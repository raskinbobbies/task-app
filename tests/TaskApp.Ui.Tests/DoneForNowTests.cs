using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

public sealed class DoneForNowTests : IDisposable
{
    private readonly Harness _h = new();

    [Fact]
    public async Task Now_done_for_now_saves_note_status_snooze_stops_timer_and_undoes()
    {
        var first = _h.Add("Draft quarterly summary", due: Harness.Wed10am.AddHours(4));
        var second = _h.Add("Book review room", daysAgo: 1);
        var vm = new NowViewModel(_h.Core, _h.Clock);
        await vm.RefreshAsync();
        await vm.StartFocusCommand.ExecuteAsync(null);
        Assert.Equal(FocusState.Running, vm.Focus);

        await vm.DoneForNow.ToggleCommand.ExecuteAsync(null);
        Assert.True(vm.DoneForNow.IsOpen);
        Assert.Equal((TaskProgress.InProgress, DoneForNowWhen.Tomorrow, false), (vm.DoneForNow.Progress, vm.DoneForNow.When, vm.StartIsDefault));

        vm.DoneForNow.Note = "Sent draft — waiting on Sam";
        vm.DoneForNow.IsWaiting = true;
        await vm.DoneForNow.ConfirmCommand.ExecuteAsync(null);

        Assert.Equal((false, FocusState.Idle, second.Id, "Shifted"), (vm.DoneForNow.IsOpen, vm.Focus, vm.TopId, vm.UndoLabel));
        var shifted = _h.Service.Get(first.Id)!;
        Assert.Equal((TaskState.Snoozed, TaskProgress.Waiting, new DateTimeOffset(2025, 12, 11, 9, 0, 0, TimeSpan.FromHours(1))),
            (shifted.State, shifted.Progress, shifted.SnoozedUntil));
        Assert.Contains(_h.Service.History(first.Id), e => e.Kind == TaskEventKind.Comment && e.Text == "Sent draft — waiting on Sam");

        await vm.UndoCommand.ExecuteAsync(null);
        var restored = _h.Service.Get(first.Id)!;
        Assert.Equal((TaskState.Active, TaskProgress.None, (DateTimeOffset?)null, first.Id), (restored.State, restored.Progress, restored.SnoozedUntil, vm.TopId));
        Assert.DoesNotContain(_h.Service.History(first.Id), e => e.Kind == TaskEventKind.Comment);
    }

    [Fact]
    public void Resolve_until_handles_later_today_next_workday_and_next_week()
    {
        var tz = _h.Clock.LocalTimeZone;
        var fri10am = new DateTimeOffset(2025, 12, 12, 10, 0, 0, TimeSpan.FromHours(1));
        Assert.Equal(new DateTimeOffset(2025, 12, 12, 13, 0, 0, TimeSpan.FromHours(1)), DoneForNowViewModel.ResolveUntil(fri10am, 9, tz, DoneForNowWhen.LaterToday));
        Assert.Equal(new DateTimeOffset(2025, 12, 15, 9, 0, 0, TimeSpan.FromHours(1)), DoneForNowViewModel.ResolveUntil(fri10am, 9, tz, DoneForNowWhen.Tomorrow));
        Assert.Equal(new DateTimeOffset(2025, 12, 15, 9, 0, 0, TimeSpan.FromHours(1)), DoneForNowViewModel.ResolveUntil(Harness.Wed10am, 9, tz, DoneForNowWhen.NextWeek));
    }

    [Fact]
    public async Task Detail_done_for_now_shifts_and_undoes()
    {
        var item = _h.Add("Prepare vendor notes");
        var vm = new TaskDetailViewModel(_h.Core, _h.Clock);
        await vm.OpenAsync(item.Id);

        await vm.DoneForNow.ToggleCommand.ExecuteAsync(null);
        vm.DoneForNow.Note = "Halfway through";
        vm.DoneForNow.IsNextWeek = true;
        await vm.DoneForNow.ConfirmCommand.ExecuteAsync(null);

        Assert.Equal("Shifted · ", vm.UndoText);
        var updated = _h.Service.Get(item.Id)!;
        Assert.Equal((TaskState.Snoozed, TaskProgress.InProgress, new DateTimeOffset(2025, 12, 15, 9, 0, 0, TimeSpan.FromHours(1))),
            (updated.State, updated.Progress, updated.SnoozedUntil));
        Assert.Contains(vm.Lines, l => l.IsComment && l.Text == "Halfway through");

        await vm.UndoCommand.ExecuteAsync(null);
        var restored = _h.Service.Get(item.Id)!;
        Assert.Equal((TaskState.Active, TaskProgress.None), (restored.State, restored.Progress));
        Assert.DoesNotContain(vm.Lines, l => l.IsComment && l.Text == "Halfway through");
    }

    [Fact]
    public async Task Detail_not_for_me_drops_owed_task_and_undoes()
    {
        var item = _h.Add("Wrong team request");
        var vm = new TaskDetailViewModel(_h.Core, _h.Clock);
        await vm.OpenAsync(item.Id);
        Assert.True(vm.CanNotForMe);

        await vm.NotForMeCommand.ExecuteAsync(null);
        Assert.Equal((false, "Not for me · "), (vm.CanNotForMe, vm.UndoText));
        Assert.Equal((TaskState.Dropped, true), (_h.Service.Get(item.Id)!.State, _h.Service.Get(item.Id)!.NotMine));

        await vm.UndoCommand.ExecuteAsync(null);
        Assert.Equal((true, TaskState.Active, false), (vm.CanNotForMe, _h.Service.Get(item.Id)!.State, _h.Service.Get(item.Id)!.NotMine));
    }

    public void Dispose() => _h.Dispose();
}
