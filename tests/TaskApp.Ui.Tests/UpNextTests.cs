using System.Globalization;
using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Pipeline;
using TaskApp.Ui.Now;
using TaskApp.Ui.Sync;

namespace TaskApp.Ui.Tests;

/// <summary>Wide Now's "Up next" beside the card: "Then" grown into a short list, in Now's own order (docs/ui/WIDE-MODE.md).</summary>
public sealed class UpNextTests : IDisposable
{
    private readonly Harness _h = new(new CoreOptions { TrackWaiting = true });
    public void Dispose() => _h.Dispose();

    private List<TaskItem> AddDue(int count) =>
        Enumerable.Range(1, count).Select(i => _h.Add($"Task {i}", due: Harness.Wed10am.AddDays(i))).ToList();

    /// <summary>The owner's own ranking (what Now's card and "Then" come from), by summary.</summary>
    private List<string> Ranked() => _h.Service.RankActive().Select(r => r.Item.Summary).ToList();

    private NowViewModel Vm() => new(_h.Core, _h.Clock) { WindowVisible = true };

    [Fact]
    public async Task Lists_the_tasks_after_the_card_in_Nows_order_starting_with_Then()
    {
        AddDue(9);
        var vm = Vm();

        await vm.RefreshAsync();

        var ranked = Ranked();
        Assert.Equal(ranked[0], vm.Summary);
        Assert.Equal(ranked.Skip(1).Take(NowViewModel.UpNextMax), vm.UpNext.Select(r => r.Summary));
        Assert.Equal(6, vm.UpNext.Count);
        Assert.Equal(vm.Next, vm.UpNext.Take(2)); // the same rows "Then" shows, with the same fact
        Assert.StartsWith("Due ", vm.UpNext[0].Hint);
        Assert.Equal($"{vm.UpNext[0].Summary}, {vm.UpNext[0].Hint}", vm.UpNext[0].Spoken);
        Assert.False(vm.UpNextIsEmpty);
        Assert.True(vm.ShowUpNext);
    }

    [Fact]
    public async Task Leaves_out_asks_the_owner_waits_on_and_snoozed_tasks()
    {
        foreach (var name in new[] { "Task 1", "Task 2", "Task 3" }) _h.Add(name, effort: Effort.Large); // asked today, no date
        _h.Add("Overdue", due: Harness.Wed10am.AddDays(-3)); // takes the card, so the ask is one of the next two
        _h.Service.Snooze(_h.Add("Snoozed one").Id, Harness.Wed10am.AddDays(2));
        var asked = Harness.Wed10am.AddDays(-4);
        _h.Store.Save(new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Send the deck", Requester = "Pat Lee", SourceKind = SourceKind.Sent, SourceIds = ["sent-1#to-ab12"],
            Direction = TaskDirection.Waiting, State = TaskState.Active, CreatedAt = asked, AskedAt = asked, LastTouchedAt = asked,
            ChaseAt = Harness.Wed10am.AddHours(-1),
        });
        var vm = Vm();

        await vm.RefreshAsync();

        var all = new[] { vm.Summary }.Concat(vm.UpNext.Select(r => r.Summary)).ToList();
        Assert.Equal("Overdue", vm.Summary);
        Assert.True(vm.Next.Any(r => r.Summary == "Send the deck"), string.Join(", ", vm.Next.Select(r => r.Summary))); // "Then" shows it
        // Every owed task is on the card or in the list, once; the waiting ask is in neither.
        Assert.Equal(["Overdue", "Task 1", "Task 2", "Task 3"], all.Order());
        Assert.DoesNotContain("Send the deck", vm.UpNext.Select(r => r.Summary));
    }

    [Fact]
    public async Task With_one_task_the_list_is_empty_and_says_so()
    {
        AddDue(1);
        var vm = Vm();

        await vm.RefreshAsync();

        Assert.Empty(vm.UpNext);
        Assert.True(vm.UpNextIsEmpty);
        Assert.Equal("Nothing else for now.", NowViewModel.UpNextEmptyText);
    }

    [Fact]
    public async Task A_row_opens_its_task_and_leaves_the_card_as_it_is()
    {
        var tasks = AddDue(3);
        var vm = Vm();
        await vm.RefreshAsync();
        Guid? opened = null;
        vm.DetailRequested += id => opened = id;
        var top = vm.TopId;

        vm.OpenUpNext(vm.UpNext[1].Id);

        Assert.Equal(vm.UpNext[1].Id, opened);
        Assert.Contains(tasks, t => t.Id == opened);
        Assert.Equal(top, vm.TopId);
    }

    [Fact]
    public async Task Hides_under_a_running_focus_and_a_refresh_keeps_unchanged_rows()
    {
        AddDue(4);
        var vm = Vm();
        await vm.RefreshAsync();
        var rows = vm.UpNext.ToList();

        await vm.RefreshAsync();
        Assert.Equal(rows, vm.UpNext); // nothing rebuilt: a focused row would keep its focus
        Assert.Same(rows[0], vm.UpNext[0]);

        await vm.StartFocusCommand.ExecuteAsync(null);
        Assert.False(vm.ShowUpNext);
    }

    [Fact]
    public async Task A_new_task_shows_in_its_place_on_the_next_refresh()
    {
        AddDue(3);
        var vm = Vm();
        await vm.RefreshAsync();

        _h.Add("Later", due: Harness.Wed10am.AddDays(2).AddHours(1));
        _h.Add("Much later", due: Harness.Wed10am.AddDays(20));
        await vm.RefreshAsync();

        Assert.Equal(Ranked().Skip(1), vm.UpNext.Select(r => r.Summary));
        Assert.Contains("Later", vm.UpNext.Select(r => r.Summary));
        Assert.Equal(4, vm.UpNext.Count);
    }

    [Fact]
    public async Task L_opens_all_tasks_even_with_one_task_and_stops_during_focus()
    {
        AddDue(1);
        var vm = Vm();
        await vm.RefreshAsync();

        Assert.Empty(vm.UpNext);
        Assert.Equal(NowKey.AllTasks, vm.MapKey('L', windowActive: true, textHasFocus: false));

        await vm.StartFocusCommand.ExecuteAsync(null);
        Assert.Equal(NowKey.None, vm.MapKey('L', windowActive: true, textHasFocus: false));
    }

    [Fact]
    public async Task Updating_UpNext_in_place_keeps_unchanged_row_instances()
    {
        AddDue(4);
        var vm = Vm();
        await vm.RefreshAsync();
        var keepFirst = vm.UpNext[0];
        var removed = vm.UpNext[1];
        var keepLast = vm.UpNext[2];

        // Replace the middle Up next row with a new task and finish the removed row.
        _h.Add("Inserted", due: Harness.Wed10am.AddDays(3));
        _h.Service.Done(removed.Id);
        await vm.RefreshAsync();

        Assert.Equal(Ranked().Skip(1), vm.UpNext.Select(r => r.Summary));
        Assert.Contains("Inserted", vm.UpNext.Select(r => r.Summary));
        Assert.DoesNotContain(removed.Id, vm.UpNext.Select(r => r.Id));
        Assert.Same(keepFirst, vm.UpNext.Single(r => r.Id == keepFirst.Id));
        Assert.Same(keepLast, vm.UpNext.Single(r => r.Id == keepLast.Id));
    }
}
