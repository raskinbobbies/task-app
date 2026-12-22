using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Pipeline;

namespace TaskApp.Ui.Sync;

/// <summary>
/// The app's background pipeline: sources â†’ pre-filter â†’ extractor â†’ Core, writing through the same
/// <see cref="CoreGateway"/> the UI reads, so new asks reach triage and Now. Until a model is loaded the worker waits
/// ("Waiting for the model") and mail stays queued; polling still runs. Owns the inbox store and the extractor.
/// </summary>
public sealed class PipelineHost : IAsyncDisposable
{
    public static readonly TimeSpan DefaultSentDebounce = TimeSpan.FromSeconds(2);

    private readonly CoreGateway _core;
    private readonly InboxStore _inbox;
    private readonly IRunPolicy _policy;
    private readonly ModelSlot _model = new();
    private DateTimeOffset? _lastRunAt;
    private int _checkedEmailVersion;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stopping = new(); // cancels ad-hoc polls on dispose; never disposed
    private readonly HashSet<Task> _adHoc = [];
    private bool _disposed;
    private readonly ReflectScheduler? _learn;
    private readonly SentUpdateRunner? _sentUpdates;
    private readonly TaskCategoryRunner? _taskCategories;
    private readonly TimeSpan _sentDebounce;
    private CancellationTokenSource? _sentDebounceCts;

    /// <param name="memory">Turns on the reflect pass over this memory (the "Learn from my tasks" setting); null: off.</param>
    /// <param name="schedule">When the reflect pass runs; the defaults unless a test says otherwise.</param>
    /// <param name="sent">
    /// The Sent Items source (<see cref="SentSource"/>), registered through <paramref name="replies"/> (close on reply, F6):
    /// never queued for the model, starting at switch-on, silent while the switch is off. Both or neither.
    /// </param>
    public PipelineHost(CoreGateway core, InboxStore inbox, IEnumerable<PipelineSource> sources, IRunPolicy policy,
        IPreFilter? filter = null, PipelineOptions? options = null, TimeProvider? clock = null,
        MemoryStore? memory = null, ReflectSchedule? schedule = null, PipelineSource? sent = null, SentReplies? replies = null,
        ISentUpdateClassifier? sentUpdateClassifier = null, TimeSpan? sentDebounce = null,
        ITaskCategoryClassifier? taskCategoryClassifier = null, Func<bool>? isLearningEnabled = null)
    {
        if ((sent is null) != (replies is null))
            throw new ArgumentException("The Sent Items source and its replies go together.", nameof(sent));
        _core = core;
        _inbox = inbox;
        _policy = policy;
        _sentDebounce = sentDebounce ?? DefaultSentDebounce;
        if (core.Service.Options.TrackWaiting) sources = sources.Select(s => s.Name == MailSource ? WithAnswers(s, core) : s);
        if (sent is not null && replies is not null)
        {
            if (sentUpdateClassifier is not null)
                _sentUpdates = new SentUpdateRunner(core, sentUpdateClassifier, policy, canRun: () => !IsDisposed && Pipeline?.ReadingPaused != true);
            sources = sources.Append(replies.Register(sent, _sentUpdates is { } runner ? m => runner.Enqueue(m) : null));
        }
        Pipeline = new IngestPipeline(inbox, core.Service, _model, new ModelGate(_model, policy), sources, options, filter, clock,
            UiLog.Error, line => UiLog.Info(line));
        Pipeline.Changed += OnPipelineChanged;
        _ = replies?.Attach(Pipeline);
        if (memory is not null)
            _learn = new ReflectScheduler(memory, ReflectOnModel, new ReflectGate(_model, policy),
                () => inbox.Count(InboxState.Pending, InboxState.RetryLater), schedule, clock,
                line => UiLog.Info(line), UiLog.Error, isLearningEnabled);
        if (taskCategoryClassifier is not null)
        {
            _taskCategories = new TaskCategoryRunner(core, taskCategoryClassifier, policy, () => !IsDisposed && HasModel && !Pipeline.ReadingPaused);
            _core.Service.TaskCreated += OnTaskCreated;
        }
    }

    private bool IsDisposed
    {
        get { lock (_gate) return _disposed; }
    }

    private void OnTaskCreated(TaskItem task)
    {
        if (task.IsOpen && task.CategoryId is null && !task.CategoryManual)
            _taskCategories?.Enqueue(task);
    }

