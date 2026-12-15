using System.Collections.Concurrent;
using System.IO;
using TaskApp.Core;
using TaskApp.Ui.Now;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Tests;

public sealed class FocusBridgeTests : IDisposable
{
    private readonly Harness _h = new();

    private NowViewModel Vm() => new(_h.Core, _h.Clock);

    private sealed class FakeOpener : IWorkspaceOpener
    {
        public ConcurrentQueue<(Guid Id, string Title, string? MailId)> Calls { get; } = new();
        public ConcurrentQueue<TaskStateUpdate> States { get; } = new();
        private readonly Func<int, Task<WorkspaceOpenResult>> _reply;
        private int _count;

        public FakeOpener(WorkspaceOpenResult result) : this(_ => Task.FromResult(result)) { }

        public FakeOpener(Func<int, Task<WorkspaceOpenResult>> reply) => _reply = reply;

        public Task<WorkspaceOpenResult> OpenTaskAsync(Guid taskId, string title, string? mailId, CancellationToken cancellationToken)
        {
            var n = Interlocked.Increment(ref _count);
            Calls.Enqueue((taskId, title, mailId));
            return _reply(n);
        }

        public Task SendTaskStateAsync(TaskStateUpdate update, CancellationToken cancellationToken)
        {
            States.Enqueue(update);
            return Task.CompletedTask;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> ready, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!ready())
        {
            if (Environment.TickCount64 >= deadline) throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Setting_off_starts_timer_without_calling_Focus()
    {
        _h.Add("Send the Q3 numbers", sourceId: "mail-1");
        var vm = Vm();
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();

        Assert.True(vm.IsRunning);
        Assert.Null(vm.FocusMessage);
        Assert.False(vm.HasFocusMessage);
    }

    [Fact]
    public async Task Start_calls_opener_once_with_sanitized_truncated_title_and_mail_id()
    {
        var longSummary = "Line one\r\nLine two\t\u0007 " + new string('x', 120);
        var task = _h.Add(longSummary, kind: SourceKind.Email, sourceId: "entry-abc#2");
        var opener = new FakeOpener(WorkspaceOpenResult.Opened);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.Calls.Count == 1);

        var call = Assert.Single(opener.Calls);
        Assert.Equal(task.Id, call.Id);
        Assert.Equal("entry-abc", call.MailId);
        Assert.True(call.Title.Length <= WorkspaceOpen.MaxTitleLength);
        Assert.StartsWith("Line one Line two ", call.Title);
        Assert.DoesNotContain('\r', call.Title);
        Assert.DoesNotContain('\n', call.Title);
        Assert.DoesNotContain('\u0007', call.Title);
    }

    [Fact]
    public async Task Start_omits_mail_id_for_non_mail_task()
    {
        var task = _h.Add("Call vendor about badge", kind: SourceKind.ManualCapture, sourceId: "cap-1");
        var opener = new FakeOpener(WorkspaceOpenResult.Opened);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.Calls.Count == 1);

        var call = Assert.Single(opener.Calls);
        Assert.Equal(task.Id, call.Id);
        Assert.Null(call.MailId);
    }

    [Fact]
    public async Task Keep_going_does_not_call_Focus()
    {
        _h.Add("Send the Q3 numbers");
        var opener = new FakeOpener(WorkspaceOpenResult.Opened);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.Calls.Count == 1);

        _h.Clock.Advance(NowViewModel.FocusLength);
        vm.Tick();
        Assert.True(vm.IsEnded);

        await vm.KeepGoingCommand.ExecuteAsync();
        await Task.Delay(50);

