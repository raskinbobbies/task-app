using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

public class TaskMailTests
{
    private static TaskItem Task(SourceKind kind, params string[] ids) => new()
    {
        Id = Guid.NewGuid(), Summary = "x", SourceKind = kind, SourceIds = ids, CreatedAt = Harness.Wed10am,
        AskedAt = Harness.Wed10am, LastTouchedAt = Harness.Wed10am,
    };

    [Fact]
    public void The_newest_email_source_id_without_its_ask_suffix_is_the_mail()
    {
        Assert.Equal("BBB2", TaskMail.IdOf(Task(SourceKind.Email, "AAA1", "BBB2#1")));
        Assert.Equal("AAA1", TaskMail.IdOf(Task(SourceKind.Email, "AAA1")));
    }

    [Theory]
    [InlineData(SourceKind.ManualCapture)]
    [InlineData(SourceKind.TeamsDigest)]
    [InlineData(SourceKind.Meeting)]
    [InlineData(SourceKind.Voice)]
    public void Only_email_tasks_have_a_mail(SourceKind kind) => Assert.Null(TaskMail.IdOf(Task(kind, "AAA1")));

    [Fact]
    public void No_source_id_means_no_mail() => Assert.Null(TaskMail.IdOf(Task(SourceKind.Email)));

    [Fact]
    public void Each_result_has_its_quiet_line_and_opened_has_none()
    {
        Assert.Null(TaskMail.Message(MailOpenResult.Opened));
        Assert.Equal("Outlook isn't running.", TaskMail.Message(MailOpenResult.NotRunning));
        Assert.StartsWith("Couldn't find that mail", TaskMail.Message(MailOpenResult.NotFound));
        Assert.Equal("Couldn't open that mail in Outlook.", TaskMail.Message(MailOpenResult.Unavailable));
    }
}

