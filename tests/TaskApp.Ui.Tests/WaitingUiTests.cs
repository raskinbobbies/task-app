using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

/// <summary>
/// Waiting on others on Now and in the full list (docs/SENT-ITEMS.md, F7; Sent Items PR S9a): the card for a task whose
/// chase is due, Chase / Still waiting / Done / Drop, the "New reply" offer, and Now asking Core for waiting tasks only
/// while the window is visible. Fictional data only.
/// </summary>
public class WaitingUiTests : IDisposable
{
    private static readonly DateTimeOffset Now = Harness.Wed10am;

    private readonly Harness _h = new(new CoreOptions { TrackWaiting = true });
    private readonly FakeMailOpener _opener = new();
    public void Dispose() => _h.Dispose();

    /// <summary>A waiting task as ingest leaves it: asked four days ago, its chase due an hour ago.</summary>
    private TaskItem Wait(string summary = "Send the deck", string who = "Pat Lee", string id = "sent-1", DateTimeOffset? chase = null,
        Func<TaskItem, TaskItem>? edit = null, TaskStore? store = null)
    {
        var asked = Now.AddDays(-4);
        var t = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = summary, Requester = who, SourceKind = SourceKind.Sent, SourceIds = [$"{id}#to-ab12"],
            Direction = TaskDirection.Waiting, State = TaskState.Active, CreatedAt = asked, AskedAt = asked, LastTouchedAt = asked,
            ChaseAt = chase ?? Now.AddHours(-1),
        };
        t = edit?.Invoke(t) ?? t;
        (store ?? _h.Store).Save(t);
        return t;
    }

    private NowViewModel Vm(bool visible = true)
    {
        var vm = new NowViewModel(_h.Core, _h.Clock);
        vm.UseMailOpener(_opener);
        vm.WindowVisible = visible;
        return vm;
    }

    [Fact]
    public async Task A_waiting_task_with_a_due_chase_takes_the_card_with_its_nudge_and_waiting_actions()
    {
        Wait();
        var vm = Vm();

        await vm.RefreshAsync();

        Assert.True(vm.IsWaiting);
        Assert.Equal("Send the deck", vm.Summary);
        Assert.Equal("No reply from Pat Lee · asked 4 days ago", vm.NudgeText);
        Assert.True(vm.ShowNudge);
        Assert.StartsWith("Waiting on Pat Lee · asked 4 days ago", vm.Explanation);
        Assert.False(vm.StartFocusCommand.CanExecute(null)); // nothing to start: the work is theirs
        Assert.False(vm.StartIsDefault); // Enter on a waiting card is Chase, never Start
        Assert.False(vm.CanOpenInOutlook);
        Assert.True(vm.CanChase);
        Assert.True(vm.StillWaitingCommand.CanExecute(null));
        Assert.True(vm.DoneCommand.CanExecute(null));
        Assert.True(vm.DropCommand.CanExecute(null));
        Assert.Equal((NowKey.None, NowKey.Chase, NowKey.StillWaiting, NowKey.Done, NowKey.NotForMe),
            (vm.MapKey('f', true, false), vm.MapKey('c', true, false), vm.MapKey('w', true, false), vm.MapKey('d', true, false), vm.MapKey('n', true, false)));
    }

    [Fact]
    public async Task Chase_shows_the_sent_mail_and_changes_nothing()
    {
        var t = Wait();
        var vm = Vm();
        await vm.RefreshAsync();

        await vm.ChaseCommand.ExecuteAsync(null);

        Assert.Equal(["sent-1"], _opener.Opened);
        var after = _h.Store.Get(t.Id)!;
        Assert.Equal((TaskState.Active, 0, t.ChaseAt), (after.State, after.Chases, after.ChaseAt));
    }

    [Fact]
    public async Task Chase_says_so_quietly_when_the_mail_cannot_be_found()
    {
        Wait();
        _opener.Result = MailOpenResult.NotFound;
        var vm = Vm();
        await vm.RefreshAsync();

        await vm.ChaseCommand.ExecuteAsync(null);

        Assert.Equal("Couldn't find that mail in Outlook. It may have been moved or deleted.", vm.OpenMessage);
    }

    [Fact]
    public async Task Still_waiting_pushes_the_chase_on_and_Undo_puts_it_back()
    {
        var t = Wait();
        var other = _h.Add("Book the room");
        var vm = Vm();
        await vm.RefreshAsync();

        await vm.StillWaitingCommand.ExecuteAsync(null);

        var after = _h.Store.Get(t.Id)!;
        Assert.Equal(1, after.Chases);
        Assert.True(after.ChaseAt > Now.AddDays(1));
        Assert.Equal(other.Id, vm.TopId); // it leaves the card until its next chase
        Assert.True(vm.UndoCommand.CanExecute(null));

        await vm.UndoCommand.ExecuteAsync(null);

        Assert.Equal((0, t.ChaseAt), (_h.Store.Get(t.Id)!.Chases, _h.Store.Get(t.Id)!.ChaseAt));
    }

    [Fact]
    public async Task Done_and_Drop_close_a_waiting_task_and_Undo_reopens_it()
    {
        var other = Wait("Send the deck");
        var drop = Wait("Confirm the venue", id: "sent-2", chase: Now.AddDays(-1)); // a day more overdue: it is the one waiting task Now takes
        var vm = Vm();
        await vm.RefreshAsync();
        Assert.Equal(drop.Id, vm.TopId);

        await vm.DropCommand.ExecuteAsync(null);
        Assert.Equal(TaskState.Dropped, _h.Store.Get(drop.Id)!.State);
        Assert.Equal("Dropped", vm.UndoLabel);
        await vm.UndoCommand.ExecuteAsync(null);
        Assert.Equal(TaskState.Active, _h.Store.Get(drop.Id)!.State);

        await vm.DoneCommand.ExecuteAsync(null);
        Assert.Equal(TaskState.Done, _h.Store.Get(drop.Id)!.State);
        Assert.Equal(other.Id, vm.TopId); // the next due chase takes the card
    }

    [Fact]
    public async Task A_refresh_nobody_sees_never_asks_for_waiting_tasks()
    {
        var t = Wait();
        var owed = _h.Add("Book the room");
        var vm = Vm(visible: false);

        await vm.RefreshAsync();

        Assert.Equal(owed.Id, vm.TopId);
        Assert.False(vm.IsWaiting);
        Assert.True(vm.StartIsDefault); // an owed card: Enter starts the timer
        Assert.Null(_h.Store.Get(t.Id)!.LastSurfacedAt); // not counted as shown: no comeback used up

        vm.WindowVisible = true;
        await vm.RefreshAsync();

        Assert.Equal(t.Id, vm.TopId);
        Assert.NotNull(_h.Store.Get(t.Id)!.LastSurfacedAt);
    }

    [Fact]
    public async Task With_waiting_off_the_card_is_the_owners_own_ranking_whatever_the_window()
    {
        using var off = new Harness();
        Wait(store: off.Store);
        var owed = off.Add("Book the room");
        var vm = new NowViewModel(off.Core, off.Clock) { WindowVisible = true };

        await vm.RefreshAsync();

        Assert.Equal(owed.Id, vm.TopId);
        Assert.False(vm.IsWaiting);
    }

    [Fact]
    public async Task A_waiting_task_whose_chase_is_not_due_stays_off_Now()
    {
        Wait(chase: Now.AddDays(2));
        var owed = _h.Add("Book the room");
        var vm = Vm();

        await vm.RefreshAsync();

        Assert.Equal(owed.Id, vm.TopId);
        Assert.Empty(vm.Next);
    }

    [Fact]
    public async Task A_task_the_person_has_answered_leaves_Now_and_waits_for_the_owners_Done_in_the_list()
    {
        Wait(edit: w => w with { AnsweredAt = Now.AddMinutes(-20) });
        var owed = _h.Add("Book the room");
        var vm = Vm();

        await vm.RefreshAsync();

        Assert.Equal(owed.Id, vm.TopId); // an answered chase isn't a nudge (Ranker.ChaseDue), so it takes no slot
        Assert.False(vm.ShowReply);
    }

    [Fact]
    public async Task A_waiting_card_has_no_snooze_effort_or_status()
    {
        Wait();
        var vm = Vm();
        await vm.RefreshAsync();

        Assert.False(vm.SnoozeCommand.CanExecute(null));
        Assert.False(vm.SetEffortCommand.CanExecute(null));
        Assert.False(vm.SetStatusCommand.CanExecute(null));
        Assert.Equal(NowKey.None, vm.MapKey('s', true, false));
        Assert.Equal(NowKey.None, vm.MapKey('m', true, false));
    }

    [Fact]
    public async Task Quick_wins_first_with_no_quick_task_keeps_the_usual_order_with_the_due_waiting_task_in_it()
    {
        var t = Wait();
        _h.Add("Book the room", effort: Effort.Large);
        var vm = Vm();
        vm.EnergyLow = true;

        await vm.RefreshAsync();

        Assert.True(vm.HasQuickWinsNote);
        Assert.Equal(t.Id, vm.TopId);
        Assert.Single(vm.Next);
    }

    // ---- The full list ----

    private async Task<AllTasksViewModel> ListAsync()
    {
        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock);
        vm.UseMailOpener(_opener);
        await vm.OpenAsync();
        return vm;
    }

    [Fact]
    public async Task The_waiting_list_holds_active_waiting_tasks_by_when_they_come_back_and_not_the_owed_list()
    {
        Wait("Later chase", id: "sent-2", chase: Now.AddDays(3));
        Wait("Earlier chase", id: "sent-1", chase: Now.AddHours(-1));
        _h.Add("Book the room");

        var vm = await ListAsync();

        Assert.Equal(["Book the room"], vm.Rows.Select(r => r.Summary));
        Assert.Equal(["Earlier chase", "Later chase"], vm.WaitingRows.Select(r => r.Summary));
        Assert.True(vm.ShowWaiting);
        Assert.All(vm.WaitingRows, r => Assert.True(r.IsWaiting));
        Assert.Contains("Waiting on Pat Lee", vm.WaitingRows[0].Explanation);
        Assert.False(vm.WaitingRows[0].HasMail); // the mail it opens is the one the owner sent: Chase
        Assert.True(vm.WaitingRows[0].HasChase);
    }

    [Fact]
    public async Task The_waiting_list_is_empty_with_waiting_off_and_a_search_narrows_it()
    {
        Wait();
        using var off = new Harness();
        Wait("Other", id: "sent-9", store: off.Store);
        var offList = new AllTasksViewModel(off.Core, clock: off.Clock);
        await offList.OpenAsync();
        Assert.Empty(offList.WaitingRows);
        await offList.SetSearchAsync("other");
        Assert.Empty(offList.WaitingRows);

        var vm = await ListAsync();
        Assert.Single(vm.WaitingRows);
        await vm.SetSearchAsync("deck"); // S9b: a search finds waiting tasks too
        Assert.Single(vm.WaitingRows);
        await vm.SetSearchAsync("nothing like it");
        Assert.Empty(vm.WaitingRows);
    }

    [Fact]
    public async Task A_waiting_row_can_be_chased_kept_waiting_done_or_dropped()
    {
        var a = Wait("A", id: "sent-a");
        var b = Wait("B", id: "sent-b");
        var c = Wait("C", id: "sent-c");
        var vm = await ListAsync();
        TaskRow Row(TaskItem t) => vm.WaitingRows.First(r => r.Id == t.Id);

        await vm.ChaseCommand.ExecuteAsync(Row(a));
        await vm.StillWaitingCommand.ExecuteAsync(Row(a));
        await vm.DoneWaitingCommand.ExecuteAsync(Row(b));
        await vm.DropWaitingCommand.ExecuteAsync(Row(c));

        Assert.Equal(["sent-a"], _opener.Opened);
        Assert.Equal((1, TaskState.Done, TaskState.Dropped),
            (_h.Store.Get(a.Id)!.Chases, _h.Store.Get(b.Id)!.State, _h.Store.Get(c.Id)!.State));
        Assert.Equal([a.Id], vm.WaitingRows.Select(r => r.Id)); // still listed, for a later chase
    }

    [Fact]
    public async Task A_reply_shows_on_the_waiting_row_with_Not_yet()
    {
        var t = Wait(edit: w => w with { AnsweredAt = Now.AddMinutes(-20) });
        var vm = await ListAsync();

        var row = Assert.Single(vm.WaitingRows);
        Assert.Equal("New reply on this thread today · Done waiting?", row.ReplyLine);
        Assert.DoesNotContain("No reply", row.Explanation);

        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        await vm.NotYetCommand.ExecuteAsync(row);
        Assert.Null(vm.WaitingRows.Single().ReplyLine);
        Assert.Equal(t.Id, vm.WaitingRows.Single().Id);
    }

    [Fact]
    public async Task Done_and_Drop_in_the_list_can_be_undone()
    {
        var a = Wait("A", id: "sent-a");
        var b = Wait("B", id: "sent-b");
        var vm = await ListAsync();

        await vm.DropWaitingCommand.ExecuteAsync(vm.WaitingRows.First(r => r.Id == a.Id));
        Assert.True(vm.HasUndo);
        Assert.Equal("Dropped · ", vm.UndoText);
        await vm.UndoCommand.ExecuteAsync(null);
        Assert.Equal(TaskState.Active, _h.Store.Get(a.Id)!.State);
        Assert.False(vm.HasUndo);
        Assert.Equal(2, vm.WaitingRows.Count);

        await vm.StillWaitingCommand.ExecuteAsync(vm.WaitingRows.First(r => r.Id == b.Id));
        Assert.Equal(1, _h.Store.Get(b.Id)!.Chases);
        await vm.UndoCommand.ExecuteAsync(null);
        Assert.Equal(0, _h.Store.Get(b.Id)!.Chases);

        await vm.DoneWaitingCommand.ExecuteAsync(vm.WaitingRows.First(r => r.Id == b.Id));
        await vm.OpenAsync(); // opening the list again forgets it
        Assert.False(vm.HasUndo);
    }
}
