using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

/// <summary>
/// "Waiting on" in All tasks holds both kinds: the asks the owner sent (F7, <see cref="TaskDirection.Waiting"/>) and the
/// owner's own tasks marked "Waiting on someone" (<see cref="TaskProgress.Waiting"/>). Fictional data only.
/// </summary>
public class AllTasksWaitingKindsTests : IDisposable
{
    private readonly Harness _h = new(new CoreOptions { TrackWaiting = true });
    public void Dispose() => _h.Dispose();

    private async Task<AllTasksViewModel> Open()
    {
        var vm = new AllTasksViewModel(_h.Core);
        await vm.OpenAsync();
        return vm;
    }

    private TaskItem Asked(string summary, string who = "Pat Lee")
    {
        var asked = Harness.Wed10am.AddDays(-4);
        var t = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = summary, Requester = who, SourceKind = SourceKind.Sent, SourceIds = ["sent-1#to-ab12"],
            Direction = TaskDirection.Waiting, State = TaskState.Active, CreatedAt = asked, AskedAt = asked, LastTouchedAt = asked,
            ChaseAt = Harness.Wed10am.AddDays(1),
        };
        _h.Store.Save(t);
        return t;
    }

    private TaskItem OwedWaiting(string summary, int daysAgo = 0)
    {
        var t = _h.Add(summary, daysAgo: daysAgo);
        _h.Service.SetProgress(t.Id, TaskProgress.Waiting);
        return t;
    }

    [Fact]
    public async Task An_owed_task_marked_waiting_moves_from_the_main_list_to_Waiting_on()
    {
        _h.Add("Book the room");
        var held = OwedWaiting("Send the staffing numbers");

        var vm = await Open();

        Assert.Equal(["Book the room"], vm.Rows.Select(r => r.Summary));
        Assert.Equal(["Send the staffing numbers"], vm.OwnWaitingRows.Select(r => r.Summary));
        Assert.Equal(held.Id, vm.OwnWaitingRows.Single().Id);
        Assert.True(vm.ShowWaiting);
        Assert.Contains("Waiting on someone", vm.OwnWaitingRows.Single().Explanation); // the kind is on the row already
        Assert.False(vm.OwnWaitingRows.Single().IsWaiting); // an ordinary row (Details), not a Chase row
        Assert.False(vm.IsEmpty);
    }

    [Fact]
    public async Task Both_kinds_share_the_section_the_asks_you_sent_first_then_your_own_in_the_main_lists_order()
    {
        Asked("Send the deck");
        var older = OwedWaiting("Older own task", daysAgo: 3);
        var newer = OwedWaiting("Newer own task", daysAgo: 0);
        var ranked = _h.Service.RankActive().Select(r => r.Item.Id).Where(id => id == older.Id || id == newer.Id).ToList();

        var vm = await Open();

        Assert.Empty(vm.Rows);
        Assert.Equal(["Send the deck"], vm.WaitingRows.Select(r => r.Summary));
        Assert.True(vm.WaitingRows.Single().IsWaiting);
        Assert.Equal(ranked, vm.OwnWaitingRows.Select(r => r.Id)); // kept in the order they had in the main list
        Assert.True(vm.ShowWaiting);
    }

    [Fact]
    public async Task A_section_with_only_own_waiting_tasks_shows_even_with_tracking_off()
    {
        using var off = new Harness(new CoreOptions { TrackWaiting = false });
        var t = off.Add("Wait for the quote");
        off.Service.SetProgress(t.Id, TaskProgress.Waiting);
        var vm = new AllTasksViewModel(off.Core);

        await vm.OpenAsync();

        Assert.Empty(vm.Rows);
        Assert.Empty(vm.WaitingRows);
        Assert.Equal(["Wait for the quote"], vm.OwnWaitingRows.Select(r => r.Summary));
        Assert.True(vm.ShowWaiting);
        Assert.True(vm.IsEmpty); // the Tasks tab
        vm.SetTab(AllTasksTab.Waiting);
        Assert.False(vm.IsEmpty);
    }

    [Fact]
    public async Task A_new_mail_that_clears_the_status_puts_the_task_back_in_the_main_list_on_refresh()
    {
        var first = new SourceMessage("m-1", SourceKind.Email, "Sam Rivers", "sam@example.test", ["me@example.test"], [], "Deck", "Could you send the deck?",
            _h.Clock.GetUtcNow(), "c-1");
        var t = _h.Service.Ingest(first, new ExtractionResult("m-1", ExtractionStatus.Completed,
            [new ExtractedAsk("m-1", true, "Send the deck", null, null, Effort.Medium, 0.9)])).Single().Task!;
        _h.Service.Keep(t.Id); // triaged: new tasks only reach the list once kept
        _h.Service.SetProgress(t.Id, TaskProgress.Waiting);
        var vm = await Open();
        Assert.Single(vm.OwnWaitingRows);

        _h.Clock.Advance(TimeSpan.FromMinutes(30));
        var chaser = first with { SourceId = "m-2", Body = "Any update?", ReceivedAt = _h.Clock.GetUtcNow() };
        _h.Service.Ingest(chaser, new ExtractionResult("m-2", ExtractionStatus.Completed,
            [new ExtractedAsk("m-2", true, "Send the deck", null, null, Effort.Medium, 0.9)]));
        await vm.RefreshAsync();

        Assert.Empty(vm.OwnWaitingRows);
        Assert.Equal(["Send the deck"], vm.Rows.Select(r => r.Summary));
        Assert.False(vm.ShowWaiting);
    }

    [Fact]
    public async Task The_menu_counts_the_main_list_and_the_waiting_ones_apart()
    {
        var contacts = new ContactStore(_h.Store);
        var sam = new Contact { Id = Guid.NewGuid(), DisplayName = "Sam Rivers", CreatedAt = Harness.Wed10am, UpdatedAt = Harness.Wed10am };
        contacts.Add(sam);
        var only = new Contact { Id = Guid.NewGuid(), DisplayName = "Priya Nair", CreatedAt = Harness.Wed10am, UpdatedAt = Harness.Wed10am };
        contacts.Add(only);
        TaskItem For(Contact c, string summary) { var t = _h.Add(summary); t = t with { ContactId = c.Id }; _h.Store.Save(t); return t; }
        For(sam, "One"); For(sam, "Two");
        _h.Service.SetProgress(For(sam, "Three").Id, TaskProgress.Waiting);
        _h.Service.SetProgress(For(only, "Four").Id, TaskProgress.Waiting); // nothing left in the main list

        var vm = await Open();

        var s = vm.Contacts.Single(c => c.Id == sam.Id);
        Assert.Equal((2, 1), (s.Count, s.Waiting)); // the list shows 2; the third is under Waiting on
        Assert.Equal("2 · 1 waiting", s.CountText);
        var p = vm.Contacts.Single(c => c.Id == only.Id); // still listed: it has a row under Waiting on
        Assert.Equal((0, 1), (p.Count, p.Waiting));
        await vm.ChooseAsync(s);
        Assert.Equal(s.Count, vm.Rows.Count);
    }

    [Fact]
    public async Task Quick_wins_first_ignores_a_quick_task_that_moved_to_Waiting_on()
    {
        _h.Add("Slow one", effort: Effort.Large, daysAgo: 3);
        _h.Add("Medium one", effort: Effort.Medium);
        var quick = _h.Add("Quick one", effort: Effort.Quick);
        _h.Service.SetProgress(quick.Id, TaskProgress.Waiting);
        var usual = _h.Service.RankActive(false).Where(r => r.Item.Progress != TaskProgress.Waiting).Select(r => r.Item.Summary).ToList();
        var vm = new AllTasksViewModel(_h.Core, () => true);

        await vm.OpenAsync();

        Assert.Equal(["Quick one"], vm.OwnWaitingRows.Select(r => r.Summary));
        Assert.Equal(usual, vm.Rows.Select(r => r.Summary)); // no quick task is left in the list, so the usual order stands
    }

    [Fact]
    public async Task A_search_and_the_contact_filter_narrow_both_kinds()
    {
        var sam = new ContactStore(_h.Store);
        var contact = new Contact { Id = Guid.NewGuid(), DisplayName = "Sam Rivers", CreatedAt = Harness.Wed10am, UpdatedAt = Harness.Wed10am };
        sam.Add(contact);
        var mine = OwedWaiting("Chase the vendor quote");
        _h.Store.Save(_h.Store.Get(mine.Id)! with { ContactId = contact.Id });
        OwedWaiting("Wait for the lease copy");
        var vm = await Open();
        Assert.Equal(2, vm.OwnWaitingRows.Count);

        await vm.SetSearchAsync("vendor");
        Assert.Equal(["Chase the vendor quote"], vm.OwnWaitingRows.Select(r => r.Summary));
        Assert.Empty(vm.Rows);

        await vm.SetSearchAsync(string.Empty);
        await vm.ChooseAsync(vm.Contacts.Single(c => c.Id == contact.Id));
        Assert.Equal(["Chase the vendor quote"], vm.OwnWaitingRows.Select(r => r.Summary));
    }

    [Fact]
    public async Task A_closed_task_leaves_the_section()
    {
        var t = OwedWaiting("Send the staffing numbers");
        var vm = await Open();
        Assert.Single(vm.OwnWaitingRows);

        _h.Service.Done(t.Id);
        await vm.RefreshAsync();

        Assert.Empty(vm.OwnWaitingRows);
        Assert.True(vm.IsEmpty);
    }
}
