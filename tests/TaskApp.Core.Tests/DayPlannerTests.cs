using TaskApp.Core;

namespace TaskApp.Core.Tests;

public class DayPlannerTests
{
    // Wednesday 10 Dec 2025, UTC+1, as in the other tests. The working day ends at 17:30.
    private static readonly TimeSpan Off = TimeSpan.FromHours(1);
    private static DateTimeOffset At(int h, int m = 0) => new(2025, 12, 10, h, m, 0, Off);
    private static readonly DateTimeOffset DayEnd = At(17, 30);
    private static readonly DateTimeOffset EndOfLocalDay = new(2025, 12, 10, 23, 59, 59, Off);

    private static BusyInterval Meet(string title, int h1, int m1, int h2, int m2) => new(title, At(h1, m1), At(h2, m2));

    private static RankedTask Rank(string summary, Effort effort, DateTimeOffset? due = null) =>
        new(Fx.Task(summary, effort: effort, due: due), 50, "Due today · from Sam Rivers", false, null);

    private static DayPlan Plan(DateTimeOffset now, IEnumerable<BusyInterval> busy, params RankedTask[] ranked) =>
        DayPlanner.Plan(now, DayEnd, EndOfLocalDay, busy, ranked);

    private static string Shape(DayPlan plan) => string.Join("; ", plan.Lines.Select(l =>
        $"{l.Start:HH:mm}-{l.End:HH:mm} {(l.Meeting?.Title ?? l.Task!.Item.Summary)}"));

