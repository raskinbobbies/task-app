using System.Collections.Concurrent;
using TaskApp.Core;
using TaskApp.Ui.Now;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Tests;

public sealed class StartAnyTaskTests : IDisposable
{
    private readonly Harness _h = new();

    private NowViewModel Vm() => new(_h.Core, _h.Clock);

    private sealed class FakeOpener : IWorkspaceOpener
    {
        public bool IsAvailable { get; set; } = true;
        public ConcurrentQueue<(Guid Id, string Title, string? MailId)> Calls { get; } = new();
        public ConcurrentQueue<TaskStateUpdate> States { get; } = new();
        private readonly Func<int, Task<WorkspaceOpenResult>> _reply;
        private int _count;

        public FakeOpener(WorkspaceOpenResult result = WorkspaceOpenResult.Opened) : this(_ => Task.FromResult(result)) { }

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

        public Task SendTaskDoneAsync(Guid taskId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendTaskReopenedAsync(Guid taskId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendThemeAsync(ThemeMode theme, CancellationToken cancellationToken) => Task.CompletedTask;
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
    public async Task StartTaskAsync_on_non_top_active_task_pins_it_starts_timer_and_pushes_Focus_bridge()
    {
        var top1 = _h.Add("Urgent board deck", due: Harness.Wed10am.AddHours(2), sourceId: "mail-1");
        var second = _h.Add("Review vendor quote", due: Harness.Wed10am.AddDays(4), sourceId: "mail-2");
        var opener = new FakeOpener();
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();
        Assert.Equal(top1.Id, vm.TopId);

        var started = await vm.StartTaskAsync(second.Id);

        Assert.True(started);
        Assert.Equal(second.Id, vm.TopId);
        Assert.Equal("Review vendor quote", vm.Summary);
        Assert.True(vm.IsRunning);
        Assert.Equal("10:00", vm.FocusRemainingText);
        Assert.Contains(vm.UpNext, r => r.Id == top1.Id);
        Assert.DoesNotContain(vm.UpNext, r => r.Id == second.Id);

        await WaitUntilAsync(() => opener.Calls.Count == 1 && opener.States.Count == 1);
        var openCall = Assert.Single(opener.Calls);
        Assert.Equal((second.Id, "Review vendor quote", "mail-2"), openCall);
        var state = Assert.Single(opener.States);
        Assert.Equal(TaskStateKind.Running, state.State);
        Assert.Equal(second.Id, state.TaskId);
    }

    [Fact]
    public async Task StartTaskAsync_on_snoozed_and_new_tasks_wakes_via_Keep_pins_and_starts_timer()
    {
        _h.Add("Top active task", due: Harness.Wed10am.AddHours(1));
        var snoozed = _h.Add("Snoozed follow-up", due: Harness.Wed10am.AddDays(5));
        _h.Service.Snooze(snoozed.Id, Harness.Wed10am.AddDays(1));
        Assert.Equal(TaskState.Snoozed, _h.Service.Get(snoozed.Id)!.State);

        var vm = Vm();
        await vm.RefreshAsync();

        Assert.True(await vm.StartTaskAsync(snoozed.Id));
        Assert.Equal(TaskState.Active, _h.Service.Get(snoozed.Id)!.State);
        Assert.Null(_h.Service.Get(snoozed.Id)!.SnoozedUntil);
        Assert.Equal(snoozed.Id, vm.TopId);
        Assert.True(vm.IsRunning);

        var triage = _h.Add("New triage ask", TaskState.New);
        Assert.True(await vm.StartTaskAsync(triage.Id));
        Assert.Equal(TaskState.Active, _h.Service.Get(triage.Id)!.State);
        Assert.Equal(triage.Id, vm.TopId);
        Assert.True(vm.IsRunning);
    }

    [Fact]
    public async Task StartTaskAsync_while_running_another_task_switches_resets_timer_and_pushes_for_new_task()
    {
        var taskA = _h.Add("First task", due: Harness.Wed10am.AddHours(2), sourceId: "mail-a");
        var taskB = _h.Add("Second task", due: Harness.Wed10am.AddDays(3), sourceId: "mail-b");
        var firstGate = new TaskCompletionSource<WorkspaceOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opener = new FakeOpener(n => n == 1 ? firstGate.Task : Task.FromResult(WorkspaceOpenResult.Opened));
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.Calls.Count == 1);
        Assert.Equal(taskA.Id, vm.TopId);

        _h.Clock.Advance(TimeSpan.FromMinutes(4));
        vm.Tick();
        Assert.Equal("6:00", vm.FocusRemainingText);

        var expectedEndsAt = _h.Clock.GetUtcNow() + NowViewModel.FocusLength;
        Assert.True(await vm.StartTaskAsync(taskB.Id));

        Assert.Equal(taskB.Id, vm.TopId);
        Assert.True(vm.IsRunning);
        Assert.Equal("10:00", vm.FocusRemainingText);

        await WaitUntilAsync(() => opener.Calls.Count == 2 && opener.States.Count == 1);
        var secondCall = opener.Calls.ElementAt(1);
        Assert.Equal((taskB.Id, "Second task", "mail-b"), secondCall);
        var state = Assert.Single(opener.States);
        Assert.Equal(TaskStateKind.Running, state.State);
        Assert.Equal(taskB.Id, state.TaskId);
        Assert.Equal(expectedEndsAt, state.EndsAt);

        // Late failure from taskA's attempt must not show on taskB.
        firstGate.SetResult(WorkspaceOpenResult.NotRunning);
        await Task.Delay(50);
        Assert.Null(vm.FocusMessage);
    }

    [Fact]
    public async Task StopFocusCommand_after_non_top_task_returns_Now_to_top_ranked_task()
    {
        var top1 = _h.Add("Urgent board deck", due: Harness.Wed10am.AddHours(2));
        var second = _h.Add("Low priority cleanup", due: Harness.Wed10am.AddDays(6));
        var opener = new FakeOpener();
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();
        Assert.Equal(top1.Id, vm.TopId);

        Assert.True(await vm.StartTaskAsync(second.Id));
        Assert.Equal(second.Id, vm.TopId);
        Assert.True(vm.IsRunning);
        await WaitUntilAsync(() => opener.States.Count == 1);

        await vm.StopFocusCommand.ExecuteAsync();

        Assert.True(vm.IsIdle);
        Assert.Equal(top1.Id, vm.TopId);
        await WaitUntilAsync(() => opener.States.Count == 2);
        var idle = opener.States.ElementAt(1);
        Assert.Equal(TaskStateKind.Idle, idle.State);
        Assert.Equal(second.Id, idle.TaskId);
    }

    [Fact]
    public async Task StartTaskAsync_returns_false_for_missing_closed_or_waiting_tasks()
    {
        var active = _h.Add("Active owed task");
        var done = _h.Add("Done task");
        _h.Service.Done(done.Id);
        var dropped = _h.Add("Dropped task");
        _h.Service.Drop(dropped.Id);
        var waiting = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Waiting on Sam", Requester = "Sam Rivers",
            Direction = TaskDirection.Waiting, State = TaskState.Active, SourceKind = SourceKind.Email,
            SourceIds = ["sent-1"], CreatedAt = Harness.Wed10am, AskedAt = Harness.Wed10am, LastTouchedAt = Harness.Wed10am,
        };
        _h.Store.Save(waiting);

        var vm = Vm();
        await vm.RefreshAsync();

        Assert.False(await vm.StartTaskAsync(Guid.NewGuid()));
        Assert.False(await vm.StartTaskAsync(done.Id));
        Assert.False(await vm.StartTaskAsync(dropped.Id));
        Assert.False(await vm.StartTaskAsync(waiting.Id));
        Assert.True(vm.IsIdle);
        Assert.Equal(active.Id, vm.TopId);
    }

