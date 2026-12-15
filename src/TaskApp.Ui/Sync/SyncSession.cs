using TaskApp.Core;
using TaskApp.Pipeline;

namespace TaskApp.Ui.Sync;

/// <summary>
/// Background sync for one app run: builds and starts the <see cref="PipelineHost"/> off the UI thread, loads an
/// installed model (never goes online) and stops everything on dispose. Platform pieces (Outlook, the model loader)
/// come in as delegates, so this runs and is tested on Mac.
/// </summary>
public sealed class SyncSession : IAsyncDisposable
{
    private readonly bool _storeFailed;
    private readonly Func<PipelineHost> _build;
    private readonly Func<CancellationToken, Task<string?>>? _findModel;
    private readonly Func<string, IAskExtractor> _loadModel;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TimeSpan _shutdownWait;
    private readonly object _gate = new();
    private readonly HashSet<Task> _work = [];
    private bool _disposed;
    private readonly object _statusGate = new();
    private long _statusSequence;
    private volatile bool _readingPaused; // "Pause reading mail"; applied to the pipeline before it starts

    /// <param name="storeFailed">
    /// The task list fell back to memory. Sync stays off: the queue on disk would mark mail read while its tasks
    /// vanish on exit, and that mail would never be read again.
    /// </param>
    /// <param name="findModel">Finds an installed model to load on start; null when something else does (the status lines).</param>
    /// <param name="shutdownWait">How long disposing waits for pending work (default 2 s; tests pass zero).</param>
    public SyncSession(bool storeFailed, Func<PipelineHost> build, Func<CancellationToken, Task<string?>>? findModel,
        Func<string, IAskExtractor> loadModel, TimeSpan? shutdownWait = null)
    {
        _shutdownWait = shutdownWait ?? TimeSpan.FromSeconds(2);
        _storeFailed = storeFailed;
        _build = build;
        _findModel = findModel;
        _loadModel = loadModel;
    }

    public PipelineHost? Host { get; private set; }

    /// <summary>Nothing syncs this run (the task list or the queue couldn't open).</summary>
    public bool SyncOff { get; private set; }

    /// <summary>Cancelled when the session is disposed; pass it to anything started for this session.</summary>
    public CancellationToken ShuttingDown => _shutdown.Token;

    /// <summary>
    /// A status snapshot and its sequence number, raised on a background thread. Snapshots are numbered in the order
    /// they were taken, so a late one can be dropped (<see cref="StatusViewModel.Update"/>).
    /// </summary>
    public event Action<PipelineStatus, long>? StatusChanged;

    private void OnHostChanged()
    {
        if (Host is not { } host) return;
        PipelineStatus status;
        long sequence;
        try
        {
            lock (_statusGate) { status = host.Pipeline.Status; sequence = ++_statusSequence; }
        }
        catch (Exception ex) { UiLog.Error("sync status", ex); return; }
        StatusChanged?.Invoke(status, sequence);
    }

    /// <summary>Builds and starts the pipeline, then loads the model if it is installed. Never throws.</summary>
    public async Task StartAsync()
    {
        if (_storeFailed) { SyncOff = true; return; }
        PipelineHost host;
        try { host = await Task.Run(_build, ShuttingDown).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ShuttingDown.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            UiLog.Error("sync start", ex);
            SyncOff = true;
            return;
        }
        // Start under the gate: once DisposeAsync has seen the host it may dispose it, so Start must come first.
        var started = false;
        lock (_gate)
        {
            if (!_disposed)
            {
                Host = host;
                host.Changed += OnHostChanged;
                host.Pipeline.SetReadingPaused(_readingPaused); // before Start: a pause kept across a restart reads nothing
                host.Start();
                started = true;
            }
        }
        if (!started) { await host.DisposeAsync().ConfigureAwait(false); return; } // quit while building
        await OnStartedAsync().ConfigureAwait(false);
    }

    private async Task OnStartedAsync()
    {
        if (_findModel is null) return;
        try
        {
            if (await _findModel(ShuttingDown).ConfigureAwait(false) is { } path)
                await UseModelAsync(path).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ShuttingDown.IsCancellationRequested) { }
        catch (Exception ex) { UiLog.Error("model load", ex); }
    }

