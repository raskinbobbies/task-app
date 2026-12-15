using TaskApp.Core;

namespace TaskApp.Pipeline;

/// <summary>
/// The cheap rule check that runs before the model. The pipeline's own seam, so it doesn't depend on
/// TaskApp.Extraction; the app adapts the extraction filter to it.
/// </summary>
public interface IPreFilter
{
    PreFilterDecision Evaluate(SourceMessage message);
}

/// <summary>Whether a message goes on to the extractor, and a one-line reason a person can read.</summary>
public sealed record PreFilterDecision(bool Keep, string Reason);

/// <summary>A source the pipeline polls. <paramref name="Name"/> keys its watermark, so keep it stable ("mail").</summary>
/// <param name="Classify">
/// Turns an exception from the source into a state and an owner-facing message (e.g. Outlook's security prompt was
/// denied). Null, or a null result, reports <see cref="SourceState.Error"/> with the exception message.
/// </param>
/// <param name="Report">
/// Asked after each read that didn't throw: a source that read in a degraded way (e.g. Outlook's guard hid senders
/// and bodies) returns its state and message here. Null, or a null result, reports <see cref="SourceState.Ok"/>.
/// A delegate, not an interface, so source projects don't reference Pipeline.
/// </param>
/// <param name="IsFlagged">
/// Whether the owner flagged this message in the source (Outlook follow-up flag). A flagged message always becomes a
/// task, and one flagged after it was already read is read again. False (the flag is off) forgets an earlier flag,
/// so flagging the message again reads it again; return null when the source can't tell (its flag read failed or
/// was cut short), so a hiccup doesn't look like the owner unflagging everything. Null delegate: nothing is flagged.
/// </param>
/// <param name="Note">
/// Asked after each read that didn't throw: one line for the owner about what the read left out (e.g. Outlook's read
/// stopped at its cap), shown with the source's status. Null, or a null result: nothing to say.
/// </param>
/// <param name="ReadComplete">
/// Asked after each read that didn't throw: false when the read was cut short (an item cap, a time budget), so mail
/// it didn't return may still exist. Mail being tried again that no read returns newer mail past is only given up
/// after complete reads (see <paramref name="ReadHorizon"/> for the rest). "Read older mail" stops at a complete read.
/// Null: every read that doesn't throw is complete.
/// </param>
/// <param name="Extract">
/// False: the source's items are read, watermarked and handed to <paramref name="OnRead"/>, but never queued for the
/// model, so they leave no inbox row (and no withheld, retry or skipped state). Default true.
/// </param>
/// <param name="OnRead">
/// Called for every item a poll or a late sweep returns (after the pipeline drops items with no id), before the
/// pre-filter and the model ever see it. Repeats included: the poll's overlap and every sweep hand the same item over
/// again, so the callback must be idempotent (key on <see cref="SourceMessage.SourceId"/>). An item whose body the
/// source withheld is passed as read. Runs on the poll's thread, inside the read, so keep it quick.
/// A callback that throws is logged and the read goes on as if it had returned: the item is still queued (when
/// <paramref name="Extract"/>) and the watermark moves as usual, so one bad item can't stall the source or kill the
/// poll loop. The item is not lost to the callback: the next late sweep (every
/// <see cref="PipelineOptions.LateSweepInterval"/>, <see cref="PipelineOptions.LateArrivalWindow"/> behind the
/// watermark) and the next poll's overlap hand it over again. Cancellation of the poll itself is not swallowed.
/// </param>
/// <param name="ReadHorizon">
/// Asked after each read that didn't throw: the time before which the read covered every place the source keeps mail
/// without a gap from the read's <c>since</c> (e.g. the earliest point a cut-short folder got to), or null when it
/// covered everything. Mail being tried again is only called gone when it is older than this (as well as older than
/// newer mail the read returned). A source that reads one list oldest first needn't say: null hook means null.
/// A hook that throws proves nothing.
/// </param>
/// <param name="InitialLookback">
/// How far back this source's very first read goes; null: <see cref="PipelineOptions.InitialLookback"/>. When set,
/// no read of the source (poll or sweep) reaches behind its first read, so zero means "from switch-on" exactly.
/// </param>
/// <param name="ProveGone">
/// Asked before a sweep marks mail being tried again gone (see <paramref name="ReadHorizon"/>): whether the source can
/// still find it by id. True: it doesn't exist where the source keeps mail (deleted, or not found), so it is gone.
/// False: it still exists (e.g. moved to another folder), so it isn't gone and keeps waiting. Null, or a hook that
/// throws or times out: nothing is proved and the row keeps waiting too. At most
/// <see cref="PipelineOptions.GoneChecksPerSweep"/> are asked per sweep (never-asked rows first, then those asked
/// longest ago), and none after one that proved nothing; the rest wait for the next sweep.
/// Null hook: the sweep's own proof is final (as before).
/// </param>
public sealed record PipelineSource(
    string Name,
    IMessageSource Source,
    TimeSpan PollInterval,
    Func<Exception, SourceReport?>? Classify = null,
    Func<SourceReport?>? Report = null,
    Func<SourceMessage, bool?>? IsFlagged = null,
    Func<bool>? ReadComplete = null,
    Func<string?>? Note = null,
    bool Extract = true,
    Action<SourceMessage>? OnRead = null,
    TimeSpan? InitialLookback = null,
    Func<DateTimeOffset?>? ReadHorizon = null,
    Func<string, CancellationToken, Task<bool?>>? ProveGone = null);

