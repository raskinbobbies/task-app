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
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class DummyRegistrar : IHotkeyRegistrar
    {
        public HotkeyRefusal? TryApply(HotkeySlot slot, string hotkey) => null;
        public string? ProblemWith(HotkeySlot slot) => null;
    }

    public void Dispose() => _h.Dispose();
}
