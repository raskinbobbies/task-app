using TaskApp.Core;
using TaskApp.Ui.Now;
using TaskApp.Ui.Week;

namespace TaskApp.Ui.Tests;

public class WeekViewModelTests : IDisposable
{
    private readonly Harness _h = new();
    private WeekViewModel Vm(int stepMs = 0) => new(_h.Core, _h.Clock, TimeSpan.FromMilliseconds(stepMs));

    private TaskItem Ask(string from, string address, string summary, int daysAgo)
    {
        var msg = new SourceMessage($"m-{Guid.NewGuid():N}", SourceKind.Email, from, address, ["me@example.test"], [],
            summary, "Could you do this?", Harness.Wed10am.AddDays(-daysAgo), null);
        var task = _h.Service.Ingest(msg, new ExtractedAsk(msg.SourceId, true, summary, from, null, Effort.Medium, 0.9)).Task!;
        return _h.Service.Keep(task.Id);
    }

    [Fact]
    public async Task Opens_on_this_week_with_the_dates_and_what_got_done()
    {
        foreach (var s in new[] { "Book the room", "Reply to Alex" }) _h.Service.Done(_h.Add(s).Id);
        var vm = Vm();

        await vm.LoadAsync();

        Assert.Equal("This week", vm.Title);
        Assert.Equal("4 – 10 Dec", vm.Range);
        Assert.Equal(2, vm.DoneCount);
        Assert.Equal(0, vm.SlippedCount);
        Assert.Equal(0, vm.OwedCount);
        Assert.Equal("2 done", vm.DoneText);
        Assert.Equal(new[] { "Book the room", "Reply to Alex" }, vm.Done.Select(r => r.Summary).Order());
        Assert.False(vm.HasMoreDone);
        Assert.True(vm.NoSlipped);
        Assert.Equal("None slipped", WeekViewModel.NoSlippedText);
        Assert.True(vm.NoOwed);
        Assert.Equal("All clear", WeekViewModel.NoOwedText);
        Assert.False(vm.CanGoLater);
    }

    [Fact]
    public async Task A_quiet_week_says_so_plainly()
    {
        var vm = Vm();
        await vm.LoadAsync();
        Assert.Equal("None yet", vm.DoneText);
        Assert.True(vm.NoDone);
        Assert.Equal(0, vm.DoneCount);
        Assert.False(vm.HasDone);
    }

    [Fact]
    public async Task Long_lists_stop_at_five_with_and_n_more()
    {
        for (var i = 1; i <= 8; i++) _h.Service.Done(_h.Add($"Done {i}").Id);
        for (var i = 1; i <= 7; i++) _h.Add($"Late {i}", due: Harness.Wed10am.AddDays(-1).AddMinutes(i));
        var vm = Vm();

        await vm.LoadAsync();

        Assert.Equal("8 done", vm.DoneText);
        Assert.Equal(8, vm.DoneCount);
        Assert.Equal(7, vm.SlippedCount);
        Assert.Equal(5, vm.Done.Count);
        Assert.Equal("and 3 more", vm.MoreDoneText);
        Assert.Equal(5, vm.Slipped.Count);
        Assert.Equal("and 2 more", vm.MoreSlippedText);
        Assert.True(vm.HasMoreSlipped);
    }

    [Fact]
    public async Task Slipped_rows_say_why_in_the_owners_local_time()
    {
        _h.Add("Send the pack", due: new DateTimeOffset(2025, 12, 9, 23, 30, 0, TimeSpan.FromHours(1)));
        var often = _h.Add("Review the checklist");
        for (var i = 0; i < 4; i++) _h.Service.Snooze(often.Id, Harness.Wed10am.AddMinutes(1 + i));
        var both = _h.Add("Plan the offsite", due: Harness.Wed10am.AddDays(-2));
        for (var i = 0; i < 3; i++) _h.Service.Snooze(both.Id, Harness.Wed10am.AddMinutes(1 + i));
        var vm = Vm();

        await vm.LoadAsync();

        Assert.Equal(
            [("Plan the offsite", "Due Mon 8 Dec · snoozed 3 times"), ("Send the pack", "Due Tue 9 Dec"),
             ("Review the checklist", "Snoozed 4 times")],
            vm.Slipped.Select(r => (r.Summary, r.Detail)));
        Assert.False(vm.NoSlipped);
    }