/// <summary>
/// A source's state: an open set keyed by <see cref="Code"/>. The well-known ones are below; sources add their own
/// (e.g. <c>new SourceState("GuardDenied", Healthy: false)</c>) without changing this project.
/// </summary>
/// <param name="Healthy">True when the source is reading normally; the UI flags the others.</param>
public readonly record struct SourceState(string Code, bool Healthy)
{
    /// <summary>Not polled yet.</summary>
    public static SourceState Unknown { get; } = new("Unknown", true);
    public static SourceState Ok { get; } = new("Ok", true);
    /// <summary>The app behind the source isn't running (e.g. Outlook closed).</summary>
    public static SourceState NotRunning { get; } = new("NotRunning", false);
    /// <summary>The source refused access.</summary>
    public static SourceState Blocked { get; } = new("Blocked", false);
    public static SourceState Error { get; } = new("Error", false);
    /// <summary>Task's own queue (<c>pipeline.db</c>) failed, not the source.</summary>
    public static SourceState QueueError { get; } = new("QueueError", false);

    public override string ToString() => Code;
}

/// <summary>A state plus one line for the owner ("Outlook's security prompt was denied: senders are hidden").</summary>
public sealed record SourceReport(SourceState State, string Message);

/// <param name="Note">The source's note on its last good read (<see cref="PipelineSource.Note"/>).</param>
public sealed record SourceStatus(string Name, SourceState State, string? Message, DateTimeOffset? LastPolledAt,
    string? Note = null);

/// <summary>What the UI shows about the background pipeline.</summary>
/// <param name="QueueDepth">Messages waiting to be read (pending or waiting to retry).</param>
/// <param name="LastRunAt">When the worker last finished a message.</param>
/// <param name="FailedCount">Messages given up for good (failed, or withheld past the recovery limit).</param>
/// <param name="WithheldCount">Messages the source withheld (e.g. Outlook's guard); read again when access returns.</param>
/// <param name="PausedReason">Why the worker is waiting (e.g. on battery), or null when it may run.</param>
/// <param name="Skipped">The newest failed messages (sender and subject only), for the "skipped" status line.</param>
/// <param name="RetryingCount">Skipped messages being looked for in their source again after "Try again".</param>
/// <param name="RetryableCount">
/// How many of the failed messages "Try again" can still read (the rest are too old or gone from the source).
/// Null: all of them.
/// </param>
/// <param name="Polling">A source is being read now (the "Checking Outlook…" state).</param>
/// <param name="DueCount">Queued messages due now (the rest wait out a back-off after a failed try). Null: all of them.</param>
public sealed record PipelineStatus(
    IReadOnlyList<SourceStatus> Sources,
    int QueueDepth,
    DateTimeOffset? LastRunAt,
    int FailedCount,
    bool Running,
    string? PausedReason,
    int WithheldCount = 0,
    IReadOnlyList<SkippedMessage>? Skipped = null,
    int RetryingCount = 0,
    int? RetryableCount = null,
    bool Polling = false,
    int? DueCount = null);

/// <summary>A message Task gave up on. Only what is kept after the body is purged.</summary>
/// <param name="CanRetry">"Try again" can still read it: false when it is too old or gone from its source.</param>
/// <param name="PartlyRead">The model read the rest of it, and the asks found there are tasks (<see cref="InboxStore.PartlyRead"/>).</param>
public sealed record SkippedMessage(string From, string Subject, DateTimeOffset ReceivedAt, string? Detail, bool CanRetry = true,
    bool PartlyRead = false);

