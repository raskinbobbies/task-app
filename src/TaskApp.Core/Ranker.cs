using System.Globalization;

namespace TaskApp.Core;

/// <summary>A task with its score and the one-line reason for it.</summary>
public sealed record RankedTask(TaskItem Item, double Score, string Explanation, bool Nudge, string? NudgeText);

/// <summary>
/// Deterministic, explainable ranking. The formula is described in <c>docs/CORE.md</c>; keep the two in step.
/// </summary>
/// <param name="contactFor">The contact behind a task's <see cref="TaskItem.ContactId"/>; null: no task has one.</param>
public sealed class Ranker(CoreOptions options, TimeProvider clock, Func<Guid, Contact?>? contactFor = null)
{
    public const double BaseScore = 10;
    public const double PointsPerWaitingDay = 3;
    public const int MaxWaitingDaysCounted = 10;
    public const double NudgeBonus = 15;

    /// <summary>A task waiting on someone counts this much of its score.</summary>
    public const double WaitingFactor = 0.5;

    /// <summary>A waiting task (F7) that came back this many times unanswered stops taking Now slots.</summary>
    public const int MaxNowChases = 3;

    /// <summary>At most this many waiting tasks across the Now card and the next two.</summary>
    public const int MaxWaitingInNow = 1;

    /// <summary>Highest score first; ties go to the older ask, then to the id so order is stable.</summary>
    public IReadOnlyList<RankedTask> Rank(IEnumerable<TaskItem> tasks, bool energyLow = false) =>
        tasks.Select(t => Score(t, energyLow))
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.Item.AskedAt)
            .ThenBy(r => r.Item.Id)
            .ToList();

    public RankedTask Score(TaskItem task, bool energyLow = false)
    {
        if (task.Direction == TaskDirection.Waiting) return ScoreWaiting(task);
        var now = clock.GetUtcNow();
        var parts = new List<string>();

        var duePoints = 0.0;
        if (task.DueAt is { } due)
        {
            var days = CalendarDays(now, due);
            duePoints = DuePoints(days);
            parts.Add(days switch
            {
                < 0 => $"Overdue {Plural(-days, "day")}",
                0 => "Due today",
                1 => "Due tomorrow",
                _ => $"Due in {days} days",
            });
        }

        var contact = task.ContactId is { } id ? contactFor?.Invoke(id) : null;
        var weight = contact?.Weight ?? 1;
        // A shared contact's name is whoever its address was first seen as, so name this message's requester.
        var from = contact is { Shared: false } ? contact.DisplayName : task.Requester;
        if (!string.IsNullOrWhiteSpace(from))
            parts.Add(weight == 1
                ? $"from {from}"
                : $"from {from} (×{weight.ToString("0.##", CultureInfo.InvariantCulture)})");

        var waiting = Math.Max(0, CalendarDays(task.AskedAt, now));
        parts.Add(waiting == 0 ? "asked today" : $"waiting {Plural(waiting, "day")}");
        var agePoints = Math.Min(waiting, MaxWaitingDaysCounted) * PointsPerWaitingDay;

        var waitingOn = task.Progress == TaskProgress.Waiting;
        if (waitingOn) parts.Add("waiting on someone");

        // The offer to close on a reply (docs/SENT-ITEMS.md): named, never scored.
        if (options.OfferDoneOnReply && task.ReplyOffered && task.RepliedAt is { } replied)
            parts.Add(Math.Max(0, CalendarDays(replied, now)) switch
            {
                0 => "you replied today",
                1 => "you replied yesterday",
                var days => $"you replied {days} days ago",
            });

        var nudge = IsNudge(task, now);
        string? nudgeText = null;
        if (task.FlaggedSinceTouched && nudge)
        {
            nudgeText = "Flagged again";
        }
        else if (nudge)
        {
            // A chaser or new ask after Done reads "asked again", dated from that ask; otherwise from the first ask.
            var askedAgain = task.AskedAgain;
            var days = askedAgain ? Math.Max(0, CalendarDays(task.AskedAgainAt!.Value, now)) : waiting;
            var when = (days == 0 ? "today" : $"{Plural(days, "day")} ago");
            var verb = askedAgain ? "asked again" : "asked";
            nudgeText = string.IsNullOrWhiteSpace(from)
                ? $"{char.ToUpperInvariant(verb[0])}{verb[1..]} {when}"
                : $"{from} {verb} {when}";
        }

        var effortFactor = EffortFactor(task.Effort, energyLow);
        if (energyLow && task.Effort == Effort.Quick) parts.Add("quick win");

        var score = (BaseScore + duePoints + agePoints + (nudge ? NudgeBonus : 0)) * weight * effortFactor * (waitingOn ? WaitingFactor : 1);
        return new RankedTask(task, score, string.Join(" · ", parts), nudge, nudgeText);
    }

    public static double EffortFactor(Effort effort, bool energyLow) => (effort, energyLow) switch
    {
        (Effort.Quick, false) => 1.1,
        (Effort.Large, false) => 0.9,
        (_, false) => 1.0,
        (Effort.Quick, true) => 2.0,
        (Effort.Medium, true) => 1.0,
        (Effort.Large, true) => 0.5,
        (_, true) => 0.8,
    };

    /// <summary>
    /// Active and either chased or flagged again since the owner last acted, or untouched for at least
    /// <see cref="CoreOptions.NudgeAfterDays"/> days (not while it waits on someone).
    /// </summary>
    public bool IsNudge(TaskItem task, DateTimeOffset now) =>
        task.Direction == TaskDirection.Waiting ? TakesNowSlot(task, now) :
        task.State == TaskState.Active &&
        (task.AskedAgain || task.FlaggedSinceTouched ||
         (options.NudgeAfterDays > 0 && task.Progress != TaskProgress.Waiting && CalendarDays(task.OwnerHasActed ? task.LastTouchedAt : task.CreatedAt, now) >= options.NudgeAfterDays));

    /// <summary>
    /// A waiting task whose chase has come: active, not answered (<see cref="Answered"/>), and its local
    /// <see cref="TaskItem.ChaseAt"/> day is today or past. An answered task waits for the owner's Done instead.
    /// </summary>
    public bool ChaseDue(TaskItem task, DateTimeOffset now) =>
        task.Direction == TaskDirection.Waiting && task.State == TaskState.Active && !Answered(task) &&
        task.ChaseAt is { } chase && CalendarDays(chase, now) >= 0;

    /// <summary>
    /// The person's reply is news, as <see cref="TaskItem.ReplyOffered"/> counts the owner's: it came after the owner's
    /// last action on the task (a task the owner never acted on counts as untouched, whenever the reply came). Still
    /// waiting, Not yet or any other action on a reply makes it old, so the chase comes back; a newer reply is news again.
    /// </summary>
    public static bool Answered(TaskItem task) =>
        task.AnsweredAt is { } answered && (!task.OwnerHasActed || answered > task.LastTouchedAt);

    /// <summary>A due chase that may take a Now slot: fewer than <see cref="MaxNowChases"/> unanswered comebacks so far.</summary>
    public bool TakesNowSlot(TaskItem task, DateTimeOffset now) => task.Chases < MaxNowChases && ChaseDue(task, now);

    /// <summary>
    /// A waiting task (docs/SENT-ITEMS.md, F7 "Ranking"): scored only while it may take a Now slot, as
    /// <c>10 + 3 × days past chase_at (capped at 10) + due points</c>; otherwise 0. Contact weight, effort and age don't
    /// apply. The explanation is "Waiting on Sam · asked 4 days ago · due Friday" (or "No reply in 9 days" once the
    /// comebacks are used up); the nudge line, while a chase is due, is "No reply from Sam · asked 3 days ago".
    /// </summary>
    private RankedTask ScoreWaiting(TaskItem task)
    {
        var now = clock.GetUtcNow();
        var competes = TakesNowSlot(task, now);
        var contact = task.ContactId is { } id ? contactFor?.Invoke(id) : null;
        var who = contact is { Shared: false } ? contact.DisplayName : task.Requester;
        who = who?.StartsWith("To: ", StringComparison.Ordinal) == true ? who[4..] : who;
        who = string.IsNullOrWhiteSpace(who) ? null : who.Trim();

        var asked = Math.Max(0, CalendarDays(task.AskedAt, now));
        var parts = new List<string> { who is null ? "Waiting on someone" : $"Waiting on {who}" };
        parts.Add(task.Chases >= MaxNowChases ? $"No reply in {Plural(asked, "day")}"
            : asked == 0 ? "asked today" : $"asked {Plural(asked, "day")} ago");

        var duePoints = 0.0;
        if (task.DueAt is { } due)
        {
            var days = CalendarDays(now, due);
            duePoints = DuePoints(days);
            parts.Add(days switch
            {
                < 0 => $"overdue {Plural(-days, "day")}",
                0 => "due today",
                1 => "due tomorrow",
                <= 6 => $"due {TimeZoneInfo.ConvertTime(due, clock.LocalTimeZone).ToString("dddd", CultureInfo.InvariantCulture)}",
                _ => $"due {TimeZoneInfo.ConvertTime(due, clock.LocalTimeZone).ToString("d MMM", CultureInfo.InvariantCulture)}",
            });
        }

        var past = competes ? Math.Min(Math.Max(0, CalendarDays(task.ChaseAt!.Value, now)), MaxWaitingDaysCounted) : 0;
        var score = competes ? BaseScore + past * PointsPerWaitingDay + duePoints : 0;
        var nudgeText = competes
            ? (who is null ? "No reply" : $"No reply from {who}") + $" · asked {(asked == 0 ? "today" : $"{Plural(asked, "day")} ago")}"
            : null;
        return new RankedTask(task, score, string.Join(" · ", parts), competes, nudgeText);
    }

    private static double DuePoints(int days) => days switch
    {
        < 0 => 60.0,
        0 => 50.0,
        1 => 40.0,
        <= 3 => 25.0,
        <= 7 => 10.0,
        _ => 0.0,
    };

    /// <summary>Whole local calendar days from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public int CalendarDays(DateTimeOffset from, DateTimeOffset to)
    {
        var tz = clock.LocalTimeZone;
        return (TimeZoneInfo.ConvertTime(to, tz).Date - TimeZoneInfo.ConvertTime(from, tz).Date).Days;
    }

    private static string Plural(int n, string unit) => n == 1 ? $"1 {unit}" : $"{n} {unit}s";
}