    [Fact]
    public void Effort_lengths_are_the_named_constants()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), DayPlanner.LengthOf(Effort.Quick));
        Assert.Equal(TimeSpan.FromMinutes(30), DayPlanner.LengthOf(Effort.Medium));
        Assert.Equal(TimeSpan.FromMinutes(90), DayPlanner.LengthOf(Effort.Large));
        Assert.Equal(TimeSpan.FromMinutes(30), DayPlanner.LengthOf(Effort.Unknown));
    }

    [Fact]
    public void No_meetings_places_tasks_back_to_back_in_rank_order()
    {
        var plan = Plan(At(9), [], Rank("A", Effort.Medium), Rank("B", Effort.Quick), Rank("C", Effort.Large));

        Assert.Equal("09:00-09:30 A; 09:30-09:35 B; 09:35-11:05 C", Shape(plan));
        Assert.Empty(plan.WontFit);
        Assert.False(plan.DayIsOver);
    }

    [Fact]
    public void No_tasks_lists_only_the_meetings()
    {
        var plan = Plan(At(9), [Meet("Standup", 10, 0, 10, 15)]);

        Assert.Equal("10:00-10:15 Standup", Shape(plan));
        Assert.Empty(plan.WontFit);
    }

    [Fact]
    public void Nothing_at_all_is_an_empty_plan()
    {
        var plan = Plan(At(9), []);
        Assert.Empty(plan.Lines);
        Assert.Empty(plan.WontFit);
    }

    [Fact]
    public void First_suggestion_starts_on_the_next_five_minutes()
    {
        var plan = Plan(new DateTimeOffset(2025, 12, 10, 9, 3, 20, Off), [], Rank("A", Effort.Quick));
        Assert.Equal("09:05-09:10 A", Shape(plan));
        Assert.Equal(At(9, 5), plan.From);
        Assert.Equal("09:05-09:10 A", Shape(Plan(At(9, 5), [], Rank("A", Effort.Quick)))); // already on a mark: unchanged
    }

    [Fact]
    public void A_task_goes_in_the_first_gap_it_fits_and_a_short_one_can_backfill()
    {
        // 09:00-09:20 is too small for Medium, so Medium waits for 10:00; the Quick behind it takes the early gap.
        var plan = Plan(At(9), [Meet("Review", 9, 20, 10, 0)],
            Rank("Medium first", Effort.Medium), Rank("Quick second", Effort.Quick));

        Assert.Equal("09:00-09:05 Quick second; 09:20-10:00 Review; 10:00-10:30 Medium first", Shape(plan));
    }

    [Fact]
    public void Gap_can_be_used_exactly_to_its_end()
    {
        var plan = Plan(At(9), [Meet("Sync", 9, 30, 10, 0)], Rank("A", Effort.Medium), Rank("B", Effort.Quick));

        Assert.Equal("09:00-09:30 A; 09:30-10:00 Sync; 10:00-10:05 B", Shape(plan));
    }

    [Fact]
    public void Gap_shorter_than_quick_is_left_empty()
    {
        var plan = Plan(At(9), [Meet("One", 9, 0, 9, 58), Meet("Two", 10, 1, 17, 30)], Rank("A", Effort.Quick));

        Assert.DoesNotContain(plan.Lines, l => l.Task is not null);
        Assert.Single(plan.WontFit);
    }

    [Fact]
    public void Back_to_back_meetings_leave_no_gap_between_them()
    {
        var plan = Plan(At(9), [Meet("One", 9, 0, 10, 0), Meet("Two", 10, 0, 11, 0)], Rank("A", Effort.Quick));

        Assert.Equal("09:00-10:00 One; 10:00-11:00 Two; 11:00-11:05 A", Shape(plan));
    }

    [Fact]
    public void Overlapping_meetings_are_one_busy_stretch_and_both_are_listed()
    {
        var plan = Plan(At(9), [Meet("Long", 10, 0, 12, 0), Meet("Inside", 10, 30, 11, 0), Meet("Spill", 11, 30, 12, 30)],
            Rank("A", Effort.Medium));

        // A fits before 10:00, so nothing hides in the overlap; both inner meetings still show.
        Assert.Equal("09:00-09:30 A; 10:00-12:00 Long; 10:30-11:00 Inside; 11:30-12:30 Spill", Shape(plan));
        // A second Medium finds the next free time only after 12:30.
        var second = Plan(At(10), [Meet("Long", 10, 0, 12, 0), Meet("Spill", 11, 30, 12, 30)], Rank("B", Effort.Medium));
        Assert.Equal("10:00-12:00 Long; 11:30-12:30 Spill; 12:30-13:00 B", Shape(second));
    }

    [Fact]
    public void Unordered_meetings_give_the_same_plan()
    {
        var meetings = new[] { Meet("Late", 14, 0, 15, 0), Meet("Early", 9, 30, 10, 0) };
        Assert.Equal(Shape(Plan(At(9), meetings, Rank("A", Effort.Medium))),
            Shape(Plan(At(9), meetings.Reverse(), Rank("A", Effort.Medium))));
    }

    [Fact]
    public void Meeting_in_progress_holds_the_plan_back_until_it_ends()
    {
        var plan = Plan(At(10, 20), [Meet("Workshop", 10, 0, 11, 0)], Rank("A", Effort.Quick));

        Assert.Equal("10:00-11:00 Workshop; 11:00-11:05 A", Shape(plan));
    }

    [Fact]
    public void Meetings_already_over_are_not_listed()
    {
        var plan = Plan(At(10, 20), [Meet("Done", 9, 0, 10, 0), Meet("Just over", 10, 0, 10, 20)], Rank("A", Effort.Quick));

        Assert.Equal("10:20-10:25 A", Shape(plan));
    }

    [Fact]
    public void Meeting_running_past_the_end_of_day_cuts_the_day_short()
    {
        var plan = Plan(At(16), [Meet("Late call", 17, 0, 19, 0)], Rank("A", Effort.Large), Rank("B", Effort.Medium));

        // Large (90 min) doesn't fit in the hour before; Medium does.
        Assert.Equal("16:00-16:30 B; 17:00-19:00 Late call", Shape(plan));
        Assert.Equal(["A"], plan.WontFit.Select(r => r.Item.Summary));
    }

    [Fact]
    public void A_task_never_runs_past_the_end_of_the_working_day()
    {
        var plan = Plan(At(17, 0), [], Rank("A", Effort.Medium), Rank("B", Effort.Quick));

        // 30 min needs until 17:30 exactly; it fits. The Quick then has no room left.
        Assert.Equal("17:00-17:30 A", Shape(plan));
        Assert.Equal(["B"], plan.WontFit.Select(r => r.Item.Summary));
    }

    [Fact]
    public void Meeting_after_the_end_of_day_is_ignored()
    {
        var plan = Plan(At(9), [Meet("Evening", 18, 0, 19, 0)], Rank("A", Effort.Quick));

        Assert.Equal("09:00-09:05 A", Shape(plan));
    }

    [Fact]
    public void After_the_end_of_day_nothing_fits_and_the_day_is_over()
    {
        var plan = Plan(At(17, 30), [Meet("Late", 17, 45, 18, 0)], Rank("A", Effort.Quick), Rank("B", Effort.Medium));

        Assert.True(plan.DayIsOver);
        Assert.Empty(plan.Lines);
        Assert.Equal(["A", "B"], plan.WontFit.Select(r => r.Item.Summary));
    }

    [Fact]
    public void Rounding_up_past_the_end_leaves_no_room()
    {
        var plan = Plan(new DateTimeOffset(2025, 12, 10, 17, 28, 0, Off), [], Rank("A", Effort.Quick));

        Assert.False(plan.DayIsOver);
        Assert.Equal(["A"], plan.WontFit.Select(r => r.Item.Summary));
    }

    [Fact]
    public void Tasks_due_today_go_first_even_when_ranked_lower_and_overdue_counts_as_due()
    {
        var plan = Plan(At(9), [Meet("Block", 9, 40, 17, 30)],
            Rank("Not due", Effort.Medium),
            Rank("Due tonight", Effort.Medium, due: new DateTimeOffset(2025, 12, 10, 23, 59, 59, Off)),
            Rank("Overdue", Effort.Quick, due: At(8)),
            Rank("Due tomorrow", Effort.Medium, due: At(9).AddDays(1)));

        // Overdue (due earlier) and Due tonight come before the two undated/later ones, each group in rank order.
        Assert.Equal("09:00-09:30 Due tonight; 09:30-09:35 Overdue; 09:40-17:30 Block", Shape(plan));
        Assert.Equal(["Not due", "Due tomorrow"], plan.WontFit.Select(r => r.Item.Summary));
    }

    [Fact]
    public void Due_group_keeps_the_rankers_order_inside_it()
    {
        var plan = Plan(At(9), [],
            Rank("First", Effort.Quick, due: At(12)), Rank("Second", Effort.Quick, due: At(10)));

        Assert.Equal("09:00-09:05 First; 09:05-09:10 Second", Shape(plan));
    }

    [Fact]
    public void A_task_that_fits_nowhere_is_listed_as_wont_fit_and_does_not_block_smaller_ones()
    {
        var plan = Plan(At(15), [Meet("Review", 15, 45, 17, 30)], Rank("Big", Effort.Large), Rank("Small", Effort.Quick));

        Assert.Equal("15:00-15:05 Small; 15:45-17:30 Review", Shape(plan));
        Assert.Equal(["Big"], plan.WontFit.Select(r => r.Item.Summary));
    }

    [Fact]
    public void Placement_is_deterministic()
    {
        RankedTask[] tasks = [Rank("A", Effort.Medium), Rank("B", Effort.Quick), Rank("C", Effort.Large)];
        var meetings = new[] { Meet("M", 9, 45, 10, 15) };

        Assert.Equal(Shape(Plan(At(9), meetings, tasks)), Shape(Plan(At(9), meetings, tasks)));
    }

    // ---- DST ----

    /// <summary>A zone at UTC-5 that moves to UTC-4 at 02:00 on 8 March and back at 02:00 on 1 November.</summary>
    private static TimeZoneInfo DstZone()
    {
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 8),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1));
        return TimeZoneInfo.CreateCustomTimeZone("Test DST", TimeSpan.FromHours(-5), "Test DST", "Test DST", "Test DST DT", [rule]);
    }

    [Fact]
    public void Spring_forward_day_counts_real_time_not_wall_clock_time()
    {
        var zone = DstZone();
        var now = new DateTimeOffset(2026, 3, 8, 1, 0, 0, TimeSpan.FromHours(-5)); // 01:00 before the jump
        var dayEnd = DayPlanner.LocalTime(now, zone, new TimeOnly(4, 0));          // 04:00 after it: 2 real hours away
        Assert.Equal(TimeSpan.FromHours(-4), dayEnd.Offset);

        // 01:00 to 04:00 on the wall clock reads as 3 hours but is 2: one Large (90 min) fits, a second does not.
        var plan = DayPlanner.Plan(now, dayEnd, dayEnd, [], [Rank("Large", Effort.Large), Rank("Second large", Effort.Large)]);

        Assert.Equal(["Second large"], plan.WontFit.Select(r => r.Item.Summary));
        Assert.Equal(now, plan.Lines[0].Start);
        Assert.Equal(now.AddMinutes(90), plan.Lines[0].End);
    }

    [Fact]
    public void Fall_back_day_has_the_extra_hour()
    {
        var zone = DstZone();
        var now = new DateTimeOffset(2026, 11, 1, 0, 30, 0, TimeSpan.FromHours(-4)); // 00:30 daylight time
        var dayEnd = DayPlanner.LocalTime(now, zone, new TimeOnly(3, 0));            // 03:00 standard time: 3.5 real hours away
        Assert.Equal(TimeSpan.FromHours(-5), dayEnd.Offset);
        Assert.Equal(TimeSpan.FromMinutes(210), dayEnd - now);

        var plan = DayPlanner.Plan(now, dayEnd, dayEnd, [],
            [Rank("L1", Effort.Large), Rank("L2", Effort.Large), Rank("Q", Effort.Quick)]);

        Assert.Equal(["L1", "L2", "Q"], plan.Lines.Select(l => l.Task!.Item.Summary)); // 90 + 90 + 5 ≤ 210
    }

    [Fact]
    public void Meeting_across_the_spring_jump_blocks_its_real_length()
    {
        var jump = new DateTimeOffset(2026, 3, 8, 1, 30, 0, TimeSpan.FromHours(-5));
        var meeting = new BusyInterval("Overnight deploy", jump, new DateTimeOffset(2026, 3, 8, 3, 30, 0, TimeSpan.FromHours(-4)));
        // 01:30 EST to 03:30 EDT is 1 hour of real time, so it ends 30 minutes after 03:00 EDT.
        Assert.Equal(TimeSpan.FromHours(1), meeting.End - meeting.Start);
        var now = new DateTimeOffset(2026, 3, 8, 1, 0, 0, TimeSpan.FromHours(-5));
        var dayEnd = new DateTimeOffset(2026, 3, 8, 17, 30, 0, TimeSpan.FromHours(-4));

        var plan = DayPlanner.Plan(now, dayEnd, dayEnd, [meeting], [Rank("A", Effort.Medium), Rank("B", Effort.Medium)]);

        Assert.Equal(now, plan.Lines[0].Start);                // A: 01:00-01:30 EST, the gap before the meeting
        Assert.Equal(meeting.End, plan.Lines[^1].Start);       // B: straight after it
    }

    [Fact]
    public void LocalTime_steps_past_a_time_that_does_not_exist()
    {
        var zone = DstZone();
        var now = new DateTimeOffset(2026, 3, 8, 1, 0, 0, TimeSpan.FromHours(-5));

        var twoThirty = DayPlanner.LocalTime(now, zone, new TimeOnly(2, 30)); // doesn't exist on that day

        Assert.Equal(new DateTimeOffset(2026, 3, 8, 3, 0, 0, TimeSpan.FromHours(-4)), twoThirty);
    }

    [Fact]
    public void LocalTime_uses_the_local_day_of_now_not_the_utc_day()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.FromHours(10), "Test", "Test");
        var now = new DateTimeOffset(2025, 12, 10, 23, 0, 0, TimeSpan.Zero); // 09:00 on 11 Dec in UTC+10

        Assert.Equal(new DateTimeOffset(2025, 12, 11, 17, 30, 0, TimeSpan.FromHours(10)),
            DayPlanner.LocalTime(now, zone, new TimeOnly(17, 30)));
    }

    [Fact]
    public void Preferred_order_places_listed_tasks_first_and_appends_rest_in_default_order()
    {
        var a = Rank("A", Effort.Medium, due: At(15));
        var b = Rank("B", Effort.Medium);
        var c = Rank("C", Effort.Medium);
        var d = Rank("D", Effort.Medium, due: At(16));
        var ghost = Guid.NewGuid();

        // Preferred puts C then B first (ignoring unknown/duplicate IDs); D (due today) then A (due today) follow in default order.
        var plan = DayPlanner.Plan(At(9), DayEnd, EndOfLocalDay, [Meet("Sync", 9, 30, 10, 0)],
            [a, b, c, d], preferredOrder: [ghost, c.Item.Id, b.Item.Id, c.Item.Id]);

        Assert.Equal("09:00-09:30 C; 09:30-10:00 Sync; 10:00-10:30 B; 10:30-11:00 A; 11:00-11:30 D", Shape(plan));
    }

    [Fact]
    public void Preferred_order_changes_which_tasks_fit_before_end_of_day()
    {
        var first = Rank("First", Effort.Medium);
        var second = Rank("Second", Effort.Medium);

        var defaultPlan = DayPlanner.Plan(At(17, 0), DayEnd, EndOfLocalDay, [], [first, second]);
        Assert.Equal("17:00-17:30 First", Shape(defaultPlan));
        Assert.Equal(["Second"], defaultPlan.WontFit.Select(r => r.Item.Summary));

        var reordered = DayPlanner.Plan(At(17, 0), DayEnd, EndOfLocalDay, [], [first, second],
            preferredOrder: [second.Item.Id, first.Item.Id]);
        Assert.Equal("17:00-17:30 Second", Shape(reordered));
        Assert.Equal(["First"], reordered.WontFit.Select(r => r.Item.Summary));
    }
}
