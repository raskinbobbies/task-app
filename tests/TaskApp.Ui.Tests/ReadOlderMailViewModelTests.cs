using TaskApp.Pipeline;
using TaskApp.Ui.Settings;
using TaskApp.Ui.Sync;

namespace TaskApp.Ui.Tests;

public sealed class ReadOlderMailViewModelTests
{
    internal sealed class Reader
    {
        public TimeSpan? Asked;
        public int Starts;
        public IProgress<int>? Progress;
        public CancellationToken Token;
        public TaskCompletionSource<ReadBackResult> Done { get; } = new();
        public OlderMailReader.ReadBack Read => (lookback, progress, ct) =>
        {
            Asked = lookback;
            Progress = progress;
            Token = ct;
            Starts++;
            return Done.Task;
        };
    }

    [Fact]
    public void Starts_at_seven_days_and_keeps_the_choice_between_1_and_14()
    {
        var vm = new ReadOlderMailViewModel(new Reader().Read);
        Assert.Equal(7, vm.Days);
        Assert.Equal("7", vm.DaysText);

        vm.DaysText = "30";
        Assert.Equal((14, "14"), (vm.Days, vm.DaysText));
        vm.DaysText = "0";
        Assert.Equal((1, "1"), (vm.Days, vm.DaysText));
        vm.DaysText = "3";
        vm.DaysText = "abc"; // not a number: back to the last good value
        Assert.Equal((3, "3"), (vm.Days, vm.DaysText));
    }

    [Fact]
    public void The_drop_down_offers_1_2_3_7_and_14_days()
    {
        Assert.Equal(new[] { 1, 2, 3, 7, 14 }, ReadOlderMailViewModel.DayChoices.Select(c => c.Days));
        Assert.Equal(new[] { "1 day", "2 days", "3 days", "7 days", "14 days" }, ReadOlderMailViewModel.DayChoices.Select(c => c.Text));
        Assert.Contains(ReadOlderMailViewModel.DayChoices, c => c.Days == ReadOlderMailViewModel.DefaultDays);
    }

    [Fact]
    public async Task Shows_the_count_while_reading_then_the_result_and_disables_the_button_meanwhile()
    {
        var reader = new Reader();
        var vm = new ReadOlderMailViewModel(reader.Read);
        vm.Days = 3;

        var run = ((AsyncCommand)vm.ReadNow).ExecuteAsync();
        Assert.Equal(TimeSpan.FromDays(3), reader.Asked);
        Assert.True(vm.IsRunning);
        Assert.False(vm.ReadNow.CanExecute(null));
        Assert.True(vm.Stop.CanExecute(null));
        Assert.False(vm.CanEditDays);
        Assert.Equal("Reading mail from the last 3 days… Closing Settings doesn't stop it.", vm.Status);
        Assert.True(vm.Announce); // the start is announced

        reader.Progress!.Report(12);
        Assert.Equal("Reading mail from the last 3 days… 12 found so far. Closing Settings doesn't stop it.", vm.Status);
        Assert.False(vm.Announce); // a page's count is not

        reader.Done.SetResult(new ReadBackResult(14, ReadBackEnd.Done, null));
        await run;
        Assert.False(vm.IsRunning);
        Assert.True(vm.ReadNow.CanExecute(null));
        Assert.False(vm.Stop.CanExecute(null));
        Assert.Equal("Done: 14 new mails queued.", vm.Status);
        Assert.True(vm.Announce);
        Assert.True(vm.CanEditDays);
    }

