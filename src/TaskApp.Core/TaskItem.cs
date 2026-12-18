namespace TaskApp.Core;

public enum TaskState
{
    /// <summary>Waiting for morning triage.</summary>
    New,
    Active,
    Snoozed,
    Done,
    Dropped,
}

/// <summary>
/// Where an open task stands, set by the owner (docs/TASK-UPDATES.md). Separate from <see cref="TaskState"/>: Done,
/// Dropped and Not mine reset it to <see cref="None"/>. Stored as an int (0, 1, 2) in <c>tasks.progress</c>.
/// </summary>
public enum TaskProgress
{
    None,
    InProgress,

    /// <summary>Waiting on someone: ranks lower and gets no time-based nudge; a new mail in the thread clears it.</summary>
    Waiting,
}

/// <summary>
/// Who owes whom (docs/SENT-ITEMS.md, "F7: waiting on others"). Stored as an int in <c>tasks.direction</c>; every task
/// query says which it wants.
/// </summary>
public enum TaskDirection
{
    /// <summary>The owner was asked to do it (every task before F7).</summary>
    Owed = 0,

    /// <summary>The owner asked someone else and is waiting on them.</summary>
    Waiting = 1,
}

/// <summary>One thing the owner has been asked to do, or (<see cref="TaskDirection.Waiting"/>) asked someone else to do.</summary>
public sealed record TaskItem
{
    public required Guid Id { get; init; }
    public required string Summary { get; init; }

    /// <summary>Owed: who asked the owner. Waiting: the person owing, who the owner asked (never the owner).</summary>
    public string? Requester { get; init; }

    /// <summary>The contact the requester resolved to; null for no requester, or when that contact was deleted. Waiting:
    /// the person owing's contact; the owner is never stored as it.</summary>
    public Guid? ContactId { get; init; }

    /// <summary>The sender's address, when the requester is the sender. Waiting: the person owing's address (the
    /// recipient of the owner's sent mail).</summary>
    public string? RequesterAddress { get; init; }

    /// <summary>Owed (0, every task before F7) or Waiting. Set when the task is made and never changed.</summary>
    public TaskDirection Direction { get; init; }
    public required SourceKind SourceKind { get; init; }

    /// <summary>
    /// Every <see cref="SourceMessage.SourceId"/> that fed this task, the first one first and the newest message's id
    /// last (a message that arrives late, older than the newest, goes in just before it). The order in between isn't
    /// strictly by time. Waiting: the owner's sent mail.
    /// </summary>
    public IReadOnlyList<string> SourceIds { get; init; } = [];

