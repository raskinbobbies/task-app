using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Pipeline;

namespace TaskApp.Ui.Sync;

/// <summary>
/// Bounded background worker that classifies owner sent replies against open owed email tasks via
/// <see cref="ISentUpdateClassifier"/> and applies timeline/progress updates through <see cref="CoreGateway"/>.
/// Mirrors <see cref="ReflectScheduler"/>'s start/stop lifecycle; never blocks Outlook polling or the UI thread.
/// </summary>
public sealed class SentUpdateRunner : IAsyncDisposable
{
    public const int DefaultCapacity = 64;
    public const int DefaultMaxFailuresPerMessage = 2;
    public static readonly IReadOnlyList<TimeSpan> DefaultBusyBackoffs =
    [
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(6),
        TimeSpan.FromSeconds(12),
    ];

    private readonly CoreGateway _core;
    private readonly ISentUpdateClassifier _classifier;
    private readonly Func<bool> _canRun;
    private readonly int _capacity;
    private readonly int _maxFailures;
    private readonly IReadOnlyList<TimeSpan> _busyBackoffs;
    private readonly object _gate = new();
    private readonly Queue<SourceMessage> _queue = new();
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _failures = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _signal = new(0);
    private CancellationTokenSource? _stop;
    private Task? _worker;
    private bool _stopped;

    public SentUpdateRunner(
        CoreGateway core,
        ISentUpdateClassifier classifier,
        IRunPolicy policy,
        int capacity = DefaultCapacity,
        int maxFailuresPerMessage = DefaultMaxFailuresPerMessage,
        IReadOnlyList<TimeSpan>? busyBackoffs = null,
        Func<bool>? canRun = null)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (maxFailuresPerMessage <= 0) throw new ArgumentOutOfRangeException(nameof(maxFailuresPerMessage));
        _core = core;
        _classifier = classifier;
        _canRun = canRun is null ? () => policy.Evaluate().Allowed : () => canRun() && policy.Evaluate().Allowed;
        _capacity = capacity;
        _maxFailures = maxFailuresPerMessage;
        _busyBackoffs = busyBackoffs ?? DefaultBusyBackoffs;
    }

    /// <summary>Starts the single background worker loop. Safe to call more than once; no-op after <see cref="StopAsync"/>.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_stopped || _worker is not null) return;
            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            _worker = Task.Run(() => RunLoopAsync(token));
        }
    }

    /// <summary>
    /// Fast, non-blocking enqueue of a sent reply for background classification. Drops when stopped, blank id/body,
    /// queue full, already queued/in-flight, or per-session failure cap reached.
    /// </summary>
    public bool Enqueue(SourceMessage sent)
    {
        if (string.IsNullOrWhiteSpace(sent.SourceId) || string.IsNullOrWhiteSpace(sent.Body))
            return false;

        lock (_gate)
        {
            if (_stopped) return false;
            if (_failures.TryGetValue(sent.SourceId, out var fails) && fails >= _maxFailures) return false;
            if (_queue.Count >= _capacity) return false;
            if (!_pending.Add(sent.SourceId)) return false;
            _queue.Enqueue(sent);
            _signal.Release();
            return true;
        }
    }

    /// <summary>Cancels any in-flight classification and awaits the worker loop cleanly.</summary>
    public async ValueTask StopAsync()
    {
        Task? worker;
        CancellationTokenSource? stop;
        lock (_gate)
        {
            _stopped = true;
            stop = _stop;
            _stop = null;
            worker = _worker;
            _worker = null;
            _queue.Clear();
            _pending.Clear();
        }
        stop?.Cancel();
        if (worker is not null)
        {
            try { await worker.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        stop?.Dispose();
    }

    public ValueTask DisposeAsync() => StopAsync();

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _signal.WaitAsync(ct).ConfigureAwait(false);

                SourceMessage? sent;
                lock (_gate)
                {
                    if (!_queue.TryDequeue(out sent))
                        continue;
                }

                try
                {
                    await ProcessOneAsync(sent, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    RecordFailure(sent.SourceId);
                    UiLog.Error("sent update", ex);
                }
                finally
                {
                    lock (_gate) _pending.Remove(sent.SourceId);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task ProcessOneAsync(SourceMessage sent, CancellationToken ct)
    {
        if (!_canRun())
            return;

        var target = await _core.RunAsync(s => s.FindSentUpdateTarget(sent)).ConfigureAwait(false);
        if (target is null)
            return;

        var sentTo = sent.To is { Count: > 0 } ? string.Join("; ", sent.To) : string.Empty;
        var sentCc = sent.Cc is { Count: > 0 } ? string.Join("; ", sent.Cc) : string.Empty;
        var isForward = ReplyRules.IsForward(sent.Subject);

        for (var attempt = 0; ; attempt++)
        {
            if (!_canRun())
                return;

            ct.ThrowIfCancellationRequested();

            var result = await _classifier
                .ClassifyAsync(target.Summary, sent.Subject, sentTo, sent.Body, sentCc, ct)
                .ConfigureAwait(false);

            if (ct.IsCancellationRequested)
                return;

            switch (result.Outcome)
            {
                case SentUpdateOutcome.Ok:
                    var nextProgress = result.Status switch
                    {
                        SentUpdateStatus.InProgress when !isForward => TaskProgress.InProgress,
                        SentUpdateStatus.Waiting => TaskProgress.Waiting,
                        // Done stays a one-click offer ("You replied ... · Done?"); never auto-close silently.
                        SentUpdateStatus.DoneCandidate => (TaskProgress?)null,
                        SentUpdateStatus.None => (TaskProgress?)null,
                        _ => (TaskProgress?)null,
                    };
                    var summary = isForward && result.Status != SentUpdateStatus.Waiting ? null : result.Summary;
                    var changed = await _core
                        .RunAsync(s => s.ApplySentUpdate(target.Id, sent, nextProgress, summary))
                        .ConfigureAwait(false);
                    if (changed)
                        _core.NotifyChanged();
                    return;

                case SentUpdateOutcome.Busy:
                    if (attempt >= _busyBackoffs.Count)
                        return;
                    await Task.Delay(_busyBackoffs[attempt], ct).ConfigureAwait(false);
                    continue;

                case SentUpdateOutcome.ModelUnavailable:
                    // Leave sent_updates unmarked so the next overlap or late sweep retries once the model is ready.
                    return;

                case SentUpdateOutcome.Invalid:
                    RecordFailure(sent.SourceId);
                    UiLog.Error("sent update", new InvalidOperationException("Sent update classifier returned invalid output."));
                    return;
            }
        }
    }

    private void RecordFailure(string sourceId)
    {
        lock (_gate)
            _failures[sourceId] = _failures.GetValueOrDefault(sourceId) + 1;
    }
}