    /// <summary>Loads the model at <paramref name="path"/> into the running pipeline.</summary>
    /// <exception cref="InvalidOperationException">Sync is off, so there is nothing to load it into.</exception>
    public Task UseModelAsync(string path) =>
        Host is { } host
            ? Track(host.LoadModelAsync(() => _loadModel(path)))
            : throw new InvalidOperationException("Mail sync is off this session, so the model can't be used.");

    /// <summary>
    /// "Pause reading mail": no Outlook reads and no model runs while true (owner-started work, like a capture, is
    /// not affected). Queued mail stays queued. Safe before the pipeline exists: it is applied when it starts.
    /// </summary>
    public bool ReadingPaused
    {
        get => _readingPaused;
        set
        {
            lock (_gate)
            {
                _readingPaused = value;
                Host?.Pipeline.SetReadingPaused(value);
            }
        }
    }

    /// <summary>Reads a source now; returns 0 when sync is off or shutting down.</summary>
    public Task<int> PollNowAsync(string source) =>
        Host is { } host ? Track(host.PollNowAsync(source, ShuttingDown)) : Task.FromResult(0);

    /// <summary>"Read older mail" for a source; sync off reports a failure with its reason.</summary>
    public Task<ReadBackResult> ReadBackAsync(string source, TimeSpan lookback, IProgress<int>? progress, CancellationToken cancellationToken) =>
        Host is { } host
            ? Track(host.ReadBackAsync(source, lookback, progress, cancellationToken))
            : Task.FromResult(new ReadBackResult(0, ReadBackEnd.Failed, "Mail sync is off this session"));

    /// <summary>Reads the skipped messages from their sources again; 0 when sync is off or shutting down.</summary>
    public Task<int> RetrySkippedAsync() =>
        Host is { } host ? Track(host.RetrySkippedAsync(ShuttingDown)) : Task.FromResult(0);

    /// <summary>Stops listing the skipped messages that can't be read again.</summary>
    public Task<int> ClearSkippedAsync() =>
        Host is { } host ? Track(host.ClearSkippedAsync()) : Task.FromResult(0);

    /// <summary>
    /// Runs <paramref name="work"/> after <paramref name="delay"/> unless the session shuts down first. The returned
    /// task completes when the work ran or was cancelled.
    /// </summary>
    public Task After(TimeSpan delay, Func<Task> work) => Track(Task.Run(async () =>
    {
        try
        {
            await Task.Delay(delay, ShuttingDown).ConfigureAwait(false);
            await work().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ShuttingDown.IsCancellationRequested) { }
        catch (Exception ex) { UiLog.Error("sync", ex); }
    }));

    private T Track<T>(T task) where T : Task
    {
        lock (_gate)
        {
            if (_disposed) return task;
            _work.Add(task);
        }
        task.ContinueWith(t => { lock (_gate) _work.Remove(t); }, TaskContinuationOptions.ExecuteSynchronously);
        return task;
    }

    /// <summary>Cancels pending work, stops the pipeline and releases it. Waits <c>shutdownWait</c> at most.</summary>
    public ValueTask DisposeAsync() => StopAsync(ExitTimeouts.DrainFor(sessionEnding: false));

    /// <summary><see cref="DisposeAsync"/>, with at most <paramref name="drain"/> for the message in flight and for pending work.</summary>
    public async ValueTask StopAsync(TimeSpan drain)
    {
        Task[] work;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            work = [.. _work];
        }
        _shutdown.Cancel();
        if (Host is { } host)
        {
            host.Changed -= OnHostChanged;
            await host.StopAsync(drain).ConfigureAwait(false);
        }
        // A model still loading finishes on its own and is disposed by the host; don't wait for it.
        try { await Task.WhenAll(work).WaitAsync(drain < _shutdownWait ? drain : _shutdownWait).ConfigureAwait(false); }
        catch (Exception) { }
    }
}
