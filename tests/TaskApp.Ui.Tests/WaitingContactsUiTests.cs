using TaskApp.Core;
using TaskApp.Ui.Contacts;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

/// <summary>
/// Waiting on others across the contacts page and the full list's filter and search (docs/SENT-ITEMS.md, F7; Sent Items
/// PR S9b): "Waiting on them" on a contact, the contact filter and search for waiting rows, the menu counts, closed
/// waiting tasks in the history, and the same Chase / Still waiting / Done / Drop / Undo on both pages. Fictional data only.
/// </summary>
public class WaitingContactsUiTests : IDisposable
{
    private static readonly DateTimeOffset Now = Harness.Wed10am;

    private readonly Harness _h = new(new CoreOptions { TrackWaiting = true });
    private readonly ContactStore _contacts;
    private readonly FakeMailOpener _opener = new();

    public WaitingContactsUiTests() => _contacts = new ContactStore(_h.Store);
    public void Dispose() => _h.Dispose();

    private Contact Person(string name, string? address = null, TaskStore? store = null)
    {
        var contact = new Contact { Id = Guid.NewGuid(), DisplayName = name, CreatedAt = Now, UpdatedAt = Now };
        var contacts = store is null ? _contacts : new ContactStore(store);
        contacts.Add(contact);
        if (address is not null) contacts.AddKey(new ContactKey(contact.Id, ContactKeyKind.Address, address, ContactKeyOrigin.Auto, Now));
        return contact;
    }

