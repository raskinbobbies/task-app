namespace TaskApp.Core;

/// <summary>Seven local calendar days, <see cref="First"/> to <see cref="Last"/> inclusive.</summary>
public readonly record struct ReviewWeek(DateOnly First, DateOnly Last)
{
    public const int Days = 7;

    /// <summary>The seven days ending on <paramref name="today"/>, moved back by <paramref name="weeksBack"/> weeks.</summary>
    public static ReviewWeek Ending(DateOnly today, int weeksBack)
    {
        var last = today.AddDays(-Days * weeksBack);
        return new ReviewWeek(last.AddDays(-(Days - 1)), last);
    }

    public bool Contains(DateOnly day) => day >= First && day <= Last;
}

/// <summary>A task that slipped. <see cref="DueMissed"/>: its due time passed in the week. <see cref="Snoozes"/>
/// is the owner's snooze count; 3 or more also counts as slipped.</summary>
public sealed record SlippedTask(TaskItem Task, bool DueMissed, int Snoozes)
{
    public bool OftenSnoozed => Snoozes >= WeeklyReview.SnoozedOften;
}

/// <summary>A contact the owner has open asks from: how many, and how old the oldest is.</summary>
public sealed record OwedContact(Guid ContactId, int Open, DateTimeOffset OldestAskedAt, int OldestDays);

/// <summary>
/// The weekly review, worked out from stored tasks with no model call. Every number has one rule:
/// <list type="bullet">
/// <item><b>Done</b>: tasks in state Done whose <see cref="TaskItem.ClosedAt"/> falls on one of the week's local
/// days. Newest first.</item>
/// <item><b>Slipped</b>: tasks still open (new, active or snoozed) that either had a due time that passed on one of
/// the week's local days (and is before now), or were snoozed by the owner <see cref="SnoozedOften"/> times or more
/// and last touched on one of the week's days. Tasks are not stored with a history, so "still open" means open now.
/// Due-passed first, oldest due first; then often-snoozed, most snoozes first.</item>
/// <item><b>Stepping back</b> stops at the week that holds the oldest task (asked, closed or due time).</item>
/// <item><b>Owed</b> (only for the week that includes today): contacts with active tasks, most first; ties go to the
/// heavier weight, then the older ask. The owner and a shared address are never listed, nor tasks with no contact.</item>
/// </list>
/// The week is a window of seven local calendar days, compared by local date, so a time zone or daylight-saving change
/// never moves a task into another day.
/// </summary>
public sealed record WeeklyReview(
    ReviewWeek Week, IReadOnlyList<TaskItem> Done, IReadOnlyList<SlippedTask> Slipped, IReadOnlyList<OwedContact> Owed,
    int MaxWeeksBack)
{
    /// <summary>Snoozed this many times or more counts as slipped.</summary>
    public const int SnoozedOften = 3;

    /// <summary>How many contacts "who you owe most" lists.</summary>
    public const int OwedShown = 5;

    /// <summary>The local day of an instant.</summary>
    public static DateOnly LocalDay(DateTimeOffset t, TimeProvider clock) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t, clock.LocalTimeZone).DateTime);

    /// <param name="tasks">The tasks to read: done ones closed around the week and the open ones are enough.</param>
    /// <param name="contacts">All contacts by id.</param>
    /// <param name="weeksBack">0: the seven days ending today; 1: the seven days before those; and so on.</param>
    /// <param name="oldest">The earliest time any stored task holds (stepping back stops at its week); null reads it
    /// from <paramref name="tasks"/>.</param>
    public static WeeklyReview Build(
        IReadOnlyList<TaskItem> tasks, IReadOnlyDictionary<Guid, Contact> contacts, int weeksBack, TimeProvider clock,
        DateTimeOffset? oldest = null)
    {
        var now = clock.GetUtcNow();
        DateOnly Day(DateTimeOffset t) => LocalDay(t, clock);
        oldest ??= tasks.Count == 0 ? null : tasks.Min(Earliest);
        var week = ReviewWeek.Ending(Day(now), weeksBack);

        var done = tasks
            .Where(t => t.State == TaskState.Done && t.ClosedAt is { } c && week.Contains(Day(c)))
            .OrderByDescending(t => t.ClosedAt).ThenBy(t => t.Summary, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var slipped = tasks.Where(t => t.IsOpen)
            .Select(t => new SlippedTask(t,
                DueMissed: t.DueAt is { } due && due <= now && week.Contains(Day(due)),
                Snoozes: t.OwnerSnoozes))
            .Where(s => s.DueMissed || (s.OftenSnoozed && week.Contains(Day(s.Task.LastTouchedAt))))
            .OrderByDescending(s => s.DueMissed).ThenBy(s => s.DueMissed ? s.Task.DueAt : null)
            .ThenByDescending(s => s.Snoozes).ThenBy(s => s.Task.Summary, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        // Owed counts the tasks asked of the owner: TaskService.Review passes direction 0 tasks only (SENT-ITEMS S7a).
        IReadOnlyList<OwedContact> owed = weeksBack > 0 ? [] : tasks
            .Where(t => t.State == TaskState.Active && t.ContactId is { } id
                        && contacts.TryGetValue(id, out var c) && !c.IsOwner && !c.Shared)
            .GroupBy(t => t.ContactId!.Value)
            .Select(g => (Id: g.Key, Count: g.Count(), Oldest: g.Min(t => t.AskedAt), Contact: contacts[g.Key]))
            .OrderByDescending(g => g.Count).ThenByDescending(g => g.Contact.Weight ?? 1).ThenBy(g => g.Oldest)
            .ThenBy(g => g.Contact.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Take(OwedShown)
            .Select(g => new OwedContact(g.Id, g.Count, g.Oldest, Math.Max(0, Day(now).DayNumber - Day(g.Oldest).DayNumber)))
            .ToList();

        var weeks = oldest is { } o ? Math.Max(0, (Day(now).DayNumber - Day(o).DayNumber) / ReviewWeek.Days) : 0;
        return new WeeklyReview(week, done, slipped, owed, weeks);
    }

    private static DateTimeOffset Earliest(TaskItem t)
    {
        var e = t.AskedAt;
        if (t.ClosedAt is { } c && c < e) e = c;
        if (t.IsOpen && t.DueAt is { } d && d < e) e = d;
        return e;
    }
}