    public string? ConversationId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the ask was made (the first message's received time). Waiting: when the owner sent the ask.</summary>
    public required DateTimeOffset AskedAt { get; init; }

    /// <summary>
    /// Received time of the newest message that fed this task. A message older than this never changes the due date
    /// (unless there was none), urgency, snooze or summary; it can still move <see cref="AskedAt"/> back and fill an
    /// unknown effort, requester or contact. Null only on a task made before this was kept: <see cref="AskedAt"/> then.
    /// </summary>
    public DateTimeOffset? NewestSourceAt { get; init; }

    public DateTimeOffset? DueAt { get; init; }
    public Effort Effort { get; init; }

    /// <summary>The model's effort, kept when the owner changed <see cref="Effort"/>. Null: not corrected.</summary>
    public Effort? ModelEffort { get; init; }
    public TaskState State { get; init; } = TaskState.New;
    public DateTimeOffset? SnoozedUntil { get; init; }

    /// <summary>Last time the UI showed this task on the Now card.</summary>
    public DateTimeOffset? LastSurfacedAt { get; init; }

    /// <summary>Last owner action on this task (keep, snooze, note…). Drives resurfacing.</summary>
    public required DateTimeOffset LastTouchedAt { get; init; }

    /// <summary>Received time of the latest follow-up message (a chaser) in this conversation.</summary>
    public DateTimeOffset? ChasedAt { get; init; }

    /// <summary>When it moved to Done or Dropped.</summary>
    public DateTimeOffset? ClosedAt { get; init; }

    /// <summary>Dropped because the owner said "not mine". Later asks in the same conversation are ignored.</summary>
    public bool NotMine { get; init; }

    public string? Notes { get; init; }

    /// <summary>The owner's status for an open task; always <see cref="TaskProgress.None"/> on a closed one.</summary>
    public TaskProgress Progress { get; init; }

    /// <summary>How often the owner snoozed this task (an end-of-day carry-over doesn't count).</summary>
    public int OwnerSnoozes { get; init; }

    /// <summary>
    /// The morning an end-of-day carry-over snoozed this task to. It's still "carried over" while
    /// <see cref="SnoozedUntil"/> equals it; a task the owner snoozed to the same morning themselves has none.
    /// Every owner action that moves the task (keep, snooze, done, drop, not mine), a wake and a chaser clear it.
    /// </summary>
    public DateTimeOffset? CarriedOverTo { get; init; }

    /// <summary>
    /// When the owner flagged the mail of a task they had closed, which reopened it. It reads "Flagged again" until
    /// their next action on the task.
    /// </summary>
    public DateTimeOffset? FlaggedAt { get; init; }

    /// <summary>
    /// When the owner last replied on this task's thread, from their Sent Items (docs/SENT-ITEMS.md, "F6: close on
    /// reply"). Set by ingest, never by an owner action; Undo doesn't copy it back. Null: no reply seen.
    /// </summary>
    public DateTimeOffset? RepliedAt { get; init; }

    /// <summary>The Outlook entry id of the reply behind <see cref="RepliedAt"/> ("Show my reply" opens it).</summary>
    public string? ReplyId { get; init; }

    /// <summary>Waiting only: when the task next comes back if nobody replied. Null on owed tasks.</summary>
    public DateTimeOffset? ChaseAt { get; init; }

    /// <summary>Waiting only: how many times it came back unanswered. 0 on owed tasks.</summary>
    public int Chases { get; init; }

    /// <summary>Waiting only: the latest reply from the person owing. Null on owed tasks, or no reply yet.</summary>
    public DateTimeOffset? AnsweredAt { get; init; }

    /// <summary>Waiting only: the Outlook entry id of the reply behind <see cref="AnsweredAt"/> ("Open reply" opens it).</summary>
    public string? AnsweredId { get; init; }

    /// <summary>
    /// The newest closed Done owed task on the same conversation that this task follows (ingest rule 6: a new ask after
    /// Done). Null for tasks not following a Done task (including tasks on a conversation whose prior task was Dropped).
    /// </summary>
    public Guid? FollowsTaskId { get; init; }

    /// <summary>Optional user-defined category (<c>task_categories.id</c>); null when uncategorized.</summary>
    public Guid? CategoryId { get; init; }

    /// <summary>True when the owner explicitly set or cleared <see cref="CategoryId"/>; auto-categorization skips these tasks.</summary>
    public bool CategoryManual { get; init; }

    /// <summary>
    /// A 1–2 sentence gist of the task's first mail, cached when the model summarised it for the mail preview (at most
    /// <see cref="TaskStore.MaxMailGistLength"/> characters, never the mail body). Null: none yet. A passive cache: setting
    /// it is no owner action and writes no history; <see cref="TaskStore.Save"/> never clears it.
    /// </summary>
    public string? MailGist { get; init; }

    public bool IsOpen => State is TaskState.New or TaskState.Active or TaskState.Snoozed;

    /// <summary>
    /// The owner has acted on this task. <see cref="LastTouchedAt"/> is set only by owner actions (and Undo, which puts
    /// one back); a new task's is its creation time exactly, which is no action (<c>TaskServiceTests</c> audits every
    /// path that sets it).
    /// </summary>
    public bool OwnerHasActed => LastTouchedAt > CreatedAt;

    /// <summary>
    /// The reply is news: the task is open, the owner replied after their last action on it (a task they never acted on
    /// counts as untouched, whenever the reply was sent) and no chaser came after the reply. Any owner action clears
    /// it; a chaser after the reply replaces it ("asked again"). The settings switch is <see cref="TaskService.ReplyOffered"/>'s.
    /// </summary>
    public bool ReplyOffered =>
        IsOpen && RepliedAt is { } replied && (!OwnerHasActed || replied > LastTouchedAt) &&
        (ChasedAt is not { } chased || replied >= chased);

    /// <summary>A chaser arrived after the owner last acted on this task, and no reply of theirs followed it.</summary>
    public bool ChasedSinceTouched => ChasedAt is { } c && c > LastTouchedAt && !(RepliedAt >= c);

    /// <summary>
    /// Someone asked again and the owner hasn't acted since: either a chaser arrived on this task
    /// (<see cref="ChasedSinceTouched"/>), or this task is a new ask on a thread whose earlier task was marked Done
    /// (<see cref="FollowsTaskId"/>) and the owner hasn't acted on it yet.
    /// </summary>
    public bool AskedAgain => ChasedSinceTouched || FollowsUnacted;

    /// <summary>A new ask after Done that the owner hasn't acted on or replied to.</summary>
    private bool FollowsUnacted => FollowsTaskId is not null && !OwnerHasActed && !(RepliedAt >= AskedAt);

    /// <summary>
    /// When the latest "asked again" happened: the chaser's time when <see cref="ChasedSinceTouched"/>, else
    /// <see cref="AskedAt"/> for an untouched ask after Done; null when <see cref="AskedAgain"/> is false.
    /// </summary>
    public DateTimeOffset? AskedAgainAt => ChasedSinceTouched ? ChasedAt : FollowsUnacted ? AskedAt : null;

    /// <summary>Reopened by a flag the owner hasn't acted on yet.</summary>
    public bool FlaggedSinceTouched => FlaggedAt is { } f && f > LastTouchedAt;
}

/// <summary>Due-date conventions shared with the extractor (see <see cref="ExtractedAsk"/>).</summary>
public static class DueDate
{
    /// <summary>A date-only deadline ("by Friday"): 23:59:59 local time on that day, with that day's local offset.</summary>
    public static DateTimeOffset EndOfDay(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(new TimeOnly(23, 59, 59));
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }
}

/// <summary>Owner settings that drive ingest and ranking.</summary>
public sealed record CoreOptions
{
    /// <summary>Asks below this extractor confidence are ignored.</summary>
    public double MinConfidence { get; init; } = 0.6;

