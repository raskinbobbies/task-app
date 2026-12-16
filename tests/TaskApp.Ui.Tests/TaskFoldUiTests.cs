using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

public class TaskFoldUiTests : IDisposable
{
    private readonly Harness _h = new();
    private TaskDetailViewModel Vm() => new(_h.Core, _h.Clock);
    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task OpenFoldPicker_lists_only_other_open_tasks_and_filters_live_by_query()
    {
        var current = _h.Add("Draft Q3 memo");
        var budget = _h.Add("Review Q3 budget", requester: "Priya Nair");
        var hiring = _h.Add("Approve hiring plan", requester: "Jordan Lee");
        _h.Service.Done(_h.Add("Old finished budget").Id);

        var vm = Vm();
        await vm.OpenAsync(current.Id);
        Assert.True(vm.CanFold);
        Assert.False(vm.FoldPickerOpen);

        await vm.OpenFoldPickerCommand.ExecuteAsync();
        Assert.True(vm.FoldPickerOpen);
        Assert.Equal(2, vm.FoldCandidates.Count);
        Assert.DoesNotContain(vm.FoldCandidates, c => c.Id == current.Id);

        vm.FoldQuery = "budget";
        Assert.Equal(budget.Id, Assert.Single(vm.FoldCandidates).Id);
        vm.FoldQuery = "jordan";
        Assert.Equal(hiring.Id, Assert.Single(vm.FoldCandidates).Id);
        vm.FoldQuery = "nonexistent";
        Assert.True(vm.HasFoldEmpty);

        await vm.CancelFoldPickerCommand.ExecuteAsync();
        Assert.Equal((false, string.Empty, 0), (vm.FoldPickerOpen, vm.FoldQuery, vm.FoldCandidates.Count));
    }

    [Fact]
    public async Task FoldInto_navigates_to_target_shows_undo_refreshes_list_and_Undo_restores()
    {
        var source = _h.Add("Send appendix table");
        _h.Service.AddComment(source.Id, "Waiting on numbers");
        var target = _h.Add("Send board deck");

        var list = new AllTasksViewModel(_h.Core, clock: _h.Clock, debounce: TimeSpan.Zero);
        await list.OpenAsync();
        var vm = Vm();
        vm.UseList(list);
        vm.Beside = true;
        await vm.OpenAsync(source.Id);
        list.SelectShown(source.Id);

        await vm.OpenFoldPickerCommand.ExecuteAsync();
        await vm.FoldIntoCommand.ExecuteAsync(Assert.Single(vm.FoldCandidates, c => c.Id == target.Id));

        Assert.Equal((false, (Guid?)target.Id, true, "Folded into Send board deck · "),
            (vm.FoldPickerOpen, vm.TaskId, vm.HasUndo, vm.UndoText));
        Assert.Equal(["Folded: Send appendix table", "Waiting on numbers"], vm.Lines.Take(2).Select(l => l.Text));
        Assert.Equal((TaskState.Dropped, false), (_h.Store.Get(source.Id)!.State, _h.Store.Get(source.Id)!.NotMine));
        Assert.DoesNotContain(list.Rows, r => r.Id == source.Id);
        Assert.Equal(target.Id, list.SelectedId);

        await vm.UndoCommand.ExecuteAsync();

        Assert.Equal(((Guid?)source.Id, false, TaskState.Active, (Guid?)source.Id),
            (vm.TaskId, vm.HasUndo, _h.Store.Get(source.Id)!.State, list.SelectedId));
        Assert.Contains(list.Rows, r => r.Id == source.Id);
        Assert.DoesNotContain(_h.Service.History(target.Id), e => e.Kind == TaskEventKind.Comment);
    }

    [Fact]
    public async Task Closed_task_cannot_open_fold_picker()
    {
        var task = _h.Add("Closed task");
        _h.Service.Done(task.Id);
        var vm = Vm();
        await vm.OpenAsync(task.Id);

        Assert.False(vm.CanFold);
        Assert.False(vm.OpenFoldPickerCommand.CanExecute(null));
    }
}
