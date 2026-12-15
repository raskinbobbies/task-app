using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

/// <summary>Which row of the wide list is selected, and which task it asks for. Fictional data only.</summary>
public class AllTasksSelectionTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly List<Guid?> _shown = [];

    public void Dispose() => _h.Dispose();

    private async Task<AllTasksViewModel> Open(params string[] summaries)
    {
        foreach (var (summary, i) in summaries.Select((s, i) => (s, i))) _h.Add(summary, daysAgo: i);
        var vm = new AllTasksViewModel(_h.Core, debounce: TimeSpan.Zero);
        vm.ShowTask += _shown.Add;
        await vm.OpenAsync();
        return vm;
    }

    [Fact]
    public async Task Opening_selects_the_top_row_every_time()
    {
        var vm = await Open("One", "Two");
        Assert.Same(vm.ListRows[0], vm.Selected);
        Assert.Equal([vm.Rows[0].Id], _shown);
        vm.Selected = vm.ListRows[1];
        vm.ShowNow();
        await vm.OpenAsync();
        Assert.Same(vm.ListRows[0], vm.Selected);
        Assert.Equal([vm.Rows[0].Id, vm.Rows[1].Id, vm.Rows[0].Id], _shown);
    }

    [Theory]
    [InlineData(1, 2)] // the next one
    [InlineData(2, 1)] // the last one: the one before it
    public async Task After_Done_the_row_next_to_it_is_selected_also_with_the_history_on(int done, int next)
    {
        var vm = await Open("One", "Two", "Three");
        await vm.SetHistoryAsync(true);
        var ids = vm.Rows.Select(r => r.Id).ToArray();
        vm.Selected = vm.ListRows[done];
        await vm.DoneAsync(ids[done])!;
        Assert.Equal((ids[next], ids[next]), (vm.SelectedId, _shown[^1]));
        Assert.Equal(("Done and dropped", true, ids[done]), (vm.ListRows[2].Header, vm.ListRows[2].IsClosed, vm.ListRows[2].Id));
        Assert.Null(vm.DoneAsync(ids[done])); // closed: nothing to do again

        await vm.UndoCommand.ExecuteAsync();
        Assert.Equal((ids[done], ids[done]), (vm.SelectedId, _shown[^1]));
        vm.Selected = vm.ListRows[0];
        await vm.RefreshAsync();
        Assert.Equal(ids[0], vm.SelectedId); // the Undo chose once
    }

    [Fact]
    public async Task A_refresh_keeps_the_row_objects_and_the_selection_and_loads_nothing()
    {
        var vm = await Open("One", "Two", "Three");
        var rows = vm.ListRows.ToArray();
        vm.Selected = rows[2];
        vm.ShowNow();
        _shown.Clear();
        _h.Service.SetProgress(rows[0].Id, TaskProgress.Waiting); // moves to the Waiting on tab
        await vm.RefreshAsync();
        Assert.Equal([rows[1], rows[2]], vm.ListRows);
        Assert.Equal(1, vm.WaitingCount);
        Assert.Same(rows[2], vm.Selected);
        Assert.Empty(_shown);
    }

    [Fact]
    public async Task A_search_keeps_the_selected_task_if_it_finds_it_and_else_selects_the_first_hit()
    {
        var vm = await Open("Book a room", "Send the deck", "Send the bill");
        vm.Selected = vm.ListRows.Single(r => r.Row.Summary == "Send the bill");
        await vm.SetSearchAsync("send");
        Assert.Equal("Send the bill", vm.Selected!.Row.Summary);
        await vm.SetSearchAsync("room");
        Assert.Equal(("Book a room", vm.SelectedId), (vm.Selected!.Row.Summary, _shown[^1]));
        await vm.SetSearchAsync("zebra");
        Assert.Equal((null, null), (vm.Selected, _shown[^1]));
    }

    [Fact]
    public async Task A_task_the_owner_is_on_stays_when_something_else_closes_it()
    {
        var vm = await Open("One", "Two");
        var id = vm.SelectedId!.Value;
        vm.OnTask = () => true;
        _h.Service.Done(id);
        await vm.RefreshAsync();
        Assert.Equal((id, null), (vm.SelectedId, vm.Selected));
        vm.OnTask = () => false; // it doesn't jump later either, until they pick a row
        await vm.RefreshAsync();
        Assert.Equal(id, Assert.Single(_shown));
        Assert.Equal(id, vm.SelectedId);
    }

    [Fact]
    public async Task An_Undo_whose_own_refresh_is_overtaken_still_selects_its_row()
    {
        Action? refreshing = null; // runs at the start of every refresh, once it has its turn
        _h.Add("One");
        _h.Add("Two", daysAgo: 1);
        var vm = new AllTasksViewModel(_h.Core, () => { refreshing?.Invoke(); return false; });
        await vm.OpenAsync();
        var id = vm.SelectedId!.Value;
        await vm.DoneAsync(id)!;
        Assert.NotEqual(id, vm.SelectedId);

        refreshing = () =>
        {
            refreshing = () => throw new InvalidOperationException("a newer refresh that fills nothing yet");
            _ = vm.RefreshAsync(); // takes the turn from the Undo's
            refreshing = null;
        };
        await vm.UndoCommand.ExecuteAsync();
        Assert.Single(vm.ListRows); // overtaken: nothing filled
        await vm.RefreshAsync(); // the one that overtook it lands
        Assert.Equal(id, vm.SelectedId);

        await vm.SetSearchAsync(vm.ListRows.Single(r => r.Id != id).Row.Summary);
        var hit = vm.SelectedId;
        await vm.SetSearchAsync("");
        Assert.Equal(hit, vm.SelectedId); // the Undo chose once
    }

    [Fact]
    public async Task An_undone_row_the_search_hides_never_takes_the_selection_from_a_row_the_owner_chose_since()
    {
        var vm = await Open("Send the deck", "Book a room", "Book a desk");
        var deck = vm.ListRows.Single(r => r.Row.Summary == "Send the deck").Id;
        await vm.DoneAsync(deck)!;
        await vm.SetSearchAsync("book");
        await vm.UndoCommand.ExecuteAsync();
        vm.Selected = vm.ListRows[1];
        var chosen = vm.SelectedId;
        await vm.SetSearchAsync("");
        Assert.Contains(vm.ListRows, r => r.Id == deck);
        Assert.Equal(chosen, vm.SelectedId);
    }

    [Fact]
    public async Task An_Undo_that_lands_while_the_owner_is_on_the_next_task_leaves_it_there()
    {
        var vm = await Open("One", "Two");
        var id = vm.SelectedId!.Value;
        await vm.DoneAsync(id)!;
        var next = vm.SelectedId;
        vm.OnTask = () => true;
        await vm.UndoCommand.ExecuteAsync();
        Assert.Contains(vm.ListRows, r => r.Id == id);
        Assert.Equal((next, next, next), (vm.SelectedId, vm.Selected?.Id, _shown[^1]));
        vm.OnTask = () => false; // nor later, when they are back in the list
        await vm.RefreshAsync();
        Assert.Equal((next, next), (vm.SelectedId, _shown[^1]));
    }

    [Fact]
    public async Task Still_waiting_does_not_let_a_later_close_take_the_page_from_the_owner()
    {
        _h.Service.Options = _h.Service.Options with { TrackWaiting = true };
        _h.Store.Save(_h.Add("Confirm the catering numbers") with { Direction = TaskDirection.Waiting });
        var vm = await Open("One");
        vm.SetTab(AllTasksTab.Waiting);
        vm.Selected = vm.ListRows.Single(r => r.Row.IsWaiting);
        var id = vm.SelectedId!.Value;
        await vm.StillWaitingCommand.ExecuteAsync(vm.Selected!.Row);
        Assert.Equal((true, id), (vm.HasUndo, vm.Selected!.Id)); // it worked, and the row stays
        vm.OnTask = () => true;
        _h.Service.Drop(id);
        await vm.RefreshAsync();
        Assert.Equal((id, null), (vm.SelectedId, vm.Selected));
    }

    [Fact]
    public async Task A_closed_task_kept_at_the_right_goes_with_a_new_search_from_the_list()
    {
        var vm = await Open("One", "Two", "Three");
        var id = vm.SelectedId!.Value;
        vm.OnTask = () => true;
        _h.Service.Done(id);
        await vm.RefreshAsync();
        vm.OnTask = () => false;
        var left = vm.ListRows[1];
        await vm.SetSearchAsync(left.Row.Summary);
        Assert.Equal((left.Id, left.Id), (vm.SelectedId, _shown[^1]));
    }

    [Fact]
    public async Task A_task_read_as_open_and_as_closed_shows_once()
    {
        var vm = await Open("One", "Two");
        vm.HistoryRows.Add(vm.Rows[0] with { Explanation = "Done" });
        vm.HistoryRows.Add(new TaskRow(Guid.NewGuid(), "Old one", "Done"));
        vm.FillListRows((null, ""));
        Assert.Equal([vm.Rows[0].Id, vm.Rows[1].Id, vm.HistoryRows[1].Id], vm.ListRows.Select(r => r.Id));
        Assert.Equal([null, null, "Done and dropped"], vm.ListRows.Select(r => r.Header));
        Assert.Equal([false, false, true], vm.ListRows.Select(r => r.IsClosed));
        vm.HistoryRows.Clear();
        vm.FillListRows((null, ""));
        Assert.Equal(2, vm.ListRows.Count);
    }

    [Fact]
    public async Task A_slow_load_empties_the_page_and_never_lands_after_a_newer_one()
    {
        var (first, second) = (_h.Add("First"), _h.Add("Second"));
        var detail = new TaskDetailViewModel(_h.Core, _h.Clock);
        await detail.OpenAsync(first.Id);
        using var hold = new ManualResetEventSlim();
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var block = _h.Core.RunAsync(s => _h.Store.Atomic(() => { holding.SetResult(); return hold.Wait(TimeSpan.FromSeconds(20)); }));
        await holding.Task; // the store is taken: both loads wait
        var blanked = new TaskCompletionSource();
        detail.PropertyChanged += (_, e) => { if (e.PropertyName == string.Empty && !detail.HasTask) blanked.TrySetResult(); };
        var slow = detail.OpenAsync(first.Id);
        var newer = detail.OpenAsync(second.Id);
        await blanked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("", detail.Summary);
        hold.Set();
        await Task.WhenAll(block, slow, newer);
        Assert.Equal("Second", detail.Summary);
        detail.Clear();
        Assert.Equal((null, false), (detail.OpenId, detail.HasTask));
    }

    [Theory]
    [InlineData(680, 280)]
    [InlineData(1060, 339)]
    [InlineData(1700, 440)]
    public void The_list_side_is_32_percent_from_280_to_440(double workspace, double list) => Assert.Equal(list, WideLayout.ListSide(workspace));
}