public sealed record PipelineOptions
{
    /// <summary>Re-read this much before the watermark each poll; inbox dedupe makes the overlap safe.</summary>
    public TimeSpan Overlap { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Mail can land with an older received time than the watermark (moved from Junk or Other, or synced
    /// newest-first after being offline). A separate sweep re-reads this far behind the watermark; dedupe keeps it
    /// cheap. Separate from the main read, so a source's item cap filled by already-seen mail can't stall new mail.
    /// </summary>
    public TimeSpan LateArrivalWindow { get; init; } = TimeSpan.FromDays(3);

    /// <summary>How often the late-arrival sweep runs (it also runs when a source recovers).</summary>
    public TimeSpan LateSweepInterval { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Withheld (unreadable) mail is re-read when its source recovers for at most this long after it was received;
    /// older, it is given up as Failed, so one protected mail can't make every launch re-read months of mail.
    /// </summary>
    public TimeSpan WithheldRecoveryLimit { get; init; } = TimeSpan.FromDays(14);

    /// <summary>
    /// How many times a healthy source's scheduled sweep reaches back for one sent mail withheld behind the
    /// <see cref="LateArrivalWindow"/> because its sender wasn't read (a guarded read refused while the source stayed
    /// readable). The gaps between tries double from <see cref="LateSweepInterval"/>: 30 min, 1 h, 2 h ... 32 h, so
    /// eight tries span about 2.6 days (six in the first day); after them the row stays unreadable until a degraded
    /// spell ends or Task restarts.
    /// </summary>
    public int WithheldReachTries { get; init; } = 8;

    /// <summary>
    /// A message being tried again that no sweep returns is given up ("no longer in the Inbox") after this many
    /// complete sweeps, when no sweep could show it was read past.
    /// </summary>
    public int RetrySweeps { get; init; } = 3;

    /// <summary>
    /// The most mail one sweep asks a source's <see cref="PipelineSource.ProveGone"/> about, so a long list of rows
    /// being tried again can't hold the source; the rest are asked at the next sweep.
    /// </summary>
    public int GoneChecksPerSweep { get; init; } = 20;

    /// <summary>
    /// Tries a message gets after "Try again" found it (fewer than <see cref="MaxAttempts"/>: it used those up once,
    /// perhaps by crashing the app each time).
    /// </summary>
    public int RetriedTries { get; init; } = 2;

    /// <summary>
    /// Mail being tried again goes back to the skipped list (still retryable) when its source hasn't been readable
    /// for this long since "Try again", so the owner isn't left watching "Trying again…" with Outlook closed.
    /// </summary>
    public TimeSpan RetryWait { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How far back the very first poll of a source reads. Older mail is read on demand by
    /// <see cref="IngestPipeline.ReadBackAsync"/> ("Read older mail" in Settings), up to <see cref="WithheldRecoveryLimit"/>.
    /// </summary>
    public TimeSpan InitialLookback { get; init; } = TimeSpan.FromDays(2);

    /// <summary>
    /// Attempts that count against a message before it is marked failed: ones that crashed the app or threw, and a
    /// <see cref="ExtractionStatus.RetryLater"/> the extractor blames on this message
    /// (<see cref="IngestPipeline.ThisMessage"/>) when the model read another message since its last miss, or it
    /// missed twice running. A busy or missing model never counts, and the queue is held for as long as it takes.
    /// The extractor has its own cap for the same trouble (six tries in one run, <c>MaxTriesPerMessage</c>, the same
    /// point as this one once the uncounted first miss is added); this count is kept in the queue file, so it is what
    /// stops a message that outlives restarts.
    /// </summary>
    public int MaxAttempts { get; init; } = 5;

    /// <summary>
    /// Wait after the first retryable failure; doubles each time, up to <see cref="MaxRetryDelay"/>. Also how long the
    /// whole queue is held after the model was busy or timed out, doubling while it stays that way.
    /// </summary>
    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromMinutes(1);

    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>How many skipped messages <see cref="PipelineStatus.Skipped"/> lists.</summary>
    public int SkippedShown { get; init; } = 20;

    /// <summary>Longest the worker sleeps before re-checking the run policy and the queue.</summary>
    public TimeSpan WorkerRecheck { get; init; } = TimeSpan.FromSeconds(30);

    public static TimeSpan MailInterval { get; } = TimeSpan.FromMinutes(5);
    public static TimeSpan CalendarInterval { get; } = TimeSpan.FromMinutes(3);
}

/// <summary>How a "Read older mail" ended.</summary>
public enum ReadBackEnd
{
    /// <summary>The source was read through the whole window.</summary>
    Done,
    /// <summary>Stopped early (a read cut short with nothing newer, or too many pages): what was queued stays; running it again continues.</summary>
    Partial,
    /// <summary>The source is guarding mail bodies (Outlook's guard): body-less mail isn't queued; try again later.</summary>
    Blocked,
    /// <summary>The read was cancelled (the window or the app closed) before it ended.</summary>
    Cancelled,
    /// <summary>The app behind the source isn't running (Outlook closed): nothing was queued.</summary>
    SourceNotRunning,
    /// <summary>The source or the queue failed part-way; what was queued before stays queued.</summary>
    Failed,
    /// <summary>The owner has paused reading mail: nothing was read (or the read stopped at the page it was on).</summary>
    Paused,
}

/// <param name="Added">How many new messages were queued (mail the inbox had already seen isn't counted).</param>
/// <param name="Message">The source's one-line reason when it didn't end <see cref="ReadBackEnd.Done"/>; when it did, the source's note on its last read, if any (what it read past, e.g. a folder it can't read).</param>
public sealed record ReadBackResult(int Added, ReadBackEnd End, string? Message);

/// <summary>Result of one worker step.</summary>
public enum StepResult
{
    /// <summary>One message was taken off the queue and finished, filtered, retried or failed.</summary>
    Processed,
    /// <summary>Nothing is due.</summary>
    Idle,
    /// <summary>The run policy says not now.</summary>
    Paused,
}
