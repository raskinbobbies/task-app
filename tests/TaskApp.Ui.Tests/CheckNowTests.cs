using System.Globalization;
using TaskApp.Extraction;
using TaskApp.Pipeline;
using TaskApp.Ui.Sync;

namespace TaskApp.Ui.Tests;

/// <summary>Now's Refresh: "Check for new mail now" (the header button and F5).</summary>
public sealed class CheckNowTests
{
    private sealed class Actions : IStatusActions
    {
        public int Checks;
        public TaskCompletionSource Running = new();
        public void OpenOutlook() { }
        public Task TryOutlookAgainAsync() => Task.CompletedTask;
        public string? PickModelFile() => null;
        public Task UseModelAsync(string path) => Task.CompletedTask;
        public Task RetrySkippedAsync() => Task.CompletedTask;
        public void ReadNow() { }
        public Task ClearSkippedAsync() => Task.CompletedTask;
        public Task CheckNowAsync()
        {
            Checks++;
            return Running.Task;
        }
    }

    private sealed class Model : IModelSetup
    {
        public long SizeBytes => 1;
        public void Dispose() { }
        public Task<string?> FindInstalledAsync(CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string> DownloadAsync(IProgress<ModelDownloadProgress> progress, CancellationToken ct) => Task.FromResult("");
        public Task<string> ImportAsync(string file, IProgress<ModelDownloadProgress> progress, CancellationToken ct) => Task.FromResult("");
    }

    private sealed class Handle : IDisposable
    {
        public bool Disposed;
        public void Dispose() => Disposed = true;
    }

    private readonly Actions _actions = new();
    private readonly List<(TimeSpan Delay, Action Run, Handle Handle)> _scheduled = [];
    private readonly List<(TimeSpan Delay, Action Run, Handle Handle)> _readingScheduled = [];
    private readonly StatusViewModel _status;
    private readonly ReadingViewModel _reading;
    private long _sequence;

    public CheckNowTests()
    {
        _status = new StatusViewModel(_actions, new Model())
        {
            After = (delay, run) =>
            {
                var h = new Handle();
                _scheduled.Add((delay, run, h));
                return h;
            },
        };
        _reading = new ReadingViewModel(new FakeClock(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero)), _ => { }, _ => { },
            (delay, run) =>
            {
                var h = new Handle();
                _readingScheduled.Add((delay, run, h));
                return h;
            }) { Culture = CultureInfo.InvariantCulture };
        _status.UseReading(_reading);
    }

    private void Feed(int queued = 0, SourceState? mail = null, bool polling = false)
    {
        var sources = mail is { } state ? new[] { new SourceStatus(StatusViewModel.MailSource, state, null, null) } : Array.Empty<SourceStatus>();
        var status = new PipelineStatus(sources, queued, null, 0, true, null, Polling: polling);
        _status.Update(status, ++_sequence);
        _reading.Update(status, _sequence);
    }

    [Fact]
    public async Task Each_press_checks_once_and_a_press_while_one_runs_does_nothing()
    {
        Assert.Equal("Check for new mail now (F5)", _status.CheckNowTip);
        var command = _status.CheckNowCommand;

        var first = command.ExecuteAsync();
        Assert.False(command.CanExecute(null)); // the button is off while it runs
        await command.ExecuteAsync();
        command.Execute(null);
        Assert.Equal(1, _actions.Checks);

        _actions.Running.SetResult();
        await first;
        Assert.True(command.CanExecute(null));

        await command.ExecuteAsync();
        Assert.Equal(2, _actions.Checks);
    }

    [Fact]
    public async Task Paused_reading_turns_it_off_and_says_why()
    {
        _actions.Running.SetResult();
        var raised = 0;
        _status.CheckNowCommand.CanExecuteChanged += (_, _) => raised++;

        _reading.Pause(PauseLength.OneHour);

        Assert.True(raised > 0);
        Assert.False(_status.CheckNowCommand.CanExecute(null));
        Assert.Equal("Reading is paused", _status.CheckNowTip);
        await _status.CheckNowCommand.ExecuteAsync();
        Assert.Equal(0, _actions.Checks);

        _reading.Resume();
        Assert.True(_status.CheckNowCommand.CanExecute(null));
        Assert.Equal("Check for new mail now (F5)", _status.CheckNowTip);
    }

