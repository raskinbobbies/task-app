using System.Diagnostics;
using System.Text;
using LLama;
using LLama.Common;
using LLama.Exceptions;
using LLama.Native;
using LLama.Sampling;
using Microsoft.Extensions.Logging;
using TaskApp.Core;

namespace TaskApp.Extraction;

/// <summary>The prompt plus the token cap doesn't fit the model context. The caller can shorten the body and retry.</summary>
public sealed class PromptTooLongException(int promptTokens, int availableTokens)
    : Exception($"prompt is {promptTokens} tokens, the context leaves room for {availableTokens}")
{
    public int PromptTokens { get; } = promptTokens;
    public int AvailableTokens { get; } = availableTokens;
}

/// <summary>Whether a generator's model is in memory right now (the usage line's "model loaded").</summary>
public interface IResidentModel
{
    bool IsResident { get; }
}

/// <summary>
/// llama.cpp in-process via LLamaSharp. Loads the model and one context (KV cache) and reuses them for every message,
/// clearing the cache between messages, so there is no per-message multi-hundred-MB allocation. After
/// <see cref="ExtractorOptions.UnloadAfterIdle"/> with no call both are freed, and the next call loads them again
/// (a few seconds). One inference at a time; a load or unload never overlaps one.
/// </summary>
public sealed class LlamaTextGenerator : ITextGenerator, IResidentModel, IDisposable
{
    private readonly IdleUnload<LoadedModel> _model;
    private readonly CancellationTokenSource _disposing = new();
    private readonly ILogger? _log;
    private int _disposeStarted;

    private sealed class LoadedModel(LLamaWeights weights, LLamaContext context) : IDisposable
    {
        public LLamaWeights Weights { get; } = weights;
        public LLamaContext Context { get; } = context;

        public void Dispose()
        {
            Context.Dispose();
            Weights.Dispose();
        }
    }

    /// <param name="clock">Drives the idle unload; a test passes a fake.</param>
    public LlamaTextGenerator(ExtractorOptions options, TimeProvider? clock = null)
    {
        if (!File.Exists(options.ModelPath))
            throw new FileNotFoundException("Model file not found. Download it with ModelInstaller first.", options.ModelPath);

        var started = Stopwatch.StartNew();
        LoadedModel first;
        (Backend, first) = LoadMarked(options);
        options.Logger?.LogInformation("{Line}", LlamaBackend.LoadedLine(Backend, LlamaBackend.OffloadedLayers, started.Elapsed, Path.GetFileName(options.ModelPath)));
        _log = options.Logger;
        // A reload uses the native library already in the process, so the backend can't change. Each reload logs the
        // same line as the first load, so a reload that offloads fewer layers (VRAM taken meanwhile) shows up.
        _model = new IdleUnload<LoadedModel>(() =>
            {
                var reload = Stopwatch.StartNew();
                var (_, model) = LoadMarked(options);
                options.Logger?.LogInformation("{Line}", LlamaBackend.LoadedLine(Backend, LlamaBackend.OffloadedLayers, reload.Elapsed, Path.GetFileName(options.ModelPath)));
                return model;
            }, options.UnloadAfterIdle, clock,
            options.Logger is { } log ? line => log.LogInformation("{Line}", line) : null);
        _model.Adopt(first);
    }

    /// <summary>One load, with the crash marker (a reload can crash a bad driver too) and counted as busy time.</summary>
    private static (LlamaBackendInfo Backend, LoadedModel Model) LoadMarked(ExtractorOptions options)
    {
        var preferred = LlamaBackend.CpuAfterUnfinishedLoad ? LlamaBackendPreference.Cpu : options.Backend;
        BusyActivity.Begin(); // loading the model is model work, not idle time, in the usage line
        try
        {
            return ModelLoadMarker.Run(options.LoadMarkerPath, preferred, options.Logger,
                (preference, afterUnfinished) =>
                {
                    if (afterUnfinished)
                        LlamaBackend.NoteCpuAfterUnfinishedLoad();
                    return Load(options, preference);
                });
        }
        finally { BusyActivity.End(); }
    }

