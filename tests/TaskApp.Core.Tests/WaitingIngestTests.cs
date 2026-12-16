using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>
/// Waiting on others ingest (docs/SENT-ITEMS.md, F7 "Ingest" and "How a reply closes or updates it"): sent asks make
/// waiting tasks for the resolved recipient, and a reply from that person sets <see cref="TaskItem.AnsweredAt"/>.
/// </summary>
public class WaitingIngestTests : IDisposable
{
    private static readonly DateTimeOffset T10 = Fx.Wed10am;
    private const string Owner = "alex@example.test";
    private const string Sam = "Sam Rivers <sam@example.test>";
    private const string Jo = "Jo Park <jo@example.test>";

    private static readonly CoreOptions On = new()
    {
        OwnerName = "Alex Rivera", OwnerAddresses = [Owner], TrackWaiting = true,
    };

    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am);
    private readonly List<string> _log = [];
    private readonly TaskService _svc;

    public WaitingIngestTests() => _svc = new TaskService(_store, On, _clock, _log.Add);
    public void Dispose() => _store.Dispose();

    private static SourceMessage Sent(string id = "sent-1", string[]? to = null, string[]? cc = null,
        string? fromAddress = Owner, string conversation = "c1", DateTimeOffset? at = null) =>
        new(id, SourceKind.Sent, "Alex Rivera", fromAddress, to ?? [Sam], cc ?? [], "Quarterly deck",
            "Could you send the deck by Friday?", at ?? T10, conversation);

    private static ExtractedAsk Ask(SourceMessage m, string? askedOf, int n = 0, string summary = "Send the quarterly deck",
        DateTimeOffset? due = null, double confidence = 0.9) =>
        new(n == 0 ? m.SourceId : $"{m.SourceId}#{n}", true, summary, null, due, Effort.Medium, confidence, askedOf);

    private IReadOnlyList<IngestResult> Ingest(SourceMessage m, params ExtractedAsk[] asks) =>
        _svc.Ingest(m, new ExtractionResult(m.SourceId, ExtractionStatus.Completed, asks));

    private int Contacts() => new ContactStore(_store).All().Count;

    // ---- Option off: today's behaviour ----

    [Fact]
    public void Off_a_sent_ask_goes_the_old_way_and_incoming_mail_touches_nothing()
    {
        var options = On with { TrackWaiting = false };
        using var store = TaskStore.InMemory();
        var off = new TaskService(store, options, _clock);
        var m = Sent();

        var made = off.Ingest(m, new ExtractionResult(m.SourceId, ExtractionStatus.Completed, [Ask(m, "Sam")])).Single();

        // As before F7: the generic path, requester from From, a task the owner owes, waiting for triage.
        Assert.Equal(IngestOutcome.Created, made.Outcome);
        Assert.Equal((TaskDirection.Owed, "Alex Rivera", TaskState.New, (DateTimeOffset?)null),
            (made.Task!.Direction, made.Task.Requester, made.Task.State, made.Task.ChaseAt));
        Assert.Equal(m.SourceId, made.Task.SourceIds.Single());

        // A waiting task (made while it was on) is not answered while it is off.
        var waiting = Fx.Task() with { Direction = TaskDirection.Waiting, ConversationId = "c9", RequesterAddress = "sam@example.test" };
        store.Save(waiting);
        Assert.Equal(0, off.NoteIncoming(Fx.Msg(conversation: "c9", at: T10.AddHours(1))));
        Assert.Null(store.Get(waiting.Id)!.AnsweredAt);
    }

    [Fact]
    public void Off_close_on_reply_still_works_as_before()
    {
        using var store = TaskStore.InMemory();
        var svc = new TaskService(store, On with { TrackWaiting = false, OfferDoneOnReply = true }, _clock);
        var incoming = Fx.Msg(conversation: "c1");
        var task = svc.Ingest(incoming, Fx.Ask(incoming)).Task!;

        Assert.Equal(1, svc.NoteOwnerReply(Sent(at: T10.AddMinutes(5))));
        Assert.Equal(T10.AddMinutes(5), store.Get(task.Id)!.RepliedAt);
    }

    // ---- Owner check ----

    [Theory]
    [InlineData("boss@example.test")] // sent for someone else: the source puts them in From
    [InlineData(null)] // degraded: no sender read (the pipeline withholds it before here)
    public void Mail_not_sent_by_the_owner_as_themselves_makes_no_task(string? from)
    {
        var m = Sent(fromAddress: from);
        var r = Ingest(m, Ask(m, "Sam")).Single();
        Assert.Equal(IngestOutcome.NotOwner, r.Outcome);
        Assert.Empty(_store.All(direction: null));
    }

    [Fact]
    public void No_owner_address_set_fails_the_check()
    {
        using var store = TaskStore.InMemory();
        var svc = new TaskService(store, On with { OwnerAddresses = [] }, _clock);
        var m = Sent();
        Assert.Equal(IngestOutcome.NotOwner,
            svc.Ingest(m, new ExtractionResult(m.SourceId, ExtractionStatus.Completed, [Ask(m, "Sam")])).Single().Outcome);
    }

    [Fact]
    public void Sent_skip_runs_the_owner_check_before_the_model()
    {
        // Written for a manager whose address couldn't be read: the sender was read, so it is no one's to withhold.
        var forManager = Sent() with { From = "Pat Manager", FromAddress = null };
        Assert.Equal(TaskService.NotOwnerReason, _svc.SentSkip(forManager, flagged: false));
        Assert.Equal(TaskService.NotOwnerReason, _svc.SentSkip(Sent(fromAddress: "jo@example.test"), flagged: true));
        Assert.Equal(TaskService.NoOwnTextReason, _svc.SentSkip(Sent() with { Body = " " }, flagged: false));
        Assert.Null(_svc.SentSkip(Sent() with { Body = " " }, flagged: true)); // a flagged one always makes a task (part 2)
        Assert.Null(_svc.SentSkip(Sent(), flagged: false));
        Assert.Null(_svc.SentSkip(Fx.Msg(), flagged: false));
        Assert.Null(new TaskService(_store, On with { TrackWaiting = false }, _clock).SentSkip(forManager, flagged: false));
    }

    [Fact]
    public void Close_on_reply_switched_on_with_waiting_on_skips_replies_sent_before_it()
    {
        var incoming = Fx.Msg(conversation: "c1");
        var since = T10.AddMinutes(30);
        _svc.Options = On with { OfferDoneOnReply = true, OfferDoneOnReplySince = since };
        var task = _svc.Ingest(incoming, Fx.Ask(incoming)).Task!;

        Assert.Equal(0, _svc.NoteOwnerReply(Sent(at: T10.AddMinutes(5)))); // sent while the switch was off
        Assert.Null(_store.Get(task.Id)!.RepliedAt);
        Assert.Equal(1, _svc.NoteOwnerReply(Sent("sent-2", at: since.AddMinutes(1))));

        // Waiting off: the start-over already keeps those out, and the time isn't used.
        using var store = TaskStore.InMemory();
        var off = new TaskService(store, _svc.Options with { TrackWaiting = false }, _clock);
        var owed = off.Ingest(incoming, Fx.Ask(incoming)).Task!;
        Assert.Equal(1, off.NoteOwnerReply(Sent(at: T10.AddMinutes(5))));
        Assert.Equal(T10.AddMinutes(5), store.Get(owed.Id)!.RepliedAt);
    }

    // ---- Who was asked ----

    [Theory]
    [InlineData("Sam Rivers")]
    [InlineData("sam")]
    [InlineData("sam@example.test")]
    public void Asked_of_resolves_to_a_recipient_who_becomes_requester_and_contact(string askedOf)
    {
        var m = Sent(to: [Sam, Jo]);
        var task = Ingest(m, Ask(m, askedOf)).Single().Task!;

        Assert.Equal((TaskDirection.Waiting, "Sam Rivers", "sam@example.test", SourceKind.Sent),
            (task.Direction, task.Requester, task.RequesterAddress, task.SourceKind));
        Assert.NotNull(task.ContactId);
        Assert.Equal("Sam Rivers", new ContactStore(_store).Get(task.ContactId!.Value)!.DisplayName);
    }

    [Theory]
    [InlineData("Shah", "Priya Shah <priya.shah@example.test>")] // a last name
    [InlineData("Priya", "priya.shah@example.test")] // a bare address: its local part
    [InlineData("priya shah", "priya.shah@example.test")]
    public void Asked_of_matches_as_the_parser_does(string askedOf, string recipient)
    {
        var m = Sent(to: [recipient, Jo]);
        var task = Ingest(m, Ask(m, askedOf)).Single().Task!;
        Assert.Equal("priya.shah@example.test", task.RequesterAddress);
    }

    [Fact]
    public void Asked_of_never_names_the_owner_on_cc()
    {
        var m = Sent(to: [Sam], cc: [$"Alex Rivera <{Owner}>"]);
        Assert.Equal(IngestOutcome.Unresolved, Ingest(m, Ask(m, "Rivera")).Single().Outcome);
        Assert.Equal(IngestOutcome.Unresolved, Ingest(Sent("sent-2", to: [Sam]), Ask(Sent("sent-2"), "Alex Rivera")).Single().Outcome);
    }

    [Fact]
    public void A_cc_recipient_can_be_the_one_asked()
    {
        var m = Sent(to: [Sam], cc: [Jo]);
        Assert.Equal("Jo Park", Ingest(m, Ask(m, "Jo")).Single().Task!.Requester);
    }

    [Fact]
    public void One_to_recipient_and_no_one_named_takes_that_recipient_the_owner_on_cc_left_out()
    {
        var m = Sent(to: [Sam], cc: [$"Alex Rivera <{Owner}>"]);
        Assert.Equal("Sam Rivers", Ingest(m, Ask(m, null)).Single().Task!.Requester);
    }

    [Theory]
    [InlineData("Morgan Lee")] // a name only the text gives
    [InlineData(null)] // no one named, two To recipients
    public void An_unresolved_ask_is_dropped_and_makes_no_contact(string? askedOf)
    {
        var m = Sent(to: [Sam, Jo]);
        var before = Contacts();

        Assert.Equal(IngestOutcome.Unresolved, Ingest(m, Ask(m, askedOf)).Single().Outcome);
        Assert.Empty(_store.All(direction: null));
        Assert.Equal(before, Contacts());
        Assert.Contains(_log, l => l.Contains("named no recipient"));
        Assert.DoesNotContain(_log, l => l.Contains("Morgan"));
    }

    [Fact]
    public void A_first_name_two_recipients_share_is_unresolved()
    {
        var m = Sent(to: [Sam, "Sam Ortiz <sam.o@example.test>"]);
        Assert.Equal(IngestOutcome.Unresolved, Ingest(m, Ask(m, "Sam")).Single().Outcome);
        Assert.Equal("Sam Ortiz", Ingest(Sent("sent-2", to: [Sam, "Sam Ortiz <sam.o@example.test>"]),
            Ask(Sent("sent-2"), "Sam Ortiz")).Single().Task!.Requester);
    }

    // ---- New task ----

    [Fact]
    public void A_waiting_task_starts_active_and_chases_at_its_due_date()
    {
        var due = T10.AddDays(2);
        var m = Sent();
        var task = Ingest(m, Ask(m, "Sam", due: due)).Single().Task!;
        Assert.Equal((TaskState.Active, (DateTimeOffset?)due, (DateTimeOffset?)null), (task.State, task.ChaseAt, task.AnsweredAt));
    }

    [Theory]
    [InlineData(10, 15)] // Wednesday: Monday
    [InlineData(12, 17)] // Friday: Wednesday
    [InlineData(13, 17)] // Saturday: Wednesday
    public void With_no_due_date_it_chases_three_working_days_after_the_ask(int askedDay, int chaseDay)
    {
        var at = new DateTimeOffset(2025, 12, askedDay, 10, 0, 0, TimeSpan.Zero);
        var m = Sent(at: at);
        Assert.Equal(new DateTimeOffset(2025, 12, chaseDay, 10, 0, 0, TimeSpan.Zero), Ingest(m, Ask(m, "Sam")).Single().Task!.ChaseAt);
    }

    [Fact]
    public void One_mail_asking_two_people_makes_two_waiting_tasks()
    {
        var m = Sent(to: [Sam, Jo]);
        var results = Ingest(m, Ask(m, "Sam"), Ask(m, "Jo", 1, "Book the room"));
        Assert.All(results, r => Assert.Equal(IngestOutcome.Created, r.Outcome));
        Assert.Equal(["Jo Park", "Sam Rivers"], _store.All(TaskDirection.Waiting).Select(t => t.Requester).Order());
    }

    [Fact]
    public void Asks_are_keyed_by_person_so_a_rerun_in_another_order_finds_the_same_tasks()
    {
        var m = Sent(to: [Sam, Jo]);
        Ingest(m, Ask(m, "Sam"), Ask(m, "Jo", 1));

        var again = Ingest(m, Ask(m, "Jo"), Ask(m, "Morgan Lee", 1), Ask(m, "Sam", 2));

        Assert.Equal([IngestOutcome.AlreadySeen, IngestOutcome.Unresolved, IngestOutcome.AlreadySeen], again.Select(r => r.Outcome));
        Assert.Equal(2, _store.All(direction: null).Count);
    }

    // ---- Merging ----

    [Fact]
    public void A_later_sent_mail_to_the_same_person_on_the_thread_merges_and_an_earlier_due_wins()
    {
        var m1 = Sent();
        var first = Ingest(m1, Ask(m1, "Sam")).Single().Task!;
        var m2 = Sent("sent-2", at: T10.AddDays(1));

        var r = Ingest(m2, Ask(m2, "Sam", due: T10.AddDays(3))).Single();

        Assert.Equal((IngestOutcome.Updated, first.Id), (r.Outcome, r.Task!.Id));
        Assert.Equal(2, r.Task.SourceIds.Count);
        Assert.Equal(T10.AddDays(3), r.Task.DueAt);
        Assert.Equal(T10.AddDays(3), r.Task.ChaseAt); // asked again: the chase starts over from the new ask
    }

    [Fact]
    public void A_new_ask_after_an_answer_starts_the_wait_over()
    {
        var m1 = Sent();
        var first = Ingest(m1, Ask(m1, "Sam")).Single().Task!;
        _svc.NoteIncoming(Incoming("Sam Rivers", "sam@example.test", at: T10.AddHours(2)));
        Assert.NotNull(_store.Get(first.Id)!.AnsweredAt);
        var m2 = Sent("sent-2", at: T10.AddDays(1)); // Thursday, no due date

        var r = Ingest(m2, Ask(m2, "Sam")).Single();

        Assert.Equal((IngestOutcome.Updated, T10.AddDays(1), (DateTimeOffset?)null),
            (r.Outcome, r.Task!.AskedAt, r.Task.AnsweredAt));
        Assert.Equal(TaskService.AddWorkingDays(T10.AddDays(1), 3, _clock.LocalTimeZone), r.Task.ChaseAt);
    }

    [Fact]
    public void An_older_ask_read_late_leaves_the_wait_as_it_was()
    {
        var m2 = Sent("sent-2", at: T10.AddDays(1));
        var task = Ingest(m2, Ask(m2, "Sam")).Single().Task!;
        _svc.NoteIncoming(Incoming("Sam Rivers", "sam@example.test", at: T10.AddDays(1).AddHours(1)));
        var m1 = Sent(); // a day older

        var r = Ingest(m1, Ask(m1, "Sam")).Single().Task!;

        Assert.Equal((task.AskedAt, task.ChaseAt, T10.AddDays(1).AddHours(1)), (r.AskedAt, r.ChaseAt, r.AnsweredAt!.Value));
    }

    [Fact]
    public void Another_person_on_the_thread_gets_their_own_task()
    {
        var m1 = Sent(to: [Sam, Jo]);
        Ingest(m1, Ask(m1, "Sam"));
        var m2 = Sent("sent-2", to: [Sam, Jo], at: T10.AddHours(1));

        Assert.Equal(IngestOutcome.Created, Ingest(m2, Ask(m2, "Jo")).Single().Outcome);
    }

    [Fact]
    public void Sent_ingest_never_merges_into_or_reopens_a_task_the_owner_owes()
    {
        var incoming = Fx.Msg(conversation: "c1", at: T10.AddMinutes(-30));
        var owed = _svc.Ingest(incoming, Fx.Ask(incoming)).Task!;
        var before = _store.Get(owed.Id)!;
        var m = Sent();

        var r = Ingest(m, Ask(m, "Sam")).Single();

        Assert.Equal(IngestOutcome.Created, r.Outcome);
        Assert.NotEqual(owed.Id, r.Task!.Id);
        var after = _store.Get(owed.Id)!;
        Assert.Equal(before.SourceIds, after.SourceIds);
        Assert.Equal((before.State, before.ChasedAt, before.AskedAt), (after.State, after.ChasedAt, after.AskedAt));
    }

    [Fact]
    public void A_not_mine_on_the_thread_does_not_block_a_waiting_task()
    {
        var incoming = Fx.Msg(conversation: "c1", at: T10.AddMinutes(-30));
        var owed = _svc.Ingest(incoming, Fx.Ask(incoming)).Task!;
        _svc.NotMine(owed.Id);
        var m = Sent();

        Assert.Equal(IngestOutcome.Created, Ingest(m, Ask(m, "Sam")).Single().Outcome);
    }

    [Fact]
    public void A_closed_waiting_task_is_not_reopened_by_a_new_ask()
    {
        var m1 = Sent();
        var first = Ingest(m1, Ask(m1, "Sam")).Single().Task!;
        _svc.Done(first.Id);
        var m2 = Sent("sent-2", at: T10.AddDays(1));

        var r = Ingest(m2, Ask(m2, "Sam")).Single();

        Assert.Equal(IngestOutcome.Created, r.Outcome);
        Assert.False(_store.Get(first.Id)!.IsOpen);
    }

    [Fact]
    public void Incoming_mail_on_the_thread_never_merges_into_a_waiting_task()
    {
        var m = Sent();
        var waiting = Ingest(m, Ask(m, "Sam")).Single().Task!;
        var reply = Fx.Msg(conversation: "c1", at: T10.AddHours(1));

        var r = _svc.Ingest(reply, Fx.Ask(reply, summary: "Review my draft"));

        Assert.Equal(IngestOutcome.Created, r.Outcome);
        Assert.Equal(TaskDirection.Owed, r.Task!.Direction);
        Assert.Single(_store.Get(waiting.Id)!.SourceIds);
    }

    // ---- answered_at ----

    private TaskItem Waiting(string[]? to = null, string askedOf = "Sam")
    {
        var m = Sent(to: to);
        return Ingest(m, Ask(m, askedOf)).Single().Task!;
    }

    private static SourceMessage Incoming(string from, string? address, DateTimeOffset? at = null, string conversation = "c1") =>
        new($"in-{Guid.NewGuid():N}", SourceKind.Email, from, address, [Owner], [], "RE: Quarterly deck", "Here it is",
            at ?? T10.AddHours(2), conversation);

    [Fact]
    public void A_reply_from_the_person_owing_sets_answered_at_and_never_closes()
    {
        var task = Waiting();
        var reply = Incoming("Sam Rivers", "SAM@example.test");
        Assert.Equal(1, _svc.NoteIncoming(reply));

        var after = _store.Get(task.Id)!;
        Assert.Equal(T10.AddHours(2), after.AnsweredAt);
        Assert.Equal(reply.SourceId, after.AnsweredId);
        Assert.Equal(TaskState.Active, after.State);
        Assert.True(after.IsOpen);
        Assert.Equal(0, _svc.NoteIncoming(Incoming("Sam Rivers", "sam@example.test"))); // the same time again: no change
    }

    [Fact]
    public void A_reply_from_the_contact_by_name_counts()
    {
        var task = Waiting(to: ["Sam Rivers"]); // the header gave a name only
        Assert.Null(task.RequesterAddress);
        Assert.Equal(1, _svc.NoteIncoming(Incoming("Sam Rivers", null)));
        Assert.NotNull(_store.Get(task.Id)!.AnsweredAt);
    }

    [Fact]
    public void Degraded_mail_with_no_sender_counts_as_an_answer()
    {
        var task = Waiting();
        // What the Outlook source gives when the guard kept the sender back.
        Assert.Equal(1, _svc.NoteIncoming(Incoming(TaskService.UnknownSender, null)));
        Assert.NotNull(_store.Get(task.Id)!.AnsweredAt);
    }

    [Fact]
    public void A_named_sender_with_no_address_is_not_degraded()
    {
        var task = Waiting();
        Assert.Equal(0, _svc.NoteIncoming(Incoming("Jo Park", null)));
        Assert.Null(_store.Get(task.Id)!.AnsweredAt);
    }

    [Fact]
    public void A_reply_from_someone_else_or_from_before_the_ask_does_not_count()
    {
        var task = Waiting(to: [Sam, Jo]);
        Assert.Equal(0, _svc.NoteIncoming(Incoming("Jo Park", "jo@example.test")));
        Assert.Equal(0, _svc.NoteIncoming(Incoming("Sam Rivers", "sam@example.test", at: T10.AddMinutes(-5))));
        Assert.Equal(0, _svc.NoteIncoming(Incoming("Sam Rivers", "sam@example.test", conversation: "c2")));
        Assert.Null(_store.Get(task.Id)!.AnsweredAt);
    }

    [Fact]
    public void Each_person_of_a_two_person_mail_is_answered_on_their_own()
    {
        var m = Sent(to: [Sam, Jo]);
        Ingest(m, Ask(m, "Sam"), Ask(m, "Jo", 1));

        Assert.Equal(1, _svc.NoteIncoming(Incoming("Jo Park", "jo@example.test")));

        var tasks = _store.All(TaskDirection.Waiting).ToDictionary(t => t.Requester!);
        Assert.NotNull(tasks["Jo Park"].AnsweredAt);
        Assert.Null(tasks["Sam Rivers"].AnsweredAt);
    }

    [Fact]
    public void Clearing_answered_at_on_follow_up_or_reopen_also_clears_answered_id()
    {
        var sent = Sent();
        var task = Ingest(sent, Ask(sent, "Sam")).Single().Task!;
        var reply = Incoming("Sam Rivers", "sam@example.test", at: T10.AddHours(2));
        Assert.Equal(1, _svc.NoteIncoming(reply));
        Assert.Equal(reply.SourceId, _store.Get(task.Id)!.AnsweredId);

        // A newer sent follow-up clears AnsweredAt and AnsweredId.
        var followUp = Sent("sent-2", at: T10.AddHours(3));
        Ingest(followUp, Ask(followUp, "Sam"));
        var afterFollowUp = _store.Get(task.Id)!;
        Assert.Null(afterFollowUp.AnsweredAt);
        Assert.Null(afterFollowUp.AnsweredId);

        // Another reply sets them again; closing and reopening via flag clears both.
        var reply2 = Incoming("Sam Rivers", "sam@example.test", at: T10.AddHours(4));
        Assert.Equal(1, _svc.NoteIncoming(reply2));
        Assert.Equal(reply2.SourceId, _store.Get(task.Id)!.AnsweredId);
        _svc.Done(task.Id);
        _svc.Ingest(followUp, new ExtractionResult(followUp.SourceId, ExtractionStatus.Completed, [Ask(followUp, "Sam")]), ownerFlagged: true);
        var reopened = _store.Get(task.Id)!;
        Assert.Null(reopened.AnsweredAt);
        Assert.Null(reopened.AnsweredId);

        // Reopening via CreateFromFocus also clears both.
        var reply3 = Incoming("Sam Rivers", "sam@example.test", at: T10.AddHours(5));
        Assert.Equal(1, _svc.NoteIncoming(reply3));
        Assert.Equal(reply3.SourceId, _store.Get(task.Id)!.AnsweredId);
        _svc.Done(task.Id);
        _svc.CreateFromFocus("Send the quarterly deck", mailId: followUp.SourceId);
        var reopenedFocus = _store.Get(task.Id)!;
        Assert.Null(reopenedFocus.AnsweredAt);
        Assert.Null(reopenedFocus.AnsweredId);
    }
}
