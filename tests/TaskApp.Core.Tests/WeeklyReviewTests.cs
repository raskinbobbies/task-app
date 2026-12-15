using TaskApp.Core;

namespace TaskApp.Core.Tests;

public class WeeklyReviewTests
{
    /// <summary>Sunday 14 Dec 2025, 10:00 UTC. The week is Monday 8 to Sunday 14 Dec.</summary>
    private static readonly DateTimeOffset Sun = new(2025, 12, 14, 10, 0, 0, TimeSpan.Zero);

    private static DateTimeOffset At(int month, int day, int hour = 12, int minute = 0, int second = 0) =>
        new(2025, month, day, hour, minute, second, TimeSpan.Zero);

    private static TaskItem Done(string summary, DateTimeOffset closed) =>
        Fx.Task(summary, state: TaskState.Done) with { ClosedAt = closed };

    private static WeeklyReview Build(IEnumerable<TaskItem> tasks, int weeksBack = 0, TimeProvider? clock = null,
        params Contact[] contacts) =>
        WeeklyReview.Build([.. tasks], contacts.ToDictionary(c => c.Id), weeksBack, clock ?? new FakeClock(Sun));

    private static Contact Person(string name, double? weight = null, bool owner = false, bool shared = false) => new()
    {
        Id = Guid.NewGuid(), DisplayName = name, Weight = weight, IsOwner = owner, Shared = shared,
        CreatedAt = Sun, UpdatedAt = Sun,
    };

    [Fact]
    public void Week_is_the_seven_local_days_ending_today_and_steps_back_by_weeks()
    {
        var week = ReviewWeek.Ending(new DateOnly(2025, 12, 14), 0);
        Assert.Equal((new DateOnly(2025, 12, 8), new DateOnly(2025, 12, 14)), (week.First, week.Last));
        var before = ReviewWeek.Ending(new DateOnly(2025, 12, 14), 2);
        Assert.Equal((new DateOnly(2025, 11, 24), new DateOnly(2025, 11, 30)), (before.First, before.Last));
    }

    [Fact]
    public void Done_covers_the_week_newest_first_with_the_edges_exact()
    {
        var review = Build([
            Done("Sunday night, last week", At(12, 7, 23, 59, 59)),
            Done("Monday at midnight", At(12, 8, 0, 0, 0)),
            Done("Wednesday", At(12, 10)),
            Done("Today", At(12, 14, 9)),
            Fx.Task("Still open"),
            Fx.Task("Dropped", state: TaskState.Dropped) with { ClosedAt = At(12, 10) },
        ]);

        Assert.Equal(["Today", "Wednesday", "Monday at midnight"], review.Done.Select(t => t.Summary));
        var last = Build([Done("Sunday night, last week", At(12, 7, 23, 59, 59)), Done("Monday", At(12, 8, 0))], weeksBack: 1);
        Assert.Equal(["Sunday night, last week"], last.Done.Select(t => t.Summary));
    }

    [Fact]
    public void Days_are_the_local_days_not_utc_days()
    {
        // UTC+10: 14:30 UTC on Sunday 7 Dec is 00:30 on Monday 8 Dec there.
        var clock = new FakeClock(Sun, TimeSpan.FromHours(10));
        var review = Build([Done("Early Monday, local", At(12, 7, 14, 30)), Done("Late Sunday, local", At(12, 7, 13, 30))],
            clock: clock);
        Assert.Equal(["Early Monday, local"], review.Done.Select(t => t.Summary));
    }

    [Fact]
    public void A_daylight_saving_change_does_not_move_a_task_to_another_day()
    {
        var london = London();
        // Clocks went back at 02:00 on Sunday 26 Oct 2025 (a 25-hour day). Today is Sunday 2 Nov: the week is 27 Oct to 2 Nov.
        var clock = new FakeClock(new DateTimeOffset(2025, 11, 2, 10, 0, 0, TimeSpan.Zero), london);
        var review = Build([
            Done("Sunday 23:59:59, week before", new DateTimeOffset(2025, 10, 26, 23, 59, 59, TimeSpan.Zero)),
            Done("Monday 00:00", new DateTimeOffset(2025, 10, 27, 0, 0, 0, TimeSpan.Zero)),
        ], clock: clock);
        Assert.Equal(["Monday 00:00"], review.Done.Select(t => t.Summary));

        // A week that holds the change: Thursday 23 Oct to Wednesday 29 Oct. 23 Oct 00:00 BST is 22 Oct 23:00 UTC.
        var across = new FakeClock(new DateTimeOffset(2025, 10, 29, 10, 0, 0, TimeSpan.Zero), london);
        var spanning = Build([
            Done("Just before the week", new DateTimeOffset(2025, 10, 22, 22, 59, 59, TimeSpan.Zero)),
            Done("First minute of the week", new DateTimeOffset(2025, 10, 22, 23, 0, 0, TimeSpan.Zero)),
            Done("After the clocks went back", new DateTimeOffset(2025, 10, 26, 1, 30, 0, TimeSpan.Zero)),
        ], clock: across);
        Assert.Equal(["After the clocks went back", "First minute of the week"], spanning.Done.Select(t => t.Summary));
    }

