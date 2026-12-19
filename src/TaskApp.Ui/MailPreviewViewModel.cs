using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Ui.Now;

namespace TaskApp.Ui;

/// <summary>
/// The live mail preview under a task (Triage, Now, the task page): sender, time and first lines of the task's mail, read
/// from Outlook when the task shows, with an optional short local AI summary above the body. The raw mail body is held in
/// memory only and never persisted (no database, log or settings). The one-sentence local AI summary is made once per
/// mail: it is kept in a bounded in-memory cache, in SQLite by mail id (<c>mail_summaries</c>, through
/// <see cref="IMailSummaryCache"/>) so it shows at once after a restart, even while Outlook is closed, and on the task
/// as its mail gist. Another task, or <see cref="Clear"/>, drops the displayed preview and cancels any read or summary
/// still on its way; <see cref="Dispose"/> and <see cref="ClearSummaryCache"/> clear only the in-memory cache.
/// </summary>
public sealed class MailPreviewViewModel : Observable, IDisposable
{
    /// <summary>A backstop for a previewer that ignores its own limit: the Outlook one gives up after 4 s of its own (which
    /// includes any wait behind other Outlook work), so this only matters for a seam that doesn't.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan SummaryLimit = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan OnDemandSummaryLimit = TimeSpan.FromSeconds(45);
    public const int MinSummaryBodyChars = 160;
    public const int MinOnDemandSummaryBodyChars = 80;
    public const int MaxCachedSummaries = 64;

    public const string SummaryUnavailableNote = "Couldn't summarize right now — local AI isn't ready or is busy.";
    public const string SummaryTimedOutNote = "Couldn't summarize right now — timed out.";

    private readonly string _what;
    private readonly TimeProvider _clock;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, LinkedListNode<(string EntryId, string Summary)>> _summaryCache = new(StringComparer.Ordinal);
    private readonly LinkedList<(string EntryId, string Summary)> _summaryOrder = new();
    private IMailPreview? _previewer;
    private IMailSummarizer? _summarizer;
    private Func<string, string?>? _subjectOf;
    private Guid? _for;            // the task the preview below was asked for
    private string? _mailId;
    private string? _subject;
    private string? _requester;
    private bool _isLatest = true;
    private bool _isSent;
    private MailPreview? _preview;
    private string? _summary;
    private string? _summaryNote;
    private bool _summarizing;
    private bool _missed;          // asked and got nothing: the quiet line shows
    private CancellationTokenSource? _limit;
    private CancellationTokenSource? _summaryLimit;
    internal TimeSpan? OnDemandLimitOverride { get; set; } // tests only
    private bool _disposed;
    private readonly Action<Guid, string>? _onSummaryGenerated;
    private readonly IMailSummaryCache? _summaryCacheStore;

    /// <param name="onSummaryGenerated">Called on the UI thread with a task and the model's summary of its mail, fresh or
    /// from a cache (so each task of a multi-ask mail gets it), only when the mail shown is the task's original
    /// received one (not a later mail of the thread, not a sent ask): the caller caches it as the task's mail gist.</param>
    /// <param name="summaryCache">Where summaries outlive this view model (SQLite <c>mail_summaries</c>): read before a
    /// summary is made, written after one is. Null keeps them in memory only.</param>
    public MailPreviewViewModel(string what, TimeProvider? clock = null, Action<Guid, string>? onSummaryGenerated = null,
        IMailSummaryCache? summaryCache = null)
    {
        _what = what;
        _onSummaryGenerated = onSummaryGenerated;
        _summaryCacheStore = summaryCache;
        _clock = clock ?? TimeProvider.System;
        RetryCommand = new AsyncCommand(() => { Retry(); return Task.CompletedTask; }, () => CanRetry);
        SummarizeCommand = new AsyncCommand(() => { SummarizeOnDemand(); return Task.CompletedTask; }, () => ShowSummarizeButton);
    }

    /// <summary>Retries loading the mail preview after a miss.</summary>
    public AsyncCommand RetryCommand { get; }

    /// <summary>Generates a local AI summary on demand, waking the local model if it idle-unloaded.</summary>
    public AsyncCommand SummarizeCommand { get; }

    private bool CanRetry => !_disposed && _missed && _previewer is not null && _for is not null && _mailId is not null;

    /// <summary>Wires the reader. Null (a fake-mail run) shows neither the preview nor the quiet line. Drops what is held;
    /// the owner calls <see cref="Load"/> again.</summary>
    public void UsePreview(IMailPreview? previewer)
    {
        _previewer = previewer;
        Clear();
    }

