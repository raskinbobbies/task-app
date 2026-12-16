using TaskApp.Core;
using TaskApp.Ui.Meetings;
using TaskApp.Ui.Plan;

namespace TaskApp.Ui.Tests;

public class PlanViewModelTests : IDisposable
{
    private readonly Harness _h = new(); // Wednesday 10 Dec 2025, 10:00 local (UTC+1)
    private static DateTimeOffset At(int h, int m = 0) => new(2025, 12, 10, h, m, 0, TimeSpan.FromHours(1));

    private static CalendarMeeting Meeting(string subject, int h1, int m1, int h2, int m2, MeetingBusy showAs = MeetingBusy.Busy,
        MeetingAttendance attendance = MeetingAttendance.Accepted, bool allDay = false, bool cancelled = false) =>
        new($"id-{subject}", subject, At(h1, m1), At(h2, m2), attendance, showAs, allDay, cancelled);

    private PlanViewModel Vm(IReadOnlyList<CalendarMeeting>? meetings = null, Func<bool>? energyLow = null, bool noCalendar = false,
        Func<string, bool>? copy = null, Func<CalendarMeeting, Task>? recordMeetingActions = null) =>
        new(_h.Core, noCalendar ? null : _ => Task.FromResult(meetings ?? []), () => new TimeOnly(17, 30), _h.Clock, energyLow,
            copyToClipboard: copy, recordMeetingActions: recordMeetingActions);

    public void Dispose() => _h.Dispose();

    /// <summary>Every task as JSON (records compare their lists by reference).</summary>
    private string Snapshot() => System.Text.Json.JsonSerializer.Serialize(_h.Service.AllTasks().OrderBy(t => t.Id));

    /// <summary>Snoozed until the afternoon, so reading the ranking doesn't wake it.</summary>
    private void Snooze(TaskItem task) => _h.Store.Save(task with { SnoozedUntil = At(15) });

    [Fact]
    public async Task Lists_meetings_and_suggested_tasks_in_time_order_with_the_ranking_reason()
    {
        _h.Add("Send the budget", due: At(15), effort: Effort.Medium);
        _h.Add("Reply to Jordan", effort: Effort.Quick);
        var vm = Vm([Meeting("Team sync", 10, 0, 10, 30), Meeting("Planning", 11, 0, 12, 0)]);

        await vm.LoadAsync();

        Assert.Equal("2 tasks fit before 17:30.", vm.Summary);
        Assert.Equal(["10:00–10:30", "10:30–11:00", "11:00–12:00", "12:00–12:05"], vm.Lines.Select(l => l.Time));
        Assert.Equal(["Team sync", "Send the budget", "Planning", "Reply to Jordan"], vm.Lines.Select(l => l.Title));
        Assert.Equal([true, false, true, false], vm.Lines.Select(l => l.IsMeeting));
        Assert.Equal("Under way now", vm.Lines[0].Detail);
        Assert.StartsWith("Due today", vm.Lines[1].Detail);
        Assert.False(vm.HasCalendarNote);
        Assert.False(vm.HasWontFit);
        Assert.True(vm.HasPlan);
    }

    [Fact]
    public async Task A_task_that_fits_nowhere_goes_under_wont_fit_with_how_long_it_needs()
    {
        _h.Add("Write the report", effort: Effort.Large);
        var vm = Vm([Meeting("All afternoon", 10, 20, 17, 30)]);

        await vm.LoadAsync();

        Assert.Equal("Nothing fits before 17:30.", vm.Summary);
        Assert.True(vm.HasWontFit);
        var row = Assert.Single(vm.WontFit);
        Assert.Equal("Write the report", row.Title);
        Assert.Equal("1 h 30 min", row.Time);
    }

    [Fact]
    public async Task Without_a_calendar_it_says_so_and_plans_against_an_empty_one()
    {
        _h.Add("Send the budget", effort: Effort.Medium);
        var vm = Vm(noCalendar: true);

        await vm.LoadAsync();

        Assert.Equal(PlanViewModel.NoCalendarText, vm.CalendarNote);
        Assert.Equal("10:00–10:30", Assert.Single(vm.Lines).Time);
    }

    [Fact]
    public async Task A_calendar_read_that_throws_is_the_same_as_no_calendar()
    {
        _h.Add("Send the budget", effort: Effort.Medium);
        var vm = new PlanViewModel(_h.Core, _ => throw new InvalidOperationException("Outlook isn't connected yet."),
            () => new TimeOnly(17, 30), _h.Clock);

        await vm.LoadAsync();

        Assert.True(vm.HasCalendarNote);
        Assert.False(vm.HasStatus);
        Assert.Single(vm.Lines);
    }