    /// <summary>
    /// Waiting on others (F7): every item the mail source reads also goes to <see cref="TaskService.NoteIncoming"/>, so a
    /// reply from the person asked marks their waiting task answered. Only when <see cref="CoreOptions.TrackWaiting"/> is
    /// on as the app starts; off, the mail source is registered as it was.
    /// </summary>
    private static PipelineSource WithAnswers(PipelineSource mail, CoreGateway core)
    {
        var own = mail.OnRead;
        return mail with
        {
            OnRead = message =>
            {
                own?.Invoke(message);
                if (core.Service.NoteIncoming(message) > 0) core.NotifyChanged();
            },
        };
    }

    /// <summary>The reflect call on the model the mail uses: one model, one inference at a time (its own gate).</summary>
    private Task<ReflectResult> ReflectOnModel(
        IReadOnlyList<ReflectTask> batch, IReadOnlyList<MemoryEntry> notes, Func<NoteFields, bool> isDeleted,
        IReadOnlyList<string> contactNames, CancellationToken cancellationToken) =>
        _model.Current is IGeneratorSource { Generator: var generator }
            ? ReflectPrompt.RunAsync(generator, batch, notes, isDeleted, cancellationToken, contactNames)
            : throw new InvalidOperationException("no model loaded");

    /// <summary>Cancels a learning pass in flight (Pause, Reset); the next one starts fresh.</summary>
    public void InterruptLearning() => _learn?.Interrupt();

    public const string WaitingForModel = "Waiting for the model";

    /// <summary>The Outlook mail source's name (its watermark key). Teams digests arrive as mail.</summary>
    public const string MailSource = "mail";

    /// <summary>The Sent Items source's name (its watermark key). Guarded members through the Inbox's gate (unguarded only when it is closed); see docs/SENT-ITEMS.md.</summary>
    public const string SentSource = "sent";

    public IngestPipeline Pipeline { get; }