    private static (LlamaBackendInfo, LoadedModel) Load(ExtractorOptions options, LlamaBackendPreference preference)
    {
        var backend = LlamaBackend.Load(preference);
        var parameters = new ModelParams(options.ModelPath)
        {
            ContextSize = options.ContextSize,
            GpuLayerCount = options.GpuLayerCount,
            Threads = options.Threads,
            // Memory-mapped (the default) and not locked: the mapped file pages are shared and the OS can drop them
            // under pressure. Read into private buffers instead, the CPU backend held 0.7 GB more private memory.
            UseMemorymap = true,
            UseMemoryLock = false,
        };
        LlamaBackend.BeginModelLoad();
        var weights = LLamaWeights.LoadFromFile(parameters);
        try
        {
            return (backend, new LoadedModel(weights, weights.CreateContext(parameters)));
        }
        catch
        {
            weights.Dispose();
            throw;
        }
    }

    /// <summary>The native backend in use (for an About line).</summary>
    public LlamaBackendInfo Backend { get; }

    /// <summary>Whether the weights and context are in memory now (false after an idle unload).</summary>
    public bool IsResident => _model.IsLoaded;

    public Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken cancellationToken) =>
        ModelCall.RunAsync(_model, request, cancellationToken, _disposing.Token, this, _log,
            (model, ct) => RunAsync(model, request, ct));

    private static async Task<GenerationResult> RunAsync(LoadedModel model, GenerationRequest request, CancellationToken ct)
    {
        var weights = model.Weights;
        var context = model.Context;
        // Templates trim the message text; trim it first so it can be found in the result.
        var user = request.User.Trim();
        var template = new LLamaTemplate(weights) { AddAssistant = true };
        template.Add("system", request.System);
        template.Add("user", user);
        var prompt = Encoding.UTF8.GetString(template.Apply());

        var tokens = Tokenize(context, prompt, user);
        var available = (int)context.ContextSize - request.MaxTokens;
        if (tokens.Length > available)
            throw new PromptTooLongException(tokens.Length, available);
        if (request.Meter is { } meter) meter.PromptTokens = tokens.Length;

        // Fresh state for this message; the KV buffer itself stays allocated.
        context.NativeHandle.MemoryClear(true);

        using var sampler = new DefaultSamplingPipeline
        {
            Temperature = 0,
            Grammar = new Grammar(request.Grammar, "root"),
            GrammarOptimization = DefaultSamplingPipeline.GrammarOptimizationMode.Extended,
        };

        var batch = new LLamaBatch();
        var batchSize = (int)context.BatchSize;
        var pos = 0;
        for (var start = 0; start < tokens.Length; start += batchSize)
        {
            ct.ThrowIfCancellationRequested();
            batch.Clear();
            var end = Math.Min(start + batchSize, tokens.Length);
            for (var i = start; i < end; i++)
                batch.Add(tokens[i], pos++, LLamaSeqId.Zero, i == tokens.Length - 1);
            await DecodeAsync(context, batch, ct).ConfigureAwait(false);
        }

        var decoder = new StreamingTokenDecoder(context);
        var output = new StringBuilder();
        var written = 0;
        var hitCap = await GenerationLoop.RunAsync(
            request.MaxTokens,
            () =>
            {
                ct.ThrowIfCancellationRequested();
                return sampler.Sample(context.NativeHandle, batch.TokenCount - 1);
            },
            token => token.IsEndOfGeneration(context.Vocab),
            async token =>
            {
                if (request.Meter is { } m) m.OutputTokens = ++written;
                decoder.Add(token);
                output.Append(decoder.Read());

                batch.Clear();
                batch.Add(token, pos++, LLamaSeqId.Zero, true);
                await DecodeAsync(context, batch, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
        return new GenerationResult(output.ToString(), hitCap);
    }

    /// <summary>See <see cref="PromptPieces"/>: the user text is never parsed for control tokens.</summary>
    private static LLamaToken[] Tokenize(LLamaContext context, string prompt, string user)
    {
        var tokens = new List<LLamaToken>();
        foreach (var (text, special) in PromptPieces.Split(prompt, user))
            tokens.AddRange(context.Tokenize(text, addBos: tokens.Count == 0, special: special));
        return [.. tokens];
    }

    private static async Task DecodeAsync(LLamaContext context, LLamaBatch batch, CancellationToken ct)
    {
        var result = await context.DecodeAsync(batch, ct).ConfigureAwait(false);
        if (result != DecodeResult.Ok)
            throw new LLamaDecodeError(result);
    }

    /// <summary>Cancels a running inference, waits for it to stop, then frees the context and weights.</summary>
    public void Dispose()
    {
        // Idempotent and safe to call from several threads: only the first caller cancels, waits and frees.
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            return;
        _disposing.Cancel();
        _model.Dispose(); // waits a few seconds for the inference (or a reload) to stop
        // _disposing stays undisposed: a call abandoned by a bounded Dispose may still read its token.
    }
}

/// <summary>The model couldn't be loaded again after an idle unload (memory or VRAM taken, the file replaced). Not the
/// message's fault: the extractor holds the queue and tries again later.</summary>
public sealed class ModelLoadException(Exception inner)
    : Exception($"the model couldn't be loaded ({inner.GetType().Name}: {inner.Message})", inner);

/// <summary>
/// One call on a model that may have been freed while idle, apart from llama.cpp so it can be tested: waits its turn,
/// loads the model if needed, then runs with <see cref="GenerationRequest.Timeout"/>, which starts only once the model
/// is loaded (a reload is not generation time). A failed load throws <see cref="ModelLoadException"/>.
/// </summary>
public static class ModelCall
{
    public static async Task<T> RunAsync<TModel, T>(IdleUnload<TModel> model, GenerationRequest request,
        CancellationToken cancellationToken, CancellationToken disposing, object owner, ILogger? log,
        Func<TModel, CancellationToken, Task<T>> run) where TModel : class, IDisposable
    {
        // One inference at a time: the app runs extraction in the background, and RAM is the constraint.
        var asked = Stopwatch.GetTimestamp();
        IdleUnload<TModel>.Lease lease;
        using (var waitOrQuit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disposing))
        {
            try { lease = await model.WaitAsync(waitOrQuit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (disposing.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new ObjectDisposedException(owner.GetType().Name);
            }
        }
        var held = Stopwatch.GetTimestamp();
        BusyActivity.Begin(); // counts as busy time in the usage line; ended in the finally below
        if (request.Meter is { } meter0) meter0.Wait += Stopwatch.GetElapsedTime(asked, held);
        try
        {
            // A model freed while idle loads again here; its load counts as model time, not queue wait.
            TModel loaded;
            try { loaded = lease.Value; }
            catch (Exception ex) when (ex is not OperationCanceledException and not ObjectDisposedException)
            {
                log?.LogWarning("model: load failed ({Type}: {Message}); mail waits and tries again", ex.GetType().Name, ex.Message);
                throw new ModelLoadException(ex);
            }
            // The generation clock starts here, after the queue wait and any reload.
            using var timeout = new CancellationTokenSource();
            if (request.Timeout is { } limit)
                timeout.CancelAfter(limit);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disposing, timeout.Token);
            try
            {
                return await run(loaded, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"generation took longer than {request.Timeout!.Value.TotalSeconds:F0} s");
            }
        }
        finally
        {
            if (request.Meter is { } meter) meter.Generation += Stopwatch.GetElapsedTime(held);
            BusyActivity.End();
            lease.Dispose();
        }
    }
}