    [Fact]
    public async Task A_failed_check_is_logged_and_the_button_comes_back()
    {
        _actions.Running.SetException(new InvalidOperationException("Test: Outlook gone"));

        await _status.CheckNowCommand.ExecuteAsync();

        Assert.Equal(1, _actions.Checks);
        Assert.True(_status.CheckNowCommand.CanExecute(null));
        Assert.Empty(_status.Lines);
    }

    [Fact]
    public async Task Manual_check_shows_checking_then_no_new_tasks_and_clears_itself()
    {
        var check = _status.CheckNowCommand.ExecuteAsync();
        Assert.Equal(StatusViewModel.CheckingText, Assert.Single(_status.Lines).Text);
        Assert.Equal(StatusViewModel.CheckingText, _status.Announcement);

        _actions.Running.SetResult();
        await check;
        Assert.Equal(StatusViewModel.CheckedNoNewText, Assert.Single(_status.Lines).Text);
        Assert.Equal(StatusViewModel.CheckedNoNewText, _status.Announcement);
        var notice = Assert.Single(_scheduled);
        Assert.Equal(StatusViewModel.CheckedNoticeLifetime, notice.Delay);

        notice.Run();
        Assert.Empty(_status.Lines);
        Assert.Null(_status.Announcement);
    }

    [Fact]
    public async Task A_second_manual_check_cancels_the_previous_notice_timer()
    {
        _actions.Running.SetResult();
        await _status.CheckNowCommand.ExecuteAsync();
        var firstTimer = Assert.Single(_scheduled);
        Assert.Equal(StatusViewModel.CheckedNoNewText, Assert.Single(_status.Lines).Text);

        _actions.Running = new TaskCompletionSource();
        var second = _status.CheckNowCommand.ExecuteAsync();
        Assert.True(firstTimer.Handle.Disposed);
        Assert.Equal(StatusViewModel.CheckingText, Assert.Single(_status.Lines).Text);

        _actions.Running.SetResult();
        await second;
        Assert.Equal(StatusViewModel.CheckedNoNewText, Assert.Single(_status.Lines).Text);
    }

    [Fact]
    public void Background_polls_stay_quiet_and_never_show_manual_refresh_lines()
    {
        Feed(mail: SourceState.Ok, polling: true);
        _readingScheduled.Single().Run();
        Assert.Equal(ReadingPhase.Checking, _reading.Phase);
        Assert.Empty(_status.Lines);

        Feed(mail: SourceState.Ok, polling: false);
        Assert.Empty(_status.Lines);
        Assert.Empty(_scheduled);
    }

    [Fact]
    public async Task Manual_check_that_queues_new_mail_hands_off_to_the_reading_line()
    {
        var check = _status.CheckNowCommand.ExecuteAsync();
        Assert.Equal(StatusViewModel.CheckingText, Assert.Single(_status.Lines).Text);

        Feed(queued: 2, mail: SourceState.Ok);
        Assert.Equal("Reading mail… 2 left", Assert.Single(_status.Lines).Text);

        _actions.Running.SetResult();
        await check;
        Assert.Equal("Reading mail… 2 left", Assert.Single(_status.Lines).Text);
        Assert.Empty(_scheduled);
    }

    [Fact]
    public async Task Manual_check_never_pretends_it_checked_when_Outlook_is_unavailable()
    {
        Feed(mail: SourceState.NotRunning);
        var check = _status.CheckNowCommand.ExecuteAsync();
        Assert.Contains(_status.Lines, l => l.Text == StatusViewModel.CheckingText);

        _actions.Running.SetResult();
        await check;
        Assert.DoesNotContain(_status.Lines, l => l.Text == StatusViewModel.CheckedNoNewText);
        Assert.Contains(_status.Lines, l => l.Text == "Outlook isn't running.");
        Assert.Empty(_scheduled);
    }
}