    [Fact]
    public async Task TaskDetailViewModel_CanStart_matches_open_owed_tasks_and_StartCommand_raises_StartRequested()
    {
        var active = _h.Add("Active owed");
        var snoozed = _h.Add("Snoozed owed");
        _h.Service.Snooze(snoozed.Id, Harness.Wed10am.AddDays(1));
        var triage = _h.Add("New owed", TaskState.New);
        var done = _h.Add("Done owed");
        _h.Service.Done(done.Id);
        var dropped = _h.Add("Dropped owed");
        _h.Service.Drop(dropped.Id);
        var waiting = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Waiting ask", Requester = "Sam Rivers",
            Direction = TaskDirection.Waiting, State = TaskState.Active, SourceKind = SourceKind.Email,
            SourceIds = ["sent-2"], CreatedAt = Harness.Wed10am, AskedAt = Harness.Wed10am, LastTouchedAt = Harness.Wed10am,
        };
        _h.Store.Save(waiting);

        var detail = new TaskDetailViewModel(_h.Core, _h.Clock);
        Guid? requested = null;
        detail.StartRequested += id => requested = id;

        Assert.False(detail.CanStart);
        Assert.False(detail.StartCommand.CanExecute(null));

        foreach (var openOwed in new[] { active, snoozed, triage })
        {
            await detail.OpenAsync(openOwed.Id);
            Assert.True(detail.CanStart);
            Assert.True(detail.StartCommand.CanExecute(null));
        }

        await detail.OpenAsync(active.Id);
        await detail.StartCommand.ExecuteAsync();
        Assert.Equal(active.Id, requested);

        foreach (var blocked in new[] { waiting, done, dropped })
        {
            await detail.OpenAsync(blocked.Id);
            Assert.False(detail.CanStart);
            Assert.False(detail.StartCommand.CanExecute(null));
        }
    }

    public void Dispose() => _h.Dispose();
}
