using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>Suggestions, merge and undo, split, not the same, key edits, delete (docs/CONTACTS-PROFILE.md).</summary>
public class ContactEditorTests : IDisposable
{
    private static readonly CoreOptions Owned = new()
    {
        OwnerName = "Alex Rivera", OwnerAliases = ["Lex"], OwnerAddresses = ["alex.rivera@example.test"],
    };

    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am);
    private readonly ContactStore _contacts;
    private readonly ContactEditor _edit;
    private TaskService _svc;

    public ContactEditorTests()
    {
        _contacts = new ContactStore(_store);
        _edit = new ContactEditor(_store, _clock);
        _svc = new TaskService(_store, Owned, _clock);
        _svc.StartContacts();
    }

    public void Dispose() => _store.Dispose();

    private TaskItem Mail(string from, string? address, string? requester = null, SourceKind kind = SourceKind.Email)
    {
        _clock.Advance(TimeSpan.FromMinutes(1));
        var m = Fx.Msg(from: from, at: _clock.GetUtcNow(), kind: kind) with { FromAddress = address };
        return _svc.Ingest(m, Fx.Ask(m, requester: requester)).Task!;
    }

    private TaskItem Digest(string requester) => Mail("Microsoft Teams", null, requester, SourceKind.TeamsDigest);

    private Guid C(TaskItem t) => _store.Get(t.Id)!.ContactId!.Value;

    private string[] Keys(Guid id, ContactKeyKind kind) =>
        _contacts.Keys(id).Where(k => k.Kind == kind).Select(k => k.Value).ToArray();

    /// <summary>Everything a merge touches, to compare before and after an undo.</summary>
    private string Snapshot() => string.Join("\n",
        _contacts.All().Select(c => c.ToString())
            .Concat(_contacts.All().SelectMany(c => _contacts.Keys(c.Id)).Select(k => k.ToString()).Order())
            .Concat(_store.All(TaskDirection.Owed).Select(t => $"{t.Id} {t.ContactId}").Order())
            .Concat(_contacts.NotSame().Select(p => p.ToString())));

    // ---- Suggestions ----

    [Fact]
    public void Suggests_same_full_name_and_first_name_pairs_never_not_same_or_shared()
    {
        var sam1 = C(Mail("Sam Lee", "sam.lee@contoso.example"));
        var sam2 = C(Mail("Sam Lee", "sam@fabrikam.example")); // rule 8: never merged, suggested
        var sales = C(Mail("Lee, Sam (Sales)", "sales@contoso.example")); // decorated: address only
        var oneWord = C(Digest("Sam"));
        var mailbox = C(Mail("Sam Lee", "team@contoso.example"));
        Mail("Jo Park", "team@contoso.example"); // second name: shared

        var found = _edit.Suggestions();
        Assert.True(_contacts.Get(mailbox)!.Shared);
        Assert.DoesNotContain(found, s => s.A == mailbox || s.B == mailbox);
        Assert.Contains(new DuplicateSuggestion(sam1, sam2, DuplicateReason.SameName), found);
        Assert.Contains(new DuplicateSuggestion(sam1, sales, DuplicateReason.SameName), found);
        Assert.Contains(new DuplicateSuggestion(oneWord, sam1, DuplicateReason.FirstName), found);

        _edit.NotSame(sam2, sam1);
        Assert.DoesNotContain(_edit.Suggestions(), s => s.A == sam1 && s.B == sam2 || s.A == sam2 && s.B == sam1);
    }

    [Fact]
    public void The_owner_is_never_suggested()
    {
        var namesake = C(Mail("Alex Rivera", "alex.rivera@fabrikam.example"));
        var oneWord = C(Digest("Alex"));
        var owner = _contacts.Owner()!.Id;

        var found = _edit.Suggestions();
        Assert.DoesNotContain(found, s => s.A == owner || s.B == owner);
        Assert.Equal([new DuplicateSuggestion(oneWord, namesake, DuplicateReason.FirstName)], found);
    }

    // ---- Merge and undo ----

    [Fact]
    public void Merge_moves_tasks_keys_weight_and_the_resolver_follows()
    {
        var backfilled = Digest("Sam Lee"); // address-less "Sam Lee"
        var sales = Mail("Lee, Sam (Sales)", "sales@contoso.example");
        var keep = C(backfilled);
        _contacts.Update(_contacts.Get(C(sales))! with { Weight = 2 });

        var undo = _edit.Merge(keep, C(sales));

        Assert.Null(_contacts.Get(undo.FoldedId));
        var kept = _contacts.Get(keep)!;
        Assert.Equal(("Sam Lee", 2.0, true), (kept.DisplayName, kept.Weight, kept.Confirmed));
        Assert.Equal(["sales@contoso.example"], Keys(keep, ContactKeyKind.Address));
        Assert.Equal(keep, C(sales));
        // The folded address now resolves to the kept contact (rule 2).
        Assert.Equal(keep, C(Mail("Lee, Sam (Sales)", "sales@contoso.example")));
    }

    [Fact]
    public void Merging_two_holders_of_one_name_keeps_the_name_once()
    {
        var a = C(Mail("Sam Lee", "sam.lee@contoso.example"));
        var b = C(Mail("Sam Lee", "sam@fabrikam.example"));

        _edit.Merge(a, b);

        Assert.Equal(["Sam Lee"], Keys(a, ContactKeyKind.Name));
        Assert.Equal(2, Keys(a, ContactKeyKind.Address).Length);
        Assert.Equal(a, C(Mail("Sam Lee", "sam@fabrikam.example")));
    }

    [Fact]
    public void Undo_restores_exactly_what_was_there()
    {
        var a = C(Mail("Sam Lee", "sam.lee@contoso.example"));
        var bTask = Mail("Sam Lee", "sam@fabrikam.example");
        var b = C(bTask);
        var third = C(Mail("Jo Park", "jo@contoso.example"));
        _edit.AddKey(b, ContactKeyKind.Alias, "Sammy");
        _contacts.Update(_contacts.Get(b)! with { Weight = 3 });
        _edit.NotSame(b, third);
        var before = Snapshot();

        _clock.Advance(TimeSpan.FromHours(1));
        var undo = _edit.Merge(a, b, displayName: "Samuel Lee");
        Assert.Contains(_contacts.NotSame(), p => p.A == a && p.B == third || p.A == third && p.B == a);
        Assert.NotEqual(before, Snapshot());

        Assert.True(_edit.Undo(undo));
        Assert.Equal(before, Snapshot());
        Assert.False(_edit.Undo(undo)); // already undone
    }

    [Fact]
    public void Merge_keeps_both_memos_and_takes_org_details_the_kept_one_lacks_and_undo_restores_both_rows()
    {
        var a = C(Mail("Sam Lee", "sam.lee@contoso.example"));
        var b = C(Mail("Sam Lee", "sam@fabrikam.example"));
        _contacts.SetMemo(a, "Prefers calls");
        _contacts.SetMemo(b, "Owes budget reply");
        _contacts.SetOrgInfo(b, "Finance", "Analyst", "Fabrikam", "jo@fabrikam.example", Fx.Wed10am);
        var before = Snapshot();

        var undo = _edit.Merge(a, b);
        var kept = _contacts.Get(a)!;
        Assert.Equal(("Prefers calls / Owes budget reply", "Finance", "Analyst", "Fabrikam", "jo@fabrikam.example", (DateTimeOffset?)Fx.Wed10am),
            (kept.Memo, kept.Department, kept.JobTitle, kept.Company, kept.ManagerAddress, kept.OrgCheckedAt));

        Assert.True(_edit.Undo(undo));
        Assert.Equal(before, Snapshot()); // the folded row comes back with its memo and org, the kept one without them
    }

    [Fact]
    public void Merge_keeps_the_kept_org_and_one_memo_and_undo_keeps_a_memo_changed_since()
    {
        var a = C(Mail("Sam Lee", "sam.lee@contoso.example"));
        var b = C(Mail("Sam Lee", "sam@fabrikam.example"));
        _contacts.SetOrgInfo(a, "Legal", null, null, null, Fx.Wed10am);
        _contacts.SetOrgInfo(b, "Finance", null, null, null, Fx.Wed10am);
        _contacts.SetMemo(b, "Owes budget reply");

        var undo = _edit.Merge(a, b);
        Assert.Equal(("Owes budget reply", "Legal"), (_contacts.Get(a)!.Memo, _contacts.Get(a)!.Department));

        _contacts.SetMemo(a, "Owner's new note");
        Assert.True(_edit.Undo(undo));
        Assert.Equal("Owner's new note", _contacts.Get(a)!.Memo);
        Assert.Equal(("Owes budget reply", "Finance"), (_contacts.Get(b)!.Memo, _contacts.Get(b)!.Department));
    }

    [Fact]
    public void Bulk_keys_match_each_contacts_keys_and_topics_count_the_same_tasks_as_the_counts()
    {
        var a = C(Mail("Sam Lee", "sam.lee@contoso.example"));
        _edit.AddKey(a, ContactKeyKind.Alias, "Sammy");
        C(Mail("Jo Park", "jo@contoso.example"));
        var all = _contacts.AllKeys();
        foreach (var c in _contacts.All())
            Assert.Equal(_contacts.Keys(c.Id), all.GetValueOrDefault(c.Id) ?? []);
        Assert.Equal(_contacts.All().Select(c => _contacts.Keys(c.Id)),
            _svc.ContactsWithKeys().Select(c => c.Keys));

        // Two new (triage) tasks in Hiring, one active in Travel: the topic follows the active one the counts show.
        var hiring = _store.AddCategory("Hiring").Id;
        var travel = _store.AddCategory("Travel").Id;
        var tasks = _store.All(TaskDirection.Owed).Where(t => t.ContactId == a).ToList();
        _store.Save(tasks[0] with { State = TaskState.Active, CategoryId = travel });
        foreach (var i in new[] { 1, 2 })
            _store.Save(tasks[0] with { Id = Guid.NewGuid(), State = TaskState.New, CategoryId = hiring, SourceIds = [$"new-{i}"] });
        Assert.Equal(1, _svc.ActiveTasksByContact().Single(c => c.Contact.Id == a).Active);
        Assert.Equal("Travel", _svc.PrimaryCategoriesByContact()[a]);
    }

    [Fact]
    public void Undo_leaves_tasks_that_arrived_after_the_merge_on_the_kept_contact()
    {
        var a = C(Mail("Sam Lee", "sam.lee@contoso.example"));
        var b = C(Mail("Sam Lee", "sam@fabrikam.example"));
        var undo = _edit.Merge(a, b);
        var later = Mail("Sam Lee", "sam.lee@contoso.example");

        Assert.True(_edit.Undo(undo));
        Assert.Equal(a, C(later));
    }

    [Fact]
    public void Undo_keeps_what_changed_since_and_returns_late_tasks_to_their_address()
    {
        var a = C(Mail("Sam Lee", "sam.lee@contoso.example"));
        var b = C(Mail("Sam Lee", "sam@fabrikam.example"));
        _contacts.Update(_contacts.Get(b)! with { Weight = 2 });
        var undo = _edit.Merge(a, b);
        var late = Mail("Sam Lee", "sam@fabrikam.example"); // goes to a while merged
        Assert.Equal(a, C(late));
        _edit.Rename(a, "Samuel Lee");
        Mail("Jo Park", "sam.lee@contoso.example"); // a second name marks a shared

        Assert.True(_edit.Undo(undo));
        var kept = _contacts.Get(a)!;
        Assert.Equal(("Samuel Lee", true, null, true), (kept.DisplayName, kept.Shared, kept.Weight, kept.Confirmed));
        Assert.Equal(b, C(late));
        Assert.Equal(2, _contacts.Get(b)!.Weight);
    }

    [Fact]
    public void Undo_skips_pairs_with_a_deleted_contact()
    {
        var a = C(Mail("Sam Lee", "sam.lee@contoso.example"));
        var b = C(Mail("Sam Lee", "sam@fabrikam.example"));
        var third = C(Mail("Jo Park", "jo@contoso.example"));
        _edit.NotSame(b, third);
        var undo = _edit.Merge(a, b);
        _edit.Delete(third);

        Assert.True(_edit.Undo(undo));
        Assert.Empty(_contacts.NotSame());
        Assert.NotNull(_contacts.Get(b));
    }

    [Fact]
    public void Undo_after_the_folded_address_moved_elsewhere_changes_nothing()
    {
        var a = C(Mail("Sam Lee", "sam.lee@contoso.example"));
        var b = C(Mail("Sam Lee", "sam@fabrikam.example"));
        var undo = _edit.Merge(a, b);
        _edit.Split(a, [(ContactKeyKind.Address, "sam@fabrikam.example")]);
        var before = Snapshot();

        Assert.False(_edit.Undo(undo));
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void Undo_never_moves_the_kept_contacts_own_tasks()
    {
        var inbox = C(Mail("Team Inbox", "team@contoso.example"));
        var jo = Mail("Jo Park", "team@contoso.example"); // marks the inbox shared, resolves by name
        var k = C(jo);
        Assert.NotEqual(inbox, k);
        Assert.Equal("team@contoso.example", jo.RequesterAddress);
        _edit.SetShared(inbox, false);

        var undo = _edit.Merge(k, inbox);
        Assert.True(_edit.Undo(undo));
        Assert.Equal(k, C(jo));
    }

    [Fact]
    public void Undo_refuses_when_a_folded_alias_is_now_on_another_contact()
    {
        var a = C(Mail("Sam Lee", "sam.lee@contoso.example"));
        var b = C(Mail("Sam Lee", "sam@fabrikam.example"));
        var jo = C(Mail("Jo Park", "jo@contoso.example"));
        _edit.AddKey(b, ContactKeyKind.Alias, "Sammy");
        var undo = _edit.Merge(a, b);
        _edit.RemoveKey(a, ContactKeyKind.Alias, "Sammy");
        _edit.AddKey(jo, ContactKeyKind.Alias, "Sammy");
        var before = Snapshot();

        Assert.False(_edit.Undo(undo));
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void Undo_of_a_merge_into_the_owner_restores_both()
    {
        var laptop = C(Mail("A. Rivera (Laptop)", "alex@home.example"));
        var owner = _contacts.Owner()!.Id;
        var before = Snapshot();

        var undo = _edit.Merge(owner, laptop, confirmOwner: true);
        Assert.True(_edit.Undo(undo));

        Assert.Equal(before, Snapshot());
        Assert.Equal(laptop, C(Mail("A. Rivera (Laptop)", "alex@home.example")));
    }

    [Fact]
    public void Merge_refuses_shared_contacts_the_owner_as_folded_and_one_contact()
    {
        var sam = C(Mail("Sam Lee", "sam.lee@contoso.example"));
        var mailbox = C(Mail("Team Inbox", "team@contoso.example"));
        Mail("Jo Park", "team@contoso.example");
        var owner = _contacts.Owner()!.Id;

        Assert.Throws<InvalidOperationException>(() => _edit.Merge(sam, mailbox));
        Assert.Throws<InvalidOperationException>(() => _edit.Merge(mailbox, sam));
        Assert.Throws<InvalidOperationException>(() => _edit.Merge(sam, owner));
        Assert.Throws<ArgumentException>(() => _edit.Merge(sam, sam));
        Assert.NotNull(_contacts.Get(mailbox));
    }

    [Fact]
    public void Merging_into_the_owner_survives_the_next_settings_sync()
    {
        var laptop = Mail("A. Rivera (Laptop)", "alex@home.example");
        var owner = _contacts.Owner()!.Id;

        Assert.Throws<InvalidOperationException>(() => _edit.Merge(owner, C(laptop))); // the page asks twice
        _edit.Merge(owner, C(laptop), confirmOwner: true);
        _svc = new TaskService(_store, Owned, _clock);
        _svc.StartContacts();
        _svc.Options = Owned with { OwnerAliases = [] }; // a settings change syncs the owner again

        Assert.Contains("alex@home.example", Keys(owner, ContactKeyKind.Address));
        Assert.Equal("Alex Rivera", _contacts.Get(owner)!.DisplayName);
        Assert.Equal(owner, C(Mail("Someone Else", "alex@home.example"))); // an owner-held address is the owner
        Assert.False(_contacts.Get(owner)!.Shared);
    }

    [Fact]
    public void A_catch_all_folds_into_a_person_and_a_new_mention_is_not_joined()
    {
        var sam1 = C(Mail("Sam Lee", "sam.lee@contoso.example"));
        C(Mail("Sam Lee", "sam@fabrikam.example"));
        var mention = Digest("Sam Lee"); // several holders: the address-less catch-all
        var catchAll = C(mention);

        _edit.Merge(sam1, catchAll);

        Assert.Equal(sam1, C(mention));
        var next = C(Digest("Sam Lee"));
        Assert.NotEqual(sam1, next); // still ambiguous: a new catch-all, never the merged one
        Assert.Empty(Keys(next, ContactKeyKind.Address));
    }

    // ---- Split ----

    [Fact]
    public void Split_moves_keys_and_the_tasks_their_evidence_points_to()
    {
        var work = Mail("Sam Lee", "sam.lee@contoso.example");
        var id = C(work);
        _edit.AddKey(id, ContactKeyKind.Address, "sam@fabrikam.example");
        var other = Mail("Sam Lee", "sam@fabrikam.example");
        Assert.Equal(id, C(other));

        var made = _edit.Split(id, [(ContactKeyKind.Address, "SAM@fabrikam.example")]);

        Assert.Equal(made, C(other));
        Assert.Equal(id, C(work));
        Assert.Equal(["sam@fabrikam.example"], Keys(made, ContactKeyKind.Address));
        Assert.True(_contacts.Get(made)!.Confirmed);
        Assert.Contains(_contacts.NotSame(), p => p.A == id && p.B == made || p.A == made && p.B == id);
        Assert.DoesNotContain(_edit.Suggestions(), s => s.A == id && s.B == made || s.A == made && s.B == id);
        // The resolver keeps them apart (rule 2 on each address).
        Assert.Equal(made, C(Mail("Sam Lee", "sam@fabrikam.example")));
        Assert.Equal(id, C(Mail("Sam Lee", "sam.lee@contoso.example")));
    }

    [Fact]
    public void Split_by_name_renames_the_contact_and_moves_its_name_only_tasks()
    {
        var digest = Digest("Robin Hale");
        var id = C(digest);
        _edit.AddKey(id, ContactKeyKind.Name, "Robin Shaw");
        var shaw = Digest("Robin Shaw");
        Assert.Equal(id, C(shaw));

        var made = _edit.Split(id, [(ContactKeyKind.Name, "Robin Hale")]);

        Assert.Equal(("Robin Shaw", "Robin Hale"), (_contacts.Get(id)!.DisplayName, _contacts.Get(made)!.DisplayName));
        Assert.Equal(made, C(digest));
        Assert.Equal(id, C(shaw));
        Assert.Equal(made, C(Digest("Robin Hale")));
    }

    [Fact]
    public void Split_refuses_no_keys_every_key_and_the_owners_settings_keys()
    {
        var id = C(Mail("Sam Lee", "sam.lee@contoso.example"));
        var owner = _contacts.Owner()!.Id;

        Assert.Throws<ArgumentException>(() => _edit.Split(id, []));
        Assert.Throws<ArgumentException>(() => _edit.Split(id, [(ContactKeyKind.Alias, "Nobody Here")]));
        Assert.Throws<ArgumentException>(() => _edit.Split(id,
            [(ContactKeyKind.Name, "Sam Lee"), (ContactKeyKind.Address, "sam.lee@contoso.example")]));
        Assert.Throws<InvalidOperationException>(() => _edit.Split(owner, [(ContactKeyKind.Alias, "Lex")]));
        Assert.Single(_contacts.All(), c => !c.IsOwner);
    }

    [Fact]
    public void Split_copies_the_weight_and_can_move_an_owner_auto_key()
    {
        var sam = C(Mail("Sam Lee", "sam.lee@contoso.example"));
        _edit.AddKey(sam, ContactKeyKind.Address, "sam@fabrikam.example");
        _contacts.Update(_contacts.Get(sam)! with { Weight = 3 });
        Assert.Equal(3, _contacts.Get(_edit.Split(sam, [(ContactKeyKind.Address, "sam@fabrikam.example")]))!.Weight);

        var owner = _contacts.Owner()!.Id;
        _edit.AddKey(owner, ContactKeyKind.Address, "alex@home.example");
        var made = _edit.Split(owner, [(ContactKeyKind.Address, "alex@home.example")]);
        Assert.Equal(["alex@home.example"], Keys(made, ContactKeyKind.Address));
        Assert.Equal(["alex.rivera@example.test"], Keys(owner, ContactKeyKind.Address));
        Assert.Equal("Alex Rivera", _contacts.Get(owner)!.DisplayName);
    }

    // ---- Key edits and delete ----

    [Fact]
    public void Removing_the_display_name_key_renames_and_bad_values_are_refused()
    {
        var id = C(Digest("Robin Hale"));
        _edit.AddKey(id, ContactKeyKind.Name, "Robin Shaw");

        Assert.True(_edit.RemoveKey(id, ContactKeyKind.Name, "robin hale"));
        Assert.Equal("Robin Shaw", _contacts.Get(id)!.DisplayName);
        Assert.Throws<ArgumentException>(() => _edit.AddKey(id, ContactKeyKind.Address, "not an address"));
        Assert.Throws<ArgumentException>(() => _edit.AddKey(id, ContactKeyKind.Alias, "   "));
    }

    [Fact]
    public void A_held_address_or_alias_is_refused_with_its_holder_a_name_may_be_shared()
    {
        var sam = C(Mail("Sam Lee", "sam.lee@contoso.example"));
        var jo = C(Mail("Jo Park", "jo@contoso.example"));

        Assert.Equal(sam, _edit.AddKey(jo, ContactKeyKind.Address, "Sam.Lee@contoso.example")?.Id);
        Assert.Null(_edit.AddKey(jo, ContactKeyKind.Name, "Sam Lee"));
        Assert.Null(_edit.AddKey(jo, ContactKeyKind.Alias, "JP"));
        Assert.Equal(jo, _edit.AddKey(sam, ContactKeyKind.Alias, "jp")?.Id);
        Assert.Equal(ContactKeyOrigin.Owner, _contacts.Keys(jo).Single(k => k.Kind == ContactKeyKind.Alias).Origin);
        Assert.True(_edit.RemoveKey(jo, ContactKeyKind.Name, "sam lee"));
        Assert.False(_edit.RemoveKey(jo, ContactKeyKind.Name, "sam lee"));
        Assert.True(_contacts.Get(jo)!.Confirmed);
    }

    [Fact]
    public void Owner_edits_keep_settings_keys_for_settings()
    {
        var owner = _contacts.Owner()!.Id;

        Assert.Null(_edit.AddKey(owner, ContactKeyKind.Address, "alex@home.example"));
        _svc.Options = Owned with { OwnerAliases = ["Al"] }; // the sync removes only settings keys

        Assert.Contains("alex@home.example", Keys(owner, ContactKeyKind.Address));
        Assert.Equal(["Al"], Keys(owner, ContactKeyKind.Alias));
        Assert.Throws<InvalidOperationException>(() => _edit.AddKey(owner, ContactKeyKind.Alias, "Ace"));
        Assert.Throws<InvalidOperationException>(() => _edit.AddKey(owner, ContactKeyKind.Name, "A. Rivera"));
        Assert.Throws<InvalidOperationException>(() =>
            _edit.RemoveKey(owner, ContactKeyKind.Address, "alex.rivera@example.test"));
        Assert.True(_edit.RemoveKey(owner, ContactKeyKind.Address, "alex@home.example"));
        Assert.Throws<InvalidOperationException>(() => _edit.Rename(owner, "Me"));
        Assert.Throws<InvalidOperationException>(() => _edit.Delete(owner));
    }

    [Fact]
    public void Rename_shared_and_delete()
    {
        var task = Mail("Team Inbox", "team@contoso.example");
        Mail("Jo Park", "team@contoso.example");
        var id = C(task);

        _edit.Rename(id, "  Support desk ");
        _edit.SetShared(id, false);
        Assert.Equal(("Support desk", false, true),
            (_contacts.Get(id)!.DisplayName, _contacts.Get(id)!.Shared, _contacts.Get(id)!.Confirmed));

        Assert.True(_edit.Delete(id));
        Assert.False(_edit.Delete(id));
        Assert.Null(_store.Get(task.Id)!.ContactId);
        Assert.Equal("Team Inbox", _store.Get(task.Id)!.Requester);
    }

    // ---- Proactive add ----

    [Fact]
    public void AddContact_saves_name_normalised_email_and_weight_and_matches_later_mail()
    {
        var added = _svc.AddContact("  Sarah Chen ", " SMTP:Sarah.Chen@Contoso.Example ", 3.0);
        Assert.Equal(AddContactError.None, added.Error);
        var c = Assert.IsType<Contact>(added.Contact);
        Assert.Equal(("Sarah Chen", 3.0, true), (c.DisplayName, c.Weight, c.Confirmed));
        Assert.Equal(["Sarah Chen"], Keys(c.Id, ContactKeyKind.Name));
        Assert.Equal(["sarah.chen@contoso.example"], Keys(c.Id, ContactKeyKind.Address));

        // Incoming email from that address resolves straight to the proactive contact and uses its weight.
        var mail = Mail("Chen, Sarah", "sarah.chen@contoso.example");
        Assert.Equal(c.Id, C(mail));

        // Name-only contact with Normal (1.0) weight stores unset weight and attaches address on first mail.
        var nameOnly = _svc.AddContact("Priya Patel");
        Assert.Equal(AddContactError.None, nameOnly.Error);
        Assert.Null(nameOnly.Contact!.Weight);
        Assert.Empty(Keys(nameOnly.Contact.Id, ContactKeyKind.Address));
        var priyaMail = Mail("Priya Patel", "priya@contoso.example");
        Assert.Equal(nameOnly.Contact.Id, C(priyaMail));
    }

    [Fact]
    public void AddContact_rejects_blank_or_invalid_name_owner_identity_malformed_and_duplicate_email()
    {
        var sam = _svc.AddContact("Sam Lee", "sam.lee@contoso.example", 2.0).Contact!;

        Assert.Equal(AddContactError.BlankName, _svc.AddContact("   ").Error);
        Assert.Equal(AddContactError.InvalidName, _svc.AddContact("---").Error);
        Assert.Equal(AddContactError.OwnName, _svc.AddContact("Alex Rivera").Error);
        Assert.Equal(AddContactError.OwnName, _svc.AddContact("Lex").Error);
        Assert.Equal(AddContactError.OwnAddress, _svc.AddContact("alex.rivera@example.test").Error);
        Assert.Equal(AddContactError.InvalidEmail, _svc.AddContact("Jo Park", "not-an-email").Error);
        Assert.Equal(AddContactError.OwnAddress, _svc.AddContact("Jo Park", "ALEX.RIVERA@example.test").Error);

        var dup = _svc.AddContact("Another Sam", "SAM.LEE@contoso.example");
        Assert.Equal(AddContactError.DuplicateEmail, dup.Error);
        Assert.Equal(sam.Id, dup.ExistingHolder?.Id);
        Assert.Equal(2, _contacts.All().Count); // owner + Sam only; no partial writes
    }
}
