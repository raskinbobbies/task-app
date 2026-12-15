using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>A clock the test moves by hand, in a fixed local time zone so results don't depend on the machine.</summary>
public sealed class FakeClock(DateTimeOffset start, TimeZoneInfo zone) : TimeProvider
{
    private DateTimeOffset _now = start;
    private readonly TimeZoneInfo _tz = zone;

    public FakeClock(DateTimeOffset start, TimeSpan localOffset)
        : this(start, TimeZoneInfo.CreateCustomTimeZone("Test", localOffset, "Test", "Test")) { }

    public FakeClock(DateTimeOffset start) : this(start, start.Offset) { }

    public override DateTimeOffset GetUtcNow() => _now.ToUniversalTime();
    public override TimeZoneInfo LocalTimeZone => _tz;
    public void Advance(TimeSpan by) => _now += by;
    public void Set(DateTimeOffset at) => _now = at;
}

/// <summary>Fictional data builders.</summary>
public static class Fx
{
    /// <summary>Wednesday 10 Dec 2025, 10:00 local (UTC+0).</summary>
    public static readonly DateTimeOffset Wed10am = new(2025, 12, 10, 10, 0, 0, TimeSpan.Zero);

    private static int _seq;

    public static SourceMessage Msg(
        string? id = null, string from = "Sam Rivers", string? conversation = null, DateTimeOffset? at = null,
        string subject = "Quarterly deck", SourceKind kind = SourceKind.Email) =>
        new(id ?? $"msg-{Interlocked.Increment(ref _seq)}", kind, from, "sam@example.test", ["me@example.test"], [],
            subject, "Could you send the deck?", at ?? Wed10am, conversation);

    public static ExtractedAsk Ask(
        SourceMessage m, string? summary = "Send the quarterly deck", string? requester = null,
        DateTimeOffset? due = null, Effort effort = Effort.Medium, double confidence = 0.9, bool isAsk = true) =>
        new(m.SourceId, isAsk, summary, requester, due, effort, confidence);

    public static TaskItem Task(
        string summary = "Review the budget", string? requester = "Sam Rivers", DateTimeOffset? asked = null,
        DateTimeOffset? due = null, Effort effort = Effort.Medium, TaskState state = TaskState.Active,
        DateTimeOffset? touched = null) =>
        new()
        {
            Id = Guid.NewGuid(),
            Summary = summary,
            Requester = requester,
            SourceKind = SourceKind.Email,
            SourceIds = [$"src-{Interlocked.Increment(ref _seq)}"],
            CreatedAt = asked ?? Wed10am,
            AskedAt = asked ?? Wed10am,
            DueAt = due,
            Effort = effort,
            State = state,
            LastTouchedAt = touched ?? asked ?? Wed10am,
        };
}

/// <summary>Seeds a task as the owner saving it would (cause owner, at the real now), for tests about other things.</summary>
public static class StoreSeed
{
    public static void Save(this TaskStore store, TaskItem task) =>
        store.Save(task, TaskEventCause.Owner, DateTimeOffset.UtcNow);
}