    /// <summary>The subject of a queued mail by its bare source id (kept after the body is purged); null when the queue
    /// has no such row or the host is gone. Reads SQLite: call off the UI thread.</summary>
    public string? SubjectOf(string sourceId)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            try { return _inbox.Get(sourceId)?.Subject; }
            catch (ObjectDisposedException) { return null; } // quit while the card was loading
        }
    }

    /// <summary>The subject and arrival time of a queued mail, both from its one row, by its bare source id. Null when the queue
    /// has no such row or the host is gone. Reads SQLite: call off the UI thread. "Draft a reply" uses it.</summary>
    public TaskApp.Ui.Copilot.ReplyMail? MailOf(string sourceId)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            try { return _inbox.Get(sourceId) is { } row ? new TaskApp.Ui.Copilot.ReplyMail(row.Subject, row.ReceivedAt) : null; }
            catch (ObjectDisposedException) { return null; }
        }
    }

    /// <summary>Raised on a background thread whenever <see cref="IngestPipeline.Status"/> may have changed.</summary>
    public event Action? Changed;

    public bool HasModel => _model.Current is not null;

    /// <summary>The loaded model's text generator, if any (used for local view-name suggestions and email preview summaries).</summary>
    public ITextGenerator? Generator => (_model.Current as IGeneratorSource)?.Generator;

    /// <summary>Whether the model is allowed to run right now (not disposed, model loaded, reading not paused, and the power policy allows it).</summary>
    public bool CanRunModel
    {
        get
        {
            lock (_gate) if (_disposed) return false;
            return HasModel && !Pipeline.ReadingPaused && _policy.Evaluate().Allowed;
        }
    }

    /// <summary>Whether the model's weights are in memory now: false while none is loaded and after an idle unload
    /// (<see cref="ExtractorOptions.UnloadAfterIdle"/>), when <see cref="HasModel"/> stays true.</summary>
    public bool ModelInMemory => _model.Current switch
    {
        null => false,
        IGeneratorSource { Generator: IResidentModel resident } => resident.IsResident,
        _ => true,
    };

    /// <summary>
    /// Loads the model off the calling thread, then lets the worker run. A previous extractor is disposed; so is the new
    /// one when the host was disposed while it loaded (quit during start-up).
    /// </summary>
    public async Task LoadModelAsync(Func<IAskExtractor> load)
    {
        var extractor = await Task.Run(load).ConfigureAwait(false);
        IAskExtractor? old;
        lock (_gate)
        {
            if (_disposed) old = extractor;
            else old = _model.Swap(extractor);
        }
        (old as IDisposable)?.Dispose();
        if (old == extractor) return;
        Pipeline.ResumeNow(); // a wait left by the model that was replaced doesn't apply to this one
        _taskCategories?.Trigger();
        Changed?.Invoke();
    }

    public void Start()
    {
        Pipeline.Start();
        _learn?.Start();
        _sentUpdates?.Start();
        _taskCategories?.Start();
    }

    /// <summary>
    /// Schedules an immediate Sent Items poll after a brief debounce (<see cref="DefaultSentDebounce"/>), triggered by
    /// Outlook's <c>Sent Items</c> <c>ItemAdd</c> event so sent mail is scanned right after sending instead of waiting
    /// for the 5-minute poll interval. Safe from any thread; rapid calls coalesce into one poll; no-op once disposed.
    /// </summary>
    public void NotifySentItemAdded()
    {
        CancellationTokenSource? previous;
        CancellationTokenSource next;
        Task? pending = null;
        lock (_gate)
        {
            if (_disposed || !Pipeline.SourceNames.Contains(SentSource)) return;
            previous = _sentDebounceCts;
            next = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            _sentDebounceCts = next;
            var token = next.Token;
            pending = Task.Run(async () =>
            {
                try
                {
                    if (_sentDebounce > TimeSpan.Zero)
                        await Task.Delay(_sentDebounce, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested || Pipeline.ReadingPaused) return;
                    await PollNowAsync(SentSource, token).ConfigureAwait(false);
                    if (!token.IsCancellationRequested)
                        Pipeline.ResumeNow();
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { UiLog.Error("sent immediate poll", ex); }
                finally
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_sentDebounceCts, next)) _sentDebounceCts = null;
                        if (pending is not null) _adHoc.Remove(pending);
                    }
                    next.Dispose();
                }
            });
            _adHoc.Add(pending);
        }
        try { previous?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Reads a source now (e.g. after "Try again") instead of at its next poll; waits for a poll already running.
    /// Returns 0 once the host is disposed. Dispose cancels and waits for it, so it never reads after the inbox closes.
    /// </summary>
    public async Task<int> PollNowAsync(string source, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        Task<int> poll;
        lock (_gate)
        {
            if (_disposed) return 0;
            poll = Pipeline.PollAsync(source, linked.Token);
            _adHoc.Add(poll);
        }
        try { return await poll.ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { return 0; }
        finally { lock (_gate) _adHoc.Remove(poll); }
    }

    /// <summary>
    /// "Read older mail": queues a source's unseen mail from the last <paramref name="lookback"/> (the pipeline caps it
    /// at <see cref="IngestPipeline.MaxReadBack"/>). Tracked like <see cref="PollNowAsync"/>, so dispose cancels it
    /// before the inbox closes; a disposed host, or one disposed meanwhile, returns <see cref="ReadBackEnd.Cancelled"/>.
    /// </summary>
    public async Task<ReadBackResult> ReadBackAsync(string source, TimeSpan lookback, IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        Task<ReadBackResult> read;
        lock (_gate)
        {
            if (_disposed) return new ReadBackResult(0, ReadBackEnd.Cancelled, null);
            read = Pipeline.ReadBackAsync(source, lookback, progress, linked.Token);
            _adHoc.Add(read);
        }
        try { return await read.ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new ReadBackResult(0, ReadBackEnd.Cancelled, null);
        }
        finally { lock (_gate) _adHoc.Remove(read); }
    }

    /// <summary>
    /// "Try again" for skipped messages: marks them to be read again and reads every source now. Returns how many
    /// were marked; 0 once the host is disposed. The queue file is touched on a pool thread, never the caller's (UI).
    /// </summary>
    public async Task<int> RetrySkippedAsync(CancellationToken cancellationToken = default)
    {
        // Paused: marking them "looking in Outlook" would say something that isn't happening. They stay skipped.
        if (Pipeline.ReadingPaused) return 0;
        var n = await OffThreadAsync(Pipeline.RetryFailed).ConfigureAwait(false);
        if (n > 0)
            foreach (var source in Pipeline.SourceNames) await PollNowAsync(source, cancellationToken).ConfigureAwait(false);
        return n;
    }

    /// <summary>
    /// "Clear" for skipped messages that can't be read again (too old, or gone from Outlook). Returns how many;
    /// 0 once the host is disposed.
    /// </summary>
    public Task<int> ClearSkippedAsync() => OffThreadAsync(Pipeline.ClearUnreadable);

    /// <summary>Runs a queue write on a pool thread; 0 once disposed (the lock keeps dispose from closing the inbox under it).</summary>
    private Task<int> OffThreadAsync(Func<int> write) => Task.Run(() =>
    {
        lock (_gate) return _disposed ? 0 : write();
    });

    private void OnPipelineChanged(object? sender, EventArgs e)
    {
        try
        {
            bool changed;
            lock (_gate)
            {
                var last = Pipeline.Status.LastRunAt;
                var version = Pipeline.CheckedEmailVersion;
                changed = last != _lastRunAt || version != _checkedEmailVersion;
                _lastRunAt = last;
                _checkedEmailVersion = version;
            }
            if (changed) _core.NotifyChanged();
            if (!Pipeline.ReadingPaused && HasModel) _taskCategories?.Trigger();
        }
        catch (Exception ex) { UiLog.Error("pipeline status", ex); }
        Changed?.Invoke();
    }

    /// <summary>Stops the loops (the message in flight gets a short drain), then releases the model and the inbox.</summary>
    public ValueTask DisposeAsync() => StopAsync(ExitTimeouts.DrainFor(sessionEnding: false));

    /// <summary><see cref="DisposeAsync"/> with its own <paramref name="drain"/>: after it the message in flight is cancelled
    /// and stays queued, its try given back.</summary>
    public async ValueTask StopAsync(TimeSpan drain)
    {
        Task[] adHoc;
        CancellationTokenSource? sentDebounce;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            sentDebounce = _sentDebounceCts;
            _sentDebounceCts = null;
            adHoc = [.. _adHoc];
        }
        try { sentDebounce?.Cancel(); }
        catch (ObjectDisposedException) { }
        Pipeline.Changed -= OnPipelineChanged;
        if (_taskCategories is not null) _core.Service.TaskCreated -= OnTaskCreated;
        _stopping.Cancel();
        if (_learn is not null) await _learn.DisposeAsync().ConfigureAwait(false);
        if (_sentUpdates is not null) await _sentUpdates.StopAsync().ConfigureAwait(false);
        if (_taskCategories is not null) await _taskCategories.StopAsync().ConfigureAwait(false);
        await Pipeline.StopAsync(drain).ConfigureAwait(false);
        try { await Task.WhenAll(adHoc).WaitAsync(drain).ConfigureAwait(false); }
        catch (Exception) { } // cancelled or failed: either way it is finished (or abandoned)
        await Pipeline.DisposeAsync().ConfigureAwait(false);
        (_model.Swap(null) as IDisposable)?.Dispose();
        _inbox.Dispose();
    }

    /// <summary>The extractor, swapped in once a model is loaded.</summary>
    private sealed class ModelSlot : IAskExtractor, IExtractionStatsSource
    {
        private IAskExtractor? _current;
        public IAskExtractor? Current => Volatile.Read(ref _current);
        public IAskExtractor? Swap(IAskExtractor? next) => Interlocked.Exchange(ref _current, next);

        public ExtractionStats? TakeStats() => (Current as IExtractionStatsSource)?.TakeStats();

        public Task<ExtractionResult> ExtractAsync(SourceMessage message, CancellationToken cancellationToken) =>
            Current?.ExtractAsync(message, cancellationToken)
            ?? Task.FromResult(new ExtractionResult(message.SourceId, ExtractionStatus.RetryLater, [], WaitingForModel));
    }

    /// <summary>The reflect pass needs a model that can lend its generator, on top of the mail policy.</summary>
    private sealed class ReflectGate(ModelSlot model, IRunPolicy inner) : IRunPolicy
    {
        public RunDecision Evaluate() =>
            model.Current is IGeneratorSource ? inner.Evaluate() : RunDecision.No(WaitingForModel);
    }

    /// <summary>Holds the worker (not polling) while there is no model, so queued mail isn't retried into failure.</summary>
    private sealed class ModelGate(ModelSlot model, IRunPolicy inner) : IRunPolicy
    {
        public RunDecision Evaluate() => model.Current is null ? RunDecision.No(WaitingForModel) : inner.Evaluate();
    }
}

/// <summary>Adapts the extraction rule filter to the pipeline's seam (Pipeline doesn't reference Extraction).</summary>
public sealed class RulePreFilter(TaskApp.Extraction.Filtering.IMessageFilter filter) : IPreFilter
{
    public PreFilterDecision Evaluate(SourceMessage message)
    {
        var d = filter.Evaluate(message);
        return new PreFilterDecision(d.Keep, d.Reason);
    }
}