    [Fact]
    public async Task Who_you_owe_names_contacts_with_their_count_and_the_oldest_ask()
    {
        Ask("Sam Rivers", "sam@example.test", "Send the deck", 5);
        Ask("Sam Rivers", "sam@example.test", "Book the room", 1);
        Ask("Jonas Berg", "jonas@example.test", "Approve the plan", 0);
        var vm = Vm();

        await vm.LoadAsync();

        Assert.Equal([("Sam Rivers", "2 open · oldest 5 days"), ("Jonas Berg", "1 open · oldest today")],
            vm.Owed.Select(r => (r.Name, r.Detail)));
        Assert.Equal("Sam Rivers · sam@example.test, 2 open · oldest 5 days. Shows their tasks", vm.Owed[0].SpokenName);
    }

    [Fact]
    public async Task A_name_asks_for_all_tasks_on_that_contact()
    {
        var sam = Ask("Sam Rivers", "sam@example.test", "Send the deck", 2);
        var vm = Vm();
        ContactChoice? asked = null;
        vm.ContactRequested += c => asked = c;
        await vm.LoadAsync();

        await vm.OpenContactCommand.ExecuteAsync(vm.Owed[0]);

        Assert.Equal(new ContactChoice(sam.ContactId!.Value, "Sam Rivers", "Sam Rivers · sam@example.test", 1), asked);
    }

    [Fact]
    public async Task Earlier_steps_back_a_week_hides_who_you_owe_and_later_comes_back()
    {
        _h.Add("Asked three weeks ago", daysAgo: 20); // the oldest task decides how far back it goes
        _h.Service.Done(_h.Add("Done this week").Id);
        _h.Clock.Advance(TimeSpan.FromDays(7));
        _h.Service.Done(_h.Add("Done the week after").Id);
        _h.Clock.Advance(TimeSpan.FromDays(-7));
        Ask("Sam Rivers", "sam@example.test", "Send the deck", 1);
        var vm = Vm();
        await vm.LoadAsync();
        Assert.True(vm.ShowOwed);

        await vm.StepAsync(1);

        Assert.Equal("Last week", vm.Title);
        Assert.Equal("27 Nov – 3 Dec", vm.Range);
        Assert.Equal("None yet", vm.DoneText);
        Assert.False(vm.ShowOwed);
        Assert.True(vm.CanGoLater);

        await vm.StepAsync(1);
        Assert.Equal("2 weeks ago", vm.Title);
        Assert.Equal("None yet", vm.DoneText);

        await vm.StepAsync(-1);
        await vm.StepAsync(-1);
        Assert.Equal("This week", vm.Title);
        Assert.Equal("1 done", vm.DoneText);
        Assert.True(vm.ShowOwed);
        Assert.False(vm.LaterCommand.CanExecute(null)); // never past the current week
        await vm.StepAsync(-1);
        Assert.Equal("This week", vm.Title);
    }

    [Fact]
    public async Task Opening_again_starts_on_this_week_and_changes_nothing()
    {
        _h.Add("Old", daysAgo: 10);
        var task = _h.Add("Late", due: Harness.Wed10am.AddDays(-1));
        var vm = Vm();
        await vm.LoadAsync();
        await vm.StepAsync(1);
        Assert.Equal("Last week", vm.Title);

        await vm.LoadAsync();

        Assert.Equal("This week", vm.Title);
        Assert.Equal(TaskState.Active, _h.Service.Get(task.Id)!.State);
        Assert.Equal(task.LastTouchedAt, _h.Service.Get(task.Id)!.LastTouchedAt);
    }

