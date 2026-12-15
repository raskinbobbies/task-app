using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using TaskApp.Core;
using Whisper.net;

namespace TaskApp.Speech;

public sealed class SpeechRecognizerOptions
{
    /// <summary>Path to a whisper.cpp GGML model (see <see cref="SpeechModelCatalog"/>).</summary>
    public required string ModelPath { get; init; }

    /// <summary>ISO 639-1 code. The default model is English-only.</summary>
    public string Language { get; init; } = "en";

    public int Threads { get; init; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);

    /// <summary>Optional decoder prompt (names, jargon) that nudges spelling. Not sent anywhere.</summary>
    public string? Prompt { get; init; }

    /// <summary>Free the speech model (about 480 MB) after this long without a transcription; the next one loads it
    /// again (about a second). Null or zero keeps it loaded until the recognizer is disposed.</summary>
    public TimeSpan? UnloadAfterIdle { get; init; } = TimeSpan.FromMinutes(2);
}

/// <summary>
/// whisper.cpp in-process via Whisper.net (CPU). Loads the model on first use and frees it after
/// <see cref="SpeechRecognizerOptions.UnloadAfterIdle"/>; calls are serialized. Audio stays in memory: nothing is
/// written to disk and nothing goes over the network.
/// </summary>
public sealed partial class WhisperSpeechRecognizer : ISpeechRecognizer, IAsyncDisposable
{
    // whisper.cpp drops input shorter than one second, so short clips are padded with silence.
    private const int MinSamples = SpeechAudio.SampleRate + SpeechAudio.SampleRate / 10;

    private readonly SpeechRecognizerOptions _options;
    private readonly IdleUnload<LoadedModel> _model;
    private readonly CancellationTokenSource _disposing = new();
    private volatile bool _disposed;

    /// <param name="clock">Drives the idle unload; a test passes a fake.</param>
    public WhisperSpeechRecognizer(SpeechRecognizerOptions options, TimeProvider? clock = null)
    {
        _options = options;
        _model = new IdleUnload<LoadedModel>(Load, options.UnloadAfterIdle, clock, name: "speech model");
    }

    /// <summary>Whether the speech model is in memory now.</summary>
    public bool IsLoaded => _model.IsLoaded;

    private sealed class LoadedModel(WhisperFactory factory, WhisperProcessor processor) : IDisposable
    {
        public WhisperProcessor Processor { get; } = processor;

        // Whisper.net's sync Dispose throws while native whisper_full still runs (it keeps going after a cancel);
        // DisposeAsync waits for it to stop. This runs on a pool thread (timer, or DisposeAsync's Task.Run).
        public void Dispose()
        {
            try { Processor.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            finally { factory.Dispose(); }
        }
    }

    public async Task<string> TranscribeAsync(ReadOnlyMemory<float> audio, CancellationToken ct = default)
    {
        if (!SpeechAudio.HasSpeech(audio.Span)) return "";

        float[]? padded = null;
        if (audio.Length < MinSamples)
        {
            padded = new float[MinSamples];
            audio.Span.CopyTo(padded);
            audio = padded;
        }

        ObjectDisposedException.ThrowIf(_disposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposing.Token);
        IdleUnload<LoadedModel>.Lease lease;
        try { lease = await _model.WaitAsync(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_disposing.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new ObjectDisposedException(GetType().Name);
        }
        try
        {
            var text = new StringBuilder();
            await foreach (var segment in lease.Value.Processor.ProcessAsync(audio, linked.Token).ConfigureAwait(false))
                if (!NonSpeech().IsMatch(segment.Text))
                    text.Append(segment.Text);
            return Whitespace().Replace(text.ToString(), " ").Trim();
        }
        finally
        {
            lease.Dispose();
            if (padded is not null) Array.Clear(padded);
        }
    }

    private LoadedModel Load()
    {
        var options = _options;
        if (!File.Exists(options.ModelPath))
            throw new FileNotFoundException("Speech model not found. Download it with ModelInstaller first.", options.ModelPath);
        if (OperatingSystem.IsWindows()) EnsureVisualCppRuntime();

        var factory = WhisperFactory.FromPath(options.ModelPath);
        try
        {
            var builder = factory.CreateBuilder()
                .WithLanguage(options.Language)
                .WithThreads(options.Threads)
                .WithNoContext();
            if (!string.IsNullOrWhiteSpace(options.Prompt)) builder = builder.WithPrompt(options.Prompt);
            return new LoadedModel(factory, builder.Build());
        }
        catch
        {
            factory.Dispose();
            throw;
        }
    }

    // whisper.cpp needs the VC++ runtime; fail with a clear message instead of a bare DllNotFoundException.
    private static void EnsureVisualCppRuntime()
    {
        foreach (var library in new[] { "MSVCP140.dll", "VCRUNTIME140.dll", "VCRUNTIME140_1.dll" })
        {
            if (!NativeLibrary.TryLoad(library, out var handle))
                throw new DllNotFoundException($"The Microsoft Visual C++ runtime ({library}) is missing. Install the VC++ 2015-2022 x64 redistributable.");
            NativeLibrary.Free(handle);
        }
    }

    /// <summary>Cancels a running transcription, then frees the native model.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _disposing.Cancel();
        // Waits for a running transcription to stop; off the caller's thread, as App.OnExit blocks the UI on this.
        await Task.Run(_model.Dispose).ConfigureAwait(false);
    }

    // Whisper's non-speech markers: "[BLANK_AUDIO]", "(silence)", "[Music]", "*coughs*".
    [GeneratedRegex(@"^\s*(\[[^\]]*\]|\([^)]*\)|\*[^*]*\*)\s*$")]
    private static partial Regex NonSpeech();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
