using NAudio.Wave;

namespace TaskApp.Speech.Testing;

/// <summary>
/// <c>--fake-voice &lt;wav&gt;</c>: a microphone that "hears" a WAV file. <see cref="StartRecording"/> delivers the whole
/// file at once (no real-time pacing), then stays quiet until <see cref="StopRecording"/>, like a microphone in a silent
/// room. The whole file is always delivered before <see cref="RecordingStopped"/> is raised (a stop straight after the start
/// loses nothing), and both events come from one thread, in order. A file longer than the recorder's limit hits that limit
/// as a real recording would. The real recorder, format conversion and resampling run on it; only the device is replaced.
/// A file that is not PCM or float WAV, or that ends before its data chunk says it does, is refused when opened
/// (<see cref="NotSupportedException"/> / <see cref="InvalidDataException"/>), which the recorder reports as an unavailable microphone.
/// </summary>
public sealed class WavFileMicrophone : IWaveIn
{
    private const int ChunkMilliseconds = 100;
    private readonly byte[] _data;
    private readonly object _gate = new();
    private readonly TaskCompletionSource _stopSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _started, _stopped, _disposed;

    public WavFileMicrophone(string path)
    {
        try
        {
            var fileLength = new FileInfo(path).Length;
            using var reader = new WaveFileReader(path);
            WaveFormat = SpeechAudio.Normalize(reader.WaveFormat); // not PCM or float: NotSupportedException, before any data is read
            var length = reader.Length; // the data chunk's size from the header, wherever the chunk sits among the others
            if (length > Array.MaxLength || length > fileLength)
                throw new InvalidDataException($"The WAV file's data chunk says {length} bytes but the file is only {fileLength} bytes long (truncated?).");
            _data = new byte[length];
            reader.ReadExactly(_data);
        }
        catch (Exception e) when (e is FormatException or EndOfStreamException or ArgumentException)
        {
            // NAudio's own errors for a file that is not a WAV (no RIFF/fmt/data) or ends inside a chunk.
            throw new InvalidDataException($"Not a readable WAV file: {e.Message}", e);
        }
    }

    public WaveFormat WaveFormat { get; set; }

    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public void StartRecording()
    {
        lock (_gate)
        {
            if (_started) throw new InvalidOperationException("Already recording.");
            _started = true;
        }
        var chunk = Math.Max(1, WaveFormat.AverageBytesPerSecond * ChunkMilliseconds / 1000 / WaveFormat.BlockAlign) * WaveFormat.BlockAlign;
        // On another thread, as a device's capture thread is: the recorder may be holding its lock while it starts us.
        _ = Task.Run(async () =>
        {
            Exception? error = null;
            try
            {
                for (var at = 0; at < _data.Length && !Volatile.Read(ref _disposed); at += chunk)
                {
                    var count = Math.Min(chunk, _data.Length - at);
                    DataAvailable?.Invoke(this, new WaveInEventArgs(_data.AsSpan(at, count).ToArray(), count));
                }
                await _stopSignal.Task.ConfigureAwait(false); // silence until stopped
            }
            catch (Exception e)
            {
                error = e; // as a device that fails reports it
            }
            if (!Volatile.Read(ref _disposed)) RecordingStopped?.Invoke(this, new StoppedEventArgs(error));
        });
    }

    public void StopRecording()
    {
        lock (_gate)
        {
            if (!_started || _stopped) return;
            _stopped = true;
        }
        _stopSignal.TrySetResult();
    }

    public void Dispose()
    {
        Volatile.Write(ref _disposed, true);
        _stopSignal.TrySetResult();
    }
}

/// <summary>
/// The speech model's stand-in for <c>--fake-voice</c> with <c>--fake-model</c>: says what the text file next to the WAV
/// (<c>name.wav.txt</c>) holds, as the real model would for that recording, and nothing for silence or a missing file.
/// </summary>
public sealed class FixtureSpeechRecognizer(string wavPath) : ISpeechRecognizer
{
    public Task<string> TranscribeAsync(ReadOnlyMemory<float> audio, CancellationToken ct = default)
    {
        var text = audio.Length > 0 && File.Exists(wavPath + ".txt") ? File.ReadAllText(wavPath + ".txt").Trim() : "";
        return Task.FromResult(text);
    }
}