    /// <summary>Wires the optional local AI summarizer (and optional off-thread subject lookup). Null disables summaries.</summary>
    public void UseSummarizer(IMailSummarizer? summarizer, Func<string, string?>? subjectOf = null)
    {
        (_summarizer, _subjectOf) = (summarizer, subjectOf);
        CancelSummary();
        ClearSummaryCache();
        _summary = null;
        _summaryNote = null;
        RaiseSummary();
        Raise(nameof(CanSummarizeOnDemand));
    }

    /// <summary>A reader is wired, so a task with a mail will get a preview or the quiet line.</summary>
    public bool IsEnabled => _previewer is not null;

    /// <summary>The task the held preview (or the read on its way) is for; null when none.</summary>
    public Guid? For => _for;

    /// <summary>"Sent · Today 10:42" for sent asks, "Latest mail · Today 10:42" when sender matches requester, else "Alex Chen · Today 10:42"; empty until read.</summary>
    public string PreviewHeader
    {
        get
        {
            if (_preview is not { } p) return string.Empty;
            var when = p.Received is { } at ? TaskText.When(at, _clock) : "";
            string? label;
            if (_isSent)
            {
                label = "Sent";
            }
            else
            {
                var matchesRequester = !string.IsNullOrWhiteSpace(_requester)
                    && string.Equals(p.From?.Trim(), _requester.Trim(), StringComparison.OrdinalIgnoreCase);
                label = matchesRequester ? (_isLatest ? "Latest mail" : "Original mail") : p.From;
            }
            return string.Join(" · ", new[] { label, when }.Where(x => !string.IsNullOrEmpty(x)));
        }
    }