public class NowOpenInOutlookTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly FakeMailOpener _opener = new();

    private NowViewModel Vm(bool withOpener = true)
    {
        var vm = new NowViewModel(_h.Core, _h.Clock);
        vm.UseMailOpener(withOpener ? _opener : null);
        return vm;
    }

    [Fact]
    public async Task A_kept_mail_task_offers_the_button_and_opens_its_newest_mail()
    {
        var t = _h.Add("Send the Q3 numbers", sourceId: "AAA1");
        _h.Store.Save(t with { SourceIds = ["AAA1", "BBB2#1"] });
        var vm = Vm();
        await vm.RefreshAsync();

        Assert.True(vm.CanOpenInOutlook);
        await vm.OpenInOutlookCommand.ExecuteAsync();

        Assert.Equal(["BBB2"], _opener.Opened);
        Assert.False(vm.HasOpenMessage);
    }

    [Theory]
    [InlineData(SourceKind.ManualCapture)]
    [InlineData(SourceKind.TeamsDigest)]
    public async Task Captures_and_Teams_have_no_button(SourceKind kind)
    {
        _h.Add("Call the supplier", kind: kind, sourceId: "AAA1");
        var vm = Vm();
        await vm.RefreshAsync();

        Assert.False(vm.CanOpenInOutlook);
        Assert.False(vm.OpenInOutlookCommand.CanExecute(null));
    }

    [Fact]
    public async Task Without_an_opener_the_button_is_hidden()
    {
        _h.Add("Send the Q3 numbers", sourceId: "AAA1");
        var vm = Vm(withOpener: false);
        await vm.RefreshAsync();

        Assert.False(vm.CanOpenInOutlook);
    }

    [Fact]
    public async Task The_button_stays_while_a_focus_runs_and_after_it_ends()
    {
        _h.Add("Send the Q3 numbers", sourceId: "AAA1");
        var vm = Vm();
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();

        Assert.True(vm.IsRunning);
        Assert.True(vm.CanOpenInOutlook);
        await vm.OpenInOutlookCommand.ExecuteAsync();

        _h.Clock.Advance(TimeSpan.FromMinutes(11));
        vm.Tick();

        Assert.True(vm.IsEnded);
        Assert.True(vm.CanOpenInOutlook);
        await vm.OpenLatestInThreadCommand.ExecuteAsync();
        Assert.Equal(["AAA1"], _opener.Opened);
        Assert.Equal(["AAA1"], _opener.OpenedLatest);
    }

    [Theory]
    [InlineData(MailOpenResult.NotFound, "Couldn't find that mail in Outlook. It may have been moved or deleted.")]
    [InlineData(MailOpenResult.NotRunning, "Outlook isn't running.")]
    [InlineData(MailOpenResult.Unavailable, "Couldn't open that mail in Outlook.")]
    public async Task A_miss_shows_a_quiet_line_that_clears_on_the_next_try_and_does_not_touch_the_task(MailOpenResult result, string line)
    {
        _h.Add("Send the Q3 numbers", sourceId: "AAA1");
        _opener.Result = result;
        var vm = Vm();
        await vm.RefreshAsync();

        await vm.OpenInOutlookCommand.ExecuteAsync();
        Assert.Equal(line, vm.OpenMessage);
        Assert.False(vm.HasLoadError);
        Assert.True(vm.ShowCard);

        _opener.Result = MailOpenResult.Opened;
        await vm.OpenInOutlookCommand.ExecuteAsync();
        Assert.False(vm.HasOpenMessage);
    }

    [Fact]
    public async Task An_opener_that_throws_is_a_quiet_line_not_a_crash()
    {
        _h.Add("Send the Q3 numbers", sourceId: "AAA1");
        _opener.Throws = true;
        var vm = Vm();
        await vm.RefreshAsync();

        await vm.OpenInOutlookCommand.ExecuteAsync();

        Assert.Equal("Couldn't open that mail in Outlook.", vm.OpenMessage);
    }

    [Fact]
    public async Task The_line_goes_when_the_task_changes_and_a_slow_miss_lands_on_nothing_else()
    {
        _h.Add("First", daysAgo: 3, sourceId: "AAA1", due: Harness.Wed10am.AddDays(1));
        _h.Add("Second", daysAgo: 1, sourceId: "BBB2");
        _opener.Gate = new TaskCompletionSource<MailOpenResult>();
        var vm = Vm();
        await vm.RefreshAsync();
        var first = vm.TopId;

        var open = vm.OpenInOutlookCommand.ExecuteAsync();
        await vm.DoneCommand.ExecuteAsync(); // the owner moves on
        Assert.NotEqual(first, vm.TopId);
        _opener.Gate.SetResult(MailOpenResult.NotFound);
        await open;

        Assert.False(vm.HasOpenMessage);
    }

    [Fact]
    public async Task Open_waits_while_an_action_is_with_Core()
    {
        _h.Add("First", daysAgo: 3, sourceId: "AAA1");
        var vm = Vm();
        await vm.RefreshAsync();

        Task done;
        using (_h.HoldStore())
        {
            done = vm.DoneCommand.ExecuteAsync();
            Assert.False(vm.OpenInOutlookCommand.CanExecute(null));
            Assert.False(vm.OpenLatestInThreadCommand.CanExecute(null));
        }
        await done;
    }

    [Fact]
    public async Task Open_latest_in_thread_passes_mail_id_and_surfaces_failure_message()
    {
        var t = _h.Add("Send the Q3 numbers", sourceId: "AAA1");
        _h.Store.Save(t with { SourceIds = ["AAA1", "BBB2#1"] });
        var vm = Vm();
        await vm.RefreshAsync();

        Assert.True(vm.OpenLatestInThreadCommand.CanExecute(null));
        await vm.OpenLatestInThreadCommand.ExecuteAsync();
        Assert.Equal(["BBB2"], _opener.OpenedLatest);
        Assert.Empty(_opener.Opened);
        Assert.False(vm.HasOpenMessage);

        _opener.Result = MailOpenResult.NotFound;
        await vm.OpenLatestInThreadCommand.ExecuteAsync();
        Assert.Equal(TaskMail.Message(MailOpenResult.NotFound), vm.OpenMessage);
    }

    [Fact]
    public async Task TaskDetail_open_latest_in_thread_passes_mail_id_and_surfaces_failure_message()
    {
        var t = _h.Add("Send the Q3 numbers", sourceId: "AAA1");
        _h.Store.Save(t with { SourceIds = ["AAA1", "BBB2#1"] });
        var vm = new TaskDetailViewModel(_h.Core, _h.Clock);
        vm.UseMailOpener(_opener);
        await vm.OpenAsync(t.Id);

        Assert.True(vm.CanOpenInOutlook);
        Assert.True(vm.OpenLatestInThreadCommand.CanExecute(null));
        await vm.OpenLatestInThreadCommand.ExecuteAsync();
        Assert.Equal(["BBB2"], _opener.OpenedLatest);
        Assert.Empty(_opener.Opened);
        Assert.False(vm.HasNote);

        _opener.Result = MailOpenResult.NotRunning;
        await vm.OpenLatestInThreadCommand.ExecuteAsync();
        Assert.Equal(TaskMail.Message(MailOpenResult.NotRunning), vm.Note);
    }

    [Fact]
    public async Task RecordingMailOpener_records_latest_in_thread_distinctly()
    {
        var dir = Path.Combine(Path.GetTempPath(), "task-rec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var rec = new TaskApp.Ui.Testing.RecordingMailOpener(dir);
            Assert.Equal(MailOpenResult.Opened, await rec.OpenLatestInThreadAsync("M1", CancellationToken.None));
            Assert.Equal(["M1"], rec.OpenedLatest);
            Assert.Equal(["M1"], await File.ReadAllLinesAsync(Path.Combine(dir, TaskApp.Ui.Testing.RecordingMailOpener.OpenedLatestFile)));
            Assert.False(File.Exists(Path.Combine(dir, TaskApp.Ui.Testing.RecordingMailOpener.OpenedFile)));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Waiting_open_latest_in_thread_calls_opener_with_sent_id_and_surfaces_failure()
    {
        using var h = new Harness(new CoreOptions { TrackWaiting = true });
        var asked = Harness.Wed10am.AddDays(-3);
        var waiting = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Confirm catering numbers", State = TaskState.Active, Direction = TaskDirection.Waiting,
            SourceKind = SourceKind.Sent, SourceIds = ["SENT-1#to-sam"], Requester = "Sam Rivers",
            CreatedAt = asked, AskedAt = asked, LastTouchedAt = asked, ChaseAt = Harness.Wed10am.AddHours(-1),
        };
        h.Store.Save(waiting);
        var list = new AllTasksViewModel(h.Core, clock: h.Clock);
        list.UseMailOpener(_opener, _opener);
        await list.OpenAsync();
        var row = Assert.Single(list.WaitingRows);

        await list.OpenLatestWaitingCommand.ExecuteAsync(row);
        Assert.Equal(["SENT-1"], _opener.OpenedLatest);
        Assert.Empty(_opener.Opened);
        Assert.False(list.HasOpenMessage);

        _opener.Result = MailOpenResult.NotFound;
        await list.OpenLatestWaitingCommand.ExecuteAsync(row);
        Assert.Contains(TaskMail.Message(MailOpenResult.NotFound)!, list.OpenMessage);
    }

    public void Dispose() => _h.Dispose();
}

public class AllTasksOpenInOutlookTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly FakeMailOpener _opener = new();

    private async Task<AllTasksViewModel> Vm(bool withOpener = true)
    {
        var vm = new AllTasksViewModel(_h.Core);
        vm.UseMailOpener(withOpener ? _opener : null);
        await vm.OpenAsync();
        return vm;
    }

    [Fact]
    public async Task Mail_rows_have_the_button_and_captures_and_Teams_do_not()
    {
        _h.Add("Mail task", daysAgo: 4, sourceId: "AAA1");
        _h.Add("Capture", daysAgo: 3, kind: SourceKind.ManualCapture, sourceId: "CAP1");
        _h.Add("Teams", daysAgo: 2, kind: SourceKind.TeamsDigest, sourceId: "TEAMS#chat");
        var vm = await Vm();

        Assert.Equal(["Mail task"], vm.Rows.Where(r => r.HasMail).Select(r => r.Summary));
        Assert.Equal(3, vm.Rows.Count);
    }

    [Fact]
    public async Task Without_an_opener_no_row_has_a_button()
    {
        _h.Add("Mail task", sourceId: "AAA1");
        var vm = await Vm(withOpener: false);

        Assert.DoesNotContain(vm.Rows, r => r.HasMail);
    }

    [Fact]
    public async Task The_button_opens_that_rows_newest_mail()
    {
        var t = _h.Add("Mail task", sourceId: "AAA1");
        _h.Store.Save(t with { SourceIds = ["AAA1", "BBB2"] });
        var vm = await Vm();

        await vm.OpenInOutlookCommand.ExecuteAsync(vm.Rows.Single());

        Assert.Equal(["BBB2"], _opener.Opened);
        Assert.False(vm.HasOpenMessage);
    }

    [Fact]
    public async Task A_row_without_a_mail_or_no_row_opens_nothing()
    {
        _h.Add("Capture", kind: SourceKind.ManualCapture, sourceId: "CAP1");
        var vm = await Vm();

        await vm.OpenInOutlookCommand.ExecuteAsync(vm.Rows.Single());
        await vm.OpenInOutlookCommand.ExecuteAsync(null);

        Assert.Empty(_opener.Opened);
    }

    [Fact]
    public async Task A_miss_shows_one_quiet_line_and_the_list_stays()
    {
        _h.Add("Mail task", sourceId: "AAA1");
        _opener.Result = MailOpenResult.NotFound;
        var vm = await Vm();

        await vm.OpenInOutlookCommand.ExecuteAsync(vm.Rows.Single());

        Assert.Equal("“Mail task”: Couldn't find that mail in Outlook. It may have been moved or deleted.", vm.OpenMessage);
        Assert.False(vm.HasStatus); // not the red error line
        Assert.Single(vm.Rows);

        _opener.Result = MailOpenResult.Opened;
        await vm.OpenInOutlookCommand.ExecuteAsync(vm.Rows.Single());
        Assert.False(vm.HasOpenMessage);
    }

    [Fact]
    public async Task The_line_names_the_task_and_each_row_names_its_button()
    {
        _h.Add("Reply about the Tuesday call", sourceId: "AAA1");
        _opener.Result = MailOpenResult.NotRunning;
        var vm = await Vm();

        await vm.OpenInOutlookCommand.ExecuteAsync(vm.Rows.Single());

        Assert.Equal("“Reply about the Tuesday call”: Outlook isn't running.", vm.OpenMessage);
        Assert.Equal("Open the mail for Reply about the Tuesday call in Outlook", vm.Rows.Single().OpenName);
    }

    [Fact]
    public async Task A_refresh_that_still_lists_the_task_keeps_the_line()
    {
        _h.Add("Mail task", sourceId: "AAA1");
        _opener.Result = MailOpenResult.NotFound;
        var vm = await Vm();
        await vm.OpenInOutlookCommand.ExecuteAsync(vm.Rows.Single());

        await vm.RefreshAsync(); // ingest, timer or window activation

        Assert.True(vm.HasOpenMessage);
    }

    [Fact]
    public async Task A_slow_miss_after_a_refresh_still_lands_but_after_a_filter_change_it_is_dropped()
    {
        _h.Add("Mail task", sourceId: "AAA1");
        _h.Add("Other thing", daysAgo: 1, kind: SourceKind.ManualCapture, sourceId: "CAP1");
        _opener.Result = MailOpenResult.NotFound;
        _opener.Gate = new TaskCompletionSource<MailOpenResult>();
        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock, debounce: TimeSpan.Zero);
        vm.UseMailOpener(_opener);
        await vm.OpenAsync();

        var slow = vm.OpenInOutlookCommand.ExecuteAsync(vm.Rows.Single(r => r.HasMail));
        await vm.RefreshAsync();
        _opener.Gate.SetResult(MailOpenResult.NotFound);
        await slow;
        Assert.StartsWith("“Mail task”", vm.OpenMessage);

        // The same again, but the search leaves the list before Outlook answers.
        _opener.Gate = new TaskCompletionSource<MailOpenResult>();
        var late = vm.OpenInOutlookCommand.ExecuteAsync(vm.Rows.Single(r => r.HasMail));
        await vm.SetSearchAsync("Other");
        Assert.DoesNotContain(vm.Rows, r => r.HasMail);
        _opener.Gate.SetResult(MailOpenResult.NotFound);
        await late;

        Assert.False(vm.HasOpenMessage);
    }

    [Fact]
    public async Task The_line_goes_when_its_task_leaves_the_list_and_when_the_list_is_opened_again()
    {
        _h.Add("Mail task", sourceId: "AAA1");
        _h.Add("Other thing", daysAgo: 1, kind: SourceKind.ManualCapture, sourceId: "CAP1");
        _opener.Result = MailOpenResult.NotFound;
        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock, debounce: TimeSpan.Zero);
        vm.UseMailOpener(_opener);
        await vm.OpenAsync();
        await vm.OpenInOutlookCommand.ExecuteAsync(vm.Rows.Single(r => r.HasMail));
        Assert.True(vm.HasOpenMessage);

        await vm.SetSearchAsync("Other");
        Assert.False(vm.HasOpenMessage);

        await vm.SetSearchAsync(string.Empty);
        await vm.OpenInOutlookCommand.ExecuteAsync(vm.Rows.Single(r => r.HasMail));
        await vm.OpenAsync();
        Assert.False(vm.HasOpenMessage);
    }

    [Fact]
    public async Task History_rows_have_no_button()
    {
        var t = _h.Add("Finished mail task", sourceId: "AAA1");
        _h.Service.Done(t.Id);
        var vm = await Vm();
        vm.IncludeHistory = true;
        await vm.RefreshAsync();

        Assert.NotEmpty(vm.HistoryRows);
        Assert.DoesNotContain(vm.HistoryRows, r => r.HasMail);
    }

    public void Dispose() => _h.Dispose();
}
