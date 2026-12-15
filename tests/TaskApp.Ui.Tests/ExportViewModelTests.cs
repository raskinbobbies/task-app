using TaskApp.Core;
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
}