    [Fact]
    public async Task Opening_the_plan_changes_no_task()
    {
        _h.Add("A", effort: Effort.Quick);
        Snooze(_h.Add("B", TaskState.Snoozed));
        _h.Add("C", TaskState.New);
        var before = Snapshot();
        var vm = Vm([Meeting("Sync", 10, 0, 11, 0)]);

        await vm.LoadAsync();
        await vm.LoadAsync();

        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public async Task Only_active_tasks_are_planned()
    {
        _h.Add("Active", effort: Effort.Quick);
        _h.Add("In triage", TaskState.New);
        Snooze(_h.Add("Later", TaskState.Snoozed));
        _h.Add("Finished", TaskState.Done);
        var vm = Vm();

        await vm.LoadAsync();

        Assert.Equal(["Active"], vm.Lines.Select(l => l.Title));
    }

    [Fact]
    public async Task An_unknown_effort_says_what_was_assumed()
    {
        _h.Add("Look into the invoice", effort: Effort.Unknown);
        var vm = Vm();

        await vm.LoadAsync();

        Assert.EndsWith("~30 min", vm.Lines[0].Detail);
        Assert.Equal("10:00–10:30", vm.Lines[0].Time);
    }

    [Fact]
    public async Task No_open_tasks_and_a_finished_day_have_their_own_words()
    {
        var vm = Vm([Meeting("Sync", 11, 0, 11, 30)]);
        await vm.LoadAsync();
        Assert.Equal("No open tasks to plan.", vm.Summary);
        Assert.Equal("11:00–11:30", Assert.Single(vm.Lines).Time);

        _h.Add("A");
        _h.Clock.Advance(TimeSpan.FromHours(8));
        await vm.LoadAsync();
        Assert.Equal("The working day ended at 17:30.", vm.Summary);
        Assert.Empty(vm.Lines);
        Assert.Equal(["A"], vm.WontFit.Select(w => w.Title));
    }

    [Fact]
    public async Task The_clock_decides_where_the_plan_starts()
    {
        _h.Add("A", effort: Effort.Quick);
        _h.Clock.Advance(TimeSpan.FromMinutes(3 * 60 + 42));
        var vm = Vm();

        await vm.LoadAsync();

        Assert.Equal("13:45–13:50", vm.Lines[0].Time);
    }

    [Fact]
    public async Task Energy_low_orders_like_the_Now_card()
    {
        _h.Add("Big thing", effort: Effort.Large, due: At(23, 59));
        _h.Add("Small thing", effort: Effort.Quick);
        var low = false;
        var vm = Vm(energyLow: () => low);

        await vm.LoadAsync();
        var normal = vm.Lines.Select(l => l.Title).ToList();
        low = true;
        await vm.LoadAsync();

        Assert.Equal(["Big thing", "Small thing"], normal);
        Assert.Contains("quick win", vm.Lines.Single(l => l.Title == "Small thing").Detail);
    }

    [Fact]
    public async Task Back_to_Now_closes_without_loading_anything_else()
    {
        var vm = Vm();
        var closed = 0;
        vm.Closed += () => closed++;

        await vm.CloseCommand.ExecuteAsync();

        Assert.Equal(1, closed);
    }

    [Fact]
    public async Task A_read_that_fails_shows_a_retry_line()
    {
        var vm = Vm();
        _h.Clock.Broken = true;

        await vm.LoadAsync();

        Assert.Equal("Couldn't plan your day.", vm.Status);
        Assert.False(vm.HasPlan);
    }

    [Fact]
    public async Task Each_line_has_its_own_automation_id()
    {
        _h.Add("A", effort: Effort.Large);
        _h.Add("B", effort: Effort.Large);
        var vm = Vm([Meeting("Block", 10, 20, 17, 0)]);

        await vm.LoadAsync();

        Assert.Equal(["Plan.Line.1"], vm.Lines.Select(l => l.AutomationId));
        Assert.Equal(["Plan.WontFit.1", "Plan.WontFit.2"], vm.WontFit.Select(l => l.AutomationId));
        Assert.Equal("Plan.Line.1.Title", vm.Lines[0].TitleId);
    }

    [Fact]
    public async Task Spoken_is_empty_while_loading_then_says_the_result_or_the_failure()
    {
        _h.Add("A", effort: Effort.Quick);
        var vm = Vm(noCalendar: true);
        Assert.Null(vm.Spoken);

        await vm.LoadAsync();
        Assert.Equal($"1 task fits before 17:30. {PlanViewModel.NoCalendarText}", vm.Spoken);

        _h.Clock.Broken = true;
        await vm.LoadAsync();
        Assert.Equal("Couldn't plan your day.", vm.Spoken);
    }

    [Fact]
    public async Task Refresh_does_nothing_before_the_first_load_and_keeps_the_plan_on_screen_after()
    {
        _h.Add("A", effort: Effort.Quick);
        var vm = Vm();
        await vm.RefreshAsync();
        Assert.Empty(vm.Lines);
        Assert.False(vm.HasPlan);

        await vm.LoadAsync();
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        await vm.RefreshAsync();

        Assert.True(vm.HasPlan);
        Assert.Single(vm.Lines);
    }

    [Fact]
    public async Task Many_requests_while_a_read_runs_cost_at_most_one_more_read()
    {
        _h.Add("A", effort: Effort.Quick);
        var reads = 0;
        var gate = new TaskCompletionSource();
        var vm = new PlanViewModel(_h.Core, async _ =>
        {
            reads++;
            await gate.Task;
            return [];
        }, () => new TimeOnly(17, 30), _h.Clock);

        var first = vm.LoadAsync();
        var others = Enumerable.Range(0, 5).Select(_ => vm.LoadAsync()).ToList();
        gate.SetResult();
        await Task.WhenAll(others.Append(first));

        Assert.True(reads <= 2, $"read {reads} times");
        Assert.True(vm.HasPlan);
    }

    [Fact]
    public async Task While_it_fails_nothing_else_is_offered_but_Try_again_and_Back()
    {
        var vm = Vm();
        _h.Clock.Broken = true;
        await vm.LoadAsync();

        Assert.True(vm.HasStatus);
        Assert.False(vm.HasPlan); // the plan area is hidden, not shown empty
        _h.Clock.Broken = false;
        await vm.RetryCommand.ExecuteAsync();
        Assert.False(vm.HasStatus);
        Assert.True(vm.HasPlan);
    }

    private async Task<PlanViewModel> LoadFullDayWith(int tasks)
    {
        for (var i = 1; i <= tasks; i++) _h.Add($"Task {i:00}", effort: Effort.Large, daysAgo: tasks - i);
        var vm = Vm([Meeting("All day", 10, 0, 17, 30)]);
        await vm.LoadAsync();
        return vm;
    }

    [Theory]
    [InlineData(5, 5, false)]
    [InlineData(6, 5, true)]
    [InlineData(30, 5, true)]
    public async Task Wont_fit_shows_five_rows_then_and_N_more(int tasks, int shown, bool more)
    {
        var vm = await LoadFullDayWith(tasks);

        Assert.Equal(shown, vm.WontFit.Count);
        Assert.Equal(more, vm.HasMoreWontFit);
        if (more) Assert.Equal($"and {tasks - 5} more", vm.MoreWontFitText);
        Assert.Equal(Enumerable.Range(1, shown).Select(i => $"Plan.WontFit.{i}"), vm.WontFit.Select(r => r.AutomationId));
    }

    [Fact]
    public async Task Wont_fit_keeps_the_order_and_the_day_over_case_is_capped_too()
    {
        // Oldest asks rank higher (waiting longer), so Task 01 comes first.
        var vm = await LoadFullDayWith(8);
        Assert.Equal(["Task 01", "Task 02", "Task 03", "Task 04", "Task 05"], vm.WontFit.Select(r => r.Title));

        _h.Clock.Advance(TimeSpan.FromHours(8));
        await vm.LoadAsync();
        Assert.Equal(5, vm.WontFit.Count);
        Assert.Equal("and 3 more", vm.MoreWontFitText);
    }

    [Fact]
    public async Task The_suggestion_line_is_hidden_when_the_day_is_over()
    {
        _h.Add("A");
        var vm = Vm();
        await vm.LoadAsync();
        Assert.True(vm.ShowSuggestion);

        _h.Clock.Advance(TimeSpan.FromHours(8));
        await vm.LoadAsync();
        Assert.False(vm.ShowSuggestion);
    }

    [Fact]
    public async Task A_calendar_read_that_never_answers_gives_the_no_calendar_note()
    {
        _h.Add("A", effort: Effort.Quick);
        var vm = new PlanViewModel(_h.Core, _ => new TaskCompletionSource<IReadOnlyList<CalendarMeeting>>().Task,
            () => new TimeOnly(17, 30), _h.Clock, calendarTimeout: TimeSpan.FromMilliseconds(50));

        await vm.LoadAsync();

        Assert.Equal(PlanViewModel.NoCalendarText, vm.CalendarNote);
        Assert.StartsWith("Task can't see your calendar", vm.CalendarNote);
        Assert.EndsWith("Open Outlook, then come back.", vm.CalendarNote);
        Assert.Single(vm.Lines);
    }

    [Fact]
    public async Task An_abandoned_calendar_read_that_fails_later_is_observed()
    {
        var unobserved = new List<Exception>();
        // Tests run in parallel: only this test's own failure counts.
        void OnUnobserved(object? s, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.ToString().Contains("Plan test: Outlook went away")) unobserved.Add(e.Exception);
        }
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await AbandonThenFail();
            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(20);
            }
        }
        finally { TaskScheduler.UnobservedTaskException -= OnUnobserved; }

        Assert.Empty(unobserved);
    }

    /// <summary>Runs in its own method so nothing here keeps the abandoned read reachable once it returns.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private async Task AbandonThenFail()
    {
        var stash = new List<TaskCompletionSource<IReadOnlyList<CalendarMeeting>>>();
        var vm = new PlanViewModel(_h.Core, _ =>
        {
            var read = new TaskCompletionSource<IReadOnlyList<CalendarMeeting>>();
            stash.Add(read);
            return read.Task;
        }, () => new TimeOnly(17, 30), _h.Clock, calendarTimeout: TimeSpan.FromMilliseconds(30));
        await vm.LoadAsync();
        Assert.True(vm.HasCalendarNote);
        stash[0].SetException(new InvalidOperationException("Plan test: Outlook went away"));
        stash.Clear();
    }

    [Fact]
    public async Task Opening_the_plan_only_wakes_snoozes_that_have_run_out()
    {
        var woken = _h.Add("Came back", TaskState.Snoozed, effort: Effort.Quick);
        _h.Store.Save(woken with { SnoozedUntil = At(9) });                 // ran out an hour ago
        var asleep = _h.Add("Still asleep", TaskState.Snoozed);
        _h.Store.Save(asleep with { SnoozedUntil = At(15) });
        var before = Snapshot();
        var vm = Vm();

        await vm.LoadAsync();

        Assert.Equal(["Came back"], vm.Lines.Select(l => l.Title));
        Assert.Equal(TaskState.Active, _h.Service.Get(woken.Id)!.State);
        Assert.Equal(TaskState.Snoozed, _h.Service.Get(asleep.Id)!.State);
        Assert.NotEqual(before, Snapshot()); // that one wake is the only write
        var after = Snapshot();
        await vm.LoadAsync();
        Assert.Equal(after, Snapshot());
    }

    [Fact]
    public async Task Times_use_a_colon_whatever_the_culture()
    {
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("fi-FI"); // "10.15"
        try
        {
            _h.Add("A", effort: Effort.Quick);
            var vm = Vm();
            await vm.LoadAsync();

            Assert.Equal("10:00–10:05", vm.Lines[0].Time);
            Assert.Equal("1 task fits before 17:30.", vm.Summary);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = saved; }
    }

    [Fact]
    public async Task A_solo_block_is_busy_and_nothing_is_planned_over_it()
    {
        _h.Add("Quick one", effort: Effort.Quick);
        _h.Add("Medium one", effort: Effort.Medium);
        var focus = new CalendarMeeting("solo-1", "Focus time", At(10, 30), At(12, 0), MeetingAttendance.NotResponded,
            MeetingBusy.Busy, HasAttendees: false);
        var lunch = new CalendarMeeting("solo-2", "Lunch", At(12, 0), At(13, 0), MeetingAttendance.NotResponded,
            MeetingBusy.Free, HasAttendees: false);
        var vm = Vm([focus, lunch]);

        await vm.LoadAsync();

        // Focus time is listed and blocks 10:30-12:00; Lunch is marked Free, so it neither shows nor blocks.
        Assert.Equal(["10:00–10:05", "10:30–12:00", "12:00–12:30"], vm.Lines.Select(l => l.Time));
        Assert.Equal(["Quick one", "Focus time", "Medium one"], vm.Lines.Select(l => l.Title));
        Assert.True(vm.Lines[1].IsMeeting);
    }

    [Fact]
    public void A_solo_block_blocks_like_any_meeting()
    {
        var solo = new CalendarMeeting("s", "Focus time", At(10, 0), At(11, 0), MeetingAttendance.NotResponded, HasAttendees: false);

        Assert.Equal("Focus time", PlanCalendar.Busy(solo)!.Title);
        Assert.Null(PlanCalendar.Busy(solo with { ShowAs = MeetingBusy.Free }));
    }

    // ---- what counts as busy ----

    [Theory]
    [InlineData(MeetingBusy.Busy, MeetingAttendance.Accepted, false, false, true)]
    [InlineData(MeetingBusy.Busy, MeetingAttendance.Organizer, false, false, true)]
    [InlineData(MeetingBusy.Busy, MeetingAttendance.Tentative, false, false, true)]
    [InlineData(MeetingBusy.Tentative, MeetingAttendance.Accepted, false, false, true)]
    [InlineData(MeetingBusy.Busy, MeetingAttendance.NotResponded, false, false, true)]
    [InlineData(MeetingBusy.OutOfOffice, MeetingAttendance.Accepted, false, false, true)]
    [InlineData(MeetingBusy.Free, MeetingAttendance.Accepted, false, false, false)]
    [InlineData(MeetingBusy.WorkingElsewhere, MeetingAttendance.Accepted, false, false, false)]
    [InlineData(MeetingBusy.Busy, MeetingAttendance.Declined, false, false, false)]
    [InlineData(MeetingBusy.Busy, MeetingAttendance.Accepted, true, false, false)]
    [InlineData(MeetingBusy.Busy, MeetingAttendance.Accepted, false, true, false)]
    public void What_blocks_time(MeetingBusy showAs, MeetingAttendance attendance, bool allDay, bool cancelled, bool blocks)
    {
        var busy = PlanCalendar.Busy(Meeting("Sync", 11, 0, 12, 0, showAs, attendance, allDay, cancelled));

        Assert.Equal(blocks, busy is not null);
    }

    [Fact]
    public void An_empty_length_or_untitled_meeting_is_handled()
    {
        Assert.Null(PlanCalendar.Busy(Meeting("Zero", 11, 0, 11, 0)));
        Assert.Equal("Meeting", PlanCalendar.Busy(Meeting("  ", 11, 0, 12, 0))!.Title);
    }

    private static CalendarMeeting WithPeople(string subject, int h1, int h2, string? organizer, bool hasAttendees = true) =>
        new($"id-{subject}", subject, At(h1), At(h2), HasAttendees: hasAttendees, Organizer: organizer);

    [Fact]
    public async Task Without_a_clipboard_nothing_for_copilot_shows()
    {
        _h.Add("Send the budget");
        var vm = Vm([WithPeople("Team sync", 11, 12, "Sam Rivers")]);

        await vm.LoadAsync();

        Assert.False(vm.HasCopilot);
        Assert.Null(vm.CopilotPrompt);
        Assert.All(vm.Lines, l => Assert.False(l.HasPrep));
    }

    [Fact]
    public async Task Copy_for_copilot_copies_exactly_the_prompt_shown_and_changes_no_task()
    {
        _h.Add("Send the budget", due: At(15));
        _h.Add("Reply to Jordan \"urgent\"", effort: Effort.Quick);
        string? copied = null;
        var vm = Vm(copy: text => { copied = text; return true; });
        await vm.LoadAsync();
        var before = Snapshot();

        Assert.True(vm.HasCopilot);
        Assert.StartsWith("Help me plan today, Wednesday 10 December 2025 (2025-12-10).", vm.CopilotPrompt);
        Assert.Contains("1. \"Send the budget\" (from \"Sam Rivers\"; due Wednesday 10 December 2025 (2025-12-10); about 30 minutes)", vm.CopilotPrompt);
        Assert.Contains("2. \"Reply to Jordan 'urgent'\" (from \"Sam Rivers\"; no due date; about 5 minutes)", vm.CopilotPrompt);

        await vm.CopyPlanCommand.ExecuteAsync();

        Assert.Equal(vm.CopilotPrompt, copied);
        Assert.Equal(PlanViewModel.CopilotCopiedText, vm.CopilotNotice);
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public async Task A_failed_copy_says_so_and_a_new_plan_with_the_same_prompt_keeps_the_notice()
    {
        _h.Add("Send the budget");
        var ok = false;
        var vm = Vm(copy: _ => ok);
        await vm.LoadAsync();

        await vm.CopyPlanCommand.ExecuteAsync();
        Assert.Equal(PlanViewModel.CopyFailedText, vm.CopilotNotice);

        await vm.RefreshAsync(); // the window came forward: same tasks, same prompt
        Assert.Equal(PlanViewModel.CopyFailedText, vm.CopilotNotice);

        _h.Add("A new thing");
        await vm.RefreshAsync(); // another prompt: an old notice would be about other text
        Assert.Null(vm.CopilotNotice);
    }

    [Fact]
    public async Task No_open_tasks_or_a_day_that_is_over_shows_no_plan_prompt()
    {
        var vm = Vm(copy: _ => true);
        await vm.LoadAsync();
        Assert.False(vm.HasCopilot);

        _h.Add("Send the budget");
        await vm.RefreshAsync();
        Assert.True(vm.HasCopilot);

        _h.Clock.Advance(TimeSpan.FromHours(8)); // 18:00, after the 17:30 end
        await vm.RefreshAsync();
        Assert.False(vm.HasCopilot);
        Assert.Null(vm.CopilotPrompt);
    }

    [Fact]
    public async Task Only_a_meeting_with_other_people_gets_a_prep_box_with_its_own_prompt()
    {
        _h.Add("Send Sam the numbers"); // Sam Rivers is the requester
        string? copied = null;
        var vm = Vm([WithPeople("Budget review", 11, 12, "Sam Rivers"), WithPeople("Lunch", 12, 13, null, hasAttendees: false),
            WithPeople("No organiser", 14, 15, null)], copy: text => { copied = text; return true; });

        await vm.LoadAsync();

        var review = Assert.Single(vm.Lines, l => l.Title == "Budget review").Prep!;
        Assert.Null(vm.Lines.Single(l => l.Title == "Lunch").Prep);
        var noOrganiser = vm.Lines.Single(l => l.Title == "No organiser").Prep!;
        Assert.StartsWith("Help me prepare for the meeting \"Budget review\" at Wednesday 10 December 2025 at 11:00, organised by \"Sam Rivers\".", review.Prompt);
        Assert.Contains("My open tasks for people in this meeting:\n- \"Send Sam the numbers\" (from \"Sam Rivers\")", review.Prompt);
        Assert.DoesNotContain("organised by", noOrganiser.Prompt);
        Assert.False(review.IsOpen);

        await review.CopyCommand.ExecuteAsync();
        Assert.Equal(review.Prompt, copied);
        Assert.Equal(PlanViewModel.CopilotCopiedText, review.Notice);
    }

    [Fact]
    public async Task Two_meetings_with_the_same_subject_and_time_each_get_their_own_prep()
    {
        _h.Add("Send Sam the numbers"); // Sam Rivers asked
        var vm = Vm([new CalendarMeeting("a", "Sync", At(11), At(12), HasAttendees: false, Organizer: "Priya Nair"),
            new CalendarMeeting("b", "Sync", At(11), At(12), Organizer: "Sam Rivers")], copy: _ => true);

        await vm.LoadAsync();

        var rows = vm.Lines.Where(l => l.Title == "Sync").ToList();
        Assert.Equal(2, rows.Count);
        Assert.Null(rows[0].Prep); // the solo block, whichever line it is: exactly one of the two has a box, and it is b's
        var box = Assert.Single(rows, r => r.Prep is not null).Prep!;
        Assert.Contains("organised by \"Sam Rivers\"", box.Prompt);
        Assert.Contains("- \"Send Sam the numbers\"", box.Prompt);
    }

    [Fact]
    public async Task When_the_owner_organises_the_meeting_no_task_is_listed_as_from_the_organiser()
    {
        _h.Add("Send Sam the numbers"); // requester Sam Rivers, who is also the owner here
        var vm = Vm([new CalendarMeeting("a", "My workshop", At(11), At(12), MeetingAttendance.Organizer, Organizer: "Sam Rivers")],
            copy: _ => true);

        await vm.LoadAsync();

        var prompt = vm.Lines.Single(l => l.Title == "My workshop").Prep!.Prompt;
        Assert.Contains("organised by \"Sam Rivers\"", prompt);
        Assert.DoesNotContain("My open tasks", prompt);
    }

    [Fact]
    public async Task One_prep_box_is_open_at_a_time_and_it_stays_open_when_the_plan_is_made_again()
    {
        var vm = Vm([WithPeople("Budget review", 11, 12, "Sam Rivers"), WithPeople("Design review", 13, 14, "Priya Nair")], copy: _ => true);
        await vm.LoadAsync();
        var first = vm.Lines.Single(l => l.Title == "Budget review").Prep!;
        var second = vm.Lines.Single(l => l.Title == "Design review").Prep!;

        await first.ToggleCommand.ExecuteAsync();
        await first.CopyCommand.ExecuteAsync();
        Assert.True(first.IsOpen);
        await second.ToggleCommand.ExecuteAsync();
        Assert.False(first.IsOpen);
        Assert.True(second.IsOpen);
        Assert.Null(first.Notice);

        await second.CopyCommand.ExecuteAsync();
        await vm.RefreshAsync();

        var again = vm.Lines.Single(l => l.Title == "Design review").Prep!;
        Assert.True(again.IsOpen);
        Assert.Equal(PlanViewModel.CopilotCopiedText, again.Notice);
        Assert.False(vm.Lines.Single(l => l.Title == "Budget review").Prep!.IsOpen);
    }

    [Fact]
    public async Task ClosePrep_closes_the_open_box_once_then_has_nothing_to_do()
    {
        var vm = Vm([WithPeople("Budget review", 11, 12, "Sam Rivers")], copy: _ => true);
        Assert.False(vm.ClosePrep()); // nothing loaded
        await vm.LoadAsync();
        Assert.False(vm.ClosePrep());
        var box = Assert.Single(vm.Lines, l => l.HasPrep).Prep!;
        await box.ToggleCommand.ExecuteAsync();

        Assert.True(vm.ClosePrep());
        Assert.False(box.IsOpen);
        Assert.False(vm.ClosePrep()); // the next Esc leaves the page
    }

    [Fact]
    public async Task Meeting_rows_offer_Actions_for_non_skipped_meetings_and_invoke_callback()
    {
        _h.Add("Send the budget", effort: Effort.Quick);
        var sync = WithPeople("Team sync", 11, 12, "Sam Rivers");
        var solo = WithPeople("Focus time", 12, 13, null, hasAttendees: false);
        var quick = new CalendarMeeting("short", "Quick check", At(13, 0), At(13, 5)); // < 10 min: skipped
        var recorded = new List<CalendarMeeting>();
        var vm = Vm([sync, solo, quick], recordMeetingActions: m => { recorded.Add(m); return Task.CompletedTask; });

        await vm.LoadAsync();

        var syncRow = Assert.Single(vm.Lines, l => l.Title == "Team sync");
        Assert.True(syncRow.HasActions);
        Assert.Equal(syncRow.AutomationId + ".Actions", syncRow.ActionsId);
        Assert.False(vm.Lines.Single(l => l.Title == "Focus time").HasActions);
        Assert.False(vm.Lines.Single(l => l.Title == "Quick check").HasActions);
        Assert.False(vm.Lines.Single(l => l.Title == "Send the budget").HasActions);

        await syncRow.RecordActionsCommand!.ExecuteAsync();
        Assert.Equal([sync], recorded);
    }

    [Fact]
    public async Task Meeting_actions_callback_error_is_caught_and_logged()
    {
        var sync = WithPeople("Team sync", 11, 12, "Sam Rivers");
        var vm = Vm([sync], recordMeetingActions: _ => throw new InvalidOperationException("prompt failed"));
        await vm.LoadAsync();

        var syncRow = Assert.Single(vm.Lines, l => l.Title == "Team sync");
        await syncRow.RecordActionsCommand!.ExecuteAsync(); // must not throw
    }

    [Fact]
    public async Task Today_shows_stat_pills_done_tasks_and_carry_over_with_undo()
    {
        var done = _h.Add("Finished report");
        _h.Service.Done(done.Id);
        _h.Add("Open task", effort: Effort.Quick);
        var opened = new List<Guid>();
        var vm = Vm(copy: _ => true);
        vm.DetailRequested += id => opened.Add(id);

        await vm.LoadAsync();

        Assert.Equal("1 done", vm.DoneStatText);
        Assert.Equal("1 open", vm.OpenStatText);
        Assert.Equal("ends 17:30", vm.EndsStatText);
        var doneRow = Assert.Single(vm.WrapUp.DoneItems);
        Assert.Equal((done.Id, "Finished report"), (doneRow.Id, doneRow.Summary));

        await vm.OpenDoneTaskCommand.ExecuteAsync(doneRow);
        Assert.Equal([done.Id], opened);

        Assert.True(vm.WrapUp.CanCarryOver);
        await vm.WrapUp.CarryOverCommand.ExecuteAsync();
        await vm.RefreshAsync();
        Assert.False(vm.WrapUp.CanCarryOver);
        Assert.True(vm.WrapUp.CanUndo);
        Assert.Equal("0 open", vm.OpenStatText);

        await vm.WrapUp.UndoCommand.ExecuteAsync();
        await vm.RefreshAsync();
        Assert.True(vm.WrapUp.CanCarryOver);
        Assert.False(vm.WrapUp.CanUndo);
        Assert.Equal("1 open", vm.OpenStatText);
    }

    [Fact]
    public async Task Copilot_prompt_preview_defaults_to_collapsed_and_resets_on_load()
    {
        _h.Add("Send the budget");
        var vm = Vm(copy: _ => true);
        await vm.LoadAsync();

        Assert.True(vm.HasCopilot);
        Assert.False(vm.IsPromptPreviewOpen);

        vm.IsPromptPreviewOpen = true;
        Assert.True(vm.IsPromptPreviewOpen);

        await vm.LoadAsync();
        Assert.False(vm.IsPromptPreviewOpen);
    }

    [Fact]
    public async Task WrapUpFirst_is_true_when_day_is_over_or_opened_for_wrap_up()
    {
        _h.Add("Send the budget");
        var vm = Vm();

        await vm.LoadAsync();
        Assert.False(vm.WrapUpFirst);
        Assert.False(vm.CarryIsDefault);
        Assert.True(vm.BackIsDefault);

        await vm.LoadAsync(focusWrapUp: true);
        Assert.True(vm.WrapUpFirst);
        Assert.True(vm.CarryIsDefault);
        Assert.False(vm.BackIsDefault);

        await vm.LoadAsync();
        Assert.False(vm.WrapUpFirst);
        Assert.False(vm.CarryIsDefault);
        Assert.True(vm.BackIsDefault);

        _h.Clock.Advance(TimeSpan.FromHours(8));
        await vm.LoadAsync();
        Assert.True(vm.WrapUpFirst);
        Assert.True(vm.CarryIsDefault);
        Assert.False(vm.BackIsDefault);
    }

    [Fact]
    public async Task Clicking_schedule_or_wont_fit_task_opens_detail_while_meeting_does_not()
    {
        var scheduled = _h.Add("Send the budget", effort: Effort.Quick);
        var wontFit = _h.Add("Write the report", effort: Effort.Large);
        var vm = Vm([Meeting("All afternoon", 10, 15, 17, 30)]);
        var opened = new List<Guid>();
        vm.DetailRequested += id => opened.Add(id);

        await vm.LoadAsync();

        var taskRow = Assert.Single(vm.Lines, l => !l.IsMeeting);
        var meetingRow = Assert.Single(vm.Lines, l => l.IsMeeting);
        var wontFitRow = Assert.Single(vm.WontFit);

        Assert.Equal(scheduled.Id, taskRow.TaskId);
        Assert.True(taskRow.IsTask);
        Assert.Null(meetingRow.TaskId);
        Assert.False(meetingRow.IsTask);
        Assert.Equal(wontFit.Id, wontFitRow.TaskId);
        Assert.True(wontFitRow.IsTask);

        await vm.OpenTaskCommand.ExecuteAsync(taskRow);
        await vm.OpenTaskCommand.ExecuteAsync(wontFitRow);
        await vm.OpenTaskCommand.ExecuteAsync(meetingRow);

        Assert.Equal([scheduled.Id, wontFit.Id], opened);
    }

    [Fact]
    public async Task Moving_tasks_up_and_down_recalculates_slots_around_meetings_and_persists_for_the_day()
    {
        _h.Add("First task", due: At(15), effort: Effort.Medium);
        _h.Add("Second task", daysAgo: 1, effort: Effort.Medium);
        _h.Add("Third task", effort: Effort.Medium);
        // 10:00-10:30 gap, 10:30-11:00 meeting, 11:00-11:30 gap, 11:30-17:30 meeting -> 2 fit, 1 won't fit.
        var vm = Vm([Meeting("Standup", 10, 30, 11, 0), Meeting("All afternoon", 11, 30, 17, 30)]);

        await vm.LoadAsync();
        Assert.Equal(["First task", "Standup", "Second task", "All afternoon"], vm.Lines.Select(l => l.Title));
        Assert.Equal(["Third task"], vm.WontFit.Select(w => w.Title));

        var first = vm.Lines[0];
        var second = vm.Lines[2];
        var third = vm.WontFit[0];
        Assert.False(first.CanMoveUp);
        Assert.True(first.CanMoveDown);
        Assert.True(second.CanMoveUp);
        Assert.True(second.CanMoveDown);
        Assert.True(third.CanMoveUp);
        Assert.False(third.CanMoveDown);

        // Move "Second task" up past "First task" across the Standup meeting.
        await vm.MoveTaskUpCommand.ExecuteAsync(second);
        Assert.Equal(["Second task", "Standup", "First task", "All afternoon"], vm.Lines.Select(l => l.Title));
        Assert.Equal(["10:00–10:30", "10:30–11:00", "11:00–11:30", "11:30–17:30"], vm.Lines.Select(l => l.Time));

        // Promote "Third task" from Won't fit into Remaining today.
        await vm.MoveTaskUpCommand.ExecuteAsync(vm.WontFit[0]);
        Assert.Equal(["Second task", "Standup", "Third task", "All afternoon"], vm.Lines.Select(l => l.Title));
        Assert.Equal(["First task"], vm.WontFit.Select(w => w.Title));

        // Refreshing Today on the same day keeps the custom order.
        await vm.RefreshAsync();
        Assert.Equal(["Second task", "Standup", "Third task", "All afternoon"], vm.Lines.Select(l => l.Title));
        Assert.Equal(["First task"], vm.WontFit.Select(w => w.Title));

        // Moving to the next day resets the custom order back to default.
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await vm.RefreshAsync();
        Assert.Equal(["First task", "Second task", "Third task"], vm.Lines.Select(l => l.Title));
    }

    [Fact]
    public async Task MoveTaskToAsync_reorders_across_meetings_and_to_top_ignores_no_ops_and_persists_for_the_day()
    {
        var first = _h.Add("First task", due: At(15), effort: Effort.Medium);
        var second = _h.Add("Second task", daysAgo: 1, effort: Effort.Medium);
        var third = _h.Add("Third task", effort: Effort.Medium);
        // 10:00-10:30 gap, 10:30-11:00 meeting, 11:00-11:30 gap, 11:30-17:30 meeting -> 2 fit, 1 won't fit.
        var vm = Vm([Meeting("Standup", 10, 30, 11, 0), Meeting("All afternoon", 11, 30, 17, 30)]);
        await vm.LoadAsync();
        Assert.Equal(["First task", "Standup", "Second task", "All afternoon"], vm.Lines.Select(l => l.Title));
        Assert.Equal(["Third task"], vm.WontFit.Select(w => w.Title));

        // Dropping on itself or into its existing slot is a no-op with zero collection changes.
        var changes = 0;
        vm.Lines.CollectionChanged += (_, _) => changes++;
        vm.WontFit.CollectionChanged += (_, _) => changes++;
        Assert.False(vm.CanMoveTaskTo(first.Id, first.Id, insertAfter: false));
        Assert.False(vm.CanMoveTaskTo(first.Id, first.Id, insertAfter: true));
        Assert.False(vm.CanMoveTaskTo(first.Id, second.Id, insertAfter: false));
        Assert.False(vm.CanMoveTaskTo(second.Id, first.Id, insertAfter: true));
        Assert.False(vm.CanMoveTaskTo(Guid.NewGuid(), first.Id, insertAfter: false));
        await vm.MoveTaskToAsync(first.Id, first.Id, insertAfter: true);
        await vm.MoveTaskToAsync(first.Id, second.Id, insertAfter: false);
        Assert.Equal(0, changes);

        // Drag "First task" down across Standup to after "Second task".
        Assert.True(vm.CanMoveTaskTo(first.Id, second.Id, insertAfter: true));
        await vm.MoveTaskToAsync(first.Id, second.Id, insertAfter: true);
        Assert.Equal(["Second task", "Standup", "First task", "All afternoon"], vm.Lines.Select(l => l.Title));
        Assert.Equal(["10:00–10:30", "10:30–11:00", "11:00–11:30", "11:30–17:30"], vm.Lines.Select(l => l.Time));
        Assert.Equal(["Third task"], vm.WontFit.Select(w => w.Title));

        // Drag "Third task" from Won't fit all the way up to the top (before "Second task").
        Assert.True(vm.CanMoveTaskTo(third.Id, second.Id, insertAfter: false));
        await vm.MoveTaskToAsync(third.Id, second.Id, insertAfter: false);
        Assert.Equal(["Third task", "Standup", "Second task", "All afternoon"], vm.Lines.Select(l => l.Title));
        Assert.Equal(["10:00–10:30", "10:30–11:00", "11:00–11:30", "11:30–17:30"], vm.Lines.Select(l => l.Time));
        Assert.Equal(["First task"], vm.WontFit.Select(w => w.Title));

        // Refreshing Today on the same day keeps the dragged order.
        await vm.RefreshAsync();
        Assert.Equal(["Third task", "Standup", "Second task", "All afternoon"], vm.Lines.Select(l => l.Title));
        Assert.Equal(["First task"], vm.WontFit.Select(w => w.Title));

        // Moving to the next day resets the custom order back to default.
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await vm.RefreshAsync();
        Assert.Equal(["First task", "Second task", "Third task"], vm.Lines.Select(l => l.Title));
    }

    [Fact]
    public async Task Unchanged_refresh_keeps_rows_in_place_without_collection_changes()
    {
        _h.Add("First task", due: At(15), effort: Effort.Medium);
        _h.Add("Second task", effort: Effort.Large);
        var meeting = WithPeople("Standup", 11, 12, "Sam Rivers");
        var vm = Vm([meeting, Meeting("All afternoon", 12, 0, 17, 30)], copy: _ => true, recordMeetingActions: _ => Task.CompletedTask);
        await vm.LoadAsync();
        Assert.NotEmpty(vm.Lines);
        Assert.NotEmpty(vm.WontFit);

        var beforeLines = vm.Lines.ToList();
        var beforeWontFit = vm.WontFit.ToList();
        var changes = 0;
        vm.Lines.CollectionChanged += (_, _) => changes++;
        vm.WontFit.CollectionChanged += (_, _) => changes++;

        await vm.RefreshAsync();

        Assert.Equal(0, changes);
        for (var i = 0; i < beforeLines.Count; i++) Assert.Same(beforeLines[i], vm.Lines[i]);
        for (var i = 0; i < beforeWontFit.Count; i++) Assert.Same(beforeWontFit[i], vm.WontFit[i]);
    }
}