    /// <summary>The first lines of the new text of the mail, one per line; empty when there are none.</summary>
    public string PreviewText => _preview is { } p ? string.Join('\n', p.Lines) : string.Empty;
    public bool HasPreview => PreviewHeader.Length > 0 || PreviewText.Length > 0;
    public string SummaryText => _summary ?? string.Empty;
    public bool HasSummary => SummaryText.Length > 0;
    public bool CanSummarizeOnDemand => !_disposed && _summarizer is not null;
    public bool ShowSummarizeButton => HasPreview && !HasSummary && !IsSummarizing && CanSummarizeOnDemand && PreviewText.Length >= MinOnDemandSummaryBodyChars;
    public string SummaryNote => _summaryNote ?? string.Empty;
    public bool HasSummaryNote => SummaryNote.Length > 0;
    public bool IsSummarizing
    {
        get => _summarizing;
        private set
        {
            if (_summarizing == value) return;
            _summarizing = value;
            Raise(nameof(IsSummarizing));
            Raise(nameof(ShowSummarizeButton));
            SummarizeCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>Quiet line when the mail couldn't be read from Outlook (not running, moved, busy, slow); never an error dialog.</summary>
    public string PreviewNote => _missed && _for is not null ? "Couldn't show this mail here" : string.Empty;
    public bool HasPreviewNote => PreviewNote.Length > 0;
    public bool IsShown => HasPreview || HasPreviewNote || HasSummary;

    /// <summary>
    /// Reads <paramref name="mailId"/> for <paramref name="taskId"/>, once: asking again for the same task and mail does
    /// nothing (a refresh must not read the mail again). Live preview appears immediately; if <see cref="IMailSummarizer"/>
    /// is wired and the body is non-trivial, a short local AI summary runs asynchronously without blocking the preview.
    /// </summary>
    public void Load(Guid taskId, string? mailId, string? subject = null, string? requester = null, bool isLatest = true, bool isSent = false)
    {
        if (_disposed || _previewer is not { } previewer || mailId is null) { Clear(); return; }
        if (_for == taskId && _mailId == mailId)
        {
            _subject = subject;
            if (_requester != requester || _isLatest != isLatest || _isSent != isSent)
            {
                (_requester, _isLatest, _isSent) = (requester, isLatest, isSent);
                if (_preview is not null) Raise(nameof(PreviewHeader));
            }
            return;
        }
        Clear();
        StartLoad(previewer, taskId, mailId, subject, requester, isLatest, isSent);
    }

    private void Retry()
    {
        if (!CanRetry || _previewer is not { } previewer || _for is not { } id || _mailId is not { } mailId) return;
        var (subject, requester, isLatest, isSent) = (_subject, _requester, _isLatest, _isSent);
        Clear();
        StartLoad(previewer, id, mailId, subject, requester, isLatest, isSent);
    }

    private void StartLoad(IMailPreview previewer, Guid taskId, string mailId, string? subject, string? requester, bool isLatest, bool isSent)
    {
        (_for, _mailId, _subject, _requester, _isLatest, _isSent) = (taskId, mailId, subject, requester, isLatest, isSent);
        var limit = _limit = new CancellationTokenSource(Limit);
        var token = limit.Token; // taken now: the source is disposed when the read ends
        var inMemory = TryGetCachedSummary(mailId, out var cached) ? cached : null;
        var persisted = inMemory is null ? ReadPersisted(mailId, token) : Task.FromResult<string?>(null); // beside the Outlook read
        _ = Fetch();

        async Task Fetch()
        {
            MailPreview? got = null;
            try { got = await Task.Run(() => previewer.GetAsync(mailId, token), token); }
            catch (OperationCanceledException) { } // the task moved on, or the limit passed: not a failure to log
            catch (Exception ex) { UiLog.Info($"{_what} preview: failed ({ex.GetType().Name})"); }
            var known = inMemory ?? await persisted; // never throws: ReadPersisted logs and gives null
            limit.Dispose();
            if (_disposed || !ReferenceEquals(_limit, limit) || _for != taskId || _mailId != mailId) return;
            _preview = got;
            _missed = got is null;

            var body = PreviewText;
            var summarizer = _summarizer;
            if (known is not null)
            {
                if (inMemory is null) CacheSummary(mailId, known);
                KeepGist(taskId, known);
                _summary = known;
                RaiseAll();
                return; // made once per mail: never summarize it again
            }
            RaiseAll(); // live preview renders immediately; never waits for AI
            if (got is not null && summarizer is not null && body.Length >= MinSummaryBodyChars)
                StartSummary(taskId, mailId, subject, got.From, body, summarizer, _subjectOf, loadModelIfNeeded: false);
        }
    }

    private void SummarizeOnDemand()
    {
        if (!ShowSummarizeButton || _preview is not { } preview || _for is not { } taskId || _mailId is not { } mailId || _summarizer is not { } summarizer)
            return;
        if (TryGetCachedSummary(mailId, out var cached))
        {
            KeepGist(taskId, cached);
            _summary = cached;
            _summaryNote = null;
            RaiseSummary();
            return;
        }
        StartSummary(taskId, mailId, _subject, preview.From, PreviewText, summarizer, _subjectOf, loadModelIfNeeded: true);
    }

    private void StartSummary(Guid taskId, string mailId, string? subject, string sender, string body,
        IMailSummarizer summarizer, Func<string, string?>? subjectOf, bool loadModelIfNeeded)
    {
        if (_summaryNote is not null)
        {
            _summaryNote = null;
            Raise(nameof(SummaryNote));
            Raise(nameof(HasSummaryNote));
        }
        var summaryLimit = _summaryLimit = new CancellationTokenSource(OnDemandLimitOverride ?? (loadModelIfNeeded ? OnDemandSummaryLimit : SummaryLimit));
        var summaryToken = summaryLimit.Token;
        IsSummarizing = true;
        _ = FetchSummary();

        async Task FetchSummary()
        {
            string? raw = null;
            var fromDisk = false;
            var timedOut = false;
            try
            {
                if (loadModelIfNeeded)
                {
                    raw = await ReadPersisted(mailId, summaryToken);
                    fromDisk = raw is not null;
                }
                if (raw is null)
                {
                    var task = Task.Run(async () =>
                    {
                        var resolved = subjectOf?.Invoke(mailId);
                        var subj = string.IsNullOrWhiteSpace(resolved) ? subject ?? string.Empty : resolved;
                        return await summarizer.SummarizeAsync(subj, sender, body, summaryToken, loadModelIfNeeded).ConfigureAwait(false);
                    }, summaryToken);
                    _ = task.ContinueWith(
                        t => _ = t.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    raw = await task.WaitAsync(summaryToken); // bounds the whole wait even if a cold model load ignores the token
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { UiLog.Info($"{_what} preview summary: failed ({ex.GetType().Name})"); }
            finally
            {
                timedOut = summaryToken.IsCancellationRequested && ReferenceEquals(_summaryLimit, summaryLimit) && !_disposed;
                summaryLimit.Dispose();
            }

            if (_disposed || !ReferenceEquals(_summaryLimit, summaryLimit) || _for != taskId || _mailId != mailId) return;
            try
            {
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var clean = raw.Trim();
                    CacheSummary(mailId, clean);
                    if (!fromDisk) Persist(mailId, clean);
                    KeepGist(taskId, clean);
                    _summary = clean;
                    _summaryNote = null;
                    RaiseSummary();
                }
                else if (loadModelIfNeeded)
                {
                    _summaryNote = timedOut ? SummaryTimedOutNote : SummaryUnavailableNote;
                    Raise(nameof(SummaryNote));
                    Raise(nameof(HasSummaryNote));
                }
            }
            finally { IsSummarizing = false; }
        }
    }

    /// <summary>The summary kept in <see cref="IMailSummaryCache"/>, or null: none wired, none kept, cancelled or failed.</summary>
    private async Task<string?> ReadPersisted(string mailId, CancellationToken token)
    {
        if (_summaryCacheStore is not { } store) return null;
        try
        {
            var got = await store.GetAsync(mailId, token).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(got) ? null : got.Trim();
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            UiLog.Info($"{_what} preview summary: kept summary not read ({ex.GetType().Name} 0x{ex.HResult:X8})");
            return null;
        }
    }

    /// <summary>Fire and forget: a failed write is logged (type and HRESULT only) and changes nothing on screen.</summary>
    private void Persist(string mailId, string summary)
    {
        if (_summaryCacheStore is not { } store) return;
        Task write;
        try { write = store.SetAsync(mailId, summary); }
        catch (Exception ex) { write = Task.FromException(ex); }
        _ = write.ContinueWith(
            t =>
            {
                var ex = t.Exception!.GetBaseException();
                UiLog.Info($"{_what} preview summary: not kept ({ex.GetType().Name} 0x{ex.HResult:X8})");
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void KeepGist(Guid taskId, string summary)
    {
        if (_isLatest || _isSent) return;
        try { _onSummaryGenerated?.Invoke(taskId, summary); }
        catch (Exception ex) { UiLog.Info($"{_what} preview summary: gist not kept ({ex.GetType().Name})"); }
    }

    /// <summary>Drops the preview held in memory and any read or summary still on its way.</summary>
    public void Clear()
    {
        try { _limit?.Cancel(); }
        catch (ObjectDisposedException) { }
        CancelSummary();
        var had = _for is not null || _preview is not null || _summary is not null || _summaryNote is not null || _missed;
        (_limit, _preview, _summary, _summaryNote, _missed, _for, _mailId, _subject, _requester, _isLatest, _isSent) = (null, null, null, null, false, null, null, null, null, true, false);
        if (had) RaiseAll();
    }

    public void Dispose()
    {
        _disposed = true;
        Clear();
        ClearSummaryCache();
        Raise(nameof(CanSummarizeOnDemand));
        Raise(nameof(ShowSummarizeButton));
        RetryCommand.RaiseCanExecuteChanged();
        SummarizeCommand.RaiseCanExecuteChanged();
    }

    private void CancelSummary()
    {
        var old = _summaryLimit;
        _summaryLimit = null;
        try { old?.Cancel(); }
        catch (ObjectDisposedException) { }
        IsSummarizing = false;
    }

    private bool TryGetCachedSummary(string entryId, out string summary)
    {
        lock (_cacheGate)
        {
            if (_summaryCache.TryGetValue(entryId, out var node))
            {
                _summaryOrder.Remove(node);
                _summaryOrder.AddFirst(node);
                summary = node.Value.Summary;
                return true;
            }
        }
        summary = string.Empty;
        return false;
    }

    private void CacheSummary(string entryId, string summary)
    {
        lock (_cacheGate)
        {
            if (_disposed) return;
            if (_summaryCache.TryGetValue(entryId, out var existing))
            {
                existing.Value = (entryId, summary);
                _summaryOrder.Remove(existing);
                _summaryOrder.AddFirst(existing);
                return;
            }
            _summaryCache[entryId] = _summaryOrder.AddFirst((entryId, summary));
            while (_summaryOrder.Count > MaxCachedSummaries && _summaryOrder.Last is { } oldest)
            {
                _summaryOrder.RemoveLast();
                _summaryCache.Remove(oldest.Value.EntryId);
            }
        }
    }

    /// <summary>Clears the in-memory summaries only; the ones kept in SQLite (<c>mail_summaries</c>) stay.</summary>
    public void ClearSummaryCache() { lock (_cacheGate) { _summaryCache.Clear(); _summaryOrder.Clear(); } }

    private void RaiseSummary()
    {
        Raise(nameof(SummaryText));
        Raise(nameof(HasSummary));
        Raise(nameof(SummaryNote));
        Raise(nameof(HasSummaryNote));
        Raise(nameof(ShowSummarizeButton));
        SummarizeCommand.RaiseCanExecuteChanged();
    }

    private void RaiseAll()
    {
        foreach (var name in new[] { nameof(PreviewHeader), nameof(PreviewText), nameof(HasPreview), nameof(SummaryText), nameof(HasSummary), nameof(SummaryNote), nameof(HasSummaryNote), nameof(CanSummarizeOnDemand), nameof(ShowSummarizeButton), nameof(IsSummarizing), nameof(PreviewNote), nameof(HasPreviewNote), nameof(IsShown), nameof(For) })
            Raise(name);
        RetryCommand.RaiseCanExecuteChanged();
        SummarizeCommand.RaiseCanExecuteChanged();
    }
}