    [Theory]
    [InlineData(0, ReadBackEnd.Done, null, "Done: nothing new in the last 7 days.")]
    [InlineData(1, ReadBackEnd.Done, null, "Done: 1 new mail queued.")]
    [InlineData(2, ReadBackEnd.Done, "\"Alerts\" can't be read.", "Done: 2 new mails queued. \"Alerts\" can't be read.")]
    [InlineData(0, ReadBackEnd.SourceNotRunning, "Outlook isn't running", "Outlook isn't running, so nothing was read.")]
    [InlineData(0, ReadBackEnd.Blocked, "denied", "Outlook is blocking mail bodies right now; try again later.")]
    [InlineData(4, ReadBackEnd.Partial, null, "Stopped early: 4 new mails queued. Press Read now again to continue.")]
    [InlineData(0, ReadBackEnd.Cancelled, null, "Stopped early: 0 new mails queued. Press Read now again to continue.")] // not the owner's Stop
    [InlineData(0, ReadBackEnd.Failed, "queue broke", "Couldn't read your mail: queue broke")]
    [InlineData(3, ReadBackEnd.Failed, "queue broke", "Stopped: queue broke 3 new mails queued before that.")]
    public async Task Ends_with_one_quiet_line(int added, ReadBackEnd end, string? message, string line)
    {
        var reader = new Reader();
        var vm = new ReadOlderMailViewModel(reader.Read);
        var run = ((AsyncCommand)vm.ReadNow).ExecuteAsync();
        reader.Done.SetResult(new ReadBackResult(added, end, message));
        await run;
        Assert.Equal(line, vm.Status);
    }

    [Fact]
    public void Without_mail_sync_the_button_is_off_and_the_line_says_why()
    {
        var vm = new ReadOlderMailViewModel((OlderMailReader.ReadBack?)null);
        Assert.False(vm.ReadNow.CanExecute(null));
        Assert.Equal("Task can't reach Outlook mail. See the status line on Now.", vm.Status);
    }

    [Fact]
    public void A_missing_model_is_noted_under_the_button_but_not_without_mail_sync()
    {
        var vm = new ReadOlderMailViewModel(new Reader().Read);
        Assert.Null(vm.ModelNote);
        vm.ModelMissing = true;
        Assert.Equal(ReadOlderMailViewModel.ModelMissingText, vm.ModelNote);
        Assert.True(vm.ReadNow.CanExecute(null)); // mail still queues
        vm.ModelMissing = false;
        Assert.Null(vm.ModelNote);

        var off = new ReadOlderMailViewModel((OlderMailReader.ReadBack?)null) { ModelMissing = true };
        Assert.Null(off.ModelNote);
    }

    [Fact]
    public async Task Closing_the_window_that_made_its_own_reader_cancels_the_read_without_a_message()
    {
        var vm = new ReadOlderMailViewModel(async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new ReadBackResult(0, ReadBackEnd.Done, null);
        });
        var run = ((AsyncCommand)vm.ReadNow).ExecuteAsync();
        vm.Dispose();
        await run;
        Assert.False(vm.IsRunning);
    }
}

/// <summary>The app-owned read: it outlives the Settings window, runs once at a time, and stops at Stop or exit.</summary>
public sealed class OlderMailReaderTests
{
    private static ReadOlderMailViewModelTests.Reader NewReader() => new();

    [Fact]
    public async Task A_read_goes_on_when_the_settings_window_closes_and_a_reopened_window_shows_it_running()
    {
        var read = NewReader();
        using var reader = new OlderMailReader(read.Read);
        var first = new ReadOlderMailViewModel(reader) { Days = 14 };
        var run = ((AsyncCommand)first.ReadNow).ExecuteAsync();
        read.Progress!.Report(5);

        first.Dispose(); // Settings closes
        Assert.False(read.Token.IsCancellationRequested);
        Assert.True(reader.IsRunning);

        var second = new ReadOlderMailViewModel(reader); // Settings opens again, mid-read
        Assert.True(second.IsRunning);
        Assert.False(second.ReadNow.CanExecute(null));
        Assert.False(second.CanEditDays);
        Assert.Equal(14, second.Days);
        Assert.Equal("Reading mail from the last 14 days… 5 found so far. Closing Settings doesn't stop it.", second.Status);

        read.Progress.Report(9);
        Assert.Contains("9 found so far", second.Status);
        read.Done.SetResult(new ReadBackResult(9, ReadBackEnd.Done, null));
        await run;
        Assert.False(second.IsRunning);
        Assert.Equal("Done: 9 new mails queued.", second.Status);
    }

