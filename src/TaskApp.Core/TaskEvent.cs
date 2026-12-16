namespace TaskApp.Core;

/// <summary>What a history line records (docs/TASK-UPDATES.md, "Data model"). Stored as snake_case text.</summary>
public enum TaskEventKind
{
    Created,
    SourceAdded,
    Reopened,
    State,
    Due,
    Snooze,
    Effort,
    Summary,
    Requester,
    Notes,
    Progress,
    Comment,
    /// <summary>Owed or waiting (F7): <c>owed</c>, <c>waiting</c>.</summary>
    Direction,
    /// <summary>A waiting task's next chase (<see cref="TaskItem.ChaseAt"/>).</summary>
    Chase,
    /// <summary>How many times a waiting task has come back unanswered (<see cref="TaskItem.Chases"/>).</summary>
    Chases,
    /// <summary>The latest reply from the person owing (<see cref="TaskItem.AnsweredAt"/>).</summary>
    Answered,
    /// <summary>A sent reply the owner wrote on an open owed email task's thread.</summary>
    Replied,
}

/// <summary>Who or what made the change. <see cref="Backfill"/>: rebuilt by the v7 migration from what a task held.</summary>
public enum TaskEventCause
{
    Owner,
    Mail,
    Sweep,
    Undo,
    Backfill,
}

/// <summary>
/// One line of a task's history in <c>task_events</c>. Append-only: only a comment is ever deleted, nothing is edited.
/// <see cref="SourceId"/> and <see cref="SourceAt"/> name the mail behind it and when it was received (a backfilled
/// <see cref="TaskEventKind.SourceAdded"/> may have neither time). <see cref="Old"/> and <see cref="New"/> are the
/// before and after of a field change; a state is lower-case (<c>done</c>, <c>dropped</c>, <c>not_mine</c>, …).
/// <see cref="Text"/> is a comment's body.
/// </summary>
public sealed record TaskEvent
{
    /// <summary>Order of writing; 0 until stored.</summary>
    public long Seq { get; init; }
    public required Guid TaskId { get; init; }
    public required DateTimeOffset At { get; init; }
    public required TaskEventKind Kind { get; init; }
    public required TaskEventCause Cause { get; init; }
    public string? SourceId { get; init; }
    public DateTimeOffset? SourceAt { get; init; }
    public string? Old { get; init; }
    public string? New { get; init; }
    public string? Text { get; init; }