    private static TimeZoneInfo London()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Europe/London"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("GMT Standard Time"); }
    }

    [Fact]
    public void Slipped_holds_open_tasks_whose_due_time_passed_in_the_week()
    {
        var review = Build([
            Fx.Task("Due Tuesday", due: At(12, 9)),
            Fx.Task("Due Monday, snoozed", due: At(12, 8), state: TaskState.Snoozed),
            Fx.Task("Due later today", due: At(12, 14, 17)),
            Fx.Task("Due last week", due: At(12, 7, 23, 59, 59)),
            Fx.Task("Due Wednesday but done", due: At(12, 10), state: TaskState.Done) with { ClosedAt = At(12, 11) },
            Fx.Task("Due Wednesday but dropped", due: At(12, 10), state: TaskState.Dropped),
            Fx.Task("No due date"),
        ]);

        Assert.Equal(["Due Monday, snoozed", "Due Tuesday"], review.Slipped.Select(s => s.Task.Summary));
        Assert.All(review.Slipped, s => Assert.True(s.DueMissed));
    }

    [Fact]
    public void A_task_due_in_an_earlier_week_shows_in_that_week()
    {
        var late = Fx.Task("Due the Tuesday before", due: At(12, 2));
        Assert.Empty(Build([late]).Slipped);
        Assert.Equal(["Due the Tuesday before"], Build([late], weeksBack: 1).Slipped.Select(s => s.Task.Summary));
    }

    [Fact]
    public void Slipped_also_holds_tasks_snoozed_three_times_and_touched_in_the_week()
    {
        var review = Build([
            Fx.Task("Snoozed 3 times", touched: At(12, 11)) with { OwnerSnoozes = 3, State = TaskState.Snoozed },
            Fx.Task("Snoozed 5 times", touched: At(12, 9)) with { OwnerSnoozes = 5 },
            Fx.Task("Snoozed twice", touched: At(12, 11)) with { OwnerSnoozes = 2 },
            Fx.Task("Snoozed 4 times, not touched this week", touched: At(12, 3)) with { OwnerSnoozes = 4 },
            Fx.Task("Snoozed 6 times, done", touched: At(12, 11), state: TaskState.Done) with { OwnerSnoozes = 6, ClosedAt = At(12, 11) },
        ]);

        Assert.Equal(["Snoozed 5 times", "Snoozed 3 times"], review.Slipped.Select(s => s.Task.Summary));
        Assert.All(review.Slipped, s => { Assert.False(s.DueMissed); Assert.True(s.OftenSnoozed); });
    }

    [Fact]
    public void A_task_that_is_both_overdue_and_snoozed_often_is_listed_once_overdue_first()
    {
        var review = Build([
            Fx.Task("Snoozed a lot", touched: At(12, 11)) with { OwnerSnoozes = 7 },
            Fx.Task("Both", due: At(12, 12), touched: At(12, 13)) with { OwnerSnoozes = 3 },
            Fx.Task("Only overdue", due: At(12, 9)),
        ]);

        Assert.Equal(["Only overdue", "Both", "Snoozed a lot"], review.Slipped.Select(s => s.Task.Summary));
        var both = review.Slipped.Single(s => s.Task.Summary == "Both");
        Assert.True(both.DueMissed && both.OftenSnoozed);
    }

    [Fact]
    public void Owed_lists_the_most_open_asks_first_and_leaves_out_the_owner_shared_addresses_and_no_contact()
    {
        var sam = Person("Sam Rivers");
        var jonas = Person("Jonas Berg");
        var priya = Person("Priya Nair", weight: 2);
        var me = Person("Alex Rivera", owner: true);
        var inbox = Person("Team Inbox", shared: true);
        TaskItem For(Contact c, int daysAgo = 1, TaskState state = TaskState.Active) =>
            Fx.Task(asked: Sun.AddDays(-daysAgo), state: state) with { ContactId = c.Id };
        var review = Build([
            For(sam, 5), For(sam, 2), For(sam, 1),
            For(jonas, 9), For(jonas, 3),
            For(priya, 4), For(priya, 6),
            For(me, 20), For(me, 21), For(me, 22), For(me, 23),
            For(inbox, 30), For(inbox, 31), For(inbox, 32), For(inbox, 33),
            For(sam, 40, TaskState.Done), For(jonas, 40, TaskState.Snoozed), For(jonas, 40, TaskState.New),
            Fx.Task("No contact", asked: Sun.AddDays(-50)),
        ], contacts: [sam, jonas, priya, me, inbox]);

        Assert.Equal([sam.Id, priya.Id, jonas.Id], review.Owed.Select(o => o.ContactId));
        Assert.Equal([3, 2, 2], review.Owed.Select(o => o.Open));
        Assert.Equal([5, 6, 9], review.Owed.Select(o => o.OldestDays)); // priya (x2) ties jonas on count and wins on weight
    }

    [Fact]
    public void Owed_breaks_a_tie_on_the_older_ask_and_shows_at_most_five()
    {
        var people = Enumerable.Range(1, 7).Select(i => Person($"Contact {i}")).ToArray();
        var tasks = people.Select((p, i) => Fx.Task(asked: Sun.AddDays(-(i + 1))) with { ContactId = p.Id }).ToList();

        var review = Build(tasks, contacts: people);

        Assert.Equal(5, review.Owed.Count);
        Assert.Equal(people.Reverse().Take(5).Select(p => p.Id), review.Owed.Select(o => o.ContactId));
    }

    [Fact]
    public void Owed_age_counts_local_calendar_days_and_is_only_for_this_week()
    {
        var sam = Person("Sam Rivers");
        var asked = new DateTimeOffset(2025, 12, 13, 23, 59, 0, TimeSpan.Zero); // Saturday night: "yesterday" on Sunday morning
        var task = Fx.Task(asked: asked) with { ContactId = sam.Id };

        Assert.Equal(1, Build([task], contacts: [sam]).Owed.Single().OldestDays);
        Assert.Empty(Build([task], weeksBack: 1, contacts: [sam]).Owed);
    }

    [Fact]
    public void Stepping_back_stops_at_the_week_of_the_oldest_task()
    {
        // Sunday 14 Dec: the oldest ask is on Thursday 20 Nov, 24 days back, in the week 3 steps back (22 to 28 days).
        var old = Fx.Task("Asked long ago", asked: At(11, 20));
        Assert.Equal(3, Build([old, Fx.Task("Recent")]).MaxWeeksBack);
        Assert.Equal(0, Build([]).MaxWeeksBack);
        Assert.Equal(0, Build([Fx.Task("Recent", asked: At(12, 9))]).MaxWeeksBack);
        // An open task due before it was asked counts as the oldest.
        Assert.Equal(1, Build([Fx.Task("Due before the ask", asked: At(12, 9), due: At(12, 5))]).MaxWeeksBack);
        // A stored oldest time wins over the tasks given.
        var week = WeeklyReview.Build([], new Dictionary<Guid, Contact>(), 0, new FakeClock(Sun), At(10, 1));
        Assert.Equal(10, week.MaxWeeksBack);
    }

    [Fact]
    public void Empty_store_gives_an_empty_review()
    {
        var review = Build([]);
        Assert.Empty(review.Done);
        Assert.Empty(review.Slipped);
        Assert.Empty(review.Owed);
    }
}

