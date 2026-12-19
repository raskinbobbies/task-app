using TaskApp.Core;
using TaskApp.Core.Copilot;
using TaskApp.Ui.Export;

namespace TaskApp.Ui.Tests;

public class ExportViewModelTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly FakeFiles _files = new();

    public void Dispose() => _h.Dispose();

    private ExportViewModel Vm() => new(_h.Core, _files, _h.Clock, TimeZoneInfo.Utc);

    /// <summary>Records the calls. Set Path to null to act as a cancelled dialog; set Fail to break the write.</summary>
    private sealed class FakeFiles : IExportFiles
    {
        public string? Path { get; set; } = @"C:\Exports\tasks.csv";
        public Exception? Fail { get; set; }
        public Exception? DialogFail { get; set; }
        public string? Suggested { get; private set; }
        public int Writes { get; private set; }
        public string? Text { get; private set; }

        public string? PickPath(string suggestedName, ExportFormat format)
        {
            Suggested = suggestedName;
            if (DialogFail is not null) throw DialogFail;
            return Path;
        }

        public void Write(string path, string text, ExportFormat format)
        {
            if (Fail is not null) throw Fail;
            Writes++;
            Text = text;
        }
    }

    [Fact]
    public void Open_means_New_Active_and_Snoozed_and_Everything_is_all()
    {
        var tasks = new[]
        {
            _h.Add("New", TaskState.New), _h.Add("Active", TaskState.Active), _h.Add("Snoozed", TaskState.Snoozed),
            _h.Add("Done", TaskState.Done), _h.Add("Dropped", TaskState.Dropped),
        };

        Assert.Equal(3, ExportViewModel.Select(tasks, ExportScope.Open).Count);
        Assert.All(ExportViewModel.Select(tasks, ExportScope.Open), t => Assert.True(t.IsOpen));
        Assert.Equal(5, ExportViewModel.Select(tasks, ExportScope.Everything).Count);
    }

    [Fact]
    public void The_suggested_name_has_today_and_the_format_extension()
    {
        var vm = Vm();
        Assert.Equal("tasks-2025-12-10.csv", vm.SuggestedName);

        vm.Format = ExportFormat.Markdown;
        Assert.Equal("tasks-2025-12-10.md", vm.SuggestedName);
    }

    [Fact]
    public async Task A_CSV_export_writes_the_open_tasks_to_the_picked_file()
    {
        _h.Add("Open task", TaskState.Active);
        _h.Add("Done task", TaskState.Done);
        var vm = Vm();
        string? saved = null;
        vm.Saved += p => saved = p;

        var ok = await vm.ExportAsync();

        Assert.True(ok);
        Assert.Equal("tasks-2025-12-10.csv", _files.Suggested);
        Assert.Equal(1, _files.Writes);
        Assert.Contains("Open task", _files.Text);
        Assert.DoesNotContain("Done task", _files.Text);
        Assert.Equal(@"C:\Exports\tasks.csv", saved);
        Assert.Null(vm.Error);
        Assert.False(vm.Busy);
    }

    [Fact]
    public async Task Everything_as_Markdown_includes_done_tasks_in_their_own_table()
    {
        _h.Add("Open task", TaskState.Active);
        _h.Add("Done task", TaskState.Done);
        var vm = Vm();
        vm.Scope = ExportScope.Everything;
        vm.Format = ExportFormat.Markdown;

        Assert.True(await vm.ExportAsync());

        Assert.StartsWith("# Tasks", _files.Text);
        Assert.Contains("## Done (1)", _files.Text);
        Assert.Contains("Done task", _files.Text);
    }

    [Fact]
    public async Task A_cancelled_dialog_writes_nothing_and_shows_no_error()
    {
        _h.Add("Open task", TaskState.Active);
        _files.Path = null;
        var vm = Vm();

        var ok = await vm.ExportAsync();

        Assert.False(ok);
        Assert.Equal(0, _files.Writes);
        Assert.Null(vm.Error);
        Assert.False(vm.Busy);
    }

    [Fact]
    public async Task A_file_that_cant_be_written_shows_one_plain_line_and_does_not_throw()
    {
        _h.Add("Open task", TaskState.Active);
        _files.Fail = new IOException("The file is in use.");
        var vm = Vm();
        var saved = false;
        vm.Saved += _ => saved = true;

        var ok = await vm.ExportAsync();

        Assert.False(ok);
        Assert.False(saved);
        Assert.Equal(ExportViewModel.SaveFailed, vm.Error);
        Assert.False(vm.Busy);
    }

    [Fact]
    public async Task A_failed_Save_dialog_says_so_and_writes_nothing()
    {
        _h.Add("Open task", TaskState.Active);
        _files.DialogFail = new InvalidOperationException("dialog broke");
        var vm = Vm();

        Assert.False(await vm.ExportAsync());

        Assert.Equal(0, _files.Writes);
        Assert.Equal(ExportViewModel.DialogFailed, vm.Error);
        Assert.False(vm.Busy);
    }

    [Fact]
    public async Task No_permission_gives_the_same_line()
    {
        _h.Add("Open task", TaskState.Active);
        _files.Fail = new UnauthorizedAccessException("Access denied.");
        var vm = Vm();

        Assert.False(await vm.ExportAsync());

        Assert.Equal(ExportViewModel.SaveFailed, vm.Error);
    }

    [Fact]
    public async Task An_error_clears_when_the_next_export_works()
    {
        _h.Add("Open task", TaskState.Active);
        _files.Fail = new IOException("in use");
        var vm = Vm();
        await vm.ExportAsync();
        Assert.NotNull(vm.Error);

        _files.Fail = null;

        Assert.True(await vm.ExportAsync());
        Assert.Null(vm.Error);
    }

    [Fact]
    public async Task An_empty_list_still_writes_a_file_with_the_header()
    {
        var vm = Vm();

        Assert.True(await vm.ExportAsync());

        Assert.Equal(1, _files.Writes);
        Assert.StartsWith("Summary,State,", _files.Text);
        Assert.Single(_files.Text!.Split("\r\n", StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task Markdown_with_Include_updates_has_status_changes_and_comments_but_not_deleted_ones()
    {
        var task = _h.Add("Send the deck");
        _h.Service.SetProgress(task.Id, TaskProgress.Waiting);
        _h.Service.AddComment(task.Id, "Asked Sam for the numbers");
        var gone = _h.Service.AddComment(task.Id, "Secret opinion");
        _h.Service.DeleteComment(task.Id, gone.Seq);
        var vm = Vm();
        vm.Format = ExportFormat.Markdown;

        Assert.True(vm.IncludeUpdates);
        Assert.True(await vm.ExportAsync());

        Assert.Contains("**Updates: Send the deck**", _files.Text);
        Assert.Contains("Status: Waiting on someone", _files.Text);
        Assert.Contains("Asked Sam for the numbers", _files.Text);
        // Absolute stamps (the clock is 10:00 at UTC+1, the export zone is UTC), never "Today 09:00".
        Assert.Contains("- 2025-12-10 09:00 (comment): Asked Sam for the numbers", _files.Text);
        Assert.DoesNotContain("Today", _files.Text);
        Assert.DoesNotContain("Secret opinion", _files.Text);
        // Newest first: the comment came after the status.
        Assert.True(_files.Text!.IndexOf("Asked Sam") < _files.Text.IndexOf("Status: Waiting"));
    }

    [Fact]
    public async Task Markdown_with_Include_updates_off_has_no_updates()
    {
        var task = _h.Add("Send the deck");
        _h.Service.AddComment(task.Id, "Asked Sam for the numbers");
        var vm = Vm();
        vm.Format = ExportFormat.Markdown;
        vm.IncludeUpdates = false;

        Assert.True(await vm.ExportAsync());

        Assert.DoesNotContain("Updates", _files.Text);
        Assert.DoesNotContain("Asked Sam", _files.Text);
    }

    [Fact]
    public async Task CSV_has_the_status_and_never_the_comments_and_the_box_only_applies_to_Markdown()
    {
        var task = _h.Add("Send the deck");
        _h.Service.SetProgress(task.Id, TaskProgress.InProgress);
        _h.Service.AddComment(task.Id, "Asked Sam for the numbers");
        var vm = Vm();

        Assert.False(vm.UpdatesApply);
        Assert.True(await vm.ExportAsync());

        Assert.Contains("In progress", _files.Text);
        Assert.DoesNotContain("Asked Sam", _files.Text);
        vm.Format = ExportFormat.Markdown;
        Assert.True(vm.UpdatesApply);
    }

    [Fact]
    public void Updates_skip_the_history_marker_and_stamp_each_line_in_the_export_zone()
    {
        var task = _h.Add("Send the deck");
        var at = new DateTimeOffset(2025, 12, 9, 23, 30, 0, TimeSpan.Zero);
        TaskEvent Progress(long seq, TaskEventCause cause) => new()
        {
            Seq = seq, TaskId = task.Id, At = at.AddMinutes(seq), Kind = TaskEventKind.Progress, Cause = cause, Old = "none", New = "waiting",
        };
        // A backfill-cause line makes the timeline add a "History starts" marker above it.
        IReadOnlyList<TaskEvent> events = [Progress(2, TaskEventCause.Owner), Progress(1, TaskEventCause.Backfill)];

        var updates = ExportViewModel.UpdatesFor([task], _ => events, _h.Clock, TimeZoneInfo.CreateCustomTimeZone("Plus one", TimeSpan.FromHours(1), "Plus one", "Plus one"));

        var lines = updates[task.Id];
        Assert.Equal(2, lines.Count);
        Assert.All(lines, l => Assert.DoesNotContain("History starts", l.Text));
        Assert.Equal("2025-12-10 00:32", lines[0].When);
    }

    // Clock: Wed 10 December 2025 10:00 at UTC+1; the tests' zone is UTC, so today is 2025-12-10.
    private TaskItem DoneTask(string summary, int closedDaysAgo, bool noClosedAt = false, Guid? category = null)
    {
        var at = Harness.Wed10am.AddDays(-closedDaysAgo);
        var t = _h.Add(summary, TaskState.Done, daysAgo: 400) with
        {
            ClosedAt = noClosedAt ? null : at,
            LastTouchedAt = at,
            CategoryId = category,
        };
        _h.Store.Save(t);
        return t;
    }

    private ExportViewModel CopilotVm(Func<string, bool>? copy)
    {
        var vm = new ExportViewModel(_h.Core, _files, _h.Clock, TimeZoneInfo.Utc, copy);
        vm.ApplyCopilotDonePreset();
        return vm;
    }

    [Theory]
    [InlineData(ExportPeriod.LastMonth, new[] { "Today", "29 days ago" })]
    [InlineData(ExportPeriod.LastQuarter, new[] { "Today", "29 days ago", "89 days ago" })]
    [InlineData(ExportPeriod.LastYear, new[] { "Today", "29 days ago", "89 days ago", "364 days ago" })]
    [InlineData(ExportPeriod.AllTime, new[] { "Today", "29 days ago", "89 days ago", "364 days ago", "Two years ago" })]
    public void Done_keeps_the_done_tasks_closed_in_the_period_both_ends_included(ExportPeriod period, string[] expected)
    {
        var tasks = new[]
        {
            DoneTask("Today", 0), DoneTask("29 days ago", 29), DoneTask("89 days ago", 89),
            DoneTask("364 days ago", 364), DoneTask("Two years ago", 730),
            DoneTask("Just outside a month", 30),
            _h.Add("Still open"), _h.Add("Dropped", TaskState.Dropped),
        };

        var picked = ExportViewModel.Select(tasks, ExportScope.Done, period, Harness.Wed10am, TimeZoneInfo.Utc)
            .Select(t => t.Summary).Where(s => s != "Just outside a month").ToHashSet();

        Assert.Equal(expected.ToHashSet(), picked);
        Assert.Equal(period != ExportPeriod.LastMonth,
            ExportViewModel.Select(tasks, ExportScope.Done, period, Harness.Wed10am, TimeZoneInfo.Utc).Any(t => t.Summary == "Just outside a month"));
    }

    [Fact]
    public void Done_falls_back_to_the_last_touch_when_a_task_has_no_close_time()
    {
        var recent = DoneTask("Recent, no close time", 5, noClosedAt: true);
        var old = DoneTask("Old, no close time", 50, noClosedAt: true);

        var picked = ExportViewModel.Select([recent, old], ExportScope.Done, ExportPeriod.LastMonth, Harness.Wed10am, TimeZoneInfo.Utc);

        Assert.Equal(["Recent, no close time"], picked.Select(t => t.Summary));
        Assert.Equal(2, ExportViewModel.Select([recent, old], ExportScope.Done).Count); // the 2-argument form is all time
    }

    [Fact]
    public void The_suggested_name_for_done_tasks_has_the_period()
    {
        var vm = Vm();
        vm.Scope = ExportScope.Done;
        Assert.Equal("tasks-done-month-2025-12-10.csv", vm.SuggestedName);
        vm.Period = ExportPeriod.LastQuarter;
        vm.Format = ExportFormat.Markdown;
        Assert.Equal("tasks-done-quarter-2025-12-10.md", vm.SuggestedName);
        vm.Period = ExportPeriod.LastYear;
        Assert.Equal("tasks-done-year-2025-12-10.md", vm.SuggestedName);
        vm.Period = ExportPeriod.AllTime;
        Assert.Equal("tasks-done-all-2025-12-10.md", vm.SuggestedName);
        vm.Scope = ExportScope.Everything;
        Assert.Equal("tasks-2025-12-10.md", vm.SuggestedName);
    }

    [Fact]
    public async Task A_Markdown_export_of_done_tasks_writes_only_the_period()
    {
        DoneTask("Shipped the deck", 3);
        DoneTask("Shipped last spring", 200);
        _h.Add("Open task");
        var vm = Vm();
        vm.Scope = ExportScope.Done;
        vm.Format = ExportFormat.Markdown;

        Assert.True(await vm.ExportAsync());

        Assert.Equal("tasks-done-month-2025-12-10.md", _files.Suggested);
        Assert.Contains("Shipped the deck", _files.Text);
        Assert.DoesNotContain("Shipped last spring", _files.Text);
        Assert.DoesNotContain("Open task", _files.Text);
    }

    [Fact]
    public void The_Copilot_preset_picks_done_last_month_and_the_prompt_format()
    {
        var vm = Vm();
        vm.Scope = ExportScope.Everything;
        vm.Period = ExportPeriod.AllTime;

        vm.ApplyCopilotDonePreset();

        Assert.Equal((ExportScope.Done, ExportPeriod.LastMonth, ExportFormat.CopilotPrompt), (vm.Scope, vm.Period, vm.Format));
        Assert.True(vm.PeriodApplies);
        Assert.True(vm.IsCopilotFormat);
        Assert.True(vm.UpdatesApply);
        Assert.Equal("Copy prompt", vm.PrimaryActionText);
        Assert.Null(vm.Error);
        Assert.Null(vm.Notice);
    }

    [Fact]
    public void The_prompt_format_goes_with_done_tasks_only()
    {
        var vm = Vm();
        Assert.False(vm.PeriodApplies);
        Assert.Equal("Export…", vm.PrimaryActionText);

        vm.Format = ExportFormat.CopilotPrompt;
        Assert.Equal(ExportScope.Done, vm.Scope);

        vm.Scope = ExportScope.Open;
        Assert.Equal(ExportFormat.Markdown, vm.Format);
        Assert.False(vm.PeriodApplies);
        Assert.Equal("Export…", vm.PrimaryActionText);
    }

    [Fact]
    public async Task Copy_prompt_puts_the_done_tasks_on_the_clipboard_and_says_how_many()
    {
        var category = _h.Service.AddCategory("Finance");
        DoneTask("Sent the budget review", 2, category: category.Id);
        DoneTask("Fixed the onboarding checklist", 10);
        DoneTask("Too old for last month", 60);
        _h.Add("Open task");
        string? copied = null;
        var vm = CopilotVm(text => { copied = text; return true; });
        var saved = false;
        vm.Saved += _ => saved = true;

        Assert.True(await vm.ExportAsync());

        Assert.NotNull(copied);
        Assert.StartsWith("Summarize the work I completed in this period: Last month (2025-11-11 to 2025-12-10).", copied);
        Assert.Contains("- 2025-11-30 | Fixed the onboarding checklist | for Sam Rivers | medium effort", copied);
        Assert.Contains("- 2025-12-08 | Sent the budget review | for Sam Rivers | Finance | medium effort", copied);
        Assert.True(copied!.IndexOf("Fixed the onboarding") < copied.IndexOf("Sent the budget"));
        Assert.DoesNotContain("Too old", copied);
        Assert.DoesNotContain("Open task", copied);
        Assert.Equal("Copied prompt for 2 done tasks — paste it into Copilot.", vm.Notice);
        Assert.Null(vm.Error);
        Assert.Equal(0, _files.Writes);
        Assert.Null(_files.Suggested); // no Save dialog
        Assert.False(saved); // the window stays open to show the notice
    }

    [Fact]
    public async Task Copy_prompt_carries_the_updates_unless_the_box_is_off()
    {
        var task = DoneTask("Sent the budget review", 2);
        _h.Service.AddComment(task.Id, "Avery signed it off");
        string? copied = null;
        var vm = CopilotVm(text => { copied = text; return true; });

        Assert.True(await vm.ExportAsync());
        Assert.Contains("  - Update: 2025-12-10: Avery signed it off", copied);

        vm.IncludeUpdates = false;
        Assert.True(await vm.ExportAsync());
        Assert.DoesNotContain("Avery signed it off", copied);
    }

    [Fact]
    public async Task Copy_prompt_with_no_done_tasks_says_so_and_copies_nothing()
    {
        DoneTask("Too old", 60);
        var copies = 0;
        var vm = CopilotVm(_ => { copies++; return true; });

        Assert.False(await vm.ExportAsync());

        Assert.Equal(0, copies);
        Assert.Equal(ExportViewModel.NoDoneTasks, vm.Notice);
        Assert.Null(vm.Error);

        vm.Period = ExportPeriod.LastQuarter; // a new choice clears the old notice
        Assert.Null(vm.Notice);
        Assert.True(await vm.ExportAsync());
        Assert.Equal(1, copies);
    }

    [Fact]
    public async Task The_other_button_says_Close_after_a_copy_and_Cancel_after_a_new_choice()
    {
        DoneTask("Shipped", 1);
        var vm = CopilotVm(_ => true);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        Assert.Equal("Cancel", vm.SecondaryActionText);

        Assert.True(await vm.ExportAsync());

        Assert.Equal("Close", vm.SecondaryActionText);
        Assert.True(vm.NotBusy);
        Assert.Contains(nameof(ExportViewModel.NotBusy), raised);
        Assert.Contains(nameof(ExportViewModel.SecondaryActionText), raised);
        vm.Period = ExportPeriod.LastYear;
        Assert.Equal("Cancel", vm.SecondaryActionText);
    }

    [Theory]
    [InlineData(nameof(ExportViewModel.Scope))]
    [InlineData(nameof(ExportViewModel.Period))]
    [InlineData(nameof(ExportViewModel.Format))]
    [InlineData(nameof(ExportViewModel.IncludeUpdates))]
    public async Task A_new_choice_clears_the_error(string choice)
    {
        DoneTask("Shipped", 1);
        var vm = CopilotVm(_ => false);
        Assert.False(await vm.ExportAsync());
        Assert.NotNull(vm.Error);

        if (choice == nameof(ExportViewModel.Scope)) vm.Scope = ExportScope.Open;
        else if (choice == nameof(ExportViewModel.Period)) vm.Period = ExportPeriod.LastYear;
        else if (choice == nameof(ExportViewModel.Format)) vm.Format = ExportFormat.Csv;
        else vm.IncludeUpdates = false;

        Assert.Null(vm.Error);
    }

    [Fact]
    public async Task A_failed_copy_shows_the_error_and_no_notice()
    {
        DoneTask("Shipped", 1);
        var failing = CopilotVm(_ => false);
        Assert.False(await failing.ExportAsync());
        Assert.Equal(ExportViewModel.CopyFailed, failing.Error);
        Assert.Null(failing.Notice);

        var throwing = CopilotVm(_ => throw new InvalidOperationException("clipboard busy"));
        Assert.False(await throwing.ExportAsync());
        Assert.Equal(ExportViewModel.CopyFailed, throwing.Error);

        var none = CopilotVm(null);
        Assert.False(await none.ExportAsync());
        Assert.Equal(ExportViewModel.CopyFailed, none.Error);
    }

    [Fact]
    public async Task A_cut_prompt_says_how_many_of_the_done_tasks_went_in()
    {
        for (var i = 0; i < 400; i++)
            DoneTask($"Finished piece of work number {i} " + new string('w', 80), i % 30);
        string? copied = null;
        var vm = CopilotVm(text => { copied = text; return true; });

        Assert.True(await vm.ExportAsync());

        Assert.True(copied!.Length <= CopilotPrompts.DoneSummaryChars);
        Assert.Matches(@"^Copied prompt for \d+ of 400 done tasks \(cut to fit\) — paste it into Copilot, or export Markdown for all 400\.$", vm.Notice);
        Assert.Contains("more completed tasks omitted to fit prompt size", copied);
    }
}