    /// <summary>
    /// The history lines for saving <paramref name="now"/> over <paramref name="old"/> (null: a new task, one
    /// <c>created</c> line naming its first source). A flag reopening a closed task is one <c>reopened</c> line in place
    /// of its state change; a new snooze time on an open task is one <c>snooze</c> line in place of a change to snoozed
    /// (from done, dropped or not mine both lines are written, e.g. an Undo of Done back to a snooze). Not diffed
    /// (docs/TASK-UPDATES.md): last surfaced and touched, the contact, asked_at, conversation and model effort, and what
    /// the lines already say (chased, closed, flagged, carried over, the snooze count, the newest source time).
    /// A change by mail carries <paramref name="sourceId"/> and <paramref name="sourceAt"/> on every line.
    /// </summary>
    internal static List<TaskEvent> Diff(TaskItem? old, TaskItem now, TaskEventCause cause, DateTimeOffset at,
        string? sourceId, DateTimeOffset? sourceAt)
    {
        var mail = cause == TaskEventCause.Mail;
        TaskEvent Line(TaskEventKind kind, string? before = null, string? after = null) => new()
        {
            TaskId = now.Id, At = at, Kind = kind, Cause = cause, Old = before, New = after,
            SourceId = mail ? sourceId : null, SourceAt = mail ? sourceAt : null,
        };

        if (old is null)
            return [Line(TaskEventKind.Created) with
            {
                SourceId = now.SourceIds.FirstOrDefault(), SourceAt = now.FlaggedAt is null ? now.AskedAt : null,
            }];

        var lines = now.SourceIds.Except(old.SourceIds)
            .Select(id => Line(TaskEventKind.SourceAdded) with { SourceId = id, SourceAt = id == sourceId ? sourceAt : null })
            .ToList();
        string? before = StateName(old), after = StateName(now);
        var snoozed = now.SnoozedUntil is not null && now.SnoozedUntil != old.SnoozedUntil;
        if (now.FlaggedAt is not null && now.FlaggedAt != old.FlaggedAt)
            lines.Add(Line(TaskEventKind.Reopened, before, after));
        else if (before != after &&
                 !(snoozed && now.State == TaskState.Snoozed && old.State is TaskState.New or TaskState.Active or TaskState.Snoozed))
            lines.Add(Line(TaskEventKind.State, before, after));
        if (snoozed)
            lines.Add(Line(TaskEventKind.Snooze, Time(old.SnoozedUntil), Time(now.SnoozedUntil)));

        void Field(TaskEventKind kind, string? was, string? isNow)
        {
            if (was != isNow) lines.Add(Line(kind, was, isNow));
        }
        Field(TaskEventKind.Due, Time(old.DueAt), Time(now.DueAt));
        Field(TaskEventKind.Effort, old.Effort.ToString().ToLowerInvariant(), now.Effort.ToString().ToLowerInvariant());
        Field(TaskEventKind.Summary, old.Summary, now.Summary);
        Field(TaskEventKind.Requester, old.Requester, now.Requester);
        Field(TaskEventKind.Notes, old.Notes, now.Notes);
        Field(TaskEventKind.Progress, ProgressName(old.Progress), ProgressName(now.Progress));
        Field(TaskEventKind.Direction, DirectionName(old.Direction), DirectionName(now.Direction));
        Field(TaskEventKind.Chase, Time(old.ChaseAt), Time(now.ChaseAt));
        Field(TaskEventKind.Chases, old.Chases.ToString(System.Globalization.CultureInfo.InvariantCulture),
            now.Chases.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Field(TaskEventKind.Answered, Time(old.AnsweredAt), Time(now.AnsweredAt));
        return lines;
    }

    /// <summary>A status as history stores it: <c>none</c>, <c>in_progress</c>, <c>waiting</c>.</summary>
    public static string ProgressName(TaskProgress progress) => progress switch
    {
        TaskProgress.None => "none",
        TaskProgress.InProgress => "in_progress",
        TaskProgress.Waiting => "waiting",
        _ => throw new ArgumentOutOfRangeException(nameof(progress), progress, null),
    };

    /// <summary>A direction as history stores it: <c>owed</c>, <c>waiting</c>.</summary>
    public static string DirectionName(TaskDirection direction) => direction == TaskDirection.Waiting ? "waiting" : "owed";

    /// <summary>A state as history stores it: lower case, a not-mine drop as <c>not_mine</c>.</summary>
    internal static string StateName(TaskItem task) => task.State switch
    {
        TaskState.Dropped when task.NotMine => "not_mine",
        var s => s.ToString().ToLowerInvariant(),
    };

    private static string? Time(DateTimeOffset? t) => TaskStore.Write(t) as string;

    internal static string Name(TaskEventKind kind) => kind switch
    {
        TaskEventKind.Created => "created",
        TaskEventKind.SourceAdded => "source_added",
        TaskEventKind.Reopened => "reopened",
        TaskEventKind.State => "state",
        TaskEventKind.Due => "due",
        TaskEventKind.Snooze => "snooze",
        TaskEventKind.Effort => "effort",
        TaskEventKind.Summary => "summary",
        TaskEventKind.Requester => "requester",
        TaskEventKind.Notes => "notes",
        TaskEventKind.Progress => "progress",
        TaskEventKind.Comment => "comment",
        TaskEventKind.Direction => "direction",
        TaskEventKind.Chase => "chase",
        TaskEventKind.Chases => "chases",
        TaskEventKind.Answered => "answered",
        TaskEventKind.Replied => "replied",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    internal static string Name(TaskEventCause cause) => cause switch
    {
        TaskEventCause.Owner => "owner",
        TaskEventCause.Mail => "mail",
        TaskEventCause.Sweep => "sweep",
        TaskEventCause.Undo => "undo",
        TaskEventCause.Backfill => "backfill",
        _ => throw new ArgumentOutOfRangeException(nameof(cause), cause, null),
    };

    internal static TaskEventKind ParseKind(string text) =>
        Enum.GetValues<TaskEventKind>().First(k => Name(k) == text);

    internal static TaskEventCause ParseCause(string text) =>
        Enum.GetValues<TaskEventCause>().First(c => Name(c) == text);
}
