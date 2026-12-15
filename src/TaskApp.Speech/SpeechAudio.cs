using System.Buffers.Binary;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace TaskApp.Speech;

/// <summary>Audio format helpers. Speech audio in this project is always mono 16 kHz float PCM in [-1, 1].</summary>
public static class SpeechAudio
{
    public const int SampleRate = 16_000;

    private static readonly Guid PcmSubFormat = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid FloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");

    /// <summary>
    /// Maps a WASAPI mix format (usually <see cref="WaveFormatExtensible"/>) to plain PCM or IEEE float.
    /// Throws <see cref="NotSupportedException"/> for anything else.
    /// </summary>
    public static WaveFormat Normalize(WaveFormat format)
    {
        ArgumentNullException.ThrowIfNull(format);
        var encoding = format.Encoding;
        if (encoding == WaveFormatEncoding.Extensible)
        {
            var sub = (format as WaveFormatExtensible)?.SubFormat;
            encoding = sub == PcmSubFormat ? WaveFormatEncoding.Pcm
                : sub == FloatSubFormat ? WaveFormatEncoding.IeeeFloat
                : throw new NotSupportedException($"Unsupported audio sub-format {sub?.ToString() ?? "(unknown)"}.");
        }

        var supported = format.Channels >= 1 && format.SampleRate >= 1 && encoding switch
        {
            WaveFormatEncoding.Pcm => format.BitsPerSample is 8 or 16 or 24 or 32,
            WaveFormatEncoding.IeeeFloat => format.BitsPerSample == 32,
            _ => false,
        };
        if (!supported)
            throw new NotSupportedException($"Unsupported audio format: {encoding}, {format.BitsPerSample}-bit, {format.Channels} ch, {format.SampleRate} Hz.");
        if (format.BlockAlign != format.Channels * format.BitsPerSample / 8)
            throw new NotSupportedException("Unsupported audio block alignment.");

        return encoding == WaveFormatEncoding.IeeeFloat
            ? WaveFormat.CreateIeeeFloatWaveFormat(format.SampleRate, format.Channels)
            : new WaveFormat(format.SampleRate, format.BitsPerSample, format.Channels);
    }

    /// <summary>Decodes whole frames of <paramref name="format"/> (as returned by <see cref="Normalize"/>) into mono
    /// floats at the source rate. Writes one sample per frame into <paramref name="mono"/>.</summary>
    public static void DownmixToMono(ReadOnlySpan<byte> bytes, WaveFormat format, Span<float> mono)
    {
        var bytesPerSample = format.BitsPerSample / 8;
        var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat;
        var frames = Math.Min(bytes.Length / format.BlockAlign, mono.Length);
        for (var f = 0; f < frames; f++)
        {
            double sum = 0;
            for (var c = 0; c < format.Channels; c++)
                sum += Decode(bytes.Slice(f * format.BlockAlign + c * bytesPerSample, bytesPerSample), isFloat);
            mono[f] = Math.Clamp((float)(sum / format.Channels), -1f, 1f);
        }
    }

    /// <summary>Resamples mono audio to <see cref="SampleRate"/>. The result is sized to the output.</summary>
    public static float[] Resample(ReadOnlySpan<float> mono, int sourceRate)
    {
        if (sourceRate == SampleRate) return mono.ToArray();
        var source = mono.ToArray();
        try
        {
            var expected = (int)((long)source.Length * SampleRate / sourceRate);
            var output = new float[expected];
            var provider = new WdlResamplingSampleProvider(new ArrayProvider(source, sourceRate), SampleRate);
            var done = 0;
            int read;
            while (done < expected && (read = provider.Read(output, done, expected - done)) > 0) done += read;
            for (var i = 0; i < done; i++) output[i] = float.IsFinite(output[i]) ? Math.Clamp(output[i], -1f, 1f) : 0f;
            if (done < expected) Array.Resize(ref output, done);
            return output;
        }
        finally
        {
            Array.Clear(source);
        }
    }

    /// <summary>Converts captured bytes in any supported format to mono 16 kHz float samples.</summary>
    public static float[] ToMono16k(ReadOnlySpan<byte> captured, WaveFormat format)
    {
        format = Normalize(format);
        var mono = new float[captured.Length / format.BlockAlign];
        try
        {
            DownmixToMono(captured, format, mono);
            return Resample(mono, format.SampleRate);
        }
        finally
        {
            Array.Clear(mono);
        }
    }

    /// <summary>
    /// True when the audio has at least <paramref name="minFrames"/> 20 ms frames with RMS at or above
    /// <paramref name="minFrameRms"/>. 1% RMS keeps quiet speech; requiring several frames ignores a lone click.
    /// </summary>
    public static bool HasSpeech(ReadOnlySpan<float> samples, float minFrameRms = 0.01f, int minFrames = 4)
    {
        const int frame = SampleRate / 50;
        var loud = 0;
        for (var start = 0; start + frame <= samples.Length; start += frame)
        {
            double sum = 0;
            foreach (var s in samples.Slice(start, frame)) sum += float.IsFinite(s) ? (double)s * s : 0;
            if (Math.Sqrt(sum / frame) + 1e-9 >= minFrameRms && ++loud >= minFrames) return true;
        }
        return false;
    }

    private static float Decode(ReadOnlySpan<byte> s, bool isFloat)
    {
        if (isFloat)
        {
            var v = BinaryPrimitives.ReadSingleLittleEndian(s);
            return float.IsFinite(v) ? v : 0f;
        }
        return s.Length switch
        {
            1 => (s[0] - 128) / 128f,
            2 => BinaryPrimitives.ReadInt16LittleEndian(s) / 32768f,
            3 => (s[0] | s[1] << 8 | (sbyte)s[2] << 16) / 8388608f,
            _ => BinaryPrimitives.ReadInt32LittleEndian(s) / 2147483648f,
        };
    }

    private sealed class ArrayProvider(float[] samples, int rate) : ISampleProvider
    {
        private int _position;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 1);

        public int Read(float[] buffer, int offset, int count)
        {
            var n = Math.Min(count, samples.Length - _position);
            Array.Copy(samples, _position, buffer, offset, n);
            _position += n;
            return n;
        }
    }
}
