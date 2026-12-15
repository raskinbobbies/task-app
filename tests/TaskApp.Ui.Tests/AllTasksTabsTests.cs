using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

/// <summary>All tasks' two tabs, "Tasks" and "Waiting on (N)": what each holds, its count, its own selection, and what the search,
/// the filter, Done and Undo do across them. Fictional data only.</summary>
public class AllTasksTabsTests : IDisposable
{
    private readonly Harness _h = new(new CoreOptions { TrackWaiting = true });
    private readonly List<Guid?> _shown = [];

    public void Dispose() => _h.Dispose();

    private readonly Contact _pat = new() { Id = Guid.NewGuid(), DisplayName = "Pat Lee", CreatedAt = Harness.Wed10am, UpdatedAt = Harness.Wed10am };

    private TaskItem Ask(string summary, string who = "Pat Lee", int days = 1)
    {
        var asked = Harness.Wed10am.AddDays(-4);
        var t = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = summary, Requester = who, ContactId = _pat.Id, SourceKind = SourceKind.Sent, SourceIds = [$"sent-{summary}#to-ab12"],
            Direction = TaskDirection.Waiting, State = TaskState.Active, CreatedAt = asked, AskedAt = asked, LastTouchedAt = asked,
            ChaseAt = Harness.Wed10am.AddDays(days),
        };
        _h.Store.Save(t);
        return t;
    }

    private TaskItem OwnWaiting(string summary, int daysAgo = 0)
    {
        var t = _h.Add(summary, daysAgo: daysAgo);
        _h.Service.SetProgress(t.Id, TaskProgress.Waiting);
        return t;
    }

    /// <summary>Two owed tasks, two asks you sent and one of your own marked waiting.</summary>
    private async Task<AllTasksViewModel> Open()
    {
        new ContactStore(_h.Store).Add(_pat);
        _h.Add("Book the room", daysAgo: 1);
        _h.Add("Send the deck", daysAgo: 0);
        Ask("Confirm the catering numbers");
        Ask("Get the lease copy", days: 2);
        OwnWaiting("Chase the vendor quote", daysAgo: 2);
        var vm = new AllTasksViewModel(_h.Core, debounce: TimeSpan.Zero);
        vm.ShowTask += _shown.Add;
        await vm.OpenAsync();
        return vm;
    }

    [Fact]
    public async Task Opening_lands_on_Tasks_without_the_waiting_rows_and_the_tab_counts_them()
    {
        var vm = await Open();
        Assert.Equal(AllTasksTab.Tasks, vm.Tab);
        Assert.Equal([0, 3], (int[])[vm.TabIndex, vm.WaitingCount]);
        Assert.Equal(["Book the room", "Send the deck"], vm.ListRows.Select(r => r.Row.Summary).Order());
        Assert.All(vm.ListRows, r => Assert.Null(r.Header));
        Assert.Equal("Waiting on (3)", vm.WaitingTabLabel);
        Assert.Equal("Waiting on, 3 tasks", vm.WaitingTabName);
        Assert.True(vm.ShowTasksTab);
        Assert.False(vm.ShowWaitingTab);
    }

    [Fact]
    public async Task The_Waiting_on_tab_holds_the_asks_you_sent_then_your_own_in_todays_order_with_no_section_heading()
    {
        var vm = await Open();
        vm.SetTab(AllTasksTab.Waiting);
        Assert.Equal(vm.WaitingRows.Concat(vm.OwnWaitingRows).Select(r => r.Id), vm.ListRows.Select(r => r.Id));
        Assert.Equal(["Confirm the catering numbers", "Get the lease copy", "Chase the vendor quote"], vm.ListRows.Select(r => r.Row.Summary));
        Assert.All(vm.ListRows, r => Assert.Null(r.Header));
        Assert.Equal([true, true, false], vm.ListRows.Select(r => r.Row.IsWaiting)); // Chase rows, then the ordinary one
        Assert.Same(vm.ListRows[0], vm.Selected);
        Assert.Equal(vm.ListRows[0].Id, _shown[^1]);
    }

    [Fact]
    public async Task With_nothing_waiting_the_count_hides_and_the_tab_says_so()
    {
        _h.Add("Book the room");
        var vm = new AllTasksViewModel(_h.Core);
        await vm.OpenAsync();
        Assert.Equal(("Waiting on", "Waiting on", false), (vm.WaitingTabLabel, vm.WaitingTabName, vm.ShowWaiting));
        vm.SetTab(AllTasksTab.Waiting);
        Assert.True(vm.IsEmpty);
        Assert.Equal("Nothing waiting on an answer.", vm.EmptyText);
        Assert.Empty(vm.ListRows);
        Assert.Null(vm.Selected);
    }

    [Fact]
    public async Task Each_tab_remembers_its_own_selected_row()
    {
        var vm = await Open();
        var owed = vm.ListRows[1];
        vm.Selected = owed;
        vm.ShowNow();

        vm.SetTab(AllTasksTab.Waiting);
        var second = vm.ListRows[1];
        vm.Selected = second;
        vm.ShowNow();
        Assert.Equal(second.Id, _shown[^1]);

        vm.SetTab(AllTasksTab.Tasks);
        Assert.Equal((owed.Id, owed.Id), (vm.SelectedId, _shown[^1]));
        vm.SetTab(AllTasksTab.Waiting);
        Assert.Equal((second.Id, second.Id), (vm.SelectedId, _shown[^1]));
    }

    [Fact]
    public async Task A_tab_whose_remembered_row_is_gone_selects_its_first()
    {
        var vm = await Open();
        vm.SetTab(AllTasksTab.Waiting);
        var gone = vm.ListRows[1].Id;
        vm.Selected = vm.ListRows[1];
        vm.ShowNow();
        vm.SetTab(AllTasksTab.Tasks);
        _h.Service.Drop(gone);
        await vm.RefreshAsync();
        vm.SetTab(AllTasksTab.Waiting);
        Assert.Equal((vm.ListRows[0].Id, vm.ListRows[0].Id), (vm.SelectedId, _shown[^1]));
    }

    [Fact]
    public async Task Switching_shows_the_selected_task_even_when_it_was_the_one_shown()
    {
        var vm = await Open();
        var before = _shown.Count;
        vm.SetTab(AllTasksTab.Waiting);
        vm.SetTab(AllTasksTab.Tasks);
        Assert.Equal(2, _shown.Count - before); // the task at the right follows each switch
        Assert.Equal(vm.ListRows[0].Id, _shown[^1]);
        vm.SetTab(AllTasksTab.Tasks);
        Assert.Equal(2, _shown.Count - before); // the tab it is on already: nothing
    }

    [Fact]
    public async Task A_task_the_owner_is_on_does_not_follow_them_to_the_other_tab()
    {
        var vm = await Open();
        vm.OnTask = () => true; // typing in an update box
        vm.SetTab(AllTasksTab.Waiting);
        Assert.Equal(vm.ListRows[0].Id, vm.SelectedId); // the page changes with the tab; their text stays on its task
    }

    [Fact]
    public async Task The_search_and_the_contact_filter_narrow_both_tabs_and_the_count()
    {
        var vm = await Open();
        await vm.SetSearchAsync("catering");
        Assert.Equal((0, 1, "Waiting on (1)"), (vm.ListRows.Count, vm.WaitingCount, vm.WaitingTabLabel));
        Assert.Equal("Nothing matches “catering”. Turn on Include done and dropped to search those too.", vm.EmptyText);
        vm.SetTab(AllTasksTab.Waiting);
        Assert.Equal(["Confirm the catering numbers"], vm.ListRows.Select(r => r.Row.Summary));
        Assert.Equal("1 open task found", vm.ResultSpoken);
        await vm.SetSearchAsync("zebra");
        Assert.Equal(("Nothing waiting matches “zebra”.", "Waiting on"), (vm.EmptyText, vm.WaitingTabLabel));
        await vm.SetSearchAsync(string.Empty);

        var pat = vm.Contacts.Single(c => c.Name.StartsWith("Pat", StringComparison.Ordinal));
        await vm.ChooseAsync(pat);
        Assert.Equal(AllTasksTab.Waiting, vm.Tab); // a filter keeps the tab
        Assert.Equal(["Confirm the catering numbers", "Get the lease copy"], vm.ListRows.Select(r => r.Row.Summary));
        Assert.Equal("Waiting on (2)", vm.WaitingTabLabel);
        vm.SetTab(AllTasksTab.Tasks);
        Assert.Equal("Nothing active from Pat Lee.", vm.EmptyText);
    }

    [Fact]
    public async Task Done_on_a_waiting_row_selects_the_next_one_and_Undo_works_from_either_tab()
    {
        var vm = await Open();
        vm.SetTab(AllTasksTab.Waiting);
        var (first, second) = (vm.ListRows[0].Id, vm.ListRows[1].Id);
        await vm.DoneWaitingCommand.ExecuteAsync(vm.ListRows[0].Row);
        Assert.Equal(TaskState.Done, _h.Service.Get(first)!.State);
        Assert.Equal((second, 2, true), (vm.SelectedId, vm.WaitingCount, vm.HasUndo));

        vm.SetTab(AllTasksTab.Tasks); // "Done · Undo" stays above the list
        Assert.True(vm.HasUndo);
        await vm.UndoCommand.ExecuteAsync(null);
        Assert.Equal((TaskState.Active, 3, false), (_h.Service.Get(first)!.State, vm.WaitingCount, vm.HasUndo));
        Assert.Equal(AllTasksTab.Tasks, vm.Tab); // Undo doesn't pull the owner to the other tab
        vm.SetTab(AllTasksTab.Waiting);
        Assert.Contains(first, vm.ListRows.Select(r => r.Id));
    }

    [Fact]
    public async Task A_task_set_to_waiting_leaves_Tasks_for_the_count_without_moving_the_tab()
    {
        var vm = await Open();
        var id = vm.ListRows[0].Id;
        _h.Service.SetProgress(id, TaskProgress.Waiting);
        await vm.RefreshAsync();
        Assert.Equal((AllTasksTab.Tasks, 4, 1), (vm.Tab, vm.WaitingCount, vm.ListRows.Count));
        vm.SetTab(AllTasksTab.Waiting);
        Assert.Contains(id, vm.ListRows.Select(r => r.Id));
    }

    [Fact]
    public async Task The_history_belongs_to_Tasks_only()
    {
        var vm = await Open();
        _h.Service.Done(vm.ListRows[0].Id);
        await vm.SetHistoryAsync(true);
        Assert.True(vm.ShowHistory);
        vm.SetTab(AllTasksTab.Waiting);
        Assert.Equal((false, false, false), (vm.ShowHistory, vm.HistoryIsEmpty, vm.HasMoreHistory));
        Assert.DoesNotContain(vm.ListRows, r => r.IsClosed);
        vm.SetTab(AllTasksTab.Tasks);
        Assert.True(vm.ShowHistory);
        Assert.Contains("Done and dropped", vm.ListRows.Select(r => r.Header));
    }

    [Fact]
    public async Task A_jump_to_a_waiting_row_opens_the_Waiting_on_tab_with_that_row_selected()
    {
        var vm = await Open();
        var target = vm.WaitingRows[1].Id;
        await vm.OpenAsync();
        _shown.Clear();
        vm.JumpToWaiting(target);
        Assert.Equal((AllTasksTab.Waiting, target, 1), (vm.Tab, vm.SelectedId, _shown.Count));
        Assert.Equal(target, _shown[^1]);
        Assert.Same(vm.ListRows.Single(r => r.Id == target), vm.Selected);

        vm.JumpToWaiting(vm.WaitingRows[0].Id); // already there: just select
        Assert.Equal(vm.WaitingRows[0].Id, vm.SelectedId);
        Assert.Equal(vm.WaitingRows[0].Id, _shown[^1]);
    }

    [Fact]
    public async Task A_jump_to_an_own_waiting_task_or_to_none_works_and_opening_again_lands_on_Tasks()
    {
        var vm = await Open();
        var own = vm.OwnWaitingRows.Single().Id;
        vm.JumpToWaiting(own);
        Assert.Equal((AllTasksTab.Waiting, own), (vm.Tab, vm.SelectedId));
        await vm.OpenAsync();
        Assert.Equal((AllTasksTab.Tasks, 0), (vm.Tab, vm.TabIndex));
        vm.JumpToWaiting();
        Assert.Equal(vm.ListRows[0].Id, vm.SelectedId); // no row asked for: the tab's first
        await vm.OpenAsync();
        vm.JumpToWaiting(Guid.NewGuid()); // not on the tab: its first
        Assert.Equal(vm.ListRows[0].Id, vm.SelectedId);
    }

    [Fact]
    public async Task The_tab_index_is_the_strips_two_way_binding_and_announces_the_change()
    {
        var vm = await Open();
        var changing = new List<AllTasksTab>();
        vm.TabChanging += changing.Add;
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        vm.TabIndex = 1;
        Assert.Equal(AllTasksTab.Waiting, vm.Tab);
        Assert.Equal([AllTasksTab.Tasks], changing);
        Assert.Contains(string.Empty, raised);
        vm.SwitchTab();
        Assert.Equal(AllTasksTab.AskedAgain, vm.Tab);
        vm.SwitchTab();
        Assert.Equal(AllTasksTab.Tasks, vm.Tab);
        Assert.Equal([AllTasksTab.Tasks, AllTasksTab.Waiting, AllTasksTab.AskedAgain], changing);
        vm.SwitchTab(reverse: true);
        Assert.Equal(AllTasksTab.AskedAgain, vm.Tab);
        vm.TabIndex = 0; // already there
        vm.TabIndex = 9; // never past the last
        Assert.Equal(AllTasksTab.AskedAgain, vm.Tab);
    }
}
