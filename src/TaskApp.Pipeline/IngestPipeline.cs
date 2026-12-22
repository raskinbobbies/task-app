using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using TaskApp.Core;

namespace TaskApp.Pipeline;

/// <summary>
/// Background engine: one poll loop per source fills the <see cref="InboxStore"/> queue; one worker takes queued
/// messages one at a time through the pre-filter, the extractor and <see cref="TaskService.Ingest(SourceMessage, ExtractionResult)"/>.
/// Polling always runs; only the worker (the model) waits for the <see cref="IRunPolicy"/>.
/// <see cref="PollAsync"/> and <see cref="ProcessNextAsync"/> are the single steps the loops repeat; tests drive them directly.
/// </summary>
public sealed class IngestPipeline : IAsyncDisposable
{
    private readonly InboxStore _inbox;
    private readonly TaskService _tasks;
    private readonly IAskExtractor _extractor;
    private readonly IRunPolicy _policy;
    private readonly IPreFilter? _filter;
    private readonly PipelineOptions _options;
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, PipelineSource> _sources;
    private readonly Dictionary<string, SourceStatus> _sourceStatus;
    private readonly Dictionary<string, DateTimeOffset> _nextSweep = [];
    /// <summary>Per source, when each retrying row was last asked about by id (a sequence number), to rotate the asking.</summary>
    private readonly Dictionary<string, Dictionary<string, long>> _goneAsked = [];
    private long _goneAskSeq;
    /// <summary>
    /// Per source, per withheld row behind the late window: the scheduled sweep's reach-backs for it so far and when the
    /// next may run (see <see cref="WithheldToReach"/>). In memory: a restart reaches back to every withheld row anyway.
    /// </summary>
    private readonly Dictionary<string, Dictionary<string, (int Tries, DateTimeOffset NextAt)>> _reachTries = [];
    private readonly Dictionary<string, DateTimeOffset> _unreadySince = []; // first unready poll of the current spell
    private readonly Action<string, Exception>? _log;
    private readonly Action<string>? _logInfo;
    private readonly Dictionary<string, SemaphoreSlim> _pollGates; // never disposed: no wait handle is ever made
    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);

    private CancellationTokenSource? _stop; // stops taking new work
    private CancellationTokenSource? _work; // cancels the message in flight (after the drain timeout)
    private Task[] _loops = [];
    private Task? _stopping;
    private bool _disposed;
    private DateTimeOffset? _lastRunAt;
    private string? _pausedReason;
    private int _polling; // source reads under way (the "Checking Outlookâ€¦" line)
    private volatile bool _readingPaused; // the owner paused reading: no polls, no model runs
    private TaskCompletionSource _resumed = NewResume();
    private int _modelMisses; // RetryLater results in a row, counting one message's repeats once
    private string? _lastMiss;
    private long _answers; // extractions the model finished (Completed or Failed)
    private readonly Dictionary<string, long> _missedAt = []; // _answers at each waiting message's last RetryLater
    private DateTimeOffset _holdUntil; // the queue waits until then after a RetryLater
    private readonly Dictionary<string, int> _onReadFailed = []; // OnRead throws in the current failing spell
    private readonly Dictionary<string, int> _onReadPoll = []; // OnRead throws in the poll under way

    /// <summary>The paused reason while the owner has paused reading mail.</summary>
    public const string OwnerPaused = "Paused by you";

    /// <summary>The paused reason while the queue is held after the model was busy or timed out.</summary>
    public const string ModelHold = "The model couldn't read mail just now: trying again later";

    /// <summary>
    /// How an extractor starts the error of a RetryLater that this message caused (its own timeout or model error),
    /// as opposed to a model that is busy or missing. Only these can count against the message. The same text as
    /// <c>LlamaAskExtractor.PerMessage</c> (Pipeline doesn't reference Extraction; a test keeps them equal).
    /// </summary>
    public const string ThisMessage = "this message: ";

    /// <summary>
    /// The source whose queued rows the model takes first: a row from any other source is taken only when no row of
    /// this one is due, so the owner's incoming mail is never delayed by other sources (e.g. their own sent mail).
    /// Nothing starves for good: a mail row stops being due once it is tried (finished, or rescheduled with back-off),
    /// so other rows wait only while a mail backlog is due, and for ever only if mail keeps arriving faster than the
    /// model reads it, which is the intended trade.
    /// </summary>
    public const string FirstSource = "mail";

    /// <summary>Starts the detail of withheld mail given up after <see cref="PipelineOptions.WithheldRecoveryLimit"/>.</summary>
    internal const string StillUnreadable = "Gave up: still unreadable";

    /// <summary>A source's status message when the local queue (<c>pipeline.db</c>) failed, not the source.</summary>
    public const string QueueFailed = "Task's mail queue couldn't be read; see the log";

    public IngestPipeline(
        InboxStore inbox, TaskService tasks, IAskExtractor extractor, IRunPolicy policy,
        IEnumerable<PipelineSource> sources, PipelineOptions? options = null, IPreFilter? filter = null,
        TimeProvider? clock = null, Action<string, Exception>? log = null, Action<string>? logInfo = null)
    {
        _log = log;
        _logInfo = logInfo;
        _inbox = inbox;
        _tasks = tasks;
        _extractor = extractor;
        _policy = policy;
        _filter = filter;
        _options = options ?? new PipelineOptions();
        if (_options.MaxAttempts < 1) throw new ArgumentOutOfRangeException(nameof(options), "MaxAttempts must be at least 1.");
        _clock = clock ?? TimeProvider.System;
        _sources = sources.ToDictionary(s => s.Name);
        _sourceStatus = _sources.Keys.ToDictionary(n => n, n => new SourceStatus(n, SourceState.Unknown, null, null));
        _pollGates = _sources.Keys.ToDictionary(n => n, _ => new SemaphoreSlim(1, 1));
    }

    /// <summary>Raised (on a background thread) whenever <see cref="Status"/> may have changed.</summary>
    public event EventHandler? Changed;

    public PipelineStatus Status
    {
        get
        {
            var reach = _clock.GetUtcNow() - _options.WithheldRecoveryLimit;
            lock (_gate)
                return new PipelineStatus(
                    _sourceStatus.Values.OrderBy(s => s.Name, StringComparer.Ordinal).ToList(),
                    _inbox.Count(InboxState.Pending, InboxState.RetryLater),
                    _lastRunAt,
                    _inbox.Count(InboxState.Failed),
                    _stop is not null && _stopping is null,
                    _pausedReason,
                    _inbox.Count(InboxState.Withheld),
                    _inbox.Newest(InboxState.Failed, _options.SkippedShown)
                        .Select(e => new SkippedMessage(e.From, e.Subject, e.ReceivedAt, e.Detail, CanRetry(e, reach),
                            e.Detail?.StartsWith(InboxStore.PartlyRead, StringComparison.Ordinal) == true)).ToList(),
                    _inbox.Count(InboxState.Retrying),
                    _inbox.CountRetryable(reach),
                    Volatile.Read(ref _polling) > 0,
                    _inbox.CountDue(_clock.GetUtcNow()));
        }
    }

    /// <summary>
    /// The owner's "Pause reading mail": while true the poll loops don't read a source and the worker takes no
    /// message. Queued mail stays queued; polls resume from the watermark (and its overlap), so nothing is lost. A
    /// read or model run already under way finishes. Manual reads (<see cref="PollAsync"/>) are the caller's to hold.
    /// </summary>
    public bool ReadingPaused => _readingPaused;

    /// <summary>Pauses or resumes reading; resuming wakes the poll loops and the worker at once.</summary>
    public void SetReadingPaused(bool paused)
    {
        lock (_gate)
        {
            if (_readingPaused == paused) return;
            _readingPaused = paused;
            if (paused) _resumed = NewResume();
            else _resumed.TrySetResult();
        }
        if (!paused) Nudge();
        RaiseChanged();
    }

    private static TaskCompletionSource NewResume() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The sources' names. No database read, so safe on the UI thread.</summary>
    public IReadOnlyCollection<string> SourceNames => _sources.Keys;

    private static bool CanRetry(InboxEntry e, DateTimeOffset reach) =>
        e.ReceivedAt >= reach && e.Detail?.StartsWith(InboxStore.GoneDetail, StringComparison.Ordinal) != true;

    /// <summary>Messages that couldn't be read (failed, or withheld by the source), newest first.</summary>
    public IReadOnlyList<InboxEntry> Failed => _inbox.List(InboxState.Failed, InboxState.Withheld, InboxState.Retrying);

    // ---- Single steps ----

    /// <summary>
    /// Reads a source since its watermark minus the overlap and queues what's new; every
    /// <see cref="PipelineOptions.LateSweepInterval"/>, and when the source recovers, also sweeps
    /// <see cref="PipelineOptions.LateArrivalWindow"/> behind the watermark for late arrivals. Returns how many were new.
    /// Polls of one source never overlap: an extra poll ("Try again") waits for the loop's poll to finish, so a source's
    /// per-read state (e.g. which mail is flagged) and the recovery sweep belong to one read at a time.
    /// </summary>
    public async Task<int> PollAsync(string sourceName, CancellationToken cancellationToken = default)
    {
        var gate = _pollGates[sourceName];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Paused by the owner (also while this poll waited for the one ahead of it): reads nothing.
            if (_readingPaused) return 0;
            // WaitAsync can still grant the gate when the token is cancelled as the poll ahead releases it (dispose
            // cancels both at once), so check again: a cancelled poll must never reach the source.
            cancellationToken.ThrowIfCancellationRequested();
            using var busy = BusyActivity.Span(); // reading a source is "reading mail", not idle, in the usage line
            Interlocked.Increment(ref _polling);
            RaiseChanged();
            try { return await PollCoreAsync(sourceName, cancellationToken).ConfigureAwait(false); }
            finally
            {
                Interlocked.Decrement(ref _polling);
                RaiseChanged(); // also on a cancelled or failed read, so the "checking" state never sticks
            }
        }
        finally { gate.Release(); }
    }

    private async Task<int> PollCoreAsync(string sourceName, CancellationToken cancellationToken)
    {
        var source = _sources[sourceName];
        var now = _clock.GetUtcNow();
        SourceStatus previous;
        lock (_gate) previous = _sourceStatus[sourceName];

        var added = new StrongBox<int>(); // counts across a read that throws halfway
        lock (_gate) _onReadPoll[sourceName] = 0;
        SourceStatus status;
        try
        {
            if (_inbox.GetWatermark(sourceName) is null)
                _inbox.AdvanceWatermark(sourceName, now - (source.InitialLookback ?? _options.InitialLookback), initialPending: true);
            var initialScan = _inbox.InitialPending(sourceName);
            var watermark = _inbox.GetWatermark(sourceName)!.Value;
            var from = watermark - _options.Overlap;
            // A source's own lookback is exact: no read reaches behind its first read, not even by the overlap.
            if (source.InitialLookback is not null && _inbox.GetFirstRead(sourceName) is { } start && from < start)
                from = start;
            var newest = await ReadAsync(source, from, now, added, cancellationToken, initialScan: initialScan).ConfigureAwait(false);
            // A throwing read keeps its cursor. A capped page advances it but stays in the initial scan.
            // Never past "now", so one mail with a clock-skewed future time can't hide everything before it.
            var report = Report(source.Report, null);
            status = new SourceStatus(sourceName, report?.State ?? SourceState.Ok, report?.Message, now, Note(source));

            var pending = initialScan && (!IsReady(status.State) || !Report(source.ReadComplete, true));
            if (newest is not null || initialScan)
                _inbox.AdvanceWatermark(sourceName, newest is { } n ? (n < now ? n : now) : watermark, pending);

            if (IsReady(status.State))
                await SweepAsync(source, watermark, previous, now, added, cancellationToken, initialScan).ConfigureAwait(false);
            if (OnReadSpell(source) is { } failing) status = status with { Note = failing };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SqliteException e)
        {
            // The local queue failed, not the source: say so instead of blaming Outlook or the model.
            Log($"{sourceName} poll: local queue", e);
            status = new SourceStatus(sourceName, SourceState.QueueError, QueueFailed, now);
        }
        catch (Exception e)
        {
            var report = Report(() => source.Classify?.Invoke(e), e.Message);
            status = new SourceStatus(sourceName, report?.State ?? SourceState.Error, report?.Message ?? e.Message, now);
        }

        // Not readable for a while (Outlook closed): mail being tried again goes back to the skipped list, where it
        // has its "Try again" button, instead of saying "trying" for ever. "A while" is counted from this run's first
        // unready poll, not from the row's last change: at start-up (Outlook not up yet) every row looks old.
        DateTimeOffset? unreadySince;
        lock (_gate)
        {
            // Task's own queue failing says nothing about the source, so it neither starts nor ends the spell.
            if (IsReady(status.State)) _unreadySince.Remove(sourceName);
            else if (status.State != SourceState.QueueError) _unreadySince.TryAdd(sourceName, now);
            unreadySince = _unreadySince.TryGetValue(sourceName, out var u) ? u : null;
        }
        if (unreadySince is { } since && now - since >= _options.RetryWait && status.State != SourceState.QueueError)
        {
            try
            {
                _inbox.StopRetrying(sourceName, now - _options.RetryWait,
                    "Couldn't be read again: its source wasn't available", now);
            }
            catch (SqliteException) { } // the queue failed: the status above says so, or the next poll does this
        }

        lock (_gate) _sourceStatus[sourceName] = status;
        if (added.Value > 0) Nudge();
        return added.Value; // PollAsync raises Changed once the read no longer counts as under way
    }

    /// <summary>
    /// The late-arrival sweep, due every <see cref="PipelineOptions.LateSweepInterval"/>. After a degraded spell, or on
    /// the first good read since launch, it also reaches back to the oldest withheld mail (at most
    /// <see cref="PipelineOptions.WithheldRecoveryLimit"/>) and requeues each one it re-reads in full. Withheld mail
    /// older than the limit is given up as Failed. A withheld row a sweep doesn't return is left alone: sources can
    /// return a partial read (Outlook's time budget and item cap) that looks complete. While the source stays healthy,
    /// the scheduled sweep of a source with sent mail withheld behind the late window (sender not read) reaches back for it too, with a
    /// back-off and a cap per row (<see cref="WithheldToReach"/>), so a read refused once is retried without a restart.
    /// While any mail is being tried again (<see cref="RetryFailed"/>; kept in the queue file, so across restarts too),
    /// every good poll sweeps back to the oldest of it until each one is found or gone (<see cref="ResolveRetryingAsync"/>).
    /// </summary>
    private async Task SweepAsync(PipelineSource source, DateTimeOffset watermark, SourceStatus previous,
        DateTimeOffset now, StrongBox<int> added, CancellationToken cancellationToken, bool initialScan)
    {
        var name = source.Name;
        var reach = now - _options.WithheldRecoveryLimit;
        GiveUpOld(name, InboxState.Withheld, reach,
            $"{StillUnreadable} after {_options.WithheldRecoveryLimit.TotalDays:0} days", now);
        GiveUpOld(name, InboxState.Retrying, reach,
            $"Gave up: couldn't be read again within {_options.WithheldRecoveryLimit.TotalDays:0} days", now);

        var retrying = _inbox.Oldest(name, InboxState.Retrying);
        if (retrying is null) lock (_gate) _goneAsked.Remove(name); // no Retrying rows left: their last-asked stamps go too
        var scheduled = now >= NextSweep(name);
        var window = watermark - _options.LateArrivalWindow;
        // Never behind the first read (which started Overlap before first_read): a new install reads
        // InitialLookback, not the whole window. Mail being tried again was read once, so it may reach behind that.
        // A source's own lookback is exact (see PollCoreAsync).
        DateTimeOffset? floor = _inbox.GetFirstRead(name) is { } first
            ? source.InitialLookback is null ? first - _options.Overlap : first
            : null;
        var withheld = IsReady(previous.State) ? null : _inbox.OldestWithheld(name);
        // The source read fine last time too: on the scheduled sweep only, reach back for sent mail withheld behind the
        // late window whose next try is due (a guarded read refused once while the gate stayed open).
        var due = withheld is null && scheduled ? WithheldToReach(name, window, floor, now) : null;
        if (due is not null) withheld = due.Min(e => e.ReceivedAt);
        var oldest = retrying is { } r && (withheld is null || r < withheld) ? retrying : withheld;
        if (oldest is null && !scheduled) return;

        var since = window;
        // Sources return only mail received strictly after "since" (Outlook does), so start an overlap earlier.
        if (oldest is { } o && o - _options.Overlap < since) since = o - _options.Overlap;
        if (retrying is null && since < floor) since = floor.Value;
        // TODO(outlook): each sweep re-reads the whole window. The Outlook source should cap it newest first and
        // pre-check ids against the inbox before reading bodies; IMessageSource has no upper bound or id-only read,
        // so the pipeline can't page it without a Contracts change.
        var read = new SweepRead();
        try
        {
            await ReadAsync(source, since, now, added, cancellationToken, read, initialScan: initialScan).ConfigureAwait(false);
        }
        catch (Exception e) when (due is not null && e is not OperationCanceledException)
        {
            // A reach-back that fails backs off too, not retried every poll; the read's error is the one reported.
            try { ChargeReach(name, due, _ => true, now); }
            catch (Exception charge) { Log($"{name}: withheld reach-back count", charge); }
            throw;
        }
        // A read cut short (item cap, time budget) may not have reached a row: only a complete one counts as a miss.
        var complete = Report(source.ReadComplete, true);
        if (retrying is not null)
            await ResolveRetryingAsync(source, since, read, complete, Horizon(source, since), now, cancellationToken).ConfigureAwait(false);
        if (due is not null)
        {
            // A row the read returned (still without its sender) was tried, and so was one it read past (newer mail
            // came back and the source's proof horizon is past it, see ReadPast) or a complete read didn't return (gone). One a read cut short
            // before any newer mail didn't return wasn't reached: it keeps its turn.
            var horizon = Horizon(source, since);
            ChargeReach(name, due,
                e => complete || read.Seen.Contains(e.SourceId) || ReadPast(e.ReceivedAt, read.NewestUnflagged, horizon), now);
            // Outlook reads oldest first up to its cap, so a deep read cut short may not have reached the late
            // window's new end: read that as the sweep would have.
            var usual = retrying is null && window < floor ? floor.Value : window;
            if (!complete && since < usual)
                await ReadAsync(source, usual, now, added, cancellationToken, new SweepRead(), initialScan: initialScan).ConfigureAwait(false);
        }
        lock (_gate) _nextSweep[name] = now + _options.LateSweepInterval;
    }

    /// <summary>
    /// When a healthy source's scheduled sweep should reach back for its withheld sent mail behind the late window
    /// (<paramref name="window"/>): the rows whose next try is due, or null (the sweep reads as usual). Only sent mail
    /// whose sender wasn't read (a guarded read refused) qualifies: a blank body (attachment-only, rights-protected)
    /// reads the same next time, so it isn't worth a deep read. Rows at or behind the source's first read
    /// (<paramref name="floor"/>) can't be read back to and are skipped. Each row gets
    /// <see cref="PipelineOptions.WithheldReachTries"/> tries, the gaps between them doubling from
    /// <see cref="PipelineOptions.LateSweepInterval"/> (30 min, 1 h, 2 h ... 32 h); after that only a degraded spell's
    /// recovery sweep or a restart reaches back for it, and it stays listed as unreadable. Rows inside the window need
    /// none: every sweep reads them.
    /// </summary>
    private List<InboxEntry>? WithheldToReach(string source, DateTimeOffset window, DateTimeOffset? floor, DateTimeOffset now)
    {
        var rows = _inbox.List(InboxState.Withheld)
            .Where(e => e.Source == source && e.Kind == SourceKind.Sent && e.ReceivedAt <= window && !(e.ReceivedAt <= floor))
            .ToList();
        lock (_gate)
        {
            if (rows.Count == 0)
            {
                _reachTries.Remove(source);
                return null;
            }
            var tries = _reachTries.GetValueOrDefault(source) ?? [];
            _reachTries[source] = tries;
            var live = rows.Select(e => e.SourceId).ToHashSet(StringComparer.Ordinal);
            foreach (var id in tries.Keys.Where(k => !live.Contains(k)).ToList()) tries.Remove(id);
            var due = rows.Where(e => tries.GetValueOrDefault(e.SourceId) is var t
                                      && t.Tries < _options.WithheldReachTries && t.NextAt <= now).ToList();
            return due.Count == 0 ? null : due;
        }
    }

    /// <summary>
    /// After a reach-back: each due row that <paramref name="tried"/> and that is still withheld used a try and waits
    /// twice as long as last time, so a row the source keeps refusing can't make every sweep read the recovery window.
    /// </summary>
    private void ChargeReach(string source, List<InboxEntry> due, Func<InboxEntry, bool> tried, DateTimeOffset now)
    {
        var charged = due.Where(e => tried(e) && _inbox.Get(e.SourceId)?.State == InboxState.Withheld).ToList();
        lock (_gate)
        {
            if (!_reachTries.TryGetValue(source, out var tries)) return;
            foreach (var e in charged)
            {
                var n = tries.GetValueOrDefault(e.SourceId).Tries + 1;
                tries[e.SourceId] = (n, now + _options.LateSweepInterval * Math.Pow(2, n - 1));
            }
        }
    }

    /// <summary>What a sweep returned, to settle the mail being tried again.</summary>
    private sealed class SweepRead
    {
        public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);
        /// <summary>Received time of the newest unflagged message returned.</summary>
        public DateTimeOffset? NewestUnflagged { get; set; }
    }

    /// <summary>
    /// After a sweep: what is still retrying wasn't requeued by it. One the sweep returned without a body
    /// becomes withheld. One it didn't return is gone (moved, deleted, or unreadable to the source) when the sweep read
    /// past it: older than a newer message in the same read, and older than the source's proof horizon
    /// (<see cref="PipelineSource.ReadHorizon"/>), so that every folder the source reads covered its time. A source
    /// reading several folders returns all that each one read, so newer mail from one folder says nothing of another
    /// folder cut short; the horizon is where the least-read folder got to. Flagged mail doesn't count as newer:
    /// Outlook adds all of it to every read, whatever the cap. Without a newer message (it was the newest mail) it is
    /// given up after <see cref="PipelineOptions.RetrySweeps"/> sweeps the source calls complete
    /// (<see cref="PipelineSource.ReadComplete"/>) with no horizon: a read cut short by an item cap or a time budget
    /// may never have reached it, so it proves nothing and the row keeps waiting. Gone mail returns to skipped.
    /// A source with <see cref="PipelineSource.ProveGone"/> is asked first, at most
    /// <see cref="PipelineOptions.GoneChecksPerSweep"/> per sweep: only "not found" marks the row gone. Mail it still
    /// finds (moved while the sweep ran, or to a folder in a store that keeps the id) isn't gone, and an answer it
    /// couldn't give (timeout, guard, Outlook closed) proves nothing; either way the row keeps waiting. After such an
    /// answer the sweep asks no more, so a hung Outlook costs one lookup's timeout, not one per row. Rows never asked
    /// go first, then those asked longest ago (kept in memory), so rows Outlook keeps finding take turns with the rest.
    /// </summary>
    private async Task ResolveRetryingAsync(PipelineSource source, DateTimeOffset since, SweepRead read, bool complete,
        DateTimeOffset? horizon, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var whole = complete && horizon is null;
        var candidates = new List<InboxEntry>();
        var rows = _inbox.List(InboxState.Retrying).Where(e => e.Source == source.Name && e.ReceivedAt > since).ToList();
        foreach (var e in rows)
        {
            if (read.Seen.Contains(e.SourceId))
                _inbox.Withhold(e.SourceId, BodyWithheldDetail, now);
            else if (ReadPast(e.ReceivedAt, read.NewestUnflagged, horizon) || (whole && e.Attempts + 1 >= _options.RetrySweeps))
                candidates.Add(e);
            else if (whole)
                _inbox.CountMiss(e.SourceId, now);
        }
        if (source.ProveGone is null)
        {
            foreach (var e in candidates) Fail(e);
            return;
        }

        // Never asked first, then the longest since asked (oldest mail first among equals): rows Outlook keeps
        // finding can't use up every sweep's lookups while a newer row waits.
        Dictionary<string, long> lastAsked;
        lock (_gate)
        {
            lastAsked = _goneAsked.GetValueOrDefault(source.Name) ?? [];
            _goneAsked[source.Name] = lastAsked;
            var live = rows.Select(e => e.SourceId).ToHashSet(StringComparer.Ordinal);
            foreach (var id in lastAsked.Keys.Where(k => !live.Contains(k)).ToList()) lastAsked.Remove(id);
        }
        var asked = 0;
        foreach (var e in candidates.OrderBy(e => Asked(e.SourceId)).ThenBy(e => e.ReceivedAt))
        {
            if (asked++ >= _options.GoneChecksPerSweep) break; // the rest are asked at the next sweep
            lock (_gate) lastAsked[e.SourceId] = ++_goneAskSeq;
            var gone = await ProveGoneAsync(source, e.SourceId, cancellationToken).ConfigureAwait(false);
            if (gone == true) Fail(e);
            else if (gone is null) break; // proves nothing (Outlook busy or closed): the rest wait a sweep
        }

        long Asked(string id)
        {
            lock (_gate) return lastAsked.GetValueOrDefault(id);
        }

        void Fail(InboxEntry e) => _inbox.Fail(e.SourceId, $"{InboxStore.GoneDetail}, so it couldn't be read again", 0, now);
    }

    /// <summary>How many rows of <paramref name="source"/> have a last-asked stamp (for tests).</summary>
    internal int GoneAskStamps(string source)
    {
        lock (_gate) return _goneAsked.GetValueOrDefault(source)?.Count ?? 0;
    }

    /// <summary>The source's by-id answer for one row; a hook that throws (other than this sweep's cancellation) proves nothing.</summary>
    private async Task<bool?> ProveGoneAsync(PipelineSource source, string sourceId, CancellationToken cancellationToken)
    {
        try { return await source.ProveGone!(sourceId, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            Log($"{source.Name}: gone check failed", e);
            return null;
        }
    }

    /// <summary>
    /// The gone proof for one retrying row a sweep didn't return (see <see cref="ResolveRetryingAsync"/>): the read returned
    /// newer unflagged mail and its proof horizon is past the row (null horizon: everything was read through).
    /// Public so a source's tests check their reads against this exact rule.
    /// </summary>
    public static bool ReadPast(DateTimeOffset receivedAt, DateTimeOffset? newestUnflagged, DateTimeOffset? horizon) =>
        receivedAt < newestUnflagged && !(receivedAt >= horizon);

    /// <summary>The source's proof horizon for its last read; a hook that throws gives <paramref name="since"/> (nothing proved).</summary>
    private static DateTimeOffset? Horizon(PipelineSource source, DateTimeOffset since)
    {
        try { return source.ReadHorizon?.Invoke(); }
        catch (Exception) { return since; }
    }

    /// <summary>The most "Read older mail" reaches back: the same limit as <see cref="PipelineOptions.WithheldRecoveryLimit"/>.</summary>
    public TimeSpan MaxReadBack => _options.WithheldRecoveryLimit;

    private const int MaxReadBackPages = 100;

    /// <summary>What one read-back shares between its pages.</summary>
    /// <param name="Cutoff">Mail received after this is the polls' to queue (not backlog); see <see cref="ReadBackAsync"/>.</param>
    private sealed record ReadBackPass(DateTimeOffset Cutoff)
    {
        public bool RecordedChecked { get; set; }

        /// <summary>Items of the current page that came without a body.</summary>
        public int Withheld { get; set; }
    }

    /// <summary>
    /// "Read older mail": a one-off read of a source from now minus <paramref name="lookback"/> (at most
    /// <see cref="MaxReadBack"/>) that queues what the inbox hasn't seen, as backlog the model reads after any other
    /// due mail (oldest first within it). It goes through the same queue as a poll (dedupe by source id, then
    /// pre-filter, extractor and ingest), but moves no watermark, no late-sweep time and no retry count. Mail newer than
    /// the watermark minus the overlap, as it was when this began, is queued as ordinary mail (the polls' own range: it
    /// may not have been polled yet), and a poll that reads a still-pending backlog row makes it ordinary too.
    /// A withheld or retrying row found again with its body is requeued, as a sweep does; a body-less item is never
    /// queued, and a source that reports itself degraded then ends the read as <see cref="ReadBackEnd.Blocked"/>.
    /// A source returns a capped read oldest first, so this pages: each page is its own read under the source's poll
    /// gate, and the gate is free between pages, so the regular polls (new mail) run while the backlog is being read.
    /// A read that is cut short and makes no progress, or runs out of <see cref="MaxReadBackPages"/>, is
    /// <see cref="ReadBackEnd.Partial"/>. A source that can't be read, or whose queue fails, ends it quietly in the
    /// result; cancellation throws. A source with its own <see cref="PipelineSource.InitialLookback"/> is refused.
    /// </summary>
    /// <param name="progress">Called with the running count of new mails queued after each page.</param>
    public async Task<ReadBackResult> ReadBackAsync(string sourceName, TimeSpan lookback, IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var source = _sources[sourceName];
        if (!source.Extract) return new ReadBackResult(0, ReadBackEnd.Done, null);
        if (source.InitialLookback is not null)
            return new ReadBackResult(0, ReadBackEnd.Failed, "This source reads only from when it was switched on");
        if (_readingPaused) return new ReadBackResult(0, ReadBackEnd.Paused, null);
        using var busy = BusyActivity.Span();
        var now = _clock.GetUtcNow();
        var since = now - (lookback > MaxReadBack ? MaxReadBack : lookback < TimeSpan.Zero ? TimeSpan.Zero : lookback);
        var pass = new ReadBackPass((_inbox.GetWatermark(sourceName) ?? now - _options.InitialLookback) - _options.Overlap);
        var total = 0;
        for (var page = 0; page < MaxReadBackPages; page++)
        {
            if (_readingPaused) return new ReadBackResult(total, ReadBackEnd.Paused, null); // paused between pages
            var added = new StrongBox<int>();
            DateTimeOffset? newest;
            bool complete;
            string? note;
            SourceReport? degraded = null;
            var gate = _pollGates[sourceName];
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                pass.Withheld = 0;
                newest = await ReadAsync(source, since, now, added, cancellationToken, readBack: pass, initialScan: true).ConfigureAwait(false);
                complete = Report(source.ReadComplete, true);
                note = Note(source); // inside the gate: a poll after it would replace the note
                if (pass.Withheld > 0 && Report(source.Report, null) is { State.Healthy: false } report) degraded = report;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (SqliteException e)
            {
                Log($"{sourceName} read back: local queue", e);
                return new ReadBackResult(total + added.Value, ReadBackEnd.Failed, QueueFailed);
            }
            catch (Exception e)
            {
                var report = Report(() => source.Classify?.Invoke(e), e.Message);
                var state = report?.State ?? SourceState.Error;
                return new ReadBackResult(total + added.Value, state == SourceState.NotRunning ? ReadBackEnd.SourceNotRunning : ReadBackEnd.Failed,
                    report?.Message ?? e.Message);
            }
            finally
            {
                gate.Release();
                if (added.Value > 0) Nudge();
                if (added.Value > 0 || pass.RecordedChecked) RaiseChanged();
                pass.RecordedChecked = false;
            }

            total += added.Value;
            progress?.Report(total);
            if (degraded is not null) return new ReadBackResult(total, ReadBackEnd.Blocked, degraded.Message);
            if (complete) return new ReadBackResult(total, ReadBackEnd.Done, note); // e.g. a folder it no longer waits for
            if (newest is not { } n || n <= since) break; // cut short and nothing newer: asking again won't get further
            since = n; // the next page starts after the newest mail this one returned
        }
        return new ReadBackResult(total, ReadBackEnd.Partial, null);
    }

    /// <summary>
    /// "Try again" for skipped messages: each failed one still within <see cref="PipelineOptions.WithheldRecoveryLimit"/>
    /// is looked for in its source again, from the next poll on (poll now to start at once), until it is found or
    /// gone. Returns how many.
    /// </summary>
    public int RetryFailed()
    {
        var now = _clock.GetUtcNow();
        var n = _inbox.RequeueFailed(now - _options.WithheldRecoveryLimit, now);
        RaiseChanged();
        return n;
    }

    /// <summary>
    /// "Clear" for skipped messages <see cref="RetryFailed"/> can't take (too old, or gone from the source): they are
    /// no longer listed. Returns how many.
    /// </summary>
    public int ClearUnreadable()
    {
        var now = _clock.GetUtcNow();
        var n = _inbox.ClearUnretryable(now - _options.WithheldRecoveryLimit, now);
        RaiseChanged();
        return n;
    }

    /// <summary>Ends the wait after a busy or timed-out model (a model was loaded, or the owner said "Read now") and wakes the worker.</summary>
    public void ResumeNow()
    {
        lock (_gate) (_modelMisses, _lastMiss, _holdUntil) = (0, null, default);
        Nudge();
    }

    private void GiveUpOld(string source, InboxState state, DateTimeOffset reach, string detail, DateTimeOffset now)
    {
        foreach (var w in _inbox.List(state).Where(w => w.Source == source && w.ReceivedAt < reach))
            _inbox.Fail(w.SourceId, detail, 0, now);
    }

    private async Task<DateTimeOffset?> ReadAsync(PipelineSource source, DateTimeOffset since, DateTimeOffset now,
        StrongBox<int> added, CancellationToken cancellationToken, SweepRead? sweep = null, ReadBackPass? readBack = null,
        bool initialScan = false)
    {
        var retried = Math.Max(0, _options.MaxAttempts - _options.RetriedTries);
        DateTimeOffset? newest = null;
        await foreach (var raw in source.Source.ReadSinceAsync(since, cancellationToken).WithCancellation(cancellationToken)
                           .ConfigureAwait(false))
        {
            if (Sanitize(raw) is not { } clean) continue; // no id: can't dedupe or trace it
            var m = EmptyForward.WithoutOwnForward(clean, _tasks.Options);
            OnRead(source, m, cancellationToken);
            // A withheld row is requeued only when this read has its body, so a still-guarded source can't churn it.
            var flagged = source.Extract ? source.IsFlagged?.Invoke(m) : null;
            var withheld = BodyWithheld(m);
            // A read-back never queues a body-less row (the source is guarding bodies: asking again later gets them).
            if (readBack is not null && withheld)
            {
                readBack.Withheld++;
                if (m.Kind == SourceKind.Email && m.ReceivedAt >= now.AddDays(-7))
                    _inbox.PromoteReadBack(m.SourceId);
            }
            else if (source.Extract && _inbox.Enqueue(m, source.Name, flagged, now, (sweep is not null || readBack is not null) && !withheld, retried,
                         backlog: readBack is not null && m.ReceivedAt <= readBack.Cutoff, clearBacklog: sweep is null && readBack is null,
                         initialScan: initialScan))
                added.Value++;
            else if (readBack is not null && source.Extract && m.Kind == SourceKind.Email &&
                     m.ReceivedAt >= now.AddDays(-7) && _inbox.PromoteReadBack(m.SourceId) is { } existing &&
                     CheckedKind(existing) is { } kind)
                readBack.RecordedChecked |= RecordChecked(m, kind, initialScan: true);
            if (sweep is not null)
            {
                sweep.Seen.Add(m.SourceId);
                if (flagged != true && !(m.ReceivedAt <= sweep.NewestUnflagged)) sweep.NewestUnflagged = m.ReceivedAt;
            }
            if (newest is null || m.ReceivedAt > newest) newest = m.ReceivedAt;
        }
        return newest;
    }

    /// <summary>
    /// Hands one read item to the source's <see cref="PipelineSource.OnRead"/>. A throw doesn't stop the read (the rule
    /// is on <see cref="PipelineSource"/>): the next sweep or overlap hands the item over again. Only the first throw of
    /// a failing spell is logged, so a locked database can't write a line per item on every poll.
    /// </summary>
    private void OnRead(PipelineSource source, SourceMessage m, CancellationToken cancellationToken)
    {
        if (source.OnRead is not { } onRead) return;
        try { onRead(m); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            bool first;
            lock (_gate)
            {
                first = _onReadFailed.GetValueOrDefault(source.Name) + _onReadPoll[source.Name] == 0;
                _onReadPoll[source.Name]++;
            }
            if (first) Log($"{source.Name} read callback", e);
        }
    }

    /// <summary>
    /// After a poll that didn't throw: the source's note while its <see cref="PipelineSource.OnRead"/> is failing, or
    /// null. A poll with no throws ends the spell and logs how many items failed in it.
    /// </summary>
    private string? OnReadSpell(PipelineSource source)
    {
        int poll, spell;
        lock (_gate)
        {
            poll = _onReadPoll[source.Name];
            spell = _onReadFailed.GetValueOrDefault(source.Name) + poll;
            if (poll > 0) _onReadFailed[source.Name] = spell;
            else _onReadFailed.Remove(source.Name);
        }
        if (poll > 0) return $"{OnReadFailing}: {poll} read items couldn't be handled; they are read again on the next sweep";
        if (spell > 0) Log($"{source.Name} read callback", new InvalidOperationException($"Recovered after {spell} failed items"));
        return null;
    }

    /// <summary>How a source's note starts while its <see cref="PipelineSource.OnRead"/> callback is failing.</summary>
    /// <summary>Why a row queued before its source stopped extracting was dropped.</summary>
    public const string NotExtracted = "Its source no longer sends mail to the model";

    public const string OnReadFailing = "Task couldn't record what it read";

    /// <summary>
    /// Starts a source over from now, as on its first read with a zero <see cref="PipelineSource.InitialLookback"/>:
    /// its watermark and first read move forward to now (never back), so nothing it holds from before now is read.
    /// For a feature switched back on that must not catch up on what happened while it was off (call it when the
    /// switch goes on, before the next poll).
    /// </summary>
    public void ResetStart(string sourceName) => _inbox.ResetStart(sourceName, _clock.GetUtcNow());

    private DateTimeOffset NextSweep(string sourceName)
    {
        lock (_gate) return _nextSweep.GetValueOrDefault(sourceName, DateTimeOffset.MinValue);
    }

    private const string BodyWithheldDetail =
        "The message body couldn't be read (blocked by Outlook or company policy); it is read again when access returns";

    private static bool IsReady(SourceState state) => state.Healthy && state != SourceState.Unknown;

    /// <summary>
    /// Fills fields a degraded source left null (COM can hand back nulls despite the contract), so a guarded read
    /// ("Unknown sender", no body) queues like any other message. Null when there is no source id.
    /// </summary>
    private static SourceMessage? Sanitize(SourceMessage? m) =>
        m is null || string.IsNullOrWhiteSpace(m.SourceId) ? null : m with
        {
            From = m.From ?? "",
            To = m.To ?? [],
            Cc = m.Cc ?? [],
            Subject = m.Subject ?? "",
            Body = m.Body ?? "",
        };

    /// <summary>
    /// Mail whose body the source couldn't read (Outlook's guard or company policy): the ask is in the body, so a
    /// subject-only guess from an unknown sender would make tasks the owner can't trace. It is listed as unreadable
    /// instead, and the source's status says why. Meetings and captures may have no body and still go to the model.
    /// </summary>
    private static bool BodyWithheld(SourceMessage m) =>
        m.Kind is SourceKind.Email or SourceKind.TeamsDigest && string.IsNullOrWhiteSpace(m.Body) || SentUnread(m);

    /// <summary>
    /// A sent mail whose sender wasn't read (the guard's gate closed, or a guarded read refused): the Sent Items source
    /// leaves <c>From</c> empty then, and only then. Who sent it can't be checked and the ask can't be read, so it waits
    /// like a withheld body (docs/SENT-ITEMS.md, F7 "Ingest": withheld, not dropped). Mail whose sender was read never
    /// waits: one that isn't the owner's or has no text of its own doesn't change on a re-read
    /// (<see cref="TaskService.SentSkip"/>).
    /// </summary>
    private static bool SentUnread(SourceMessage m) => m.Kind == SourceKind.Sent && string.IsNullOrWhiteSpace(m.From);

    /// <summary>Asks a source whether its last read was complete; no hook means yes, a hook that throws means no.</summary>
    private static bool Report(Func<bool>? hook, bool fallback)
    {
        try { return hook?.Invoke() ?? fallback; }
        catch (Exception) { return false; }
    }

    /// <summary>The source's note on its last read; a hook that throws gives none.</summary>
    private static string? Note(PipelineSource source)
    {
        try { return source.Note?.Invoke() is { } note && !string.IsNullOrWhiteSpace(note) ? note : null; }
        catch (Exception) { return null; }
    }

    private void Log(string context, Exception e)
    {
        try { _log?.Invoke(context, e); }
        catch (Exception) { } // a faulty log must not stop the pipeline
    }

    /// <summary>
    /// One timing line per message the worker finished: source kind, wall time from dequeue to stored, the model's
    /// share (when the extractor says), token counts and the outcome. Never any message text, sender or id.
    /// </summary>
    private void LogTiming(SourceMessage message, long started, string outcome, ExtractionStats? stats = null)
    {
        if (_logInfo is null) return;
        try
        {
            var total = _clock.GetElapsedTime(started);
            var parts = new List<string>();
            if (stats is { Wait.TotalSeconds: >= 0.1 }) parts.Add(string.Create(CultureInfo.InvariantCulture, $"wait {stats.Wait.TotalSeconds:F1} s"));
            if (stats is { ModelTime.Ticks: > 0 }) parts.Add(string.Create(CultureInfo.InvariantCulture, $"model {stats.ModelTime.TotalSeconds:F1} s"));
            // A call that never got as far as reading the prompt (queue timeout, model error) has no token counts.
            if (stats is { PromptTokens: > 0 }) parts.Add($"prompt {stats.PromptTokens} tok, {stats.OutputTokens} out");
            var detail = parts.Count == 0 ? "" : $" ({string.Join(", ", parts)})";
            _logInfo(string.Create(CultureInfo.InvariantCulture,
                $"ingest: {KindName(message.Kind)} done in {total.TotalSeconds:F1} s{detail} result={outcome}"));
        }
        catch (Exception) { } // a faulty log must not stop the pipeline
    }

    private void LogInfo(string line)
    {
        try { _logInfo?.Invoke(line); }
        catch (Exception) { } // a faulty log must not stop the pipeline
    }

    private static string KindName(SourceKind kind) => kind switch
    {
        SourceKind.Email => "mail",
        SourceKind.TeamsDigest => "teams",
        SourceKind.ManualCapture or SourceKind.Voice or SourceKind.ScreenCapture => "capture",
        _ => kind.ToString().ToLowerInvariant(),
    };

    private int _checkedEmailVersion;
    public int CheckedEmailVersion => Volatile.Read(ref _checkedEmailVersion);

    private CheckedEmailKind? CheckedKind(InboxEntry entry)
    {
        if (entry.Kind != SourceKind.Email) return null;
        if (entry.State == InboxState.FilteredOut)
            return entry.Detail is TaskService.NotOwnerReason or TaskService.NoOwnTextReason or NotExtracted
                ? null : CheckedEmailKind.Filtered;
        if (entry.State != InboxState.Extracted) return null;
        var detail = entry.Detail ?? "";
        if (detail.Contains(nameof(IngestOutcome.Created), StringComparison.Ordinal) ||
            detail.Contains(nameof(IngestOutcome.Updated), StringComparison.Ordinal) ||
            detail.Contains(nameof(IngestOutcome.Reopened), StringComparison.Ordinal) ||
            detail.Contains(nameof(IngestOutcome.AlreadySeen), StringComparison.Ordinal) ||
            _tasks.HasTaskFrom(entry.SourceId)) return null;
        return CheckedEmailKind.NoTask;
    }

    private void BackfillCheckedEmails()
    {
        try
        {
            if (_tasks.CheckedBackfillComplete) return;
            var now = _clock.GetUtcNow();
            var candidates = _inbox.ListRecentCheckedCandidates(now.AddDays(-7));
            IEnumerable<CheckedEmail> Eligible()
            {
                foreach (var e in candidates)
                    if (CheckedKind(e) is { } kind)
                        yield return new(e.SourceId, e.From, null, e.Subject, e.ReceivedAt, now, kind, true);
            }

            if (_tasks.BackfillCheckedEmails(Eligible()))
            {
                Interlocked.Increment(ref _checkedEmailVersion);
                RaiseChanged();
            }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            LogInfo($"checked email backfill: {e.GetType().Name} 0x{e.HResult:X8}");
        }
    }

    private bool RecordChecked(SourceMessage message, CheckedEmailKind kind, bool initialScan)
    {
        if (message.AlreadyRead) return false;
        if (message.Kind != SourceKind.Email || message.ReceivedAt < _clock.GetUtcNow().AddDays(-7)) return false;
        try
        {
            if (!_tasks.RecordCheckedEmail(message.SourceId, message.From, message.FromAddress, message.Subject,
                    message.ReceivedAt, kind, initialScan)) return false;
            Interlocked.Increment(ref _checkedEmailVersion);
            return true;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            LogInfo($"checked email: {e.GetType().Name} 0x{e.HResult:X8}");
            return false;
        }
    }

    private static string TimingOutcome(IReadOnlyList<IngestResult> results) =>
        results.Any(r => r.Outcome is IngestOutcome.Created or IngestOutcome.Updated or IngestOutcome.Reopened)
            ? "task" : "no-task";

    /// <summary>Calls a source's report hook; a hook that throws reports <see cref="SourceState.Error"/>.</summary>
    private static SourceReport? Report(Func<SourceReport?>? hook, string? fallback)
    {
        try { return hook?.Invoke(); }
        catch (Exception e) { return new SourceReport(SourceState.Error, fallback ?? e.Message); }
    }

    /// <summary>Takes the next due message (if the policy allows) and runs it through filter, extractor and ingest.</summary>
    /// <param name="cancellationToken">Cancels the extraction; the message stays queued as it was.</param>
    public async Task<StepResult> ProcessNextAsync(CancellationToken cancellationToken = default)
    {
        var decision = _policy.Evaluate();
        // After the model was busy or timed out the whole queue waits, so a spell of model trouble costs one try per
        // wait, not one per queued message.
        var paused = _readingPaused ? OwnerPaused
            : !decision.Allowed ? decision.Reason : _clock.GetUtcNow() < HoldUntil ? ModelHold : null;
        if (SetPaused(paused)) RaiseChanged();
        if (paused is not null) return StepResult.Paused;

        var entry = _inbox.NextDue(_clock.GetUtcNow(), FirstSource);
        if (entry is null) return StepResult.Idle;

        // From here the worker is working an item: busy in the usage line (the empty re-checks above are idle cost).
        using var busy = BusyActivity.Span();
        RaiseChanged(); // a message that fell due after a back-off: the status line says it is being read
        var message = entry.Message!;
        var started = _clock.GetTimestamp();
        ExtractionStats? stats = null;
        var outcome = "failed"; // what the timing line says; an exception below leaves it to RetryOrFail's verdict
        if (_sources.TryGetValue(entry.Source, out var from) && !from.Extract)
        {
            // Queued while the source still extracted: a source that no longer does never sends a row to the model.
            _inbox.Finish(entry.SourceId, InboxState.FilteredOut, NotExtracted, entry.Attempts, _clock.GetUtcNow(), entry.Flagged);
            LogTiming(message, started, "filtered");
            return Processed();
        }
        if (entry.Attempts >= _options.MaxAttempts)
        {
            // Every attempt was recorded but none finished: the app died while reading it each time.
            Fail(entry, $"Gave up after {entry.Attempts} tries: the app stopped while reading it", entry.Attempts);
            LogTiming(message, started, "failed");
            return Processed();
        }

        var attempts = entry.Attempts + 1;
        try
        {
            // A sent mail read without its sender (the guard's gate closed) is withheld, not filtered out as "no
            // recipients": the guarded read that a sweep makes later has them. One with its sender read is checked for
            // the owner before the model runs (F7 owner check).
            var unreadSent = SentUnread(message);
            var sentSkip = unreadSent ? null : _tasks.SentSkip(message, entry.Flagged);
            var skip = sentSkip ?? (!unreadSent && !entry.Flagged && _filter?.Evaluate(message) is { Keep: false } drop ? drop.Reason : null);
            if (skip is not null)
            {
                // With the flag it was read with: Finish requeues a row whose flag is another one (flagged meanwhile), so
                // saying "not flagged" of a flagged row would requeue it for ever.
                // A filtered short bump ("Any update?") on an open owed thread still chases that task.
                if (!entry.Flagged && !skip.StartsWith("out-of-office", StringComparison.Ordinal) && !skip.StartsWith("calendar response", StringComparison.Ordinal)
                    && !skip.StartsWith("delivery failure", StringComparison.Ordinal))
                    _tasks.NoteChase(message); // not auto-replies, calendar responses or bounces
                _inbox.Finish(entry.SourceId, InboxState.FilteredOut, skip, entry.Attempts, _clock.GetUtcNow(), entry.Flagged);
                if (sentSkip is null) RecordChecked(message, CheckedEmailKind.Filtered, (_inbox.Get(entry.SourceId) ?? entry).InitialScan);
                outcome = "filtered";
            }
            else if (BodyWithheld(message))
            {
                // Flagged: a task from the subject now (a flagged mail always becomes one), which takes the real ask
                // when a sweep reads the body (TaskService: a subject-only task is updated, not duplicated).
                var detail = BodyWithheldDetail;
                var current = _inbox.Get(entry.SourceId) ?? entry; // a poll may have changed the flag since
                if (current.Flagged && message.Kind != SourceKind.Sent) // a sent mail's task needs its sender read
                {
                    // Two files, so no one transaction. Task first: a crash in between leaves the row pending, and
                    // the next try finds the task already there and marks it. (Marking first would make that try
                    // look like an old flag and not reopen a closed task of the conversation.) The cost: a task the
                    // owner closes before that try is reopened.
                    var made = _tasks.Ingest(message, SubjectOnly(message), NewFlag(current));
                    _inbox.MarkSubjectTask(entry.SourceId);
                    detail = $"Task made from the subject ({Describe(made)}); {detail}";
                }
                _inbox.Withhold(entry.SourceId, detail, _clock.GetUtcNow());
                outcome = "withheld";
            }
            else if (_tasks.SentSubjectOnly(message, entry.Flagged))
            {
                // A flagged sent mail with no text of its own: nothing for the model, the subject is the ask (F7).
                var current = _inbox.Get(entry.SourceId) ?? entry;
                var made = _tasks.Ingest(message, SubjectOnly(message), current.Flagged && NewFlag(current));
                _inbox.Finish(entry.SourceId, InboxState.Extracted, $"{Describe(made)} from the subject (no text of your own)",
                    entry.Attempts, _clock.GetUtcNow(), current.Flagged);
                outcome = TimingOutcome(made);
            }
            else
            {
                var now = _clock.GetUtcNow();
                _inbox.BeginAttempt(entry.SourceId, attempts, now + Backoff(attempts), now);
                ExtractionResult result;
                var statsSource = _extractor as IExtractionStatsSource;
                statsSource?.TakeStats(); // numbers left from an item whose line was never written aren't this one's
                // Shutting down is not the message's fault. The try is given back as the cancel is sent: a model call that
                // can't be interrupted (a long prompt block, a reload) may not return before the process ends.
                using (cancellationToken.Register(() => GiveBackTry(entry)))
                {
                    try { result = await _extractor.ExtractAsync(message, cancellationToken).ConfigureAwait(false); }
                    catch (Exception e) when (cancellationToken.IsCancellationRequested)
                    {
                        GiveBackTry(entry); // the call's own handling of the cancel can get here before the registration runs
                        throw new OperationCanceledException(e.Message, e, cancellationToken);
                    }
                }
                // An answer is kept; a miss or failure from a call that was cancelled says nothing about the message.
                if (result.Status != ExtractionStatus.Completed && cancellationToken.IsCancellationRequested)
                {
                    GiveBackTry(entry);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                stats = statsSource?.TakeStats();
                switch (result.Status)
                {
                    case ExtractionStatus.Completed:
                        ModelAnswered(entry.SourceId);
                        // A poll may have flagged it while the model was reading: use the flag as it is now. Finish
                        // requeues it if it is flagged between here and there.
                        var current = _inbox.Get(entry.SourceId) ?? entry;
                        var flagged = current.Flagged;
                        // A digest tried again whose task came from a chat that wasn't read this time needs none from the subject.
                        var ownerFlag = flagged && (result.Asks.Any(a => a.IsAsk) || !HasDigestTask(current));
                        var ingested = _tasks.Ingest(message, ownerFlag ? WithOwnerFlag(message, result) : result,
                            flagged && NewFlag(current), current.SubjectTask);
                        // A digest with chats left unread: their asks would be lost unseen, so it is listed as skipped mail
                        // is, and "Try again" reads it once more (each chat's ask has its own key, so none is made twice).
                        if (result.Error is { Length: > 0 } unread)
                        {
                            _inbox.Finish(entry.SourceId, InboxState.Failed, InboxStore.PartlyRead + unread, attempts, _clock.GetUtcNow(), flagged);
                            LogInfo($"ingest: {KindName(message.Kind)} partly read: {unread}");
                        }
                        else _inbox.Finish(entry.SourceId, InboxState.Extracted, Describe(ingested), attempts, _clock.GetUtcNow(), flagged);
                        outcome = TimingOutcome(ingested);
                        if (outcome == "no-task" && !ingested.Any(r => r.Outcome == IngestOutcome.AlreadySeen && r.Task is not null))
                            RecordChecked(message, CheckedEmailKind.NoTask, current.InitialScan);
                        break;
                    case ExtractionStatus.RetryLater:
                        // Not the message's fault: the attempt isn't counted, the message waits its own backoff and
                        // the queue is held.
                        var retries = entry.Retries + 1;
                        now = _clock.GetUtcNow();
                        bool itsOwnFault;
                        lock (_gate)
                        {
                            // Unless it is this message and not the model: the model read something else since this
                            // message last missed, or this message missed twice running. Those tries count, so a
                            // message that always times out is skipped (visibly) instead of retried for ever.
                            // Never when the extractor doesn't blame the message (model busy, missing, or queued
                            // behind other work): that wait is nobody's fault and can last as long as it takes.
                            itsOwnFault = result.Error?.StartsWith(ThisMessage, StringComparison.Ordinal) == true &&
                                (_lastMiss == entry.SourceId ||
                                 (_missedAt.TryGetValue(entry.SourceId, out var seen) && _answers > seen));
                            _missedAt[entry.SourceId] = _answers;
                            // One message that keeps timing out is its own trouble (it has its own backoff); the
                            // hold grows only when different messages miss in a row, which is the model's trouble.
                            if (_modelMisses == 0 || _lastMiss != entry.SourceId) _modelMisses++;
                            _lastMiss = entry.SourceId;
                            _holdUntil = now + Backoff(_modelMisses);
                        }
                        var error = result.Error ?? "Model busy";
                        if (error.StartsWith(ThisMessage, StringComparison.Ordinal)) error = error[ThisMessage.Length..];
                        var counted = itsOwnFault ? attempts : entry.Attempts;
                        outcome = stats?.TimedOut == true ? "timed-out" : "retry-later"; // not "timed out waiting for the model": that is a queue wait
                        if (itsOwnFault && counted >= _options.MaxAttempts)
                        {
                            outcome = "failed";
                            Fail(entry, $"Gave up after {counted} tries: {error}", counted);
                            lock (_gate) _missedAt.Remove(entry.SourceId);
                        }
                        else _inbox.Retry(entry.SourceId, counted, retries, now + Backoff(retries), error, now);
                        break;
                    default:
                        ModelAnswered(entry.SourceId);
                        Fail(entry, result.Error ?? "Couldn't be read", attempts);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw; // the message stays as it was
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            // Extractors shouldn't throw, and ingest only throws on a bad result or a DB error: retry, then give up.
            RetryOrFail(entry, attempts, e.Message);
            outcome = attempts >= _options.MaxAttempts ? "failed" : "retry-later";
        }
        LogTiming(message, started, outcome, stats);
        return Processed();
    }

    /// <summary>Never throws: it runs inside <c>Cancel()</c>.</summary>
    private void GiveBackTry(InboxEntry entry)
    {
        try { _inbox.UndoAttempt(entry, _clock.GetUtcNow()); }
        catch (Exception e) { Log("give the try back", e); }
    }

    private StepResult Processed()
    {
        lock (_gate) _lastRunAt = _clock.GetUtcNow();
        RaiseChanged();
        return StepResult.Processed;
    }

    private void RetryOrFail(InboxEntry entry, int attempts, string error)
    {
        var now = _clock.GetUtcNow();
        if (attempts >= _options.MaxAttempts)
        {
            Fail(entry, $"Gave up after {attempts} tries: {error}", attempts);
            return;
        }
        _inbox.Retry(entry.SourceId, attempts, entry.Retries, now + Backoff(attempts), error, now);
    }

    /// <summary>
    /// Gives a message up as failed (skipped). Unless the owner flagged it: a flagged message always becomes a task,
    /// so it gets a plain one from its subject, as when the model finds no ask in it.
    /// </summary>
    private void Fail(InboxEntry entry, string detail, int attempts)
    {
        var message = entry.Message!;
        var current = _inbox.Get(entry.SourceId) ?? entry; // a poll may have changed the flag during the read
        if (current.Flagged && !HasDigestTask(current))
        {
            try
            {
                var ingested = _tasks.Ingest(message, SubjectOnly(message), NewFlag(current));
                _inbox.Finish(entry.SourceId, InboxState.Extracted, $"{Describe(ingested)} from the subject ({detail})",
                    attempts, _clock.GetUtcNow(), flagged: true);
                return;
            }
            catch (Exception) { } // the task list failed too: skip it, where the owner can see it
        }
        _inbox.Fail(entry.SourceId, detail, attempts, _clock.GetUtcNow());
    }

    /// <summary>
    /// False when this flag already made a task from the subject, or when the mail is read again under the same flag
    /// (<see cref="InboxEntry.Reread"/>) and has a task of its own: it mustn't reopen that task (a done task stays done).
    /// </summary>
    private bool NewFlag(InboxEntry entry) =>
        (!entry.SubjectTask || entry.Reflagged) && !(entry.Reread && _tasks.HasTaskFrom(entry.SourceId));

    /// <summary>A partly read digest tried again under the same flag that already made a task: it needs none from its subject.</summary>
    private bool HasDigestTask(InboxEntry entry) =>
        entry is { Kind: SourceKind.TeamsDigest, Reread: true } && _tasks.HasTaskFrom(entry.SourceId);

    private DateTimeOffset HoldUntil
    {
        get { lock (_gate) return _holdUntil; }
    }

    private void ModelAnswered(string sourceId)
    {
        lock (_gate)
        {
            _modelMisses = 0;
            _answers++;
            _missedAt.Remove(sourceId);
        }
    }

    private TimeSpan Backoff(int attempts)
    {
        var backoff = _options.RetryBaseDelay.Ticks * Math.Pow(2, Math.Min(attempts - 1, 30));
        return TimeSpan.FromTicks((long)Math.Min(_options.MaxRetryDelay.Ticks, backoff));
    }

    /// <summary>
    /// The owner flagged it, so it is a task whatever the model's confidence: every ask it found counts at full
    /// confidence (none is held below the review threshold), and with none, one from the subject. Non-ask lines
    /// (FYI) stay non-asks.
    /// </summary>
    /// Non-asks keep their place, so each ask keeps the key (<see cref="TaskService.AskKey"/>) it had unflagged and a
    /// re-flag finds its task instead of making another.
    private static ExtractionResult WithOwnerFlag(SourceMessage m, ExtractionResult result) =>
        result.Asks.Any(a => a.IsAsk)
            ? result with { Asks = result.Asks.Select(a => a.IsAsk ? a with { Confidence = 1.0 } : a).ToList() }
            : result with
            {
                // A sent mail's sender is the owner, not who was asked: Core picks the To recipients.
                Asks = [new ExtractedAsk(m.SourceId, true, TaskService.SubjectSummary(m),
                    string.IsNullOrWhiteSpace(m.From) || m.Kind == SourceKind.Sent ? null : m.From, null, Effort.Unknown, 1.0)],
            };

    private static ExtractionResult SubjectOnly(SourceMessage m) =>
        WithOwnerFlag(m, new ExtractionResult(m.SourceId, ExtractionStatus.Completed, [], null));

    private static string Describe(IReadOnlyList<IngestResult> results) =>
        results.Count == 0 ? "No asks" : string.Join(", ", results.Select(r => r.Outcome));

    // ---- Loops ----

    /// <summary>Starts the poll loops and the worker. Call once.</summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stop is not null) throw new InvalidOperationException("The pipeline was already started.");
            _stop = new CancellationTokenSource();
            _work = new CancellationTokenSource();
        }
        var stop = _stop.Token;
        _loops = _sources.Values.Select(s => Task.Run(() => PollLoopAsync(s, stop)))
            .Append(Task.Run(() => WorkerLoopAsync(stop, _work.Token)))
            .ToArray();
        RaiseChanged();
    }

    /// <summary>Wakes the worker now (e.g. after "run now" or new messages) instead of at its next re-check.</summary>
    /// <remarks>Safe at any time, including after dispose (the semaphore is never disposed: it has no wait handle).</remarks>
    public void Nudge()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { } // already signalled
    }

    /// <summary>
    /// Stops polling and taking new messages, waits up to <paramref name="drainTimeout"/> (default 10 s) for the
    /// message in flight, then cancels it (it stays queued). Idempotent: every caller awaits the same stop.
    /// </summary>
    public Task StopAsync(TimeSpan? drainTimeout = null)
    {
        lock (_gate)
        {
            if (_stopping is null && _stop is { } stop)
            {
                var work = _work!;
                // Task.Run only queues it: cancellation callbacks never run inside this lock.
                _stopping = Task.Run(() => StopCoreAsync(stop, work, drainTimeout));
            }
            return _stopping ?? Task.CompletedTask;
        }
    }

    private async Task StopCoreAsync(CancellationTokenSource stop, CancellationTokenSource work, TimeSpan? drainTimeout)
    {
        stop.Cancel();
        var all = Task.WhenAll(_loops);
        var drained = await Task.WhenAny(all, Task.Delay(drainTimeout ?? TimeSpan.FromSeconds(10))).ConfigureAwait(false);
        if (drained != all) work.Cancel();
        try { await all.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log("pipeline stop", e); } // a loop that failed has ended: quitting goes on
        RaiseChanged();
    }

    /// <summary>Stops (if running) and releases the token sources. Safe to call more than once, before or after <see cref="StopAsync"/>.</summary>
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        await StopAsync().ConfigureAwait(false);
        _stop?.Dispose();
        _work?.Dispose();
    }

    private async Task PollLoopAsync(PipelineSource source, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            if (_readingPaused)
            {
                // Held by the owner: wait for the resume (then read at once), not for the next interval.
                Task resumed;
                lock (_gate) resumed = _resumed.Task;
                try { await resumed.WaitAsync(stop).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }
            try { await PollAsync(source.Name, stop).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception) { } // PollAsync reports queue and source errors in the status; this is a last resort
            try { await Task.Delay(source.PollInterval, stop).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task WorkerLoopAsync(CancellationToken stop, CancellationToken work)
    {
        BackfillCheckedEmails();
        while (!stop.IsCancellationRequested)
        {
            var wait = _options.WorkerRecheck;
            try
            {
                var step = await ProcessNextAsync(work).ConfigureAwait(false);
                if (step == StepResult.Processed) continue;
                if (step == StepResult.Idle && _inbox.EarliestDue() is { } due)
                    wait = TimeSpan.FromTicks(Math.Clamp((due - _clock.GetUtcNow()).Ticks, 0, wait.Ticks));
                else if (step == StepResult.Paused && HoldUntil is var hold && hold > _clock.GetUtcNow())
                    wait = TimeSpan.FromTicks(Math.Clamp((hold - _clock.GetUtcNow()).Ticks, 0, wait.Ticks));
            }
            catch (OperationCanceledException) when (work.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                // An inbox read or write failed (a full disk). Wait the whole re-check, whatever is due: the row that
                // failed still is, so waiting for it would be no wait at all.
                Log("pipeline worker", e);
            }
            try { await _wake.WaitAsync(wait, stop).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    // ---- Status ----

    /// <summary>Returns true when the paused state changed.</summary>
    private bool SetPaused(string? reason)
    {
        lock (_gate)
        {
            if (_pausedReason == reason) return false;
            _pausedReason = reason;
            return true;
        }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(this, EventArgs.Empty); }
        catch (Exception) { } // a faulty UI handler must not stop the pipeline
    }
}
