using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Now;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Tests;

public class UiStabilityTests
{
    private static readonly DateTimeOffset Now = new(2025, 12, 10, 10, 0, 0, TimeSpan.Zero);

    private sealed class StubClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class NoHotkeys : IHotkeyRegistrar
    {
        public HotkeyRefusal? TryApply(HotkeySlot slot, string hotkey) => null;
        public string? ProblemWith(HotkeySlot slot) => null;
    }

    [Fact]
    public async Task AsyncCommand_Execute_logs_fault_without_throwing_while_ExecuteAsync_throws()
    {
        var logged = new TaskCompletionSource<(string Context, Exception Ex)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prev = UiLog.Sink;
        UiLog.Sink = (ctx, ex) => logged.TrySetResult((ctx, ex));
        try
        {
            var cmd = new AsyncCommand(() => Task.FromException(new InvalidOperationException("boom")));
            cmd.Execute(null);
            var (context, ex) = await logged.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("command", context);
            Assert.IsType<InvalidOperationException>(ex);
            Assert.True(cmd.CanExecute(null));

            await Assert.ThrowsAsync<InvalidOperationException>(() => cmd.ExecuteAsync());
        }
        finally
        {
            UiLog.Sink = prev;
        }
    }

    [Fact]
    public async Task TriageViewModel_RefreshAsync_drops_stale_result_when_StartAsync_interleaves()
    {
        using var store = TaskStore.InMemory();
        var clock = new StubClock();
        var svc = new TaskService(store, new CoreOptions(), clock);
        var core = new CoreGateway(svc);
        var first = new TaskItem
        {
            Id = Guid.NewGuid(),
            Summary = "First ask",
            SourceKind = SourceKind.Email,
            SourceIds = ["m-1"],
            CreatedAt = Now.AddHours(-2),
            AskedAt = Now.AddHours(-2),
            State = TaskState.New,
            LastTouchedAt = Now.AddHours(-2),
        };
        store.Save(first);

        var vm = new TriageViewModel(core, clock);
        await vm.StartAsync();
        Assert.Equal(first.Id, vm.Current?.Id);

        // Hold Core so an earlier RefreshAsync reads stale state, then StartAsync starts a newer sitting.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = core.RunAsync(_ => { entered.SetResult(); gate.Task.GetAwaiter().GetResult(); return 0; });
        await entered.Task;

        var staleRefresh = vm.RefreshAsync();
        var freshStart = vm.StartAsync();

        // Decide the task before releasing so freshStart sees an empty queue while staleRefresh would have seen first.
        svc.Keep(first.Id);
        gate.SetResult();
        await Task.WhenAll(hold, staleRefresh, freshStart);

        Assert.False(vm.HasCurrent);
        Assert.True(vm.IsEmpty);
    }

    [Fact]
    public async Task SettingsViewModel_LoadCategoriesAsync_preserves_inline_rename()
    {
        using var store = TaskStore.InMemory();
        var clock = new StubClock();
        var svc = new TaskService(store, new CoreOptions(), clock);
        var core = new CoreGateway(svc);
        var fin = svc.AddCategory("Finance");
        svc.AddCategory("Hiring");

        using var vm = new SettingsViewModel(new AppSettings(), "settings.json", new NoHotkeys(),
            _ => { }, _ => { }, clock, core: core);
        await vm.LoadCategoriesAsync();

        var row = vm.Categories.Single(c => c.Id == fin.Id);
        await vm.StartRenameCategoryCommand.ExecuteAsync(row);
        row.EditName = "Finance & Ops";

        // Background CoreGateway.Changed reload must keep the active inline rename intact.
        svc.AddCategory("Legal");
        await vm.LoadCategoriesAsync();

        var after = vm.Categories.Single(c => c.Id == fin.Id);
        Assert.Same(row, after);
        Assert.True(after.IsRenaming);
        Assert.Equal("Finance & Ops", after.EditName);
        Assert.Contains(vm.Categories, c => c.Name == "Legal");
    }

    [Fact]
    public async Task TaskDetailViewModel_CanSetStatus_is_false_for_standalone_Waiting_task()
    {
        using var store = TaskStore.InMemory();
        var clock = new StubClock();
        var svc = new TaskService(store, new CoreOptions(), clock);
        var core = new CoreGateway(svc);
        var waiting = new TaskItem
        {
            Id = Guid.NewGuid(),
            Summary = "Confirm catering",
            Requester = "Sam Rivers",
            SourceKind = SourceKind.Email,
            SourceIds = ["sent-1"],
            Direction = TaskDirection.Waiting,
            State = TaskState.Active,
            CreatedAt = Now.AddHours(-1),
            AskedAt = Now.AddHours(-1),
            LastTouchedAt = Now.AddHours(-1),
        };
        store.Save(waiting);

        var vm = new TaskDetailViewModel(core, clock);
        Assert.False(vm.Beside);
        await vm.OpenAsync(waiting.Id);

        Assert.False(vm.CanSetStatus);
        Assert.False(vm.SetStatusCommand.CanExecute(null));
        Assert.False(vm.CanMore);
    }
}
