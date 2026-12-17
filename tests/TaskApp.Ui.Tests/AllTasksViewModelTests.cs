using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

public class AllTasksViewModelTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly ContactStore _contacts;

    public AllTasksViewModelTests() => _contacts = new ContactStore(_h.Store);

    public void Dispose() => _h.Dispose();

    private Contact AddContact(string name, bool shared = false, bool owner = false, string? address = null)
    {
        var contact = new Contact
        {
            Id = Guid.NewGuid(), DisplayName = name, Shared = shared, IsOwner = owner,
            CreatedAt = Harness.Wed10am, UpdatedAt = Harness.Wed10am,
        };
        _contacts.Add(contact);
        if (address is not null)
            _contacts.AddKey(new ContactKey(contact.Id, ContactKeyKind.Address, address, ContactKeyOrigin.Auto, Harness.Wed10am));
        return contact;
    }

    private TaskItem AddFor(Contact contact, string summary, int daysAgo = 0, Effort effort = Effort.Medium)
    {
        var task = _h.Add(summary, requester: contact.DisplayName, daysAgo: daysAgo, effort: effort) with { ContactId = contact.Id };
        _h.Store.Save(task);
        return task;
    }

    private async Task<AllTasksViewModel> Open(Func<bool>? quickWins = null)
    {
        var vm = new AllTasksViewModel(_h.Core, quickWins);
        await vm.OpenAsync();
        return vm;
    }

    private static ContactChoice Choice(AllTasksViewModel vm, Contact contact) => vm.Contacts.Single(c => c.Id == contact.Id);
    private static double[] Checked(AllTasksViewModel vm) => vm.Weights.Where(w => w.IsSelected).Select(w => w.Value).ToArray();

    [Fact]
    public async Task The_menu_lists_contacts_with_active_tasks_most_first_then_by_name()
    {
        var sam = AddContact("Sam Rivers");
        var priya = AddContact("Priya Nair");
        var jonas = AddContact("Jonas Berg");
        AddContact("Nobody Waiting");
        AddFor(sam, "One");
        AddFor(sam, "Two");
        AddFor(priya, "Three");
        AddFor(jonas, "Four");
        _h.Store.Save(AddFor(AddContact("Only Waited On"), "Five") with { Direction = TaskDirection.Waiting });
        _h.Add("No contact");

        var vm = await Open();

        Assert.Equal([("Sam Rivers", 2), ("Jonas Berg", 1), ("Priya Nair", 1)], vm.Contacts.Select(c => (c.Name, c.Count)));
        Assert.Equal("Sam Rivers, 2 active tasks", vm.Contacts[0].SpokenName);
        Assert.Equal("AllTasks.Weight.1.5", vm.Weights[2].AutomationId);
        Assert.Equal(5, vm.Rows.Count);
        Assert.True(vm.IsEveryone);
    }

    [Fact]
    public async Task The_owner_reads_You_a_shared_contact_its_address_and_namesakes_are_told_apart()
    {
        AddFor(AddContact("Alex Moreau", owner: true), "Mine");
        var team = AddContact("Robin Vale", shared: true, address: "team@example.test");
        _contacts.AddKey(new ContactKey(team.Id, ContactKeyKind.Name, "Robin Vale", ContactKeyOrigin.Auto, Harness.Wed10am));
        AddFor(team, "From the team");
        AddFor(AddContact("Sam Lee", address: "sam@example.test"), "Work");
        AddFor(AddContact("Sam Lee", address: "sam@example.org"), "Home");

        var vm = await Open();

        Assert.Equal(["Sam Lee · sam@example.org", "Sam Lee · sam@example.test", "team@example.test", "You"],
            vm.Contacts.Select(c => c.Name));
        Assert.Equal(["Sam Lee · sam@example.org", "Sam Lee · sam@example.test", "team@example.test", "You"],
            vm.Contacts.Select(c => c.FullName));
    }

    [Fact]
    public async Task The_full_name_carries_the_address_for_the_tooltip_and_screen_readers()
    {
        var sam = AddContact("Sam Rivers", address: "sam@example.test");
        AddFor(sam, "One");
        var vm = await Open();

        Assert.Equal("Sam Rivers", vm.Contacts[0].Name);
        Assert.Equal("Sam Rivers · sam@example.test, 1 active task", vm.Contacts[0].SpokenName);

        await vm.ChooseAsync(Choice(vm, sam));
        Assert.Equal("Sam Rivers · sam@example.test", vm.ContactFullName);
    }

    [Fact]
    public async Task A_weight_for_a_contact_that_is_gone_clears_the_filter_and_says_so()
    {
        var sam = AddContact("Sam Rivers");
        AddFor(sam, "One");
        var vm = await Open();
        await vm.ChooseAsync(Choice(vm, sam));
        _contacts.Delete(sam.Id);

        await vm.SetWeightCommand.ExecuteAsync(vm.Weights.Single(w => w.Value == 3));

        Assert.True(vm.IsEveryone);
        Assert.Equal(AllTasksViewModel.ContactGoneText, vm.Status);
        Assert.Empty(Checked(vm));
        Assert.Single(vm.Rows);

        await vm.OpenAsync();
        Assert.False(vm.HasStatus);
    }

    [Fact]
    public async Task Choosing_a_contact_filters_the_list_and_clearing_shows_everyone()
    {
        var sam = AddContact("Sam Rivers");
        var older = AddFor(sam, "Older", daysAgo: 3);
        var newer = AddFor(sam, "Newer");
        AddFor(AddContact("Priya Nair"), "Hers");
        var vm = await Open();

        await vm.ChooseAsync(Choice(vm, sam));

        Assert.True(vm.IsFiltered);
        Assert.Equal("Sam Rivers", vm.ContactName);
        Assert.Equal([older.Id, newer.Id], vm.Rows.Select(r => r.Id));
        Assert.Equal([1.0], Checked(vm));

        await vm.ClearCommand.ExecuteAsync();

        Assert.True(vm.IsEveryone);
        Assert.Equal(3, vm.Rows.Count);
        Assert.Empty(Checked(vm));
    }

    [Fact]
    public async Task A_weight_chip_saves_the_weight_and_re_ranks_the_list_and_Now()
    {
        var sam = AddContact("Sam Rivers");
        var priya = AddContact("Priya Nair");
        var waiting = AddFor(sam, "Waiting longer", daysAgo: 2);
        var hers = AddFor(priya, "Hers");
        var now = new NowViewModel(_h.Core, _h.Clock);
        var changes = 0;
        _h.Core.Changed += () => changes++;
        var vm = await Open();
        await vm.ChooseAsync(Choice(vm, priya));
        Assert.Equal(["×0.5", "×1", "×1.5", "×2", "×3"], vm.Weights.Select(w => w.Label));

        await vm.SetWeightCommand.ExecuteAsync(vm.Weights.Single(w => w.Value == 3));

        Assert.Equal(3, _contacts.Get(priya.Id)!.Weight);
        Assert.True(_contacts.Get(priya.Id)!.Confirmed);
        Assert.Equal([3.0], Checked(vm));
        Assert.Contains("(×3)", Assert.Single(vm.Rows).Explanation);
        Assert.Equal(1, changes);
        await now.RefreshAsync();
        Assert.Equal(hers.Id, now.TopId);
        await vm.ClearCommand.ExecuteAsync();
        Assert.Equal([hers.Id, waiting.Id], vm.Rows.Select(r => r.Id));

        await vm.ChooseAsync(Choice(vm, priya));
        await vm.SetWeightCommand.ExecuteAsync(vm.Weights.Single(w => w.Value == 1));
        Assert.Null(_contacts.Get(priya.Id)!.Weight);
        Assert.Equal([1.0], Checked(vm));
    }

    [Fact]
    public async Task A_weight_that_cannot_be_saved_says_so_and_keeps_the_old_chip()
    {
        var sam = AddContact("Sam Rivers");
        AddFor(sam, "One");
        var vm = await Open();
        await vm.ChooseAsync(Choice(vm, sam));

        _h.Clock.Broken = true;
        await vm.SetWeightCommand.ExecuteAsync(vm.Weights.Single(w => w.Value == 2));

        Assert.Equal(NowViewModel.SaveErrorText, vm.Status);
        Assert.Equal([1.0], Checked(vm));
        Assert.Null(_contacts.Get(sam.Id)!.Weight);
    }

    [Fact]
    public async Task With_no_contacts_waiting_the_menu_is_empty_and_the_list_says_when_it_is_too()
    {
        var vm = await Open();

        Assert.Empty(vm.Contacts);
        Assert.True(vm.IsEmpty);
        Assert.Equal("No active tasks.", vm.EmptyText);

        _h.Add("No contact");
        await vm.RefreshAsync();
        Assert.Empty(vm.Contacts);
        Assert.False(vm.IsEmpty);
    }

    [Fact]
    public async Task Finishing_the_last_task_of_the_chosen_contact_keeps_the_chip_and_says_so()
    {
        var sam = AddContact("Sam Rivers");
        var only = AddFor(sam, "Only one");
        AddFor(AddContact("Priya Nair"), "Hers");
        var vm = await Open();
        await vm.ChooseAsync(Choice(vm, sam));
        await vm.SetWeightCommand.ExecuteAsync(vm.Weights.Single(w => w.Value == 2));

        _h.Service.Done(only.Id);
        await vm.RefreshAsync();

        Assert.True(vm.IsFiltered);
        Assert.Equal("Sam Rivers", vm.ContactName);
        Assert.True(vm.IsEmpty);
        Assert.Equal("Nothing active from Sam Rivers.", vm.EmptyText);
        Assert.Equal([2.0], Checked(vm));
        Assert.DoesNotContain(vm.Contacts, c => c.Id == sam.Id);

        await vm.ClearCommand.ExecuteAsync();
        Assert.Single(vm.Rows);
    }

    [Fact]
    public async Task Quick_wins_first_orders_the_list_as_Now_does_and_reopening_clears_the_filter()
    {
        var sam = AddContact("Sam Rivers");
        var big = AddFor(sam, "Big", daysAgo: 1, effort: Effort.Large);
        var quick = AddFor(sam, "Quick", effort: Effort.Quick);
        var on = false;
        var vm = await Open(() => on);
        Assert.Equal([big.Id, quick.Id], vm.Rows.Select(r => r.Id));

        on = true;
        await vm.ChooseAsync(Choice(vm, sam));
        Assert.Equal([quick.Id, big.Id], vm.Rows.Select(r => r.Id));

        await vm.OpenAsync();
        Assert.True(vm.IsEveryone);
    }

    [Fact]
    public async Task L_opens_all_tasks_while_idle_and_not_during_focus()
    {
        _h.Add("Only one");
        var now = new NowViewModel(_h.Core, _h.Clock);
        await now.RefreshAsync();
        Assert.Equal(NowKey.AllTasks, now.MapKey('l', windowActive: true, textHasFocus: false));

        await now.StartFocusCommand.ExecuteAsync(null);
        Assert.Equal(NowKey.None, now.MapKey('l', windowActive: true, textHasFocus: false));
    }
    [Fact]
    public async Task The_menu_can_ask_for_the_contacts_page()
    {
        var vm = await Open();
        var asked = false;
        vm.ContactsRequested += () => asked = true;

        await vm.ContactsCommand.ExecuteAsync();

        Assert.True(asked);
    }


    // ---- Search and history (F1) ----

    private async Task<AllTasksViewModel> OpenSearch()
    {
        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock, debounce: TimeSpan.Zero);
        await vm.OpenAsync();
        return vm;
    }

    private TaskItem Closed(string summary, TaskState state, int daysAgo, string requester = "Sam Rivers")
    {
        var task = _h.Add(summary, state, requester: requester) with { ClosedAt = Harness.Wed10am.AddDays(-daysAgo) };
        _h.Store.Save(task);
        return task;
    }

    [Fact]
    public async Task Without_a_search_or_history_active_and_snoozed_tasks_show_but_not_new_or_closed()
    {
        _h.Add("Send the deck");
        _h.Store.Save(_h.Add("Snoozed thing", TaskState.Snoozed) with { SnoozedUntil = Harness.Wed10am.AddDays(1) });
        _h.Add("Unsorted triage item", TaskState.New);
        Closed("Old thing", TaskState.Done, 3);
        var vm = await OpenSearch();

        Assert.Equal(["Send the deck", "Snoozed thing"], vm.Rows.Select(r => r.Summary));
        Assert.Equal("Snoozed until tomorrow · Sam Rivers", vm.Rows[1].Explanation);
        Assert.Empty(vm.HistoryRows);
        Assert.False(vm.ShowHistory);
        Assert.Equal("No active tasks.", vm.EmptyText);
    }

    [Fact]
    public async Task Snoozed_tasks_appear_after_active_ordered_by_wake_time_urgency_and_summary()
    {
        _h.Add("Active today");
        // Same wake date (tomorrow): urgent due date beats non-urgent, then alphabetical by summary.
        var tomorrow = Harness.Wed10am.AddDays(1);
        var nextWeek = Harness.Wed10am.AddDays(5);
        _h.Store.Save(_h.Add("Later next week", TaskState.Snoozed) with { SnoozedUntil = nextWeek });
        _h.Store.Save(_h.Add("Tomorrow beta", TaskState.Snoozed) with { SnoozedUntil = tomorrow });
        _h.Store.Save(_h.Add("Tomorrow alpha", TaskState.Snoozed) with { SnoozedUntil = tomorrow });
        _h.Store.Save(_h.Add("Tomorrow urgent", TaskState.Snoozed) with { SnoozedUntil = tomorrow, DueAt = Harness.Wed10am });

        var vm = await OpenSearch();

        Assert.Equal(
            ["Active today", "Tomorrow urgent", "Tomorrow alpha", "Tomorrow beta", "Later next week"],
            vm.Rows.Select(r => r.Summary));
        Assert.Equal("Snoozed until tomorrow · Sam Rivers", vm.Rows[1].Explanation);
        Assert.Equal("Snoozed until Mon 15 Dec · Sam Rivers", vm.Rows[4].Explanation);
    }

    [Fact]
    public async Task Category_and_contact_filters_apply_to_both_active_and_snoozed_tasks()
    {
        var sam = AddContact("Sam Rivers");
        var jonas = AddContact("Jonas Berg");
        var finance = _h.Service.AddCategory("Finance");
        var ops = _h.Service.AddCategory("Ops");

        _h.Store.Save(AddFor(sam, "Sam active finance") with { CategoryId = finance.Id });
        _h.Store.Save(AddFor(sam, "Sam snoozed finance") with { State = TaskState.Snoozed, SnoozedUntil = Harness.Wed10am.AddDays(1), CategoryId = finance.Id });
        _h.Store.Save(AddFor(sam, "Sam snoozed ops") with { State = TaskState.Snoozed, SnoozedUntil = Harness.Wed10am.AddDays(1), CategoryId = ops.Id });
        _h.Store.Save(AddFor(jonas, "Jonas snoozed finance") with { State = TaskState.Snoozed, SnoozedUntil = Harness.Wed10am.AddDays(1), CategoryId = finance.Id });

        var vm = await OpenSearch();
        await vm.ChooseCategoryAsync(finance.Id);
        Assert.Equal(["Sam active finance", "Jonas snoozed finance", "Sam snoozed finance"], vm.Rows.Select(r => r.Summary));

        await vm.ChooseAsync(Choice(vm, sam));
        Assert.Equal(["Sam active finance", "Sam snoozed finance"], vm.Rows.Select(r => r.Summary));

        await vm.SetSearchAsync("snoozed");
        Assert.Equal(["Sam snoozed finance"], vm.Rows.Select(r => r.Summary));
    }

    [Fact]
    public async Task A_search_filters_open_tasks_by_text_and_contact_ignoring_accents()
    {
        var sam = AddContact("Samuel Rivers", address: "sam.rivers@example.test");
        AddFor(sam, "Approve the invoice");
        _h.Add("Order the crème brûlée", requester: "Núria Vidal");
        _h.Add("Unrelated thing");
        var vm = await OpenSearch();

        await vm.SetSearchAsync("CREME");
        Assert.Equal(["Order the crème brûlée"], vm.Rows.Select(r => r.Summary));
        await vm.SetSearchAsync("rivers example.test");
        Assert.Equal(["Approve the invoice"], vm.Rows.Select(r => r.Summary));
        await vm.SetSearchAsync("nuria");
        Assert.Single(vm.Rows);
        await vm.SetSearchAsync("zzz");
        Assert.True(vm.IsEmpty);
        Assert.Equal("Nothing matches \u201czzz\u201d. Turn on Include done and dropped to search those too.", vm.EmptyText);
    }

    [Fact]
    public async Task A_search_also_finds_snoozed_and_waiting_tasks_and_says_what_state_they_are_in()
    {
        _h.Add("Send the deck");
        _h.Add("Send the notes", TaskState.Snoozed);
        _h.Add("Send the budget", TaskState.New);
        var snoozed = _h.Store.ListByState(TaskDirection.Owed, TaskState.Snoozed).Single() with { SnoozedUntil = Harness.Wed10am.AddDays(2) };
        _h.Store.Save(snoozed);
        var vm = await OpenSearch();

        await vm.SetSearchAsync("send");

        Assert.Equal(3, vm.Rows.Count);
        Assert.Equal("Send the deck", vm.Rows[0].Summary); // active first
        Assert.Equal("Snoozed until Fri 12 Dec · Sam Rivers", vm.Rows.Single(r => r.Summary == "Send the notes").Explanation);
        Assert.Equal("Waiting to be sorted · Sam Rivers", vm.Rows.Single(r => r.Summary == "Send the budget").Explanation);
    }

    [Fact]
    public async Task The_search_combines_with_the_contact_filter_and_survives_changing_it()
    {
        var sam = AddContact("Sam Rivers");
        var jonas = AddContact("Jonas Berg");
        AddFor(sam, "Send the deck");
        AddFor(jonas, "Send the budget");
        var vm = await OpenSearch();
        await vm.SetSearchAsync("send");
        Assert.Equal(2, vm.Rows.Count);

        await vm.ChooseAsync(Choice(vm, sam));

        Assert.Equal("send", vm.SearchText);
        Assert.Equal(["Send the deck"], vm.Rows.Select(r => r.Summary));
        await vm.SetSearchAsync("budget");
        Assert.True(vm.IsEmpty);
        Assert.Equal("Nothing from Sam Rivers matches \u201cbudget\u201d. Turn on Include done and dropped to search those too.", vm.EmptyText);
    }

    [Fact]
    public async Task Typing_waits_for_a_pause_and_only_the_last_text_searches()
    {
        _h.Add("Send the deck");
        _h.Add("Book the room");
        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock, debounce: TimeSpan.FromHours(1));
        await vm.OpenAsync();

        var first = vm.SetSearchAsync("book");
        var second = vm.SetSearchAsync("send");
        await first; // overtaken: returns at once without searching

        Assert.Equal("send", vm.SearchText);
        Assert.Equal(2, vm.Rows.Count); // still the whole list: the pause has not ended
        Assert.False(second.IsCompleted);

        await vm.SetSearchAsync(""); // clearing is immediate
        await second;
        Assert.Equal(2, vm.Rows.Count);
        Assert.False(vm.HasSearch);
    }

    [Fact]
    public async Task Clearing_the_search_restores_the_list()
    {
        _h.Add("Send the deck");
        _h.Add("Book the room");
        var vm = await OpenSearch();
        await vm.SetSearchAsync("book");
        Assert.Single(vm.Rows);

        await vm.ClearSearchCommand.ExecuteAsync();

        Assert.Equal("", vm.SearchText);
        Assert.Equal(2, vm.Rows.Count);
        Assert.False(vm.ClearSearchCommand.CanExecute(null));
    }

    [Fact]
    public async Task History_lists_done_and_dropped_newest_first_with_state_and_date()
    {
        _h.Add("Open thing");
        Closed("Done long ago", TaskState.Done, 40);
        Closed("Dropped yesterday", TaskState.Dropped, 1);
        var notMine = Closed("Not mine, today", TaskState.Dropped, 0, requester: "Jonas Berg");
        _h.Store.Save(notMine with { NotMine = true });
        var vm = await OpenSearch();
        Assert.Empty(vm.HistoryRows);

        vm.IncludeHistory = true;
        await vm.RefreshAsync();

        Assert.Equal(["Not mine, today", "Dropped yesterday", "Done long ago"], vm.HistoryRows.Select(r => r.Summary));
        Assert.Equal("Wed 10 Dec · Jonas Berg", vm.HistoryRows[0].Explanation);
        Assert.Equal("Not for me", vm.HistoryRows[0].ClosedLabel);
        Assert.Equal("Tue 9 Dec · Sam Rivers", vm.HistoryRows[1].Explanation);
        Assert.Equal("Dropped", vm.HistoryRows[1].ClosedLabel);
        Assert.Equal("Fri 31 Oct · Sam Rivers", vm.HistoryRows[2].Explanation);
        Assert.Equal("Done", vm.HistoryRows[2].ClosedLabel);
        Assert.Equal(["Open thing"], vm.Rows.Select(r => r.Summary));
        Assert.True(vm.ShowHistory);
    }

    [Fact]
    public async Task History_follows_the_search_and_says_so_when_nothing_matches()
    {
        Closed("Send the old deck", TaskState.Done, 2);
        Closed("Book the old room", TaskState.Done, 3);
        var vm = await OpenSearch();
        await vm.SetHistoryAsync(true);

        await vm.SetSearchAsync("deck");
        Assert.Equal(["Send the old deck"], vm.HistoryRows.Select(r => r.Summary));
        Assert.Equal("No open tasks match \u201cdeck\u201d.", vm.EmptyText);

        await vm.SetSearchAsync("zzz");
        Assert.True(vm.HistoryIsEmpty);
        Assert.Equal("No done or dropped tasks match \u201czzz\u201d.", vm.HistoryEmptyText);
        Assert.Equal("No open tasks match \u201czzz\u201d. No done or dropped tasks match \u201czzz\u201d.", vm.ResultSpoken);
    }

    [Fact]
    public async Task History_shows_a_page_then_show_more_adds_the_next()
    {
        for (var i = 0; i < AllTasksViewModel.HistoryPage + 5; i++)
            _h.Store.Save(_h.Add($"Done {i:000}", TaskState.Done) with { ClosedAt = Harness.Wed10am.AddMinutes(-i) });
        var vm = await OpenSearch();
        await vm.SetHistoryAsync(true);

        Assert.Equal(AllTasksViewModel.HistoryPage, vm.HistoryRows.Count);
        Assert.True(vm.HasMoreHistory);
        Assert.Equal("Done 000", vm.HistoryRows[0].Summary);

        await vm.ShowMoreCommand.ExecuteAsync();

        Assert.Equal(AllTasksViewModel.HistoryPage + 5, vm.HistoryRows.Count);
        Assert.False(vm.HasMoreHistory);
        Assert.Equal("Done 204", vm.HistoryRows[^1].Summary);
    }

    [Fact]
    public async Task Opening_the_list_again_starts_without_the_last_search_or_history()
    {
        Closed("Old thing", TaskState.Done, 2);
        var vm = await OpenSearch();
        await vm.SetHistoryAsync(true);
        await vm.SetSearchAsync("old");
        Assert.Single(vm.HistoryRows);

        await vm.OpenAsync();

        Assert.Equal("", vm.SearchText);
        Assert.False(vm.IncludeHistory);
        Assert.Empty(vm.HistoryRows);
    }

    [Fact]
    public async Task Esc_in_the_search_box_empties_it_and_lets_the_next_Esc_through()
    {
        _h.Add("Send the deck");
        var vm = await OpenSearch();
        await vm.SetSearchAsync("deck");

        Assert.True(vm.EscapeInSearch("deck")); // handled: it cleared the text
        Assert.Equal("", vm.SearchText);
        Assert.False(vm.EscapeInSearch(""));     // empty box: not handled, so Esc goes back to Now
        Assert.False(vm.EscapeInSearch(""));
    }

    [Fact]
    public async Task A_search_says_how_many_it_found_for_screen_readers()
    {
        _h.Add("Send the deck");
        _h.Add("Send the notes");
        Closed("Send the old plan", TaskState.Done, 2);
        var vm = await OpenSearch();
        Assert.Null(vm.ResultSpoken);

        await vm.SetSearchAsync("send");
        Assert.Equal("2 open tasks found", vm.ResultSpoken);
        await vm.SetSearchAsync("deck");
        Assert.Equal("1 open task found", vm.ResultSpoken);

        await vm.SetHistoryAsync(true);
        await vm.SetSearchAsync("send");
        Assert.Equal("2 open tasks found 1 done or dropped found", vm.ResultSpoken);
        await vm.SetSearchAsync("");
        Assert.Null(vm.ResultSpoken);
    }

    [Fact]
    public async Task Done_on_an_open_row_closes_the_task_and_Undo_brings_it_back()
    {
        var keep = _h.Add("Send the notes");
        var task = _h.Add("Send the deck");
        var vm = await Open();
        var row = vm.Rows.Single(r => r.Id == task.Id);
        Assert.Equal("Mark Send the deck done", row.MarkDoneName);

        await vm.DoneCommand.ExecuteAsync(row);

        Assert.Equal(TaskState.Done, _h.Store.Get(task.Id)!.State);
        Assert.Equal([keep.Id], vm.Rows.Select(r => r.Id)); // the row left the open list
        Assert.True(vm.HasUndo);
        Assert.Equal("Done · ", vm.UndoText);
        Assert.Contains(_h.Service.History(task.Id), e => e.Kind == TaskEventKind.State && e.New == "done"); // the timeline line Now's Done writes

        await vm.UndoCommand.ExecuteAsync(null);

        Assert.Equal(TaskState.Active, _h.Store.Get(task.Id)!.State);
        Assert.Equal(2, vm.Rows.Count);
        Assert.False(vm.HasUndo);
    }

    [Fact]
    public async Task Done_with_the_history_on_moves_the_row_to_done_and_dropped()
    {
        var task = _h.Add("Send the deck");
        var vm = await Open();
        await vm.SetHistoryAsync(true);

        await vm.DoneCommand.ExecuteAsync(vm.Rows.Single());

        Assert.Empty(vm.Rows);
        Assert.Equal(task.Id, vm.HistoryRows.Single().Id);
    }

    [Fact]
    public async Task Done_on_an_own_waiting_on_someone_row_works_too()
    {
        var task = _h.Add("Send the deck");
        _h.Service.SetProgress(task.Id, TaskProgress.Waiting);
        var vm = await Open();

        await vm.DoneCommand.ExecuteAsync(vm.OwnWaitingRows.Single());

        Assert.Equal(TaskState.Done, _h.Store.Get(task.Id)!.State);
        Assert.Empty(vm.OwnWaitingRows);
    }
}
