using TaskApp.Core;
using TaskApp.Ui.Contacts;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

/// <summary>The contacts page's second half: duplicates, merge with Undo, the owner confirm, split, delete, and the
/// All tasks filter following a merge.</summary>
public class ContactsMergeViewModelTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly ContactStore _contacts;
    private readonly ContactsViewModel _vm;
    private readonly List<(Guid From, Guid? To)> _moves = [];

    public ContactsMergeViewModelTests()
    {
        _contacts = new ContactStore(_h.Store);
        _vm = new ContactsViewModel(_h.Core, _h.Store, new ContactEditor(_h.Store, _h.Clock), _h.Clock);
        _vm.FilterMoved += (from, to) => _moves.Add((from, to));
    }

    public void Dispose() => _h.Dispose();

    private Contact AddContact(string name, string? address = null, bool shared = false, bool owner = false, int day = 0)
    {
        var at = Harness.Wed10am.AddDays(day);
        var contact = new Contact { Id = Guid.NewGuid(), DisplayName = name, Shared = shared, IsOwner = owner, CreatedAt = at, UpdatedAt = at };
        _contacts.Add(contact);
        if (address is not null) Key(contact, ContactKeyKind.Address, address);
        return contact;
    }

    private void Key(Contact c, ContactKeyKind kind, string value) =>
        _contacts.AddKey(new ContactKey(c.Id, kind, value, ContactKeyOrigin.Auto, Harness.Wed10am));

    private TaskItem AddFor(Contact contact, string summary, string? address = null)
    {
        var task = _h.Add(summary, requester: contact.DisplayName) with { ContactId = contact.Id, RequesterAddress = address };
        _h.Store.Save(task);
        return task;
    }

    /// <summary>Two Sam Lees, the second newer.</summary>
    private (Contact Work, Contact Home) Namesakes()
    {
        var work = AddContact("Sam Lee", "sam.lee@example.test");
        var home = AddContact("Sam Lee", "sam.lee@example.org", day: 1);
        Key(work, ContactKeyKind.Name, "Sam Lee");
        Key(home, ContactKeyKind.Name, "Sam Lee");
        return (work, home);
    }

    private DuplicateRow OnlyPair() => Assert.Single(_vm.Duplicates);
    private bool Exists(Contact c) => _contacts.Get(c.Id) is not null;

    // ---- Duplicates ----

    [Fact]
    public async Task The_list_offers_the_duplicates_and_the_page_lists_the_pairs()
    {
        var (work, home) = Namesakes();
        AddContact("Priya Nair", "priya@example.test");

        await _vm.OpenListAsync();
        Assert.Equal("1 possible duplicate", _vm.DuplicatesText);
        await _vm.DuplicatesCommand.ExecuteAsync();

        Assert.True(_vm.IsDuplicates);
        var pair = OnlyPair();
        Assert.Equal([work.Id, home.Id], new[] { pair.A, pair.B }.OrderBy(i => i == work.Id ? 0 : 1));
        Assert.Equal("Same name", pair.Reason);
        Assert.Equal($"Contacts.Review.{pair.A:N}.{pair.B:N}", pair.ReviewId);
        Assert.Contains("Sam Lee", pair.NameA);
    }

    [Fact]
    public async Task The_owner_is_never_suggested_as_a_namesake()
    {
        AddContact("Alex Moreau", owner: true);
        AddContact("Alex Moreau", "alex@example.org");
        AddContact("Alex Moreau", "alex@example.net", day: 1);

        await _vm.OpenListAsync();

        var pair = OnlyPair();
        var owner = _contacts.Owner()!.Id;
        Assert.NotEqual(owner, pair.A);
        Assert.NotEqual(owner, pair.B);
    }

    [Fact]
    public async Task Not_the_same_dismisses_the_pair_for_good()
    {
        Namesakes();
        await _vm.OpenListAsync();
        await _vm.DuplicatesCommand.ExecuteAsync();

        await _vm.NotSameCommand.ExecuteAsync(OnlyPair());

        Assert.Empty(_vm.Duplicates);
        Assert.True(_vm.NoDuplicates);
        var again = new ContactsViewModel(_h.Core, _h.Store, new ContactEditor(_h.Store, _h.Clock));
        await again.OpenListAsync();
        Assert.False(again.HasDuplicates);
    }

    // ---- Merge ----

    [Fact]
    public async Task Review_shows_both_contacts_and_which_is_kept_and_merges_nothing()
    {
        var (work, home) = Namesakes();
        AddFor(home, "Send the figures");
        await _vm.OpenListAsync();
        await _vm.DuplicatesCommand.ExecuteAsync();

        await _vm.ReviewCommand.ExecuteAsync(OnlyPair());

        Assert.True(_vm.IsMerge);
        var kept = _vm.Sides.Single(s => s.IsKept);
        var folded = _vm.Sides.Single(s => !s.IsKept);
        Assert.Equal(work.Id, kept.Id);
        Assert.Contains("sam.lee@example.test", kept.KnownText);
        Assert.Contains("sam.lee@example.org", folded.KnownText);
        Assert.Equal("1 active task", folded.Active);
        Assert.Equal("Merge into " + kept.Name, _vm.MergeButtonText);
        Assert.True(Exists(work) && Exists(home));
        Assert.False(_vm.HasUndo);
    }

    [Fact]
    public async Task Keep_the_other_one_swaps_which_is_kept()
    {
        var (work, home) = Namesakes();
        await _vm.OpenListAsync();
        await _vm.DuplicatesCommand.ExecuteAsync();
        await _vm.ReviewCommand.ExecuteAsync(OnlyPair());

        await _vm.SwapCommand.ExecuteAsync();
        await _vm.ConfirmMergeCommand.ExecuteAsync();

        Assert.True(Exists(home));
        Assert.False(Exists(work));
        Assert.Equal((work.Id, home.Id), (_moves.Single().From, _moves.Single().To!.Value));
    }

    [Fact]
    public async Task Confirming_merges_moves_the_filter_and_offers_Undo()
    {
        var (work, home) = Namesakes();
        var task = AddFor(home, "Send the figures");
        var changed = 0;
        _h.Core.Changed += () => changed++;
        await _vm.OpenListAsync();
        await _vm.DuplicatesCommand.ExecuteAsync();
        await _vm.ReviewCommand.ExecuteAsync(OnlyPair());

        await _vm.ConfirmMergeCommand.ExecuteAsync();

        Assert.False(Exists(home));
        Assert.Equal(work.Id, _h.Store.Get(task.Id)!.ContactId);
        Assert.Contains("sam.lee@example.org", _contacts.Keys(work.Id).Select(k => k.Value));
        Assert.True(_vm.HasUndo);
        Assert.StartsWith("Merged ", _vm.UndoText);
        Assert.True(_vm.IsDuplicates);
        Assert.Empty(_vm.Duplicates);
        Assert.Equal(1, changed);
        Assert.Equal((home.Id, (Guid?)work.Id), _moves.Single());
        Assert.False(_vm.HasStatus);
    }

    [Fact]
    public async Task Undo_puts_the_merge_back_and_clears_the_filter()
    {
        var (work, home) = Namesakes();
        var task = AddFor(home, "Send the figures", "sam.lee@example.org");
        await _vm.OpenListAsync();
        await _vm.DuplicatesCommand.ExecuteAsync();
        await _vm.ReviewCommand.ExecuteAsync(OnlyPair());
        await _vm.ConfirmMergeCommand.ExecuteAsync();

        await _vm.UndoCommand.ExecuteAsync();

        Assert.True(Exists(home));
        Assert.Equal(home.Id, _h.Store.Get(task.Id)!.ContactId);
        Assert.False(_vm.HasUndo);
        Assert.Equal("Merge undone.", _vm.Notice);
        Assert.False(_vm.HasStatus);
        Assert.Equal((work.Id, (Guid?)null), _moves.Last());
        Assert.Single(_vm.Duplicates);
    }

    [Fact]
    public async Task A_refused_undo_says_so_and_changes_nothing()
    {
        var (work, home) = Namesakes();
        await _vm.OpenListAsync();
        await _vm.DuplicatesCommand.ExecuteAsync();
        await _vm.ReviewCommand.ExecuteAsync(OnlyPair());
        await _vm.ConfirmMergeCommand.ExecuteAsync();
        // The folded address is now someone else's: the merge can't be put back.
        _contacts.RemoveKey(work.Id, ContactKeyKind.Address, "sam.lee@example.org");
        Key(AddContact("Jonas Berg"), ContactKeyKind.Address, "sam.lee@example.org");
        var before = _contacts.All().Select(c => (c.Id, c.DisplayName)).OrderBy(x => x.Id).ToList();
        var moves = _moves.Count;

        await _vm.UndoCommand.ExecuteAsync();

        Assert.Equal(ContactsViewModel.CantUndoText, _vm.Status);
        Assert.Equal("This merge can no longer be undone.", _vm.Status);
        Assert.False(_vm.HasUndo);
        Assert.False(Exists(home));
        Assert.Equal(before, _contacts.All().Select(c => (c.Id, c.DisplayName)).OrderBy(x => x.Id).ToList());
        Assert.Equal(moves, _moves.Count); // the filter stays where the merge left it
    }

    [Fact]
    public async Task Any_other_change_ends_the_Undo_offer()
    {
        Namesakes();
        var priya = AddContact("Priya Nair", "priya@example.test");
        await _vm.OpenListAsync();
        await _vm.DuplicatesCommand.ExecuteAsync();
        await _vm.ReviewCommand.ExecuteAsync(OnlyPair());
        await _vm.ConfirmMergeCommand.ExecuteAsync();
        Assert.True(_vm.HasUndo);

        await _vm.OpenAsync(priya.Id);
        _vm.NameText = "Priya N. Nair";
        await _vm.RenameCommand.ExecuteAsync();

        Assert.False(_vm.HasUndo);
    }

    [Fact]
    public async Task Merging_into_the_owner_asks_a_second_time_and_does_nothing_before()
    {
        var owner = AddContact("Alex Moreau", "alex@example.org", owner: true);
        var other = AddContact("A. Moreau", "a.moreau@example.net");
        var task = AddFor(other, "Sign the form");
        await _vm.OpenAsync(other.Id);

        await _vm.MergeIntoOwnerCommand.ExecuteAsync();

        Assert.True(_vm.IsMerge);
        Assert.Equal(owner.Id, _vm.Sides.Single(s => s.IsKept).Id);
        Assert.False(_vm.CanSwap);

        await _vm.OwnerConfirmCommand.ExecuteAsync(); // not asked yet: nothing runs
        Assert.True(_vm.IsMerge && Exists(other));

        for (var i = 0; i < 3; i++) await _vm.ConfirmMergeCommand.ExecuteAsync(); // never merges into the owner, however often
        Assert.True(_vm.IsOwnerConfirm);
        Assert.True(Exists(other));
        Assert.Equal(other.Id, _h.Store.Get(task.Id)!.ContactId);
        Assert.Empty(_moves);
        Assert.Contains("will become yours", _vm.OwnerConfirmText);

        await _vm.BackCommand.ExecuteAsync(); // Cancel: back on the contact, nothing merged
        Assert.True(_vm.IsDetail);
        Assert.True(Exists(other));

        await _vm.MergeIntoOwnerCommand.ExecuteAsync();
        await _vm.ConfirmMergeCommand.ExecuteAsync();
        await _vm.OwnerConfirmCommand.ExecuteAsync();

        Assert.False(Exists(other));
        Assert.Equal(owner.Id, _h.Store.Get(task.Id)!.ContactId);
        Assert.Equal((other.Id, (Guid?)owner.Id), _moves.Single());
        Assert.True(_vm.HasUndo);
    }

    [Fact]
    public async Task An_error_stays_with_the_merge_and_is_gone_once_it_is_left()
    {
        var (work, home) = Namesakes();
        await _vm.OpenListAsync();
        await _vm.DuplicatesCommand.ExecuteAsync();
        await _vm.ReviewCommand.ExecuteAsync(OnlyPair());
        _contacts.Update(_contacts.Get(home.Id)! with { Shared = true }); // set shared by someone else meanwhile

        await _vm.ConfirmMergeCommand.ExecuteAsync();

        Assert.Equal(ContactsViewModel.SharedMergeText, _vm.Status);
        Assert.True(_vm.IsMerge);
        Assert.True(Exists(home) && Exists(work));
        Assert.Empty(_moves);

        await _vm.BackCommand.ExecuteAsync();
        Assert.True(_vm.IsDuplicates || _vm.IsList);
        Assert.False(_vm.HasStatus);
    }

    [Fact]
    public async Task A_contact_that_is_gone_since_the_review_ends_it()
    {
        var (work, home) = Namesakes();
        await _vm.OpenListAsync();
        await _vm.DuplicatesCommand.ExecuteAsync();
        await _vm.ReviewCommand.ExecuteAsync(OnlyPair());
        _contacts.Delete(home.Id);

        await _vm.RefreshAsync();

        Assert.Equal(ContactsViewModel.ContactGoneText, _vm.Status);
        Assert.False(_vm.IsMerge);
        Assert.True(Exists(work));
    }

    // ---- Split ----

    [Fact]
    public async Task Split_moves_the_ticked_keys_to_a_new_contact()
    {
        var sam = AddContact("Sam Rivers", "sam@example.test");
        Key(sam, ContactKeyKind.Address, "sam@example.org");
        Key(sam, ContactKeyKind.Name, "Sam Rivers");
        var task = AddFor(sam, "Send the figures", "sam@example.org");
        await _vm.OpenAsync(sam.Id);

        await _vm.BeginSplitCommand.ExecuteAsync();
        Assert.True(_vm.IsSplit);
        Assert.Contains("stay with", _vm.SplitIntro);
        await _vm.ConfirmSplitCommand.ExecuteAsync(); // nothing ticked
        Assert.True(_vm.IsSplit);

        foreach (var k in _vm.SplitKeys) k.IsChecked = true; // all of them: one must stay
        Assert.False(_vm.SplitReady);
        await _vm.ConfirmSplitCommand.ExecuteAsync();
        Assert.Equal(1, _contacts.All().Count(c => c.DisplayName == "Sam Rivers"));

        foreach (var k in _vm.SplitKeys) k.IsChecked = k.Key.Value == "sam@example.org";
        await _vm.ConfirmSplitCommand.ExecuteAsync();

        Assert.True(_vm.IsDetail);
        Assert.Equal("Moved sam@example.org to a new contact.", _vm.Notice);
        Assert.Equal(["sam@example.test", "Sam Rivers"], _contacts.Keys(sam.Id).Select(k => k.Value).OrderByDescending(v => v.Contains('@')));
        var made = _contacts.All().Single(c => c.Id != sam.Id);
        Assert.Equal(made.Id, _h.Store.Get(task.Id)!.ContactId);
        Assert.Equal(["sam@example.org"], _contacts.Keys(made.Id).Select(k => k.Value));
        Assert.False(_vm.HasStatus);
    }

    [Fact]
    public async Task The_owners_settings_keys_cannot_be_ticked_for_a_split()
    {
        var owner = AddContact("Alex Moreau", owner: true);
        _contacts.AddKey(new ContactKey(owner.Id, ContactKeyKind.Name, "Alex Moreau", ContactKeyOrigin.Owner, Harness.Wed10am));
        _contacts.AddKey(new ContactKey(owner.Id, ContactKeyKind.Address, "alex@example.org", ContactKeyOrigin.Auto, Harness.Wed10am));
        await _vm.OpenAsync(owner.Id);

        await _vm.BeginSplitCommand.ExecuteAsync();

        Assert.Equal(["alex@example.org"], _vm.SplitKeys.Select(k => k.Label));
    }

    // ---- Delete ----

    [Fact]
    public async Task Delete_says_what_happens_then_removes_the_contact_and_clears_the_filter()
    {
        var sam = AddContact("Sam Rivers", "sam@example.test");
        var task = AddFor(sam, "Send the figures");
        await _vm.OpenAsync(sam.Id);

        await _vm.BeginDeleteCommand.ExecuteAsync();

        Assert.True(_vm.IsDelete);
        Assert.Contains("Their tasks stay", _vm.DeleteText);
        Assert.Contains("Notes Task keeps about them are deleted too", _vm.DeleteText);
        Assert.True(Exists(sam));

        await _vm.ConfirmDeleteCommand.ExecuteAsync();

        Assert.False(Exists(sam));
        Assert.True(_vm.IsList);
        Assert.Equal("Deleted Sam Rivers.", _vm.Notice);
        var kept = _h.Store.Get(task.Id)!;
        Assert.Null(kept.ContactId);
        Assert.Equal("Sam Rivers", kept.Requester);
        Assert.Equal((sam.Id, (Guid?)null), _moves.Single());
    }

    [Fact]
    public async Task The_owner_cannot_be_deleted_and_the_reason_stays_on_their_page()
    {
        var owner = AddContact("Alex Moreau", owner: true);
        var other = AddContact("Priya Nair");
        await _vm.OpenAsync(owner.Id);

        Assert.False(_vm.CanDelete);
        await _vm.BeginDeleteCommand.ExecuteAsync();

        Assert.False(_vm.IsDelete);
        Assert.Equal(ContactsViewModel.NoOwnerDeleteText, _vm.Status);
        Assert.True(Exists(owner));
        await _vm.OpenAsync(other.Id);
        Assert.False(_vm.HasStatus); // not under Priya
    }

    [Fact]
    public async Task Cancelling_a_delete_goes_back_to_the_contact_unchanged()
    {
        var sam = AddContact("Sam Rivers", "sam@example.test");
        await _vm.OpenAsync(sam.Id);
        await _vm.BeginDeleteCommand.ExecuteAsync();

        await _vm.BackCommand.ExecuteAsync();

        Assert.True(_vm.IsDetail);
        Assert.True(Exists(sam));
        Assert.Empty(_moves);
    }

    // ---- The All tasks filter ----

    private async Task<AllTasksViewModel> Filtered(Contact contact)
    {
        var all = new AllTasksViewModel(_h.Core);
        await all.OpenAsync();
        await all.ChooseAsync(all.Contacts.Single(c => c.Id == contact.Id));
        return all;
    }

    [Fact]
    public async Task A_filter_on_the_folded_contact_moves_to_the_kept_one_even_with_nothing_active()
    {
        var (work, home) = Namesakes();
        AddFor(home, "Send the figures");
        var all = await Filtered(home);

        await all.MoveFilterAsync(home.Id, work.Id);

        Assert.Equal(work.Id, all.ContactId);
        Assert.True(all.IsFiltered);
        Assert.False(string.IsNullOrEmpty(all.ContactName));
    }

    [Fact]
    public async Task A_filter_follows_the_merge_and_clears_on_Undo()
    {
        var (work, home) = Namesakes();
        AddFor(home, "Send the figures");
        var all = await Filtered(home);
        var moves = new System.Collections.Concurrent.ConcurrentQueue<Task>();
        _vm.FilterMoved += (from, to) => moves.Enqueue(all.MoveFilterAsync(from, to));
        await _vm.OpenListAsync();
        await _vm.DuplicatesCommand.ExecuteAsync();
        await _vm.ReviewCommand.ExecuteAsync(OnlyPair());

        await _vm.ConfirmMergeCommand.ExecuteAsync();
        await Task.WhenAll(moves).WaitAsync(Patience.HangGuard); // the filter's own move, not a guessed delay
        Assert.Equal(work.Id, all.ContactId);
        Assert.Single(all.Rows);

        await _vm.UndoCommand.ExecuteAsync();
        await Task.WhenAll(moves).WaitAsync(Patience.HangGuard);
        Assert.Null(all.ContactId);
    }

    [Fact]
    public async Task A_filter_on_a_deleted_contact_clears_and_another_filter_stays()
    {
        var sam = AddContact("Sam Rivers", "sam@example.test");
        var priya = AddContact("Priya Nair", "priya@example.test");
        AddFor(sam, "One");
        AddFor(priya, "Two");
        var onSam = await Filtered(sam);
        var onPriya = await Filtered(priya);
        var moves = new System.Collections.Concurrent.ConcurrentQueue<Task>();
        _vm.FilterMoved += (from, to) =>
        {
            moves.Enqueue(onSam.MoveFilterAsync(from, to));
            moves.Enqueue(onPriya.MoveFilterAsync(from, to));
        };
        await _vm.OpenAsync(sam.Id);
        await _vm.BeginDeleteCommand.ExecuteAsync();

        await _vm.ConfirmDeleteCommand.ExecuteAsync();
        await Task.WhenAll(moves).WaitAsync(Patience.HangGuard);

        Assert.Null(onSam.ContactId);
        Assert.Equal(priya.Id, onPriya.ContactId);
    }

    // ---- Late results, double-clicks, the rest ----

    private async Task ToReview(Contact? first = null)
    {
        await _vm.OpenListAsync();
        await _vm.DuplicatesCommand.ExecuteAsync();
        await _vm.ReviewCommand.ExecuteAsync(first is null ? _vm.Duplicates[0] : _vm.Duplicates.First(d => d.A == first.Id || d.B == first.Id));
    }

    [Fact]
    public async Task A_namesake_pair_reads_as_the_name_once_with_the_addresses_below()
    {
        Namesakes();
        AddContact("Priya", "p@example.test");
        AddContact("Priya Nair", "priya@example.test", day: 2);
        await _vm.OpenListAsync();

        var sams = _vm.Duplicates.Single(d => d.Reason == "Same name");
        Assert.Equal("Sam Lee", sams.Title);
        Assert.Equal("sam.lee@example.test and sam.lee@example.org", sams.Detail);
        var priyas = _vm.Duplicates.Single(d => d.Reason != "Same name");
        Assert.Equal("Priya and Priya Nair", priyas.Title);
        Assert.False(priyas.HasDetail);
    }

    [Fact]
    public async Task A_failed_merge_that_finishes_late_is_not_written_on_the_contact_now_open()
    {
        var (work, home) = Namesakes();
        var priya = AddContact("Priya Nair", "priya@example.test");
        await ToReview();
        _contacts.Update(_contacts.Get(home.Id)! with { Shared = true });
        Task merging, back, opening;
        using (_h.HoldStore())
        {
            merging = _vm.ConfirmMergeCommand.ExecuteAsync();
            back = _vm.BackCommand.ExecuteAsync();
            opening = _vm.OpenAsync(priya.Id);
        }

        await Task.WhenAll(merging, back, opening);

        Assert.Equal(priya.Id, _vm.SelectedId);
        Assert.False(_vm.HasStatus);
        await _vm.BackCommand.ExecuteAsync();
        Assert.True(_vm.IsList);
        Assert.StartsWith("Sam Lee", _vm.Status);
        Assert.EndsWith(ContactsViewModel.SharedMergeText, _vm.Status);
        Assert.True(Exists(work) && Exists(home));
    }

    [Fact]
    public async Task A_merge_that_finishes_late_leaves_the_owner_where_they_went_and_still_offers_Undo()
    {
        var (work, home) = Namesakes();
        var priya = AddContact("Priya Nair", "priya@example.test");
        await ToReview();
        Task merging, back, opening;
        using (_h.HoldStore())
        {
            merging = _vm.ConfirmMergeCommand.ExecuteAsync();
            back = _vm.BackCommand.ExecuteAsync();
            opening = _vm.OpenAsync(priya.Id);
        }

        await Task.WhenAll(merging, back, opening);

        Assert.False(Exists(home));
        Assert.True(_vm.IsDetail);
        Assert.Equal(priya.Id, _vm.SelectedId);
        Assert.True(_vm.HasUndo);
        Assert.Equal((home.Id, (Guid?)work.Id), _moves.Single());
    }

    [Fact]
    public async Task A_refused_undo_that_finishes_late_is_not_written_on_the_contact_now_open()
    {
        var (work, _) = Namesakes();
        var priya = AddContact("Priya Nair", "priya@example.test");
        await ToReview();
        await _vm.ConfirmMergeCommand.ExecuteAsync();
        _contacts.RemoveKey(work.Id, ContactKeyKind.Address, "sam.lee@example.org");
        Key(AddContact("Jonas Berg"), ContactKeyKind.Address, "sam.lee@example.org");
        Task undoing, opening;
        using (_h.HoldStore())
        {
            undoing = _vm.UndoCommand.ExecuteAsync();
            opening = _vm.OpenAsync(priya.Id);
        }

        await Task.WhenAll(undoing, opening);

        Assert.False(_vm.HasStatus);
        await _vm.BackCommand.ExecuteAsync();
        Assert.EndsWith(ContactsViewModel.CantUndoText, _vm.Status);
        Assert.StartsWith("Sam Lee", _vm.Status);
    }

    [Fact]
    public async Task A_dismissal_that_fails_late_is_not_written_on_the_contact_now_open()
    {
        var (_, home) = Namesakes();
        var priya = AddContact("Priya Nair", "priya@example.test");
        await _vm.OpenListAsync();
        await _vm.DuplicatesCommand.ExecuteAsync();
        var row = OnlyPair();
        _contacts.Delete(home.Id);
        Task dismissing, opening;
        using (_h.HoldStore())
        {
            dismissing = _vm.NotSameCommand.ExecuteAsync(row);
            opening = _vm.OpenAsync(priya.Id);
        }

        await Task.WhenAll(dismissing, opening);

        Assert.False(_vm.HasStatus);
        await _vm.BackCommand.ExecuteAsync();
        Assert.EndsWith(ContactsViewModel.ContactGoneText, _vm.Status);
    }

    [Fact]
    public async Task A_double_click_on_Not_the_same_cannot_dismiss_two_pairs()
    {
        Namesakes();
        AddContact("Priya Nair", "priya@example.test");
        AddContact("Priya Nair", "priya@example.org", day: 2);
        await _vm.OpenListAsync();
        await _vm.DuplicatesCommand.ExecuteAsync();
        Assert.Equal(2, _vm.Duplicates.Count);
        var (first, second) = (_vm.Duplicates[0], _vm.Duplicates[1]);

        await _vm.NotSameCommand.ExecuteAsync(first);
        await _vm.NotSameCommand.ExecuteAsync(second); // the click that lands on the next pair

        Assert.Equal(second, Assert.Single(_vm.Duplicates));
        _h.Clock.Advance(TimeSpan.FromMilliseconds(600));
        await _vm.NotSameCommand.ExecuteAsync(second);
        Assert.Empty(_vm.Duplicates);
    }

    private async Task<Contact> MergedWithSpares()
    {
        Namesakes();
        AddContact("Priya Nair", "priya@example.test");
        AddContact("Priya Nair", "priya@example.org", day: 2);
        var jo = AddContact("Jo Hart", "jo@example.test");
        Key(jo, ContactKeyKind.Address, "jo@example.org");
        await ToReview(_contacts.All().First(c => c.DisplayName == "Sam Lee"));
        await _vm.ConfirmMergeCommand.ExecuteAsync();
        Assert.True(_vm.HasUndo);
        return jo;
    }

    [Fact]
    public async Task Split_ends_the_Undo_offer()
    {
        var jo = await MergedWithSpares();
        await _vm.OpenAsync(jo.Id);
        await _vm.BeginSplitCommand.ExecuteAsync();
        _vm.SplitKeys[0].IsChecked = true;

        await _vm.ConfirmSplitCommand.ExecuteAsync();

        Assert.False(_vm.HasUndo);
    }

    [Fact]
    public async Task Delete_ends_the_Undo_offer()
    {
        var jo = await MergedWithSpares();
        await _vm.OpenAsync(jo.Id);
        await _vm.BeginDeleteCommand.ExecuteAsync();

        await _vm.ConfirmDeleteCommand.ExecuteAsync();

        Assert.False(_vm.HasUndo);
    }

    [Fact]
    public async Task Not_the_same_ends_the_Undo_offer()
    {
        await MergedWithSpares();
        await _vm.DuplicatesCommand.ExecuteAsync();

        await _vm.NotSameCommand.ExecuteAsync(OnlyPair());

        Assert.False(_vm.HasUndo);
    }

    [Fact]
    public async Task Split_names_what_moved_and_the_owner_reads_as_you()
    {
        var sam = AddContact("Sam Rivers", "sam@example.test");
        Key(sam, ContactKeyKind.Address, "sam@example.org");
        Key(sam, ContactKeyKind.Alias, "Sammy");
        await _vm.OpenAsync(sam.Id);
        await _vm.BeginSplitCommand.ExecuteAsync();
        foreach (var k in _vm.SplitKeys) k.IsChecked = k.Key.Value is "sam@example.org" or "Sammy";

        await _vm.ConfirmSplitCommand.ExecuteAsync();
        Assert.Equal("Moved 2 addresses and names to a new contact.", _vm.Notice);

        var owner = AddContact("Alex Moreau", "alex@example.org", owner: true);
        await _vm.OpenAsync(owner.Id);
        Assert.Contains("about you stay with you", _vm.SplitIntro);
        Assert.Equal("Delete You", _vm.DeleteName);
    }
}