    [Fact]
    public async Task A_second_start_while_one_runs_does_nothing()
    {
        var read = NewReader();
        using var reader = new OlderMailReader(read.Read);
        var run = reader.StartAsync(7);
        await reader.StartAsync(2); // returns at once: one read at a time
        Assert.Equal(1, read.Starts);
        Assert.Equal(TimeSpan.FromDays(7), read.Asked);
        Assert.Equal(7, reader.Days);

        // The window's own button is off too, so a second click is not even a command.
        var vm = new ReadOlderMailViewModel(reader);
        Assert.False(vm.ReadNow.CanExecute(null));

        read.Done.SetResult(new ReadBackResult(0, ReadBackEnd.Done, null));
        await run;
        Assert.False(reader.IsRunning);
    }

    [Fact]
    public async Task Stop_ends_the_read_with_a_line_that_says_what_was_queued()
    {
        var reader = new OlderMailReader(async (_, progress, ct) =>
        {
            progress.Report(3);
            await Task.Delay(Timeout.Infinite, ct);
            return new ReadBackResult(0, ReadBackEnd.Done, null);
        });
        var run = reader.StartAsync(7);
        Assert.Equal(3, reader.Found);
        reader.Stop();
        await run;
        Assert.False(reader.IsRunning);
        Assert.Equal("Stopped: 3 new mails queued before that.", reader.Result);
        reader.Dispose();
    }

    [Fact]
    public async Task Exit_cancels_the_read_and_the_task_ends_without_the_UI_thread()
    {
        var posted = new List<Action>(); // the UI thread is blocked at exit: nothing posted ever runs
        var read = NewReader();
        var reader = new OlderMailReader(read.Read, posted.Add);
        var changes = 0;
        reader.Changed += () => changes++;
        var run = reader.StartAsync(2);
        var seen = changes;

        reader.Dispose();
        Assert.True(read.Token.IsCancellationRequested);
        read.Done.SetResult(new ReadBackResult(1, ReadBackEnd.Cancelled, null));
        await run.WaitAsync(Patience.HangGuard); // would hang if it waited for the posted note of the end
        Assert.Equal(seen, changes);
        foreach (var a in posted.ToList()) a(); // even if the UI ran them late, nothing is raised
        Assert.Equal(seen, changes);
        await reader.StartAsync(2); // nothing starts after exit
        Assert.Equal(1, read.Starts);
    }

    [Fact]
    public async Task A_cancel_that_is_not_the_owners_Stop_says_stopped_early_and_stays_a_problem()
    {
        var read = NewReader();
        using var reader = new OlderMailReader(read.Read);
        var run = reader.StartAsync(7);
        read.Progress!.Report(4);
        read.Done.SetResult(new ReadBackResult(4, ReadBackEnd.Cancelled, null)); // Outlook restarted, the host was rebuilt
        await run;
        Assert.Equal("Stopped early: 4 new mails queued. Press Read now again to continue.", reader.Result);
        Assert.True(reader.ResultIsProblem);
        Assert.Equal(reader.Result, reader.EndText);
    }

    [Theory]
    [InlineData(ReadBackEnd.Done, false)]
    [InlineData(ReadBackEnd.Paused, false)]
    [InlineData(ReadBackEnd.Failed, true)]
    [InlineData(ReadBackEnd.Blocked, true)]
    [InlineData(ReadBackEnd.SourceNotRunning, true)]
    [InlineData(ReadBackEnd.Partial, true)]
    public async Task Every_end_leaves_an_end_line_for_Now_and_only_the_ones_to_act_on_are_problems(ReadBackEnd end, bool problem)
    {
        var read = NewReader();
        using var reader = new OlderMailReader(read.Read, clock: new ManualTimers());
        var run = reader.StartAsync(7);
        Assert.Null(reader.EndText); // nothing to say while it runs
        read.Done.SetResult(new ReadBackResult(2, end, "why"));
        await run;
        Assert.Equal(problem, reader.ResultIsProblem);
        Assert.Equal(reader.Result, reader.EndText);
        Assert.NotEqual("", reader.Result);
    }