        Assert.True(vm.IsRunning);
        Assert.Single(opener.Calls);
    }

    [Theory]
    [InlineData(WorkspaceOpenResult.Opened, null)]
    [InlineData(WorkspaceOpenResult.Busy, null)]
    [InlineData(WorkspaceOpenResult.NotRunning, "Focus isn't running.")]
    [InlineData(WorkspaceOpenResult.NoAnswer, "Focus didn't answer.")]
    [InlineData(WorkspaceOpenResult.VersionMismatch, "Update Task or Focus to open views.")]
    public async Task Result_maps_to_expected_running_card_message(WorkspaceOpenResult result, string? expected)
    {
        _h.Add("Send the Q3 numbers");
        var gate = new TaskCompletionSource<WorkspaceOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opener = new FakeOpener(_ => gate.Task);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        // Start returns immediately without waiting for Focus.
        await vm.StartFocusCommand.ExecuteAsync();
        Assert.True(vm.IsRunning);
        Assert.Null(vm.FocusMessage);

        gate.SetResult(result);
        if (expected is not null)
            await WaitUntilAsync(() => vm.FocusMessage == expected);
        else
            await Task.Delay(50);

        Assert.Equal(expected, vm.FocusMessage);
        Assert.Equal(expected is not null, vm.HasFocusMessage);
    }

    [Fact]
    public async Task Late_reply_after_Stop_is_dropped()
    {
        _h.Add("Send the Q3 numbers");
        var gate = new TaskCompletionSource<WorkspaceOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opener = new FakeOpener(_ => gate.Task);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.Calls.Count == 1);
        await vm.StopFocusCommand.ExecuteAsync();

        gate.SetResult(WorkspaceOpenResult.NotRunning);
        await Task.Delay(50);

        Assert.True(vm.IsIdle);
        Assert.Null(vm.FocusMessage);
    }

    [Fact]
    public async Task Late_reply_from_first_attempt_after_Start_Stop_Start_is_dropped()
    {
        _h.Add("Send the Q3 numbers");
        var first = new TaskCompletionSource<WorkspaceOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<WorkspaceOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opener = new FakeOpener(n => n == 1 ? first.Task : second.Task);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.Calls.Count == 1);
        await vm.StopFocusCommand.ExecuteAsync();
        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.Calls.Count == 2);

        second.SetResult(WorkspaceOpenResult.Opened);
        await Task.Delay(30);
        first.SetResult(WorkspaceOpenResult.NotRunning);
        await Task.Delay(50);

        Assert.True(vm.IsRunning);
        Assert.Null(vm.FocusMessage);
    }

    [Fact]
    public void Settings_persists_OpenFocusOnStart_and_merges_hand_edits()
    {
        var dir = Path.Combine(Path.GetTempPath(), "task-focus-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var store = new SettingsStore(path);
            var loaded = store.Load().Settings;
            Assert.False(loaded.OpenFocusOnStart);

            var timers = new ManualTimers();
            var applied = new List<AppSettings>();
            using var vm = new SettingsViewModel(loaded, path, new DummyRegistrar(), store.Save, _ => { }, timers,
                findModel: _ => Task.FromResult<string?>(null));
            vm.Applied += applied.Add;

            Assert.False(vm.OpenFocusOnStart);
            vm.OpenFocusOnStart = true;

            Assert.True(vm.OpenFocusOnStart);
            Assert.True(Assert.Single(applied).OpenFocusOnStart);
            vm.Flush();

            var reloaded = store.Load().Settings;
            Assert.True(reloaded.OpenFocusOnStart);

            // External hand edit turns it back off.
            vm.Reload(reloaded with { OpenFocusOnStart = false });
            Assert.False(vm.OpenFocusOnStart);
            Assert.Equal("Connect with Focus", SettingsViewModel.OpenFocusOnStartLabel);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Task_state_pushes_running_ended_keep_going_and_stop_with_latest_comment()
    {
        var task = _h.Add("Send the Q3 numbers");
        _h.Service.AddComment(task.Id, "First note");
        _h.Service.AddComment(task.Id, "Line 1\r\nLine 2 " + new string('z', 220));
        var opener = new FakeOpener(WorkspaceOpenResult.Opened);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        var expectedEndsAt = _h.Clock.GetUtcNow() + NowViewModel.FocusLength;
        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.States.Count == 1);

        var running = Assert.Single(opener.States);
        Assert.Equal(TaskStateKind.Running, running.State);
        Assert.Equal(task.Id, running.TaskId);
        Assert.Equal("Send the Q3 numbers", running.Title);
        Assert.Equal(expectedEndsAt, running.EndsAt);
        Assert.NotNull(running.NextStep);
        Assert.True(running.NextStep!.Length <= WorkspaceOpen.MaxNextStepLength);
        Assert.StartsWith("Line 1 Line 2 ", running.NextStep);

        _h.Clock.Advance(NowViewModel.FocusLength);
        vm.Tick();
        await WaitUntilAsync(() => opener.States.Count == 2);

        var ended = opener.States.ElementAt(1);
        Assert.Equal(TaskStateKind.Ended, ended.State);
        Assert.Equal(task.Id, ended.TaskId);
        Assert.Null(ended.EndsAt);
        Assert.Equal(running.NextStep, ended.NextStep);

        var nextEndsAt = _h.Clock.GetUtcNow() + NowViewModel.FocusLength;
        await vm.KeepGoingCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.States.Count == 3);

        var kept = opener.States.ElementAt(2);
        Assert.Equal(TaskStateKind.Running, kept.State);
        Assert.Equal(nextEndsAt, kept.EndsAt);
        Assert.Single(opener.Calls); // KeepGoing never calls open-task again

        await vm.StopFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.States.Count == 4);

        var idle = opener.States.ElementAt(3);
        Assert.Equal(TaskStateKind.Idle, idle.State);
        Assert.Equal(task.Id, idle.TaskId);
    }

    [Fact]
    public async Task Task_state_pushes_idle_on_Done_and_Snooze()
    {
        var first = _h.Add("First task");
        var second = _h.Add("Second task");
        var opener = new FakeOpener(WorkspaceOpenResult.Opened);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        var activeId = vm.TopId!.Value;
        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.States.Count == 1);
        Assert.Null(opener.States.ElementAt(0).NextStep);

        await vm.DoneCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.States.Count == 2);
        Assert.Equal(TaskStateKind.Idle, opener.States.ElementAt(1).State);
        Assert.Equal(activeId, opener.States.ElementAt(1).TaskId);

        var secondId = vm.TopId!.Value;
        Assert.True(secondId == first.Id || secondId == second.Id);
        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.States.Count == 3);

        await vm.SnoozeCommand.ExecuteAsync(vm.SnoozeChoices()[0]);
        await WaitUntilAsync(() => opener.States.Count == 4);
        Assert.Equal(TaskStateKind.Idle, opener.States.ElementAt(3).State);
        Assert.Equal(secondId, opener.States.ElementAt(3).TaskId);
    }

    [Fact]
    public async Task Task_state_pushes_idle_when_focused_task_is_completed_externally()
    {
        var task = _h.Add("Finish report");
        var opener = new FakeOpener(WorkspaceOpenResult.Opened);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.States.Count == 1);

        _h.Service.Done(task.Id);
        await vm.RefreshAsync();
        await WaitUntilAsync(() => opener.States.Count == 2);

        Assert.True(vm.IsIdle || vm.IsEmpty);
        Assert.Equal(TaskStateKind.Idle, opener.States.ElementAt(1).State);
        Assert.Equal(task.Id, opener.States.ElementAt(1).TaskId);
    }

    private sealed class DummyRegistrar : IHotkeyRegistrar
    {
        public HotkeyRefusal? TryApply(HotkeySlot slot, string hotkey) => null;
        public string? ProblemWith(HotkeySlot slot) => null;
    }

    public void Dispose() => _h.Dispose();
}