    [Fact]
    public async Task Earlier_stops_at_the_week_of_the_oldest_task()
    {
        var vm = Vm();
        await vm.LoadAsync();
        Assert.False(vm.CanGoEarlier); // nothing older than this week

        _h.Add("Asked ten days ago", daysAgo: 10);
        await vm.LoadAsync();
        Assert.True(vm.CanGoEarlier);
        await vm.StepAsync(1);
        Assert.Equal("Last week", vm.Title);
        Assert.False(vm.CanGoEarlier);
        await vm.StepAsync(1);
        Assert.Equal("Last week", vm.Title); // no "2 weeks ago" with nothing there
    }

    [Fact]
    public async Task Rapid_steps_load_only_the_last_week()
    {
        _h.Add("Asked 25 days ago", daysAgo: 25);
        var vm = Vm(stepMs: 300);
        await vm.LoadAsync();

        Task[] steps = [vm.StepAsync(1), vm.StepAsync(1), vm.StepAsync(1)];
        await Task.WhenAll(steps[0], steps[1]); // the first two give way to the third at once

        Assert.Equal("3 weeks ago", vm.Title); // the title moves with each press
        Assert.False(vm.HasSummary); // nothing loaded in between
        await steps[2];
        Assert.True(vm.HasSummary);
        Assert.Equal("None yet", vm.DoneText);
    }

    [Fact]
    public async Task A_read_for_a_week_already_left_never_lands()
    {
        _h.Service.Done(_h.Add("Done this week").Id);
        _h.Add("Asked 10 days ago", daysAgo: 10);
        var vm = Vm();
        await vm.LoadAsync();

        Task stale, current;
        using (_h.HoldStore())
        {
            stale = vm.RefreshAsync(); // reads this week, blocked on the store
            current = vm.StepAsync(1); // the owner has moved on to last week
        }
        await Task.WhenAll(stale, current);

        Assert.Equal("Last week", vm.Title);
        Assert.Equal("None yet", vm.DoneText); // not "1 done"
    }