    /// <summary>An active task untouched this many days gets a nudge.</summary>
    public int NudgeAfterDays { get; init; } = 3;

    /// <summary>Local hour that "tomorrow morning" means.</summary>
    public int MorningHour { get; init; } = 9;

    /// <summary>The owner's name as people write it ("Alex Rivera"). Rule 1 of contacts; empty for none.</summary>
    public string OwnerName { get; init; } = "";

    /// <summary>Other names the owner goes by.</summary>
    public IReadOnlyList<string> OwnerAliases { get; init; } = [];

    /// <summary>The owner's mail addresses, as settings have them now: a removed address is gone from every use at once.</summary>
    public IReadOnlyList<string> OwnerAddresses { get; init; } = [];

    /// <summary>
    /// The addresses the waiting owner check (<see cref="TaskService"/> sent-by-owner) uses when <see cref="OwnerAddresses"/> is
    /// empty: the last non-empty list while tracking waiting. The Sent Items source is wired for the run, so with no address
    /// at all every sent mail would read "not the owner's" and the watermark would pass it for good. Empty when not tracking.
    /// </summary>
    public IReadOnlyList<string> LastOwnerAddresses { get; init; } = [];

    /// <summary>
    /// Settings: offer Done on a task the owner has replied to (docs/SENT-ITEMS.md, F6). Off: no reply is recorded or
    /// matched, and no offer shows. Replies already stored are kept until they expire.
    /// </summary>
    public bool OfferDoneOnReply { get; init; }

    /// <summary>
    /// When <see cref="OfferDoneOnReply"/> was switched on (null: no limit; settings always give one while it is on). With <see cref="TrackWaiting"/> on,
    /// Sent Items is read whatever that switch says and isn't started over when it goes on, so a reply sent before this is
    /// not kept (F6 would otherwise catch up on replies sent while it was off). Off, the start-over does that and this is
    /// not used.
    /// </summary>
    public DateTimeOffset? OfferDoneOnReplySince { get; init; }

    /// <summary>
    /// Waiting on others (docs/SENT-ITEMS.md, F7): a sent mail with an ask makes a waiting task, and a reply from the
    /// person asked sets its <see cref="TaskItem.AnsweredAt"/>. Off by default and not in settings yet (S5's bar is not
    /// met; the switch is S9a). Off: sent mail is never ingested and incoming mail never touches a waiting task.
    /// </summary>
    public bool TrackWaiting { get; init; }

    /// <summary>Same owner name, aliases and addresses (what the owner contact is made from).</summary>
    public bool SameOwner(CoreOptions other) =>
        OwnerName == other.OwnerName && OwnerAliases.SequenceEqual(other.OwnerAliases) &&
        OwnerAddresses.SequenceEqual(other.OwnerAddresses);

    /// <summary>Throws if a setting is out of range. Call when settings are loaded.</summary>
    public CoreOptions Validate()
    {
        if (MinConfidence is < 0 or > 1 || double.IsNaN(MinConfidence))
            throw new ArgumentOutOfRangeException(nameof(MinConfidence), MinConfidence, "Must be between 0 and 1.");
        if (NudgeAfterDays < 0)
            throw new ArgumentOutOfRangeException(nameof(NudgeAfterDays), NudgeAfterDays, "Must be 0 (off) or more.");
        if (MorningHour is < 0 or > 23)
            throw new ArgumentOutOfRangeException(nameof(MorningHour), MorningHour, "Must be an hour from 0 to 23.");
        return this;
    }
}
