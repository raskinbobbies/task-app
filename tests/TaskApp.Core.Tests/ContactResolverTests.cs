using Microsoft.Data.Sqlite;
using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>Identity resolution at ingest (docs/CONTACTS-PROFILE.md, "Identity resolution"), one test per rule row.</summary>
public class ContactResolverTests : IDisposable
{
    private static readonly CoreOptions Owned = new()
    {
        OwnerName = "Alex Rivera", OwnerAliases = ["Lex"], OwnerAddresses = ["alex.rivera@example.test"],
    };

    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am);
    private readonly List<string> _log = [];
    private readonly ContactStore _contacts;
    private TaskService _svc;

    public ContactResolverTests()
    {
        _contacts = new ContactStore(_store);
        _svc = Start(Owned);
    }

    public void Dispose() => _store.Dispose();

    private TaskService Start(CoreOptions options) => Started(new TaskService(_store, options, _clock, _log.Add));

    private static TaskService Started(TaskService svc)
    {
        svc.StartContacts();
        return svc;
    }

    private TaskItem Digest(string requester) => In(Mail("Microsoft Teams", null, SourceKind.TeamsDigest), requester);

    private static SourceMessage Mail(string from, string? address, SourceKind kind = SourceKind.Email) =>
        Fx.Msg(from: from, kind: kind) with { FromAddress = address };

    private TaskItem In(SourceMessage m, string? requester = null) => _svc.Ingest(m, Fx.Ask(m, requester: requester)).Task!;

    private Contact Of(TaskItem t) => _contacts.Get(t.ContactId ?? throw new Xunit.Sdk.XunitException("no contact"))!;

    private string[] Keys(TaskItem t, ContactKeyKind kind) =>
        _contacts.Keys(t.ContactId!.Value).Where(k => k.Kind == kind).Select(k => k.Value).ToArray();

    // ---- Rule 1: owner ----

    [Fact]
    public void Rule1_owner_contact_is_made_from_settings_at_start()
    {
        var owner = _contacts.Owner()!;
        Assert.Equal("Alex Rivera", owner.DisplayName);
        Assert.True(owner.Confirmed);
        Assert.Equal(3, _contacts.Keys(owner.Id).Count(k => k.Origin == ContactKeyOrigin.Owner));
    }

    [Fact]
    public void Rule1_owner_address_and_full_name_resolve_to_the_owner()
    {
        var owner = _contacts.Owner()!.Id;
        var byAddress = In(Mail("A. Rivera (Laptop)", "Alex.Rivera@Example.test"));
        var byName = Digest("Rivera, Alex");

        Assert.Equal([owner, owner], [byAddress.ContactId, byName.ContactId]);
        Assert.Equal("Alex.Rivera@Example.test", byAddress.RequesterAddress);
        Assert.Single(_contacts.All());
    }

    [Fact]
    public void Rule1_a_namesake_from_another_address_is_not_the_owner()
    {
        var namesake = In(Mail("Alex Rivera", "alex.rivera@fabrikam.example"));
        Assert.NotEqual(_contacts.Owner()!.Id, namesake.ContactId);
        Assert.Equal(["alex.rivera@fabrikam.example"], Keys(namesake, ContactKeyKind.Address));
    }

    [Fact]
    public void Rule1_a_one_word_owner_alias_without_an_address_is_not_the_owner()
    {
        var lex = Digest("Lex");
        Assert.NotEqual(_contacts.Owner()!.Id, lex.ContactId);
        Assert.Equal("Lex", Of(lex).DisplayName);
    }

    [Fact]
    public void Rule1_settings_edits_update_the_owner_keys()
    {
        _svc.Options = Owned with { OwnerAliases = ["AR"], OwnerAddresses = ["alex@personal.example"] };

        var owner = _contacts.Owner()!;
        var keys = _contacts.Keys(owner.Id).Select(k => (k.Kind, k.Value)).ToHashSet();
        Assert.Equal([(ContactKeyKind.Address, "alex@personal.example"), (ContactKeyKind.Alias, "AR"),
            (ContactKeyKind.Name, "Alex Rivera")], keys.OrderBy(k => k.Kind));
        Assert.Equal(owner.Id, In(Mail("Alex", "alex@personal.example")).ContactId);
    }

    // ---- Rule 2: the requester is the sender, address known ----

    [Fact]
    public void Rule2_a_known_address_is_its_contact_and_the_first_name_seen_becomes_a_key()
    {
        var first = In(Mail("Sam Lee", "sam.lee@contoso.example"));
        var again = In(Mail("Lee, Sam", "SAM.LEE@contoso.example"));

        Assert.Equal(first.ContactId, again.ContactId);
        Assert.Equal("sam.lee@contoso.example", first.RequesterAddress);
        Assert.Equal(["Sam Lee"], Keys(first, ContactKeyKind.Name));
        Assert.Equal(["sam.lee@contoso.example"], Keys(first, ContactKeyKind.Address));
        Assert.False(Of(first).Confirmed);
    }

    [Fact]
    public void Rule2_a_new_address_joins_the_one_contact_with_that_full_name_if_it_has_no_address()
    {
        var digest = Digest("Priya Shah");
        var mail = In(Mail("Priya Shah", "priya.shah@contoso.example"));

        Assert.Equal(digest.ContactId, mail.ContactId);
        Assert.Equal(["priya.shah@contoso.example"], Keys(mail, ContactKeyKind.Address));
    }

    [Fact]
    public void Rule2_an_address_only_display_name_is_replaced_by_the_first_real_name()
    {
        var bare = In(Mail("sam.lee@contoso.example", "sam.lee@contoso.example"));
        Assert.Empty(Keys(bare, ContactKeyKind.Name));

        var named = In(Mail("Sam Lee", "sam.lee@contoso.example"));
        Assert.Equal(bare.ContactId, named.ContactId);
        Assert.Equal("Sam Lee", Of(named).DisplayName);
    }

    [Fact]
    public void Rule2_a_second_different_name_on_an_address_marks_it_shared_and_resolves_by_name()
    {
        var sam = In(Mail("Sam Lee", "team@contoso.example"));
        var jo = In(Mail("Jo Park", "team@contoso.example"));
        var samAgain = In(Mail("Sam Lee", "team@contoso.example"));
        var samThird = In(Mail("Sam Lee", "team@contoso.example"));
        var joAgain = In(Mail("Jo Park", "team@contoso.example"));

        Assert.True(Of(sam).Shared);
        Assert.NotEqual(sam.ContactId, jo.ContactId);
        Assert.NotEqual(sam.ContactId, samAgain.ContactId); // shared contacts never match by name
        Assert.Equal(samAgain.ContactId, samThird.ContactId);
        Assert.Equal(jo.ContactId, joAgain.ContactId);
        Assert.Equal(["Sam Lee"], Keys(sam, ContactKeyKind.Name)); // no more names added
        Assert.Empty(Keys(jo, ContactKeyKind.Address));
        Assert.Equal("team@contoso.example", jo.RequesterAddress);
    }

    // ---- Rule 3: full name only ----

    [Fact]
    public void Rule3_a_full_name_held_by_exactly_one_contact_is_that_contact()
    {
        var first = Digest("Marcus Webb");
        var second = Digest("Webb, Marcus (Contoso)");
        Assert.Equal(first.ContactId, second.ContactId);
    }

    [Fact]
    public void Rule3_an_alias_wins_and_several_holders_make_a_new_contact()
    {
        var a = In(Mail("Sam Lee", "sam.lee@contoso.example"));
        var b = In(Mail("Sam Lee", "sam.lee@fabrikam.example"));
        var byName = Digest("Sam Lee");
        Assert.Equal(3, new[] { a.ContactId, b.ContactId, byName.ContactId }.Distinct().Count());

        _contacts.AddKey(new ContactKey(a.ContactId!.Value, ContactKeyKind.Alias, "Sam Lee", ContactKeyOrigin.Owner, Fx.Wed10am));
        Assert.Equal(a.ContactId, Digest("Sam Lee").ContactId);
    }

    [Fact]
    public void Rule3_mentions_of_a_name_two_contacts_hold_add_at_most_one_contact()
    {
        In(Mail("Sam Lee", "sam.lee@contoso.example"));
        In(Mail("Sam Lee", "sam.lee@fabrikam.example"));
        var mentions = Enumerable.Range(0, 10).Select(_ => Digest("Sam Lee").ContactId).Distinct().ToList();

        Assert.Single(mentions);
        Assert.Equal(4, _contacts.All().Count); // the owner, two Sam Lees, one address-less Sam Lee
    }

    // ---- Rule 4: one word only ----

    [Fact]
    public void Rule4_one_word_matches_only_an_owner_alias_else_a_new_contact()
    {
        var full = Digest("Sam Lee");
        var sam = Digest("Sam");
        Assert.NotEqual(full.ContactId, sam.ContactId);
        Assert.Equal(sam.ContactId, Digest("sam").ContactId); // made once, then reused
        Assert.Equal("Sam", Of(sam).DisplayName);
        Assert.False(Of(sam).Confirmed);

        _contacts.AddKey(new ContactKey(full.ContactId!.Value, ContactKeyKind.Alias, "Sammy", ContactKeyOrigin.Owner, Fx.Wed10am));
        Assert.Equal(full.ContactId, Digest("sammy").ContactId);
    }

    // ---- Rule 5: the model names someone other than the sender ----

    [Fact]
    public void Rule5_someone_named_in_another_senders_mail_gets_no_sender_address()
    {
        var t = In(Mail("Jo Park", "jo.park@contoso.example"), requester: "Sam Lee");

        Assert.Equal("Sam Lee", Of(t).DisplayName);
        Assert.Null(t.RequesterAddress);
        Assert.Empty(Keys(t, ContactKeyKind.Address));
        Assert.Empty(_contacts.FindByKey(ContactKeyKind.Address, "jo.park@contoso.example"));
    }

    // ---- Rule 6: Teams digest chat sender ----

    [Fact]
    public void Rule6_a_digest_chat_sender_resolves_by_name_without_the_digest_address()
    {
        var m = Mail("Microsoft Teams", "noreply@teams.example", SourceKind.TeamsDigest);
        var t = In(m, "Nadia Kowalski");

        Assert.Equal("Nadia Kowalski", Of(t).DisplayName);
        Assert.Null(t.RequesterAddress);
        Assert.Empty(_contacts.FindByKey(ContactKeyKind.Address, "noreply@teams.example"));
    }

    [Fact]
    public void Rule6_a_digest_ask_with_no_named_sender_takes_the_digest_name_but_no_address()
    {
        var t = In(Mail("Microsoft Teams", null, SourceKind.TeamsDigest));
        Assert.Null(t.RequesterAddress);
        Assert.Empty(Keys(t, ContactKeyKind.Address));
    }

    // ---- Rule 7: captures ----

    [Fact]
    public void Rule7_own_captures_with_nobody_named_get_no_contact()
    {
        var typed = In(Mail(ContactResolver.Self, null, SourceKind.ManualCapture), ContactResolver.Self);
        var meeting = In(Mail("Alex Rivera", null, SourceKind.Meeting)); // the model named nobody
        Assert.Null(typed.ContactId);
        Assert.Null(meeting.ContactId);
        Assert.Single(_contacts.All()); // the owner only
    }

    [Fact]
    public void Rule7_a_capture_naming_someone_and_a_screen_capture_resolve_by_name_only()
    {
        var voice = In(Mail("Alex Rivera", null, SourceKind.Voice), "Olivia Brandt");
        var screen = In(Mail("Olivia Brandt", "olivia@contoso.example", SourceKind.ScreenCapture));

        Assert.Equal(voice.ContactId, screen.ContactId);
        Assert.Null(screen.RequesterAddress);
        Assert.Empty(Keys(screen, ContactKeyKind.Address));
    }

    [Fact]
    public void Rule7_a_copilot_item_with_address_links_the_contact_and_a_promise_gets_no_contact()
    {
        var copilot = In(Mail("Olivia Brandt", "olivia@contoso.example", SourceKind.Copilot), "Olivia Brandt"); // Keep sets requester = from
        var mail = In(Mail("Olivia Brandt", null));
        var promise = In(Mail(ContactResolver.Self, null, SourceKind.Copilot), ContactResolver.Self);

        Assert.Equal(mail.ContactId, copilot.ContactId);
        Assert.Equal("olivia@contoso.example", copilot.RequesterAddress);
        Assert.Equal(["olivia@contoso.example"], Keys(copilot, ContactKeyKind.Address));
        Assert.Null(promise.ContactId);
        Assert.Equal(SourceKind.Copilot, promise.SourceKind);
    }

    // ---- Rule 8: same name, different addresses ----

    [Fact]
    public void Rule8_two_people_with_the_same_full_name_are_never_merged()
    {
        var work = In(Mail("Sam Lee", "sam.lee@contoso.example"));
        var other = In(Mail("Sam Lee", "sam.lee@fabrikam.example"));

        Assert.NotEqual(work.ContactId, other.ContactId);
        Assert.Equal(["sam.lee@fabrikam.example"], Keys(other, ContactKeyKind.Address));
        Assert.Equal(work.ContactId, In(Mail("Sam Lee", "sam.lee@contoso.example")).ContactId);
    }

    // ---- Shared senders ----

    [Fact]
    public void A_shared_mailbox_sent_as_several_people_does_not_gather_their_tasks()
    {
        var inbox = In(Mail("Team Inbox", "inbox@contoso.example"));
        var asPriya = In(Mail("Priya Shah", "inbox@contoso.example"));
        var asTom = In(Mail("Tom Becker", "inbox@contoso.example"));

        Assert.True(Of(inbox).Shared);
        Assert.Equal(3, new[] { inbox.ContactId, asPriya.ContactId, asTom.ContactId }.Distinct().Count());
    }

    [Fact]
    public void Notification_senders_from_one_address_end_up_shared_and_stay_with_the_address()
    {
        var sam = In(Mail("Sam Lee (Jira)", "jira@contoso.example"));
        var jo = In(Mail("Jo Park (Jira)", "jira@contoso.example"));

        Assert.True(Of(sam).Shared);
        Assert.Equal(sam.ContactId, jo.ContactId); // a decorated name has nothing safe to resolve by
        Assert.Empty(Keys(sam, ContactKeyKind.Name));
        Assert.Empty(_contacts.FindByKey(ContactKeyKind.Name, "Jo Park"));
    }

    [Fact]
    public void A_notification_contact_never_collects_mentions_of_the_person()
    {
        var jira = In(Mail("Sam Lee (Jira)", "jira@contoso.example"));
        var mention = Digest("Sam Lee");

        Assert.NotEqual(jira.ContactId, mention.ContactId);
        Assert.Empty(Keys(jira, ContactKeyKind.Name));
        Assert.Equal("Sam Lee (Jira)", Of(jira).DisplayName);
    }

    [Fact]
    public void An_address_only_contact_seeing_a_decorated_name_takes_it_as_display_name_only()
    {
        var bare = In(Mail("jira@contoso.example", "jira@contoso.example"));
        var named = In(Mail("Sam Lee (Jira)", "jira@contoso.example"));
        var mention = Digest("Sam Lee");

        Assert.Equal(bare.ContactId, named.ContactId);
        Assert.Equal("Sam Lee (Jira)", Of(named).DisplayName);
        Assert.Empty(Keys(named, ContactKeyKind.Name));
        Assert.NotEqual(named.ContactId, mention.ContactId);
    }

    [Fact]
    public void A_mail_with_a_new_address_never_joins_the_catch_all_for_a_name_several_contacts_hold()
    {
        var contoso = In(Mail("Sam Lee", "sam.lee@contoso.example"));
        var fabrikam = In(Mail("Sam Lee", "sam.lee@fabrikam.example"));
        var catchAll = Digest("Sam Lee");
        var northwind = In(Mail("Sam Lee", "sam.lee@northwind.example"));

        Assert.Equal(4, new[] { contoso, fabrikam, catchAll, northwind }.Select(t => t.ContactId).Distinct().Count());
        Assert.Empty(Keys(catchAll, ContactKeyKind.Address));
        Assert.Equal(catchAll.ContactId, Digest("Sam Lee").ContactId);
    }

    [Fact]
    public void A_corporate_suffix_name_matches_on_its_address_only_and_stays_a_duplicate()
    {
        // The accepted cost of "a wrong merge is worse than a duplicate": PR 4's merge joins them by hand.
        var digest = Digest("Sam Lee");
        var mail = In(Mail("Lee, Sam (Sales)", "sam.lee@contoso.example"));
        var again = In(Mail("Lee, Sam (Sales)", "sam.lee@contoso.example"));

        Assert.NotEqual(digest.ContactId, mail.ContactId);
        Assert.Equal(mail.ContactId, again.ContactId);
        Assert.Empty(Keys(mail, ContactKeyKind.Name));
        Assert.Equal(["sam.lee@contoso.example"], Keys(mail, ContactKeyKind.Address));
        Assert.Equal(digest.ContactId, Digest("Sam Lee").ContactId);
    }

    [Fact]
    public void A_notification_sender_never_takes_over_a_backfilled_person()
    {
        using var store = TaskStore.InMemory();
        var old = Fx.Task(requester: "Sam Lee");
        store.Save(old);
        var svc = Started(new TaskService(store, new CoreOptions(), _clock));
        var contacts = new ContactStore(store);
        var backfilled = store.Get(old.Id)!.ContactId;
        TaskItem Mail2(string from, string address)
        {
            var m = Mail(from, address);
            return svc.Ingest(m, Fx.Ask(m)).Task!;
        }

        var jira = Mail2("Sam Lee (Jira)", "jira@contoso.example");
        Assert.NotEqual(backfilled, jira.ContactId);
        var real = Mail2("Sam Lee", "sam.lee@contoso.example");
        Mail2("Jo Park (Jira)", "jira@contoso.example");

        Assert.Equal(backfilled, real.ContactId);
        Assert.Equal(["sam.lee@contoso.example"],
            contacts.Keys(backfilled!.Value).Where(k => k.Kind == ContactKeyKind.Address).Select(k => k.Value));
        Assert.True(contacts.Get(jira.ContactId!.Value)!.Shared);
        Assert.False(contacts.Get(backfilled.Value)!.Shared);
        Assert.Equal(backfilled, Mail2("Sam Lee", "sam.lee@contoso.example").ContactId);
    }

    // ---- Where resolution runs ----

    [Fact]
    public void A_merge_by_conversation_keeps_the_tasks_contact()
    {
        var first = In(Fx.Msg(from: "Sam Lee", conversation: "c1") with { FromAddress = "sam.lee@contoso.example" });
        var reply = Fx.Msg(from: "Jo Park", conversation: "c1", at: Fx.Wed10am.AddHours(1)) with { FromAddress = "jo@contoso.example" };
        var merged = _svc.Ingest(reply, Fx.Ask(reply));

        Assert.Equal(IngestOutcome.Updated, merged.Outcome);
        Assert.Equal(first.ContactId, merged.Task!.ContactId);
        Assert.Empty(_contacts.FindByKey(ContactKeyKind.Address, "jo@contoso.example"));
    }

    [Fact]
    public void A_merge_that_fills_a_missing_requester_resolves_its_contact()
    {
        var first = In(Fx.Msg(from: "", conversation: "c3") with { FromAddress = null });
        Assert.Null(first.Requester);
        var reply = Fx.Msg(from: "Sam Lee", conversation: "c3", at: Fx.Wed10am.AddHours(1)) with { FromAddress = "sam.lee@contoso.example" };
        var merged = _svc.Ingest(reply, Fx.Ask(reply)).Task!;

        Assert.Equal("Sam Lee", Of(merged).DisplayName);
        Assert.Equal("sam.lee@contoso.example", merged.RequesterAddress);
    }

    [Fact]
    public void A_subject_task_taking_the_bodys_ask_keeps_its_contact()
    {
        var m = Mail("Sam", null);
        var subject = _svc.Ingest(m, Fx.Ask(m, summary: TaskService.SubjectSummary(m), effort: Effort.Unknown)).Task!;
        var count = _contacts.All().Count;
        var body = _svc.Ingest(m, new ExtractionResult(m.SourceId, ExtractionStatus.Completed, [Fx.Ask(m)]),
            bodyOfSubjectTask: true)[0];

        Assert.Equal(IngestOutcome.Updated, body.Outcome);
        Assert.Equal(subject.ContactId, body.Task!.ContactId);
        Assert.Equal(count, _contacts.All().Count);
    }

    [Fact]
    public void A_reopen_naming_the_same_person_keeps_the_contact_and_its_address()
    {
        var first = In(Fx.Msg(from: "Sam Lee", conversation: "c4") with { FromAddress = "sam.lee@contoso.example" });
        _svc.Done(first.Id);
        var flagged = Fx.Msg(from: "Jo Park", conversation: "c4", at: Fx.Wed10am) with { FromAddress = "jo@contoso.example" };
        var r = _svc.Ingest(flagged, new ExtractionResult(flagged.SourceId, ExtractionStatus.Completed,
            [Fx.Ask(flagged, requester: "Sam Lee")]), ownerFlagged: true)[0];

        Assert.Equal(IngestOutcome.Reopened, r.Outcome);
        Assert.Equal(first.ContactId, r.Task!.ContactId);
        Assert.Equal("sam.lee@contoso.example", r.Task.RequesterAddress);
    }

    [Fact]
    public void A_reopen_with_a_new_ask_takes_that_asks_contact()
    {
        var first = In(Fx.Msg(from: "Sam Lee", conversation: "c2") with { FromAddress = "sam.lee@contoso.example" });
        _svc.Done(first.Id);
        // Sent before the close, so without the flag it would only attach to the closed task.
        var flagged = Fx.Msg(from: "Jo Park", conversation: "c2", at: Fx.Wed10am) with { FromAddress = "jo@contoso.example" };
        var r = _svc.Ingest(flagged, new ExtractionResult(flagged.SourceId, ExtractionStatus.Completed, [Fx.Ask(flagged)]),
            ownerFlagged: true);

        Assert.Equal(IngestOutcome.Reopened, r[0].Outcome);
        Assert.Equal("Jo Park", Of(r[0].Task!).DisplayName);
        Assert.Equal("jo@contoso.example", r[0].Task!.RequesterAddress);
    }

    // ---- Backfill ----

    [Fact]
    public void Backfill_runs_once_and_links_each_distinct_requester()
    {
        using var store = TaskStore.InMemory();
        var a = Fx.Task(requester: "Marcus Webb");
        var b = Fx.Task(requester: "webb, MARCUS", asked: Fx.Wed10am.AddDays(1));
        var c = Fx.Task(requester: "Lena");
        var mine = Fx.Task(requester: ContactResolver.Self) with { SourceKind = SourceKind.ManualCapture };
        var mineCopilot = Fx.Task(requester: ContactResolver.Self) with { SourceKind = SourceKind.Copilot };
        foreach (var t in new[] { a, b, c, mine, mineCopilot }) store.Save(t);
        _log.Clear(); // the fixture's own start

        _ = Started(new TaskService(store, new CoreOptions(), _clock, _log.Add));
        var later = Fx.Task(requester: "Diego Morales");
        store.Save(later);
        _ = Started(new TaskService(store, new CoreOptions(), _clock, _log.Add));

        Assert.NotNull(store.Get(a.Id)!.ContactId);
        Assert.Equal(store.Get(a.Id)!.ContactId, store.Get(b.Id)!.ContactId);
        Assert.NotNull(store.Get(c.Id)!.ContactId);
        Assert.Null(store.Get(mine.Id)!.ContactId);
        Assert.Null(store.Get(mineCopilot.Id)!.ContactId);
        Assert.Null(store.Get(later.Id)!.ContactId); // saved after the backfill ran: not ingested, not linked
        Assert.Equal(["Lena", "Marcus Webb"], new ContactStore(store).All().Select(x => x.DisplayName)); // same created_at: by name
        Assert.Single(_log, l => l.StartsWith("contacts backfilled:", StringComparison.Ordinal));
    }

    [Fact]
    public void A_deleted_contact_is_not_made_again_at_the_next_start()
    {
        using var store = TaskStore.InMemory();
        var t = Fx.Task(requester: "Marcus Webb");
        store.Save(t);
        _ = Started(new TaskService(store, new CoreOptions(), _clock));
        var contacts = new ContactStore(store);
        Assert.True(contacts.Delete(store.Get(t.Id)!.ContactId!.Value));

        _ = Started(new TaskService(store, new CoreOptions(), _clock));

        Assert.Empty(contacts.All());
        Assert.Null(store.Get(t.Id)!.ContactId);
        Assert.Equal("Marcus Webb", store.Get(t.Id)!.Requester);
    }

    [Fact]
    public void A_failed_backfill_waits_for_the_next_start()
    {
        var dir = Directory.CreateTempSubdirectory("task-contacts-");
        try
        {
            var path = Path.Combine(dir.FullName, "task.db");
            using (var store = TaskStore.Open(path))
            {
                var old = Fx.Task(requester: "Marcus Webb");
                store.Save(old);
                RawSql(path, "CREATE TRIGGER no_meta BEFORE INSERT ON meta BEGIN SELECT RAISE(ABORT, 'test'); END;");
                _log.Clear();
                var svc = new TaskService(store, Owned, _clock, _log.Add);
                foreach (var from in new[] { "Sam Lee", "Jo Park" })
                {
                    var m = Mail(from, null);
                    svc.Ingest(m, Fx.Ask(m));
                }

                Assert.Single(_log, l => l == "contacts backfill failed (SqliteException)");
                Assert.Null(store.Get(old.Id)!.ContactId);
                Assert.NotNull(new ContactStore(store).Owner()); // the owner sync isn't part of the backfill

                RawSql(path, "DROP TRIGGER no_meta;");
                _ = Started(new TaskService(store, Owned, _clock, _log.Add));
                Assert.NotNull(store.Get(old.Id)!.ContactId);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_rolled_back_first_ingest_starts_contacts_again()
    {
        using var store = TaskStore.InMemory();
        var old = Fx.Task(requester: "Marcus Webb");
        store.Save(old);
        var svc = new TaskService(store, Owned, _clock);
        var first = Mail("Sam Lee", null);

        Assert.Throws<InvalidOperationException>(() => store.Atomic<int>(() =>
        {
            svc.Ingest(first, Fx.Ask(first));
            throw new InvalidOperationException("rolled back");
        }));
        Assert.Null(store.Get(old.Id)!.ContactId);
        Assert.Null(new ContactStore(store).Owner());

        var next = Mail("Jo Park", null);
        svc.Ingest(next, Fx.Ask(next));
        Assert.NotNull(store.Get(old.Id)!.ContactId);
        Assert.NotNull(new ContactStore(store).Owner());
    }

    [Fact]
    public void A_task_on_the_owner_or_a_shared_contact_goes_through_the_full_rules()
    {
        // Owner: it holds the one-word alias "Lex", but "Lex" alone is not the owner (rule 1).
        var owner = _contacts.Owner()!.Id;
        var digest = Mail("Microsoft Teams", null, SourceKind.TeamsDigest);
        var onOwner = _svc.Ingest(digest, Fx.Ask(digest, summary: TaskService.SubjectSummary(digest), requester: "Lex",
            effort: Effort.Unknown)).Task!;
        _store.Save(onOwner with { ContactId = owner });
        var body = _svc.Ingest(digest, new ExtractionResult(digest.SourceId, ExtractionStatus.Completed,
            [Fx.Ask(digest, requester: "Lex")]), bodyOfSubjectTask: true)[0].Task!;
        Assert.NotEqual(owner, body.ContactId);

        // Shared: it holds "Sam Lee" and the address, but a shared address never resolves by itself.
        var shared = In(Mail("Sam Lee", "team@contoso.example")).ContactId!.Value;
        In(Mail("Jo Park", "team@contoso.example"));
        Assert.True(_contacts.Get(shared)!.Shared);
        var m = Mail("Sam Lee", "team@contoso.example");
        var subject = _svc.Ingest(m, Fx.Ask(m, summary: TaskService.SubjectSummary(m), effort: Effort.Unknown)).Task!;
        _store.Save(subject with { ContactId = shared });
        var taken = _svc.Ingest(m, new ExtractionResult(m.SourceId, ExtractionStatus.Completed, [Fx.Ask(m)]),
            bodyOfSubjectTask: true)[0].Task!;
        Assert.NotEqual(shared, taken.ContactId);
        Assert.Equal("Sam Lee", Of(taken).DisplayName);
    }

    private static void RawSql(string path, string sql)
    {
        using var other = new SqliteConnection($"Data Source={path};Pooling=False");
        other.Open();
        using var cmd = other.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // ---- Failure and privacy ----

    [Fact]
    public void A_resolver_error_leaves_no_contact_and_ingest_still_succeeds()
    {
        var dir = Directory.CreateTempSubdirectory("task-contacts-");
        try
        {
            var path = Path.Combine(dir.FullName, "task.db");
            using (var store = TaskStore.Open(path))
            {
                using (var other = new SqliteConnection($"Data Source={path};Pooling=False"))
                {
                    other.Open();
                    using var cmd = other.CreateCommand();
                    cmd.CommandText = "CREATE TRIGGER no_keys BEFORE INSERT ON contact_keys BEGIN SELECT RAISE(ABORT, 'test'); END;";
                    cmd.ExecuteNonQuery();
                }
                var svc = new TaskService(store, new CoreOptions(), _clock, _log.Add);
                var m = Mail("Sam Lee", "sam.lee@contoso.example");
                var r = svc.Ingest(m, Fx.Ask(m));

                Assert.Equal(IngestOutcome.Created, r.Outcome);
                Assert.Null(store.Get(r.Task!.Id)!.ContactId);
                Assert.Empty(new ContactStore(store).All()); // the half-made contact was rolled back
                Assert.Contains("contact not resolved (SqliteException)", _log);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void No_log_line_holds_a_contact_name_or_address()
    {
        using var store = TaskStore.InMemory();
        store.Save(Fx.Task(requester: "Marcus Webb"));
        store.Save(Fx.Task(requester: "Lena"));
        var svc = Started(new TaskService(store, Owned with { OwnerAliases = ["Marcus Webb"] }, _clock, _log.Add));
        foreach (var (from, address) in new[]
                 { ("Sam Lee", "sam.lee@contoso.example"), ("Jo Park", "sam.lee@contoso.example"), ("Lena", null) })
        {
            var m = Mail(from, address);
            svc.Ingest(m, Fx.Ask(m));
        }
        svc.Options = Owned with { OwnerAddresses = ["sam.lee@contoso.example"] };

        Assert.NotEmpty(_log);
        var secrets = new[] { "Sam", "Lee", "Jo", "Park", "Lena", "Marcus", "Webb", "Alex", "Rivera", "Lex", "@", "contoso" };
        foreach (var line in _log)
            Assert.DoesNotContain(secrets, s => line.Contains(s, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Find_picks_what_ByName_would_and_never_writes()
    {
        var sam = In(Mail("Sam Okafor", "sam.okafor@example.test"), "Sam Okafor").ContactId;
        var resolver = new ContactResolver(_store, _clock);
        var count = _contacts.All().Count;

        Assert.Equal(sam, resolver.Find("Sam Okafor", Owned));
        Assert.Equal(_contacts.Owner()!.Id, resolver.Find("Alex Rivera", Owned));
        Assert.Null(resolver.Find("Riley Moss", Owned)); // ByName would make one
        Assert.Null(resolver.Find("Sam", Owned)); // one word: only a contact holding it with no address
        Assert.Null(resolver.Find("  ", Owned));
        Assert.Equal(count, _contacts.All().Count);
    }
}