    [Fact]
    public async Task A_failed_load_says_so_hides_the_week_buttons_and_try_again_loads()
    {
        _h.Add("Asked 10 days ago", daysAgo: 10);
        var vm = Vm();
        _h.Clock.Broken = true;

        await vm.LoadAsync();

        Assert.Equal("Couldn't load your week.", vm.Status);
        Assert.Equal(vm.Status, vm.Spoken);
        Assert.False(vm.HasSummary);
        Assert.False(vm.ShowRange);
        Assert.False(vm.CanGoEarlier);
        Assert.False(vm.CanGoLater);
        Assert.True(vm.RetryCommand.CanExecute(null));

        _h.Clock.Broken = false;
        await vm.RetryCommand.ExecuteAsync();

        Assert.Null(vm.Status);
        Assert.True(vm.HasSummary);
        Assert.True(vm.CanGoEarlier);
        Assert.False(vm.RetryCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_screen_reader_is_told_which_week_loaded()
    {
        _h.Service.Done(_h.Add("Book the room").Id);
        var vm = Vm();
        Assert.Null(vm.Spoken); // nothing loaded yet

        await vm.LoadAsync();

        Assert.Equal("This week, 4 – 10 Dec. 1 done. None slipped.", vm.Spoken);
    }

    [Fact]
    public async Task And_n_more_done_asks_for_all_tasks_with_history_and_rows_have_their_own_ids()
    {
        var sam = Ask("Sam Rivers", "sam@example.test", "Send the deck", 1);
        var jonas = Ask("Jonas Berg", "jonas@example.test", "Approve the plan", 1);
        var vm = Vm();
        var asked = 0;
        vm.HistoryRequested += () => asked++;
        await vm.LoadAsync();

        await vm.HistoryCommand.ExecuteAsync();

        Assert.Equal(1, asked);
        Assert.Equal(
            new[] { "Week.Owed." + sam.ContactId!.Value.ToString("N"), "Week.Owed." + jonas.ContactId!.Value.ToString("N") }.Order(),
            vm.Owed.Select(r => r.AutomationId).Order());
    }

    [Fact]
    public async Task Close_goes_back_to_now()
    {
        var vm = Vm();
        var closed = false;
        vm.Closed += () => closed = true;
        await vm.CloseCommand.ExecuteAsync();
        Assert.True(closed);
    }

    private void DoneOn(int daysAgo, string summary)
    {
        _h.Clock.Advance(TimeSpan.FromDays(-daysAgo));
        _h.Service.Done(_h.Add(summary).Id);
        _h.Clock.Advance(TimeSpan.FromDays(daysAgo));
    }

    [Fact]
    public async Task Every_workday_has_a_column_and_a_day_off_only_with_something_done()
    {
        DoneOn(3, "Sunday's"); // Today is Wednesday 10 December
        DoneOn(1, "Tuesday's");
        var vm = Vm();

        await vm.LoadAsync();

        Assert.Equal(["Thu 4", "Fri 5", "Sun 7", "Mon 8", "Tue 9", "Today"], vm.Days.Select(d => d.Header));
        Assert.Equal(["", "", "Sunday's", "", "Tuesday's", ""], vm.Days.Select(d => string.Join(",", d.Tasks.Select(t => t.Summary))));
        Assert.Equal("Thursday 4 December, nothing done", vm.Days[0].SpokenName);
        Assert.Equal("Today, Wednesday 10 December, nothing done", vm.Days[^1].SpokenName);
    }

    [Fact]
    public async Task The_workdays_are_the_ones_in_Settings_at_each_load()
    {
        IReadOnlySet<DayOfWeek> workdays = new HashSet<DayOfWeek> { DayOfWeek.Monday };
        var vm = new WeekViewModel(_h.Core, _h.Clock, TimeSpan.Zero, () => workdays);
        await vm.LoadAsync();
        Assert.Equal(["Mon 8"], vm.Days.Select(d => d.Header));

        workdays = Enum.GetValues<DayOfWeek>().ToHashSet();
        await vm.RefreshAsync();

        Assert.Equal(7, vm.Days.Count);
    }

    [Fact]
    public async Task A_day_stops_at_five_until_and_n_more_and_stays_open_through_a_reload()
    {
        for (var i = 1; i <= 7; i++) _h.Service.Done(_h.Add($"Done {i}").Id);
        var vm = Vm();
        await vm.LoadAsync();
        var today = vm.Days[^1];
        Assert.Equal((5, true, "and 2 more"), (today.Tasks.Count, today.HasMore, today.MoreText));
        Assert.Equal("Today, Wednesday 10 December, 7 done", today.SpokenName);
        Assert.False(vm.Days[0].HasMore);

        today.ToggleCommand.Execute(null);
        await vm.RefreshAsync();

        Assert.Same(today, vm.Days[^1]);
        Assert.Equal((7, "Show fewer"), (today.Tasks.Count, today.MoreText));
        today.ToggleCommand.Execute(null);
        Assert.Equal(5, today.Tasks.Count);

        today.ToggleCommand.Execute(null);
        await vm.LoadAsync(); // opened again
        Assert.Equal(5, vm.Days[^1].Tasks.Count);
    }

    [Fact]
    public async Task Clicking_a_done_task_asks_for_its_detail()
    {
        var task = _h.Add("Book the room");
        _h.Service.Done(task.Id);
        var vm = Vm();
        Guid? opened = null;
        vm.DetailRequested += id => opened = id;
        await vm.LoadAsync();

        var narrowRow = Assert.Single(vm.Done);
        Assert.Equal(task.Id, narrowRow.Id);
        Assert.Equal("Week.Done." + task.Id.ToString("N"), narrowRow.AutomationId);
        await vm.OpenTaskCommand.ExecuteAsync(narrowRow);
        Assert.Equal(task.Id, opened);

        opened = null;
        var dayRow = Assert.Single(vm.Days[^1].Tasks);
        Assert.Equal(task.Id, dayRow.Id);
        await vm.OpenTaskCommand.ExecuteAsync(dayRow);
        Assert.Equal(task.Id, opened);
    }

    public void Dispose() => _h.Dispose();
}
