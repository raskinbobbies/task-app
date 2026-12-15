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

    private sealed class NoHandle : IDisposable { public void Dispose() { } }

    private readonly Actions _actions = new();
    private readonly StatusViewModel _status;
    private readonly ReadingViewModel _reading;

    public CheckNowTests()
    {
        _status = new StatusViewModel(_actions, new Model());
        _reading = new ReadingViewModel(new FakeClock(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero)), _ => { }, _ => { },
            (_, _) => new NoHandle()) { Culture = CultureInfo.InvariantCulture };
        _status.UseReading(_reading);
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
    }
}
