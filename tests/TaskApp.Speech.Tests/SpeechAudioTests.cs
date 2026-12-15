using NAudio.Wave;

namespace TaskApp.Speech.Tests;

public class SpeechAudioTests
{
    [Fact]
    public void Pcm16_mono_16k_passes_through_scaled_to_float()
    {
        short[] pcm = [0, 16384, -16384, short.MaxValue, short.MinValue];
        var bytes = pcm.SelectMany(BitConverter.GetBytes).ToArray();

        var samples = SpeechAudio.ToMono16k(bytes, new WaveFormat(16_000, 16, 1));

        Assert.Equal([0f, 0.5f, -0.5f, 32767f / 32768f, -1f], samples);
    }

    [Fact]
    public void Float_stereo_48k_is_downmixed_and_resampled_to_a_third_of_the_frames()
    {
        // One second of a 440 Hz tone, left = tone, right = silence, as a WASAPI mix format would deliver it.
        var frames = 48_000;
        var bytes = new byte[frames * 2 * sizeof(float)];
        for (var i = 0; i < frames; i++)
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 8), (float)(0.8 * Math.Sin(2 * Math.PI * 440 * i / 48_000)));

        var samples = SpeechAudio.ToMono16k(bytes, WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2));

        Assert.InRange(samples.Length, 15_900, 16_100);
        Assert.InRange(samples.Max(), 0.35f, 0.45f); // downmix halves the 0.8 peak
        Assert.All(samples, s => Assert.InRange(s, -1f, 1f));
    }

    [Fact]
    public void Wasapi_extensible_mix_formats_are_normalised()
    {
        var floatStereo = SpeechAudio.Normalize(new WaveFormatExtensible(48_000, 32, 2));
        Assert.Equal(WaveFormatEncoding.IeeeFloat, floatStereo.Encoding);
        Assert.Equal((48_000, 2, 8), (floatStereo.SampleRate, floatStereo.Channels, floatStereo.BlockAlign));

        var pcm = SpeechAudio.Normalize(new WaveFormatExtensible(44_100, 16, 2));
        Assert.Equal((WaveFormatEncoding.Pcm, 16), (pcm.Encoding, pcm.BitsPerSample));

        var bytes = new byte[48_000 * 8];
        for (var i = 0; i < 48_000; i++)
        {
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 8), 0.5f);
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 8 + 4), 0.5f);
        }
        var samples = SpeechAudio.ToMono16k(bytes, new WaveFormatExtensible(48_000, 32, 2));
        Assert.InRange(samples.Length, 15_900, 16_000);
        Assert.InRange(samples[8_000], 0.49f, 0.51f);
    }

    [Fact]
    public void Pcm24_is_decoded_and_unsupported_formats_throw_NotSupported()
    {
        byte[] pcm24 = [0x00, 0x00, 0x40, 0x00, 0x00, 0xC0]; // +0.5, -0.5
        Assert.Equal([0.5f, -0.5f], SpeechAudio.ToMono16k(pcm24, new WaveFormat(16_000, 24, 1)));

        Assert.Throws<NotSupportedException>(() => SpeechAudio.Normalize(WaveFormat.CreateALawFormat(8_000, 1)));
        Assert.Throws<NotSupportedException>(() => SpeechAudio.Normalize(new WaveFormat(16_000, 12, 1)));
    }

    [Fact]
    public void Partial_trailing_frame_is_dropped_and_empty_input_gives_empty_output()
    {
        Assert.Single(SpeechAudio.ToMono16k(new byte[3], new WaveFormat(16_000, 16, 1)));
        Assert.Empty(SpeechAudio.ToMono16k([], new WaveFormat(16_000, 16, 1)));
    }

    [Fact]
    public void Silence_and_a_lone_click_are_not_speech_but_a_tone_is()
    {
        var silence = new float[SpeechAudio.SampleRate];
        Assert.False(SpeechAudio.HasSpeech(silence));

        var click = new float[SpeechAudio.SampleRate];
        click[1000] = 1f;
        Assert.False(SpeechAudio.HasSpeech(click));

        Assert.True(SpeechAudio.HasSpeech(Tone(seconds: 0.2, amplitude: 0.05)));
    }

    internal static float[] Tone(double seconds, double amplitude = 0.3) =>
        Enumerable.Range(0, (int)(seconds * SpeechAudio.SampleRate))
            .Select(i => (float)(amplitude * Math.Sin(2 * Math.PI * 300 * i / SpeechAudio.SampleRate)))
            .ToArray();
}
