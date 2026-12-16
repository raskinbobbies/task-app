namespace TaskApp.Core;

/// <summary>A stretch of time that is taken (a meeting). Source-neutral: the caller decides what counts as busy.</summary>
public sealed record BusyInterval(string Title, DateTimeOffset Start, DateTimeOffset End);

/// <summary>One line of a day plan: a meeting, or a task suggested for a gap. Exactly one of the two is set.</summary>
public sealed record PlanLine(DateTimeOffset Start, DateTimeOffset End, BusyInterval? Meeting, RankedTask? Task);

/// <summary>
/// A suggested day: the meetings still to come and the tasks placed between them (<see cref="Lines"/>, in time
/// order), and the tasks that fit nowhere before <see cref="DayEnd"/> (<see cref="WontFit"/>, in placement order).
/// </summary>
public sealed record DayPlan(
    DateTimeOffset From, DateTimeOffset DayEnd, IReadOnlyList<PlanLine> Lines, IReadOnlyList<RankedTask> WontFit)
{
    /// <summary>The working day has ended: nothing can be placed.</summary>
    public bool DayIsOver { get; init; }
}

/// <summary>
/// Plan my day: fits ranked tasks into the free gaps between meetings. Pure and deterministic (no clock, no I/O,
/// no model): the same inputs give the same plan, and every placement can be explained.
/// <list type="bullet">
/// <item>Effort sets the length: Quick <see cref="QuickMinutes"/>, Medium <see cref="MediumMinutes"/>, Large
/// <see cref="LargeMinutes"/>; no estimate counts as Medium.</item>
/// <item>The plan starts at <c>now</c> rounded up to <see cref="StartRounding"/> and ends at the working-day end.</item>
/// <item>Order of placement: tasks due by <c>dueBy</c> (overdue ones included) first, then the rest; inside each
/// group the ranker's order. Each task takes the first gap it fits in, so a short task can fill an early gap that a
/// higher-ranked long one didn't fit.</item>
/// <item>Overlapping and back-to-back meetings make one stretch of busy time; a meeting already under way holds
/// the plan back until it ends. All times are absolute instants, so a DST change inside the day needs no special case.</item>
/// </list>
/// A suggestion only: nothing here writes to a calendar or changes a task.
/// </summary>
public static class DayPlanner
{
    public const int QuickMinutes = 5;
    public const int MediumMinutes = 30;
    public const int LargeMinutes = 90;

    /// <summary>The first suggestion starts on the next multiple of this, not at 09:03.</summary>
    public static readonly TimeSpan StartRounding = TimeSpan.FromMinutes(5);

    public static TimeSpan LengthOf(Effort effort) => TimeSpan.FromMinutes(effort switch
    {
        Effort.Quick => QuickMinutes,
        Effort.Large => LargeMinutes,
        _ => MediumMinutes, // Medium, and Unknown: no estimate
    });

    /// <summary>The local time <paramref name="at"/> on the local day of <paramref name="now"/>. A time that doesn't
    /// exist that day (a DST gap) moves forward to the first one that does.</summary>
    public static DateTimeOffset LocalTime(DateTimeOffset now, TimeZoneInfo zone, TimeOnly at)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone).Date + at.ToTimeSpan();
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(30);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    /// <param name="now">The app clock's now.</param>
    /// <param name="dayEnd">When the working day ends; nothing is placed past it.</param>
    /// <param name="dueBy">A task due at or before this goes first (normally the end of the local day).</param>
    /// <param name="busy">Meetings; those over, empty, or starting after <paramref name="dayEnd"/> are ignored.</param>
    /// <param name="ranked">Active tasks, best first, as the ranker returns them.</param>
    /// <param name="preferredOrder">Optional user-chosen task ID order for today: listed tasks are placed in this order
    /// first, followed by any remaining tasks in the default order.</param>
    public static DayPlan Plan(DateTimeOffset now, DateTimeOffset dayEnd, DateTimeOffset dueBy,
        IEnumerable<BusyInterval> busy, IReadOnlyList<RankedTask> ranked,
        IReadOnlyList<Guid>? preferredOrder = null)
    {
        var from = RoundUp(now);
        var order = OrderTasks(ranked, dueBy, preferredOrder);
        if (now >= dayEnd) return new DayPlan(from, dayEnd, [], order) { DayIsOver = true };

        var meetings = busy.Where(b => b.End > b.Start && b.End > now && b.Start < dayEnd)
            .OrderBy(b => b.Start).ThenBy(b => b.End).ToList();
        var gaps = Gaps(from, dayEnd, meetings);

        var lines = meetings.Select(m => new PlanLine(m.Start, m.End, m, null)).ToList();
        var wontFit = new List<RankedTask>();
        foreach (var task in order)
        {
            var length = LengthOf(task.Item.Effort);
            var i = gaps.FindIndex(g => g.End - g.Start >= length);
            if (i < 0)
            {
                wontFit.Add(task);
                continue;
            }
            var start = gaps[i].Start;
            lines.Add(new PlanLine(start, start + length, null, task));
            gaps[i] = (start + length, gaps[i].End);
        }
        return new DayPlan(from, dayEnd, lines.OrderBy(l => l.Start).ThenBy(l => l.Meeting is null).ToList(), wontFit);
    }

    private static List<RankedTask> OrderTasks(IReadOnlyList<RankedTask> ranked, DateTimeOffset dueBy,
        IReadOnlyList<Guid>? preferredOrder)
    {
        var defaultOrder = ranked.Where(r => r.Item.DueAt is { } d && d <= dueBy)
            .Concat(ranked.Where(r => !(r.Item.DueAt is { } d && d <= dueBy))).ToList();
        if (preferredOrder is not { Count: > 0 }) return defaultOrder;
        var index = new Dictionary<Guid, int>(preferredOrder.Count);
        for (var i = 0; i < preferredOrder.Count; i++) index.TryAdd(preferredOrder[i], i);
        return defaultOrder
            .Select((task, pos) => (task, pref: index.TryGetValue(task.Item.Id, out var p) ? p : int.MaxValue, pos))
            .OrderBy(x => x.pref)
            .ThenBy(x => x.pos)
            .Select(x => x.task)
            .ToList();
    }

    /// <summary>The free stretches in [from, dayEnd) between the (possibly overlapping) meetings.</summary>
    private static List<(DateTimeOffset Start, DateTimeOffset End)> Gaps(
        DateTimeOffset from, DateTimeOffset dayEnd, List<BusyInterval> meetings)
    {
        var gaps = new List<(DateTimeOffset, DateTimeOffset)>();
        var cursor = from;
        foreach (var m in meetings) // by start: what is busy is covered once the cursor has passed it
        {
            if (m.Start > cursor) gaps.Add((cursor, m.Start < dayEnd ? m.Start : dayEnd));
            if (m.End > cursor) cursor = m.End;
            if (cursor >= dayEnd) return gaps;
        }
        if (cursor < dayEnd) gaps.Add((cursor, dayEnd));
        return gaps;
    }

    private static DateTimeOffset RoundUp(DateTimeOffset at)
    {
        var step = StartRounding.Ticks;
        var utc = at.UtcTicks;
        var rounded = (utc + step - 1) / step * step; // 5 minutes divides every UTC offset in use, so local marks agree
        return rounded == utc ? at : at.AddTicks(rounded - utc);
    }
}
