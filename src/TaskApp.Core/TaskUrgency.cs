namespace TaskApp.Core;

/// <summary>Visual urgency level for an open task, based on its due date or time elapsed since the ask.</summary>
public enum TaskUrgency
{
    None,
    Soon,
    Urgent,
}

/// <summary>
/// Deterministic urgency classification for tasks:
/// <list type="bullet">
/// <item>Closed tasks (<c>!task.IsOpen</c>) are always <see cref="TaskUrgency.None"/>.</item>
/// <item>When a due date is set, local calendar days until due decide: <c>&lt;= 0</c> is <see cref="TaskUrgency.Urgent"/>,
/// <c>&lt;= 2</c> is <see cref="TaskUrgency.Soon"/>, and <c>&gt; 2</c> is <see cref="TaskUrgency.None"/> (due date takes
/// precedence over ask age).</item>
/// <item>Without a due date, elapsed time since <see cref="TaskItem.AskedAt"/> decides: <c>&gt;= 7</c> days is
/// <see cref="TaskUrgency.Urgent"/>, <c>&gt;= 3</c> days is <see cref="TaskUrgency.Soon"/>, and less than 3 days (or
/// future timestamps) is <see cref="TaskUrgency.None"/>.</item>
/// </list>
/// </summary>
public static class TaskUrgencyClassifier
{
    public const int DueSoonDays = 2;
    public static readonly TimeSpan ElapsedSoon = TimeSpan.FromDays(3);
    public static readonly TimeSpan ElapsedUrgent = TimeSpan.FromDays(7);

    public static TaskUrgency Of(TaskItem task, TimeProvider clock)
    {
        var localNow = clock.GetLocalNow();
        return Of(task, localNow, DateOnly.FromDateTime(localNow.DateTime), clock.LocalTimeZone);
    }

    public static TaskUrgency Of(TaskItem task, DateTimeOffset now, DateOnly today) =>
        Of(task, now, today, timeZone: null);

    private static TaskUrgency Of(TaskItem task, DateTimeOffset now, DateOnly today, TimeZoneInfo? timeZone)
    {
        if (!task.IsOpen) return TaskUrgency.None;

        if (task.DueAt is { } due)
        {
            var dueLocal = timeZone is not null ? TimeZoneInfo.ConvertTime(due, timeZone) : due.ToOffset(now.Offset);
            var daysUntilDue = DateOnly.FromDateTime(dueLocal.DateTime).DayNumber - today.DayNumber;
            return daysUntilDue switch
            {
                <= 0 => TaskUrgency.Urgent,
                <= DueSoonDays => TaskUrgency.Soon,
                _ => TaskUrgency.None,
            };
        }

        var elapsed = now - task.AskedAt;
        if (elapsed >= ElapsedUrgent) return TaskUrgency.Urgent;
        if (elapsed >= ElapsedSoon) return TaskUrgency.Soon;
        return TaskUrgency.None;
    }
}