    [Fact]
    public async Task A_success_end_line_goes_by_itself_and_a_problem_goes_when_dismissed()
    {
        var clock = new ManualTimers();
        var ok = new ReadOlderMailViewModelTests.Reader();
        using var good = new OlderMailReader(ok.Read, clock: clock);
        var run = good.StartAsync(7);
        ok.Done.SetResult(new ReadBackResult(3, ReadBackEnd.Done, null));
        await run;
        Assert.Equal("Done: 3 new mails queued.", good.EndText);
        clock.FireDue(); // the end line's timer, then the result's
        Assert.Null(good.EndText);
        Assert.Equal("", good.Result); // a later day doesn't open on yesterday's "Done"

        var bad = new ReadOlderMailViewModelTests.Reader();
        var badClock = new ManualTimers();
        using var failing = new OlderMailReader(bad.Read, clock: badClock);
        run = failing.StartAsync(7);
        bad.Done.SetResult(new ReadBackResult(0, ReadBackEnd.Failed, "queue broke"));
        await run;
        Assert.Equal("Couldn't read your mail: queue broke", failing.EndText);
        failing.DismissEnd();
        Assert.Null(failing.EndText);
        Assert.Equal("Couldn't read your mail: queue broke", failing.Result); // Settings still has it
        badClock.FireDue(); // an hour later it goes from Settings too
        Assert.Equal("", failing.Result);
    }

    [Fact]
    public async Task Starting_again_drops_the_old_result()
    {
        var pending = new Queue<TaskCompletionSource<ReadBackResult>>([new(), new()]);
        var clock = new ManualTimers();
        using var reader = new OlderMailReader((_, _, _) => pending.Dequeue().Task, clock: clock);
        var first = pending.Peek();
        var run = reader.StartAsync(7);
        first.SetResult(new ReadBackResult(1, ReadBackEnd.Failed, "x"));
        await run;
        Assert.NotEqual("", reader.Result);

        var second = pending.Peek();
        run = reader.StartAsync(7);
        Assert.Equal(("", null), (reader.Result, reader.EndText));
        clock.FireDue(); // the first read's timers were dropped: nothing from them touches the new read
        Assert.True(reader.IsRunning);
        second.SetResult(new ReadBackResult(2, ReadBackEnd.Done, null));
        await run;
        Assert.Equal("Done: 2 new mails queued.", reader.Result);
    }

    [Fact]
    public async Task A_pause_outranks_an_old_result_in_the_settings_line()
    {
        var read = NewReader();
        using var reader = new OlderMailReader(read.Read);
        var vm = new ReadOlderMailViewModel(reader);
        var run = ((AsyncCommand)vm.ReadNow).ExecuteAsync();
        read.Done.SetResult(new ReadBackResult(5, ReadBackEnd.Done, null));
        await run;
        Assert.Equal("Done: 5 new mails queued.", vm.Status);
        vm.Paused = true;
        Assert.Equal(ReadOlderMailViewModel.PausedText, vm.Status);
        vm.Paused = false;
        Assert.Equal("Done: 5 new mails queued.", vm.Status);
    }

    [Fact]
    public async Task A_read_that_throws_ends_with_a_plain_line()
    {
        using var reader = new OlderMailReader((_, _, _) => throw new InvalidOperationException("boom"));
        await reader.StartAsync(1);
        Assert.Equal("Couldn't read your mail. See the log.", reader.Result);
        Assert.False(reader.IsRunning);
    }

    [Fact]
    public async Task Progress_from_a_background_thread_is_posted_to_the_UI()
    {
        var posted = new List<Action>();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); // the second post: the read's end
        var read = NewReader();
        using var reader = new OlderMailReader(read.Read, a => { posted.Add(a); if (posted.Count == 2) ended.SetResult(); });
        var run = reader.StartAsync(7);
        read.Progress!.Report(4);
        Assert.Equal(0, reader.Found); // not applied until the UI thread runs it
        foreach (var a in posted.ToList()) a();
        Assert.Equal(4, reader.Found);

        read.Done.SetResult(new ReadBackResult(4, ReadBackEnd.Done, null));
        await ended.Task.WaitAsync(Patience.HangGuard);
        foreach (var a in posted.ToList().Skip(1)) a();
        await run;
        Assert.Equal("Done: 4 new mails queued.", reader.Result);
    }
}

