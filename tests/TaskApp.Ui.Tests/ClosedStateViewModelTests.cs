using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

public class ClosedStateViewModelTests : IDisposable
{
    private readonly Harness _h = new(new CoreOptions { TrackWaiting = true });

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task AllTasks_history_rows_flag_done_dropped_and_not_for_me_and_open_rows_stay_unmarked()
    {
        var open = _h.Add("Still open", due: Harness.Wed10am.AddDays(-1));
        var done = _h.Add("Finished work");
        var dropped = _h.Add("Abandoned work");
        var notMine = _h.Add("Someone else's work");
        _h.Service.Done(done.Id);
        _h.Service.Drop(dropped.Id);
        _h.Service.NotMine(notMine.Id);

        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock, debounce: TimeSpan.Zero);
        await vm.OpenAsync();
        await vm.SetHistoryAsync(true);

        var openRow = vm.Rows.Single(r => r.Id == open.Id);
        Assert.False(openRow.IsDone);
        Assert.False(openRow.IsDropped);
        Assert.False(openRow.IsClosedRow);
        Assert.Null(openRow.ClosedLabel);
        Assert.Equal(string.Empty, openRow.ClosedKind);
        Assert.Equal(TaskUrgency.Urgent, openRow.Urgency);

        var doneRow = vm.HistoryRows.Single(r => r.Id == done.Id);
        Assert.True(doneRow.IsDone);
        Assert.False(doneRow.IsDropped);
        Assert.Equal("Done", doneRow.ClosedLabel);
        Assert.Equal("Done", doneRow.ClosedKind);

        var droppedRow = vm.HistoryRows.Single(r => r.Id == dropped.Id);
        Assert.False(droppedRow.IsDone);
        Assert.True(droppedRow.IsDropped);
        Assert.Equal("Dropped", droppedRow.ClosedLabel);
        Assert.Equal("Dropped", droppedRow.ClosedKind);

        var notMineRow = vm.HistoryRows.Single(r => r.Id == notMine.Id);
        Assert.True(notMineRow.IsDropped);
        Assert.Equal("Not for me", notMineRow.ClosedLabel);
    }

    [Fact]
    public async Task AllTasks_list_rows_carry_the_same_closed_state_as_their_task_rows()
    {
        var open = _h.Add("Still open");
        var done = _h.Add("Finished work");
        var dropped = _h.Add("Abandoned work");
        _h.Service.Done(done.Id);
        _h.Service.Drop(dropped.Id);

        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock, debounce: TimeSpan.Zero);
        await vm.OpenAsync();
        await vm.SetHistoryAsync(true);

        var openRow = vm.ListRows.Single(r => r.Id == open.Id);
        Assert.False(openRow.IsClosed);
        Assert.False(openRow.IsDone);
        Assert.False(openRow.IsDropped);
        Assert.Null(openRow.ClosedLabel);

        var doneRow = vm.ListRows.Single(r => r.Id == done.Id);
        Assert.True(doneRow.IsClosed);
        Assert.True(doneRow.IsDone);
        Assert.False(doneRow.IsDropped);
        Assert.Equal("Done", doneRow.ClosedLabel);
        Assert.Equal("Done", doneRow.ClosedKind);

        var droppedRow = vm.ListRows.Single(r => r.Id == dropped.Id);
        Assert.True(droppedRow.IsClosed);
        Assert.False(droppedRow.IsDone);
        Assert.True(droppedRow.IsDropped);
        Assert.Equal("Dropped", droppedRow.ClosedLabel);
        Assert.Equal("Dropped", droppedRow.ClosedKind);
    }

    [Fact]
    public async Task TaskDetail_exposes_the_closed_state_and_pill_label()
    {
        var open = _h.Add("Open task");
        var done = _h.Add("Done task");
        var dropped = _h.Add("Dropped task");
        var notMine = _h.Add("Not my task");
        _h.Service.Done(done.Id);
        _h.Service.Drop(dropped.Id);
        _h.Service.NotMine(notMine.Id);

        var detail = new TaskDetailViewModel(_h.Core, _h.Clock);

        await detail.OpenAsync(open.Id);
        Assert.False(detail.IsDone);
        Assert.False(detail.IsDropped);
        Assert.False(detail.IsClosedTask);
        Assert.Null(detail.ClosedLabel);
        Assert.Equal(string.Empty, detail.ClosedKind);

        await detail.OpenAsync(done.Id);
        Assert.True(detail.IsDone);
        Assert.False(detail.IsDropped);
        Assert.True(detail.IsClosedTask);
        Assert.Equal("Done", detail.ClosedLabel);
        Assert.Equal("Done", detail.ClosedKind);

        await detail.OpenAsync(dropped.Id);
        Assert.False(detail.IsDone);
        Assert.True(detail.IsDropped);
        Assert.Equal("Dropped", detail.ClosedLabel);
        Assert.Equal("Dropped", detail.ClosedKind);

        await detail.OpenAsync(notMine.Id);
        Assert.True(detail.IsDropped);
        Assert.Equal("Not for me", detail.ClosedLabel);
    }

    [Fact]
    public async Task TaskDetail_pill_appears_when_an_open_task_is_closed()
    {
        var task = _h.Add("Soon finished");
        var detail = new TaskDetailViewModel(_h.Core, _h.Clock);
        await detail.OpenAsync(task.Id);
        Assert.False(detail.IsClosedTask);

        _h.Service.Done(task.Id);
        await detail.RefreshAsync();

        Assert.True(detail.IsDone);
        Assert.Equal("Done", detail.ClosedLabel);
    }
}
