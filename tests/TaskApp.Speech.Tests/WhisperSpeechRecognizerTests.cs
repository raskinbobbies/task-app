using NAudio.Wave;
using Xunit.Abstractions;

namespace TaskApp.Speech.Tests;

/// <summary>Runs only when TASK_SPEECH_MODEL_PATH points at a whisper.cpp GGML model.</summary>
public sealed class SpeechModelFactAttribute : FactAttribute
{
    public SpeechModelFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TASK_SPEECH_MODEL_PATH")))
            Skip = "Set TASK_SPEECH_MODEL_PATH to a whisper.cpp model (and optionally TASK_SPEECH_SAMPLE_WAV) to run.";
    }
}

public class WhisperSpeechRecognizerTests(ITestOutputHelper output)
{
    private static string ModelPath => Environment.GetEnvironmentVariable("TASK_SPEECH_MODEL_PATH")!;

    [Fact]
    public async Task Silence_returns_empty_without_loading_a_model()
    {
        await using var recognizer = new WhisperSpeechRecognizer(new SpeechRecognizerOptions { ModelPath = "missing.bin" });
        Assert.Equal("", await recognizer.TranscribeAsync(new float[SpeechAudio.SampleRate]));
    }

    [Fact]
    public async Task Speech_with_a_missing_model_throws_FileNotFound()
    {
        await using var recognizer = new WhisperSpeechRecognizer(new SpeechRecognizerOptions { ModelPath = "missing.bin" });
        await Assert.ThrowsAsync<FileNotFoundException>(() => recognizer.TranscribeAsync(SpeechAudioTests.Tone(1)));
    }

    [Fact]
    public async Task Disposed_recognizer_refuses_work()
    {
        var recognizer = new WhisperSpeechRecognizer(new SpeechRecognizerOptions { ModelPath = "missing.bin" });
        await recognizer.DisposeAsync();
        await recognizer.DisposeAsync(); // idempotent
        await Assert.ThrowsAsync<ObjectDisposedException>(() => recognizer.TranscribeAsync(SpeechAudioTests.Tone(1)));
    }

    [SpeechModelFact]
    public async Task Real_model_cancel_then_dispose_frees_without_throwing()
    {
        var recognizer = new WhisperSpeechRecognizer(new SpeechRecognizerOptions { ModelPath = ModelPath });
        await recognizer.TranscribeAsync(SpeechAudioTests.Tone(1)); // loads the model
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var running = recognizer.TranscribeAsync(SpeechAudioTests.Tone(25), cancel.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        // whisper_full may still be running natively; the sync Dispose would throw here.
        await recognizer.DisposeAsync();
        Assert.False(recognizer.IsLoaded);
    }

    [SpeechModelFact]
    public async Task Real_model_is_freed_after_idle_and_loads_again()
    {
        var clock = new ManualClock();
        await using var recognizer = new WhisperSpeechRecognizer(
            new SpeechRecognizerOptions { ModelPath = ModelPath, UnloadAfterIdle = TimeSpan.FromMinutes(2) }, clock);
        await recognizer.TranscribeAsync(SpeechAudioTests.Tone(1));
        Assert.True(recognizer.IsLoaded);
        clock.FireAfter(TimeSpan.FromMinutes(2));
        Assert.False(recognizer.IsLoaded);
        await recognizer.TranscribeAsync(SpeechAudioTests.Tone(1));
        Assert.True(recognizer.IsLoaded);
    }

    /// <summary>One timer, fired by hand after moving time on.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        private TimerCallback? _callback;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            return new NoTimer();
        }

        public void FireAfter(TimeSpan by)
        {
            Interlocked.Add(ref _ticks, by.Ticks);
            _callback?.Invoke(null);
        }

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [SpeechModelFact]
    public async Task Real_model_transcribes_sample_speech()
    {
        await using var recognizer = new WhisperSpeechRecognizer(new SpeechRecognizerOptions { ModelPath = ModelPath });

        // A short clip below whisper.cpp's one-second minimum must not throw.
        output.WriteLine($"tone: '{await recognizer.TranscribeAsync(SpeechAudioTests.Tone(0.5))}'");

        var wav = Environment.GetEnvironmentVariable("TASK_SPEECH_SAMPLE_WAV");
        if (string.IsNullOrWhiteSpace(wav)) return;
        using var reader = new WaveFileReader(wav);
        var bytes = new byte[reader.Length];
        reader.ReadExactly(bytes);
        var audio = SpeechAudio.ToMono16k(bytes, reader.WaveFormat);

        var started = DateTime.UtcNow;
        var text = await recognizer.TranscribeAsync(audio);
        output.WriteLine($"{audio.Length / (double)SpeechAudio.SampleRate:0.0}s audio in {(DateTime.UtcNow - started).TotalSeconds:0.0}s: '{text}'");
        Assert.False(string.IsNullOrWhiteSpace(text));
    }
}