public class TaskServiceReviewTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am);
    private readonly TaskService _service;

    public TaskServiceReviewTests() =>
        _service = new TaskService(_store, new CoreOptions { OwnerName = "Alex Rivera", OwnerAddresses = ["alex@example.test"] }, _clock);

    private TaskItem Ask(string from, string address, string summary)
    {
        var msg = new SourceMessage($"m-{Guid.NewGuid():N}", SourceKind.Email, from, address, ["alex@example.test"], [],
            summary, "Could you do this?", Fx.Wed10am.AddDays(-2), null);
        var result = _service.Ingest(msg, Fx.Ask(msg, summary));
        return _service.Keep(result.Task!.Id);
    }

    [Fact]
    public void Review_reads_stored_tasks_and_contacts()
    {
        var sam = Ask("Sam Rivers", "sam@example.test", "Send the deck");
        Ask("Sam Rivers", "sam@example.test", "Book the room");
        Ask("Jonas Berg", "jonas@example.test", "Approve the plan");
        var finished = Ask("Jonas Berg", "jonas@example.test", "Sign the form");
        _service.Done(finished.Id);

        var review = _service.Review();

        Assert.Equal(["Sign the form"], review.Done.Select(t => t.Summary));
        Assert.Equal([2, 1], review.Owed.Select(o => o.Open));
        Assert.Equal(sam.ContactId, review.Owed[0].ContactId);
        Assert.Equal(2, review.Owed[0].OldestDays);
    }

    [Fact]
    public void Review_wakes_snoozes_that_have_run_out_so_they_count_as_owed()
    {
        var task = Ask("Sam Rivers", "sam@example.test", "Send the deck");
        _service.Snooze(task.Id, Fx.Wed10am.AddHours(2));
        Assert.Empty(_service.Review().Owed);

        _clock.Advance(TimeSpan.FromHours(3));

        Assert.Single(_service.Review().Owed);
    }

    public void Dispose() => _store.Dispose();
}

public class TaskStoreReviewQueryTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();

    [Fact]
    public void Closed_between_reads_only_done_tasks_in_range_newest_first_even_among_10000()
    {
        var start = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        _store.Atomic(() =>
        {
            for (var i = 0; i < 10_000; i++)
                _store.Save(Fx.Task($"Done {i}", state: TaskState.Done, asked: start) with { ClosedAt = start.AddMinutes(i * 50) });
            return 0;
        });
        _store.Save(Fx.Task("Open", asked: start));
        _store.Save(Fx.Task("Dropped", state: TaskState.Dropped, asked: start) with { ClosedAt = start.AddDays(2) });
        var from = start.AddDays(2);
        var to = start.AddDays(3);

        var rows = _store.ClosedBetween(from, to);

        Assert.Equal(29, rows.Count); // one done task every 50 minutes in a 24-hour range (the dropped one is left out)
        Assert.All(rows, t => Assert.True(t.State == TaskState.Done && t.ClosedAt >= from && t.ClosedAt < to));
        Assert.Equal(rows.OrderByDescending(t => t.ClosedAt).Select(t => t.Id), rows.Select(t => t.Id));
    }

    [Fact]
    public void The_review_of_a_service_with_10000_closed_tasks_has_just_that_weeks()
    {
        var clock = new FakeClock(new DateTimeOffset(2025, 12, 14, 10, 0, 0, TimeSpan.Zero));
        var service = new TaskService(_store, new CoreOptions(), clock);
        var oldest = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
        _store.Atomic(() =>
        {
            for (var i = 0; i < 10_000; i++)
                _store.Save(Fx.Task($"Done {i}", state: TaskState.Done, asked: oldest) with { ClosedAt = oldest.AddMinutes(i * 30) });
            return 0;
        });

        var review = service.Review(0);

        // One done task every 30 minutes from 1 Jun to 26 Dec: the week holds about 300 of the 10,000, and a task
        // closed after "now" (which can't happen in a real store) is still only read if its day is in the range.
        Assert.All(review.Done, t => Assert.InRange(t.ClosedAt!.Value, new DateTimeOffset(2025, 12, 8, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2025, 12, 15, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal(review.Done.Count, _store.ClosedBetween(new DateTimeOffset(2025, 12, 8, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2025, 12, 15, 0, 0, 0, TimeSpan.Zero)).Count);
        Assert.InRange(review.Done.Count, 250, 7 * 48 + 1);
        Assert.Equal((new DateTime(2025, 12, 14) - new DateTime(2025, 6, 1)).Days / 7, review.MaxWeeksBack);
    }

    [Fact]
    public void Oldest_task_time_is_the_earliest_ask_close_or_open_due_time()
    {
        Assert.Null(_store.OldestTaskTime());
        var asked = new DateTimeOffset(2025, 12, 9, 9, 0, 0, TimeSpan.Zero);
        _store.Save(Fx.Task("Asked", asked: asked));
        Assert.Equal(asked, _store.OldestTaskTime());
        _store.Save(Fx.Task("Due earlier than asked", asked: asked, due: asked.AddDays(-4)));
        Assert.Equal(asked.AddDays(-4), _store.OldestTaskTime());
        // A done task's due time doesn't count: it is not slipping.
        _store.Save(Fx.Task("Done", asked: asked, due: asked.AddDays(-30), state: TaskState.Done) with { ClosedAt = asked });
        Assert.Equal(asked.AddDays(-4), _store.OldestTaskTime());
    }

    public void Dispose() => _store.Dispose();
}