    /// <summary>A waiting task for <paramref name="who"/>, as ingest leaves it: asked four days ago, its chase due an hour ago.</summary>
    private TaskItem Wait(Contact who, string summary, string id, TaskState state = TaskState.Active, DateTimeOffset? chase = null,
        Func<TaskItem, TaskItem>? edit = null, TaskStore? store = null)
    {
        var asked = Now.AddDays(-4);
        var t = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = summary, Requester = who.DisplayName, ContactId = who.Id, SourceKind = SourceKind.Sent,
            SourceIds = [$"{id}#to-ab12"], Direction = TaskDirection.Waiting, State = state, CreatedAt = asked, AskedAt = asked,
            LastTouchedAt = asked, ChaseAt = chase ?? Now.AddHours(-1),
        };
        t = edit?.Invoke(t) ?? t;
        (store ?? _h.Store).Save(t);
        return t;
    }

    private TaskItem Owe(Contact who, string summary)
    {
        var t = _h.Add(summary, requester: who.DisplayName) with { ContactId = who.Id };
        _h.Store.Save(t);
        return t;
    }

    private async Task<AllTasksViewModel> ListAsync(bool opener = true)
    {
        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock, debounce: TimeSpan.Zero);
        if (opener) vm.UseMailOpener(_opener);
        await vm.OpenAsync();
        return vm;
    }

    private async Task<ContactsViewModel> PageAsync(Contact contact, bool opener = true)
    {
        var vm = new ContactsViewModel(_h.Core, _h.Store, new ContactEditor(_h.Store, _h.Clock), _h.Clock);
        if (opener) vm.UseMailOpener(_opener);
        await vm.OpenListAsync();
        await vm.OpenAsync(contact.Id);
        return vm;
    }

    // ---- The contacts page ----

    [Fact]
    public async Task A_contact_lists_what_you_wait_on_them_for_apart_from_what_you_owe_them()
    {
        var pat = Person("Pat Lee");
        var jo = Person("Jo Park");
        Owe(pat, "Book the room");
        Wait(pat, "Send the deck", "sent-2", chase: Now.AddDays(3));
        Wait(pat, "Send the numbers", "sent-1");
        Wait(jo, "Sign the form", "sent-3");
        Wait(pat, "Old ask", "sent-4", TaskState.Done);

        var vm = await PageAsync(pat);

        Assert.Equal(["Book the room"], vm.Tasks.Select(t => t.Summary));
        Assert.Equal(["Send the numbers", "Send the deck"], vm.WaitingTasks.Select(t => t.Summary)); // the sooner chase first
        Assert.True(vm.HasWaiting);
        Assert.All(vm.WaitingTasks, t => Assert.True(t.IsWaiting && t.HasChase));
        Assert.StartsWith("Waiting on Pat Lee · asked 4 days ago", vm.WaitingTasks[0].Explanation);
    }

    [Fact]
    public async Task A_contact_you_only_wait_on_has_a_page_with_no_owed_tasks_and_their_row_says_how_many()
    {
        var pat = Person("Pat Lee");
        var jo = Person("Jo Park");
        Owe(pat, "Book the room");
        Wait(pat, "Send the deck", "sent-1");
        Wait(pat, "Send the numbers", "sent-2");
        Wait(jo, "Sign the form", "sent-3");

        var vm = await PageAsync(jo);

        Assert.True(vm.HasNoTasks);
        Assert.Equal(["Sign the form"], vm.WaitingTasks.Select(t => t.Summary));
        Assert.Equal("no address · nothing active · 1 waiting on them", vm.Rows.Single(r => r.Name == "Jo Park").Detail);
        Assert.Equal("no address · 1 active · 2 waiting on them", vm.Rows.Single(r => r.Name == "Pat Lee").Detail);
    }

    [Fact]
    public async Task With_waiting_off_a_contact_page_has_no_waiting_section_and_no_count()
    {
        using var off = new Harness();
        var pat = Person("Pat Lee", store: off.Store);
        Wait(pat, "Send the deck", "sent-1", store: off.Store);
        var vm = new ContactsViewModel(off.Core, off.Store, new ContactEditor(off.Store, off.Clock), off.Clock);
        await vm.OpenListAsync();
        await vm.OpenAsync(pat.Id);

        Assert.False(vm.HasWaiting);
        Assert.Empty(vm.WaitingTasks);
        Assert.Equal("no address · nothing active", vm.Rows.Single(r => r.Name == "Pat Lee").Detail);
    }

    [Fact]
    public async Task Rows_on_the_contact_page_chase_wait_finish_drop_and_undo_as_in_the_list()
    {
        var pat = Person("Pat Lee");
        var a = Wait(pat, "A", "sent-a");
        var b = Wait(pat, "B", "sent-b");
        var c = Wait(pat, "C", "sent-c");
        var vm = await PageAsync(pat);
        TaskRow Row(TaskItem t) => vm.WaitingTasks.First(r => r.Id == t.Id);

        await vm.Waiting.ChaseCommand.ExecuteAsync(Row(a));
        await vm.Waiting.StillWaitingCommand.ExecuteAsync(Row(a));
        await vm.Waiting.DoneCommand.ExecuteAsync(Row(b));
        Assert.True(vm.Waiting.HasUndo);
        Assert.Equal("Done · ", vm.Waiting.UndoText);
        await vm.Waiting.DropCommand.ExecuteAsync(Row(c));

        Assert.Equal(["sent-a"], _opener.Opened);
        Assert.Equal((1, TaskState.Done, TaskState.Dropped),
            (_h.Store.Get(a.Id)!.Chases, _h.Store.Get(b.Id)!.State, _h.Store.Get(c.Id)!.State));
        Assert.Equal([a.Id], vm.WaitingTasks.Select(r => r.Id)); // still listed, for a later chase

        Assert.Equal("Dropped · ", vm.Waiting.UndoText);
        await vm.Waiting.UndoCommand.ExecuteAsync(null);
        Assert.Equal(TaskState.Active, _h.Store.Get(c.Id)!.State);
        Assert.False(vm.Waiting.HasUndo);
        Assert.Equal(new[] { a.Id, c.Id }.Order(), vm.WaitingTasks.Select(r => r.Id).Order());
    }

    [Fact]
    public async Task A_failed_action_on_the_contact_page_says_so_in_its_status_line()
    {
        var pat = Person("Pat Lee");
        var t = Wait(pat, "A", "sent-a");
        var vm = await PageAsync(pat);
        Assert.Null(vm.Status);

        _h.Clock.Broken = true;
        await vm.Waiting.DoneCommand.ExecuteAsync(vm.WaitingTasks.Single());

        Assert.Equal(NowViewModel.SaveErrorText, vm.Status);
        Assert.True(vm.HasStatus);
        Assert.Equal(TaskState.Active, _h.Store.Get(t.Id)!.State);
    }

    [Fact]
    public async Task An_Undo_from_the_list_does_not_reopen_a_task_closed_on_the_contact_page()
    {
        var pat = Person("Pat Lee");
        var t = Wait(pat, "A", "sent-a");
        var list = await ListAsync();
        var page = await PageAsync(pat);

        await list.StillWaitingCommand.ExecuteAsync(list.WaitingRows.Single());
        Assert.True(list.HasUndo);
        await page.Waiting.DoneCommand.ExecuteAsync(page.WaitingTasks.Single());
        Assert.Equal(TaskState.Done, _h.Store.Get(t.Id)!.State);

        await list.UndoCommand.ExecuteAsync(null);

        Assert.Equal(TaskState.Done, _h.Store.Get(t.Id)!.State); // stale Undo: the task stays closed
        Assert.False(list.HasUndo);
        Assert.Null(list.Status);
        Assert.Equal(WaitingActions.StaleUndoText, list.OpenMessage); // said quietly, not just gone
    }

    [Fact]
    public async Task An_Undo_on_the_contact_page_does_not_reopen_a_task_closed_in_the_list()
    {
        var pat = Person("Pat Lee");
        var t = Wait(pat, "A", "sent-a");
        var list = await ListAsync();
        var page = await PageAsync(pat);

        await page.Waiting.StillWaitingCommand.ExecuteAsync(page.WaitingTasks.Single());
        Assert.True(page.Waiting.HasUndo);
        await list.DropWaitingCommand.ExecuteAsync(list.WaitingRows.Single());
        Assert.Equal(TaskState.Dropped, _h.Store.Get(t.Id)!.State);

        await page.Waiting.UndoCommand.ExecuteAsync(null);

        Assert.Equal(TaskState.Dropped, _h.Store.Get(t.Id)!.State);
        Assert.False(page.Waiting.HasUndo);
    }

    [Fact]
    public async Task An_Undo_does_not_write_over_a_follow_up_mail_that_asked_again()
    {
        var pat = Person("Pat Lee");
        var t = Wait(pat, "A", "sent-a");
        var page = await PageAsync(pat);

        await page.Waiting.StillWaitingCommand.ExecuteAsync(page.WaitingTasks.Single());
        var after = _h.Store.Get(t.Id)!;
        // The owner sends a follow-up: the wait starts over (new AskedAt, ChaseAt and count), no guarded field changes.
        var again = after with { AskedAt = Now.AddHours(1), ChaseAt = Now.AddDays(3), Chases = 0 };
        _h.Store.Save(again);

        await page.Waiting.UndoCommand.ExecuteAsync(null);

        var stored = _h.Store.Get(t.Id)!;
        Assert.Equal((again.AskedAt, again.ChaseAt, 0), (stored.AskedAt, stored.ChaseAt, stored.Chases));
        Assert.Equal(WaitingActions.StaleUndoText, page.Waiting.OpenMessage);
        Assert.False(page.Waiting.HasUndo);
    }

    [Fact]
    public async Task An_Undo_still_works_when_nothing_else_touched_the_task()
    {
        var pat = Person("Pat Lee");
        var t = Wait(pat, "A", "sent-a");
        var page = await PageAsync(pat);

        await page.Waiting.DoneCommand.ExecuteAsync(page.WaitingTasks.Single());
        await page.Waiting.UndoCommand.ExecuteAsync(null);

        Assert.Equal(TaskState.Active, _h.Store.Get(t.Id)!.State);
    }

    [Fact]
    public async Task The_contact_page_shows_the_reply_offer_and_Not_yet_hides_it_and_a_missing_mail_says_so()
    {
        var pat = Person("Pat Lee");
        var t = Wait(pat, "Send the deck", "sent-1", edit: w => w with { AnsweredAt = Now.AddMinutes(-20), AnsweredId = "in-reply-1" });
        var vm = await PageAsync(pat);

        var row = Assert.Single(vm.WaitingTasks);
        Assert.Equal("New reply on this thread today · Done waiting?", row.ReplyLine);
        Assert.True(row.HasReplyMail);
        Assert.Equal("Open reply", row.ShowReplyLabel);
        await vm.Waiting.ShowReplyCommand.ExecuteAsync(row);
        Assert.Equal(["in-reply-1"], _opener.Opened);

        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        await vm.Waiting.NotYetCommand.ExecuteAsync(row);
        Assert.Null(vm.WaitingTasks.Single().ReplyLine);
        Assert.False(vm.WaitingTasks.Single().HasReplyMail);

        _opener.Result = MailOpenResult.NotFound;
        await vm.Waiting.ChaseCommand.ExecuteAsync(vm.WaitingTasks.Single());
        Assert.True(vm.Waiting.HasOpenMessage);
        Assert.StartsWith("“Send the deck”: ", vm.Waiting.OpenMessage);
        Assert.Equal(t.Id, vm.WaitingTasks.Single().Id);
    }

    [Fact]
    public async Task Without_an_opener_a_contact_row_has_no_Chase_and_the_undo_goes_when_the_page_changes()
    {
        var pat = Person("Pat Lee");
        var jo = Person("Jo Park");
        var a = Wait(pat, "A", "sent-a");
        Wait(jo, "B", "sent-b");
        var vm = await PageAsync(pat, opener: false);

        Assert.False(vm.WaitingTasks.Single().HasChase);
        await vm.Waiting.DropCommand.ExecuteAsync(vm.WaitingTasks.Single());
        Assert.True(vm.Waiting.HasUndo);
        Assert.Empty(vm.WaitingTasks);
        Assert.Equal(TaskState.Dropped, _h.Store.Get(a.Id)!.State);

        await vm.BackCommand.ExecuteAsync(null);
        await vm.OpenAsync(jo.Id);
        Assert.False(vm.Waiting.HasUndo); // Undo belongs to the page it was made on
        Assert.Equal(["B"], vm.WaitingTasks.Select(t => t.Summary));
    }

    // ---- The full list: contact filter, search, menu, history ----

    [Fact]
    public async Task The_contact_filter_narrows_the_waiting_rows_with_the_owed_ones()
    {
        var pat = Person("Pat Lee");
        var jo = Person("Jo Park");
        Owe(pat, "Book the room");
        Owe(jo, "Pay Jo");
        Wait(pat, "Send the deck", "sent-1");
        Wait(jo, "Sign the form", "sent-2");
        var vm = await ListAsync();
        Assert.Equal(["Send the deck", "Sign the form"], vm.WaitingRows.Select(r => r.Summary).Order());

        await vm.ChooseAsync(vm.Contacts.Single(c => c.Id == pat.Id));

        Assert.Equal(["Book the room"], vm.Rows.Select(r => r.Summary));
        Assert.Equal(["Send the deck"], vm.WaitingRows.Select(r => r.Summary));
        Assert.True(vm.WaitingRows.Single().HasChase);

        await vm.ClearCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.WaitingRows.Count);
    }

    [Fact]
    public async Task Someone_you_only_wait_on_is_in_the_menu_with_their_waiting_count_and_filters_to_their_rows()
    {
        var pat = Person("Pat Lee", "pat.lee@contoso.example");
        var jo = Person("Jo Park");
        Owe(pat, "Book the room");
        Wait(pat, "Send the deck", "sent-1");
        Wait(pat, "Send the numbers", "sent-2");
        Wait(jo, "Sign the form", "sent-3");
        var vm = await ListAsync();

        var (p, j) = (vm.Contacts.Single(c => c.Id == pat.Id), vm.Contacts.Single(c => c.Id == jo.Id));
        Assert.Equal(("1 · 2 waiting", "1 waiting"), (p.CountText, j.CountText));
        Assert.Equal("Pat Lee · pat.lee@contoso.example, 1 active task, 2 waiting on them", p.SpokenName);
        Assert.Equal("Jo Park, 1 waiting on them", j.SpokenName);

        await vm.ChooseAsync(j);

        Assert.Empty(vm.Rows);
        Assert.True(vm.IsEmpty); // Tasks has nothing from them...
        Assert.Equal("Nothing active from Jo Park.", vm.EmptyText);
        vm.SetTab(AllTasksTab.Waiting);
        Assert.False(vm.IsEmpty); // ...and the waiting row is on its own tab: no "nothing" line over it
        Assert.Equal(["Sign the form"], vm.WaitingRows.Select(r => r.Summary));
        Assert.Equal("Jo Park", vm.ContactName);
    }

    [Fact]
    public async Task With_waiting_off_the_menu_and_the_list_know_nothing_of_it()
    {
        using var off = new Harness();
        var jo = Person("Jo Park", store: off.Store);
        Wait(jo, "Sign the form", "sent-1", store: off.Store);
        var vm = new AllTasksViewModel(off.Core, clock: off.Clock);
        await vm.OpenAsync();

        Assert.Empty(vm.Contacts);
        Assert.Empty(vm.WaitingRows);
        Assert.True(vm.IsEmpty);
    }

    [Fact]
    public async Task A_search_finds_waiting_tasks_open_ones_and_snoozed_and_says_so_in_their_own_group()
    {
        var pat = Person("Pat Lee");
        var jo = Person("Jo Park");
        Owe(pat, "Quarterly budget for Pat");
        Wait(pat, "Budget numbers", "sent-1");
        Wait(jo, "Budget sign-off", "sent-2", TaskState.Snoozed, edit: w => w with { SnoozedUntil = Now.AddDays(5) });
        Wait(jo, "Budget old", "sent-3", TaskState.Done, edit: w => w with { ClosedAt = Now });
        Wait(pat, "Lunch order", "sent-4");
        var vm = await ListAsync();

        await vm.SetSearchAsync("budget");

        Assert.Equal(["Quarterly budget for Pat"], vm.Rows.Select(r => r.Summary));
        Assert.Equal(["Budget numbers", "Budget sign-off"], vm.WaitingRows.Select(r => r.Summary));
        Assert.All(vm.WaitingRows, r => Assert.True(r.IsWaiting));
        Assert.StartsWith("Snoozed until", vm.WaitingRows[1].Explanation);
        Assert.Equal("1 open task found", vm.ResultSpoken); // each tab says what it holds
        vm.SetTab(AllTasksTab.Waiting);
        Assert.Equal("2 open tasks found", vm.ResultSpoken);

        await vm.ChooseAsync(vm.Contacts.Single(c => c.Id == pat.Id)); // a search keeps going under a contact filter
        Assert.Equal(["Quarterly budget for Pat"], vm.Rows.Select(r => r.Summary));
        Assert.Equal(["Budget numbers"], vm.WaitingRows.Select(r => r.Summary));
        Assert.Equal("1 open task found", vm.ResultSpoken);
        vm.SetTab(AllTasksTab.Tasks);
        Assert.Equal("1 open task found", vm.ResultSpoken);
    }

    [Fact]
    public async Task A_search_for_the_contact_by_name_finds_what_you_wait_on_them_for_and_the_actions_work_there()
    {
        var pat = Person("Pat Lee");
        var t = Wait(pat, "Send the deck", "sent-1");
        var vm = await ListAsync();
        await vm.SetSearchAsync("Pat");

        Assert.Equal([t.Id], vm.WaitingRows.Select(r => r.Id));
        vm.SetTab(AllTasksTab.Waiting);
        Assert.False(vm.IsEmpty);

        await vm.StillWaitingCommand.ExecuteAsync(vm.WaitingRows.Single());
        Assert.Equal(1, _h.Store.Get(t.Id)!.Chases);
        Assert.True(vm.HasUndo);
        await vm.SetSearchAsync("zzz");
        Assert.Empty(vm.WaitingRows);
        Assert.True(vm.IsEmpty);
    }

    [Fact]
    public async Task The_history_search_includes_closed_waiting_tasks_with_who_you_waited_on()
    {
        var pat = Person("Pat Lee");
        Wait(pat, "Send the deck", "sent-1", TaskState.Done, edit: w => w with { ClosedAt = Now.AddDays(-1) });
        Wait(pat, "Send the numbers", "sent-2", TaskState.Dropped, edit: w => w with { ClosedAt = Now.AddDays(-2) });
        var vm = await ListAsync();

        await vm.SetHistoryAsync(true);
        Assert.Equal(["Send the deck", "Send the numbers"], vm.HistoryRows.Select(r => r.Summary));
        Assert.Equal(["Tue 9 Dec · Waiting on Pat Lee", "Mon 8 Dec · Waiting on Pat Lee"], vm.HistoryRows.Select(r => r.Explanation));
        Assert.Equal(["Done", "Dropped"], vm.HistoryRows.Select(r => r.ClosedLabel));

        await vm.SetSearchAsync("numbers");
        Assert.Equal(["Send the numbers"], vm.HistoryRows.Select(r => r.Summary));
    }

    [Fact]
    public async Task Chase_on_a_list_row_says_so_quietly_when_the_mail_cannot_be_found()
    {
        var pat = Person("Pat Lee");
        Wait(pat, "Send the deck", "sent-1");
        _opener.Result = MailOpenResult.NotFound;
        var vm = await ListAsync();

        await vm.ChaseCommand.ExecuteAsync(vm.WaitingRows.Single());

        Assert.True(vm.HasOpenMessage);
        Assert.StartsWith("“Send the deck”: ", vm.OpenMessage);
        await vm.OpenAsync();
        Assert.False(vm.HasOpenMessage);
    }
}