public sealed class OlderMailStatusLineTests
{
    private sealed class Actions : IStatusActions
    {
        public void OpenOutlook() { }
        public Task TryOutlookAgainAsync() => Task.CompletedTask;
        public string? PickModelFile() => null;
        public Task UseModelAsync(string path) => Task.CompletedTask;
        public Task RetrySkippedAsync() => Task.CompletedTask;
        public void ReadNow() { }
        public Task ClearSkippedAsync() => Task.CompletedTask;
    }

    private sealed class Model : IModelSetup
    {
        public long SizeBytes => 2_500_000_000;
        public Task<string?> FindInstalledAsync(CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string> DownloadAsync(IProgress<TaskApp.Extraction.ModelDownloadProgress> progress, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> ImportAsync(string path, IProgress<TaskApp.Extraction.ModelDownloadProgress> progress, CancellationToken ct) => throw new NotSupportedException();
        public void Dispose() { }
    }

    [Fact]
    public async Task The_status_line_shows_the_read_with_Stop_until_it_ends()
    {
        var read = new ReadOlderMailViewModelTests.Reader();
        var clock = new ManualTimers();
        using var reader = new OlderMailReader(read.Read, clock: clock);
        var status = new StatusViewModel(new Actions(), new Model());
        status.UseOlderMail(reader);
        Assert.DoesNotContain(status.Lines, l => l.Id == StatusViewModel.OlderMailId);

        var run = reader.StartAsync(14);
        var line = Assert.Single(status.Lines, l => l.Id == StatusViewModel.OlderMailId);
        Assert.Equal("Reading mail from the last 14 days…", line.Text);
        Assert.Equal("Stop", line.ActionText);

        read.Progress!.Report(12);
        Assert.Same(line, status.Lines.Single(l => l.Id == StatusViewModel.OlderMailId)); // changed in place
        Assert.Equal("Reading mail from the last 14 days… 12 found so far.", line.Text);

        read.Done.SetResult(new ReadBackResult(12, ReadBackEnd.Done, null));
        await run;
        // A success says how it went, with nothing to press, and goes by itself.
        var end = status.Lines.Single(l => l.Id == StatusViewModel.OlderMailId);
        Assert.Equal(("Done: 12 new mails queued.", null, false), (end.Text, end.ActionText, end.IsProblem));
        clock.FireDue();
        Assert.DoesNotContain(status.Lines, l => l.Id == StatusViewModel.OlderMailId);
    }

    [Fact]
    public async Task A_read_that_failed_after_settings_closed_stays_on_Now_until_dismissed()
    {
        var read = new ReadOlderMailViewModelTests.Reader();
        var clock = new ManualTimers();
        using var reader = new OlderMailReader(read.Read, clock: clock);
        var status = new StatusViewModel(new Actions(), new Model());
        status.UseOlderMail(reader);
        var run = reader.StartAsync(14);
        read.Done.SetResult(new ReadBackResult(0, ReadBackEnd.SourceNotRunning, "Outlook isn't running"));
        await run;

        clock.FireDue(); // a success would be gone now
        var line = status.Lines.Single(l => l.Id == StatusViewModel.OlderMailId);
        Assert.Equal(("Outlook isn't running, so nothing was read.", "Dismiss", true), (line.Text, line.ActionText, line.IsProblem));
        line.Action!.Execute(null);
        Assert.DoesNotContain(status.Lines, l => l.Id == StatusViewModel.OlderMailId);
    }

    [Fact]
    public async Task Stop_on_the_status_line_stops_the_read()
    {
        var read = new ReadOlderMailViewModelTests.Reader();
        using var reader = new OlderMailReader(read.Read);
        var status = new StatusViewModel(new Actions(), new Model());
        status.UseOlderMail(reader);
        var run = reader.StartAsync(2);

        var line = status.Lines.Single(l => l.Id == StatusViewModel.OlderMailId);
        Assert.True(line.Action!.CanExecute(null));
        line.Action.Execute(null);
        Assert.True(read.Token.IsCancellationRequested);
        read.Done.SetResult(new ReadBackResult(0, ReadBackEnd.Cancelled, null));
        await run;
        Assert.Equal("Stopped: 0 new mails queued before that.", status.Lines.Single(l => l.Id == StatusViewModel.OlderMailId).Text);
    }
}
