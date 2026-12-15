using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>
/// Sent Items PR S7b part 2 (docs/SENT-ITEMS.md): flagged sent mail always makes a waiting task, a flag reopens one
/// afresh, and search, export and history know about waiting tasks. Each with the option off as well.
/// </summary>
public class WaitingFlaggedTests : IDisposable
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
    private readonly TaskService _svc;

    public WaitingFlaggedTests() => _svc = new TaskService(_store, On, _clock);
    public void Dispose() => _store.Dispose();

    private static SourceMessage Sent(string id = "sent-1", string[]? to = null, string[]? cc = null, string body = "Could you send the deck?") =>
        new(id, SourceKind.Sent, "Alex Rivera", Owner, to ?? [Sam], cc ?? [], "Quarterly deck", body, T10, "c1");

    /// <summary>What the pipeline hands Core for a flagged mail with no ask: the subject, no one named.</summary>
    private static ExtractedAsk SubjectAsk(SourceMessage m) =>
        new(m.SourceId, true, TaskService.SubjectSummary(m), null, null, Effort.Unknown, 1.0);

    private static ExtractedAsk Ask(SourceMessage m, string? askedOf) =>
        new(m.SourceId, true, "Send the quarterly deck", null, null, Effort.Medium, 1.0, askedOf);

    private static IReadOnlyList<IngestResult> Ingest(TaskService svc, SourceMessage m, bool flagged, params ExtractedAsk[] asks) =>
        svc.Ingest(m, new ExtractionResult(m.SourceId, ExtractionStatus.Completed, asks), ownerFlagged: flagged);

    // ---- Flagged sent mail ----

    [Fact]
    public void A_flagged_sent_mail_with_no_ask_waits_on_its_one_To_recipient()
    {
        var made = Ingest(_svc, Sent(), true, SubjectAsk(Sent())).Single();

        Assert.Equal(IngestOutcome.Created, made.Outcome);
        var t = made.Task!;
        Assert.Equal((TaskDirection.Waiting, TaskState.Active, "Sam Rivers", "sam@example.test", "Quarterly deck"),
            (t.Direction, t.State, t.Requester, t.RequesterAddress, t.Summary));
        Assert.NotNull(t.ContactId);
    }

    [Fact]
    public void A_flagged_sent_mail_that_already_became_a_task_the_owner_owes_makes_no_waiting_task()
    {
        // Waiting was off: the flagged mail came through the mail source as an ordinary task, keyed by its id (or a later ask's).
        foreach (var key in new[] { "sent-1", "sent-2#1" })
            _store.Save(new TaskItem
            {
                Id = Guid.NewGuid(), Summary = "Quarterly deck", SourceKind = SourceKind.Email, SourceIds = [key],
                CreatedAt = T10, AskedAt = T10, LastTouchedAt = T10, State = TaskState.Active,
            });

        foreach (var id in new[] { "sent-1", "sent-2" })
        {
            var m = Sent(id);
            var made = Ingest(_svc, m, true, SubjectAsk(m)).Single();

            Assert.Equal(IngestOutcome.AlreadySeen, made.Outcome);
            Assert.Equal(TaskDirection.Owed, made.Task!.Direction);
        }
        Assert.Empty(_store.ListByState(TaskDirection.Waiting));
        Assert.Equal(2, _store.ListByState(TaskDirection.Owed).Count);
    }

    [Fact]
    public void With_waiting_turned_off_again_a_flagged_sent_mail_that_has_a_waiting_task_makes_no_owed_one()
    {
        var m = Sent();
        var waiting = Ingest(_svc, m, true, SubjectAsk(m)).Single().Task!;
        Assert.Equal(TaskDirection.Waiting, waiting.Direction);

        // Switched off and restarted: the mail source reads the flagged sent mail as ordinary mail, whose key is the
        // plain source id, not the waiting task's "#to-…" one. The prefix lookup finds the waiting task all the same.
        var off = new TaskService(_store, On with { TrackWaiting = false }, _clock);
        var asMail = m with { Kind = SourceKind.Email, From = Owner, FromAddress = Owner };
        var made = off.Ingest(asMail, new ExtractionResult(m.SourceId, ExtractionStatus.Completed,
            [SubjectAsk(m), Ask(m, null) with { SourceId = m.SourceId }]), ownerFlagged: true).Single();

        Assert.Equal((IngestOutcome.AlreadySeen, waiting.Id), (made.Outcome, made.Task!.Id));
        Assert.Empty(_store.ListByState(TaskDirection.Owed));
        Assert.Single(_store.ListByState(TaskDirection.Waiting));
    }

    [Theory]
    [InlineData(true, true)]   // closed and flagged again: the owner now owes something, so an owed task
    [InlineData(true, false)]  // closed, read unflagged: nothing new
    [InlineData(false, true)]  // still open: the waiting task stands, flag or not
    public void With_waiting_off_a_closed_waiting_task_flagged_again_becomes_an_owed_one(bool dropped, bool flagged)
    {
        var m = Sent();
        var waiting = Ingest(_svc, m, true, SubjectAsk(m)).Single().Task!;
        if (dropped) _svc.Drop(waiting.Id);

        var off = new TaskService(_store, On with { TrackWaiting = false }, _clock);
        var asMail = m with { Kind = SourceKind.Email, From = Owner, FromAddress = Owner };
        var made = off.Ingest(asMail, new ExtractionResult(m.SourceId, ExtractionStatus.Completed, [SubjectAsk(m)]), ownerFlagged: flagged).Single();

        if (dropped && flagged)
        {
            Assert.Equal((IngestOutcome.Created, TaskDirection.Owed, true), (made.Outcome, made.Task!.Direction, made.Task.IsOpen));
            Assert.Equal(TaskState.Dropped, _store.Get(waiting.Id)!.State); // the waiting task stays as it was
        }
        else
        {
            Assert.Equal((IngestOutcome.AlreadySeen, waiting.Id), (made.Outcome, made.Task!.Id));
            Assert.Empty(_store.ListByState(TaskDirection.Owed));
        }
    }

    [Fact]
    public void The_waiting_lookup_is_by_this_mails_prefix_only()
    {
        var m = Sent("sent-1");
        Ingest(_svc, m, true, SubjectAsk(m));

        // "sent-10" shares "sent-1" as a prefix but not "sent-1#to-": it is ordinary mail and makes its owed task.
        var off = new TaskService(_store, On with { TrackWaiting = false }, _clock);
        var other = Sent("sent-10") with { Kind = SourceKind.Email };
        var made = off.Ingest(other, new ExtractionResult(other.SourceId, ExtractionStatus.Completed, [SubjectAsk(other)])).Single();

        Assert.Equal((IngestOutcome.Created, TaskDirection.Owed), (made.Outcome, made.Task!.Direction));
        Assert.Null(_store.FindBySourceIdPrefix("sent-2#to-"));
        Assert.Throws<ArgumentException>(() => _store.FindBySourceIdPrefix("sent-1é"));
    }

    [Fact]
    public void A_flagged_sent_mail_to_several_people_waits_on_all_of_them_with_no_contact()
    {
        var m = Sent(to: [Sam, Jo], cc: ["Kim Lee <kim@example.test>"]);

        var t = Ingest(_svc, m, true, SubjectAsk(m)).Single(r => r.Task is not null).Task!;

        Assert.Equal(("To: Sam Rivers, Jo Park", (string?)null, (Guid?)null), (t.Requester, t.RequesterAddress, t.ContactId));
        Assert.Equal(TaskDirection.Waiting, t.Direction);
        Assert.DoesNotContain(new ContactStore(_store).All(), c => !c.IsOwner); // no contact for Sam, Jo or Kim
    }

    [Fact]
    public void A_flagged_sent_mail_whose_asks_all_name_no_recipient_still_gets_the_subject_task()
    {
        var m = Sent();

        var results = Ingest(_svc, m, true, Ask(m, "Kim"));

        Assert.Equal([IngestOutcome.Unresolved, IngestOutcome.Created], results.Select(r => r.Outcome));
        Assert.Equal(("Quarterly deck", "Sam Rivers"), (results[1].Task!.Summary, results[1].Task!.Requester));
    }

    [Fact]
    public void A_flagged_sent_mail_with_a_resolved_ask_makes_only_that_task()
    {
        var m = Sent(to: [Sam, Jo]);

        var results = Ingest(_svc, m, true, Ask(m, "Jo"));

        Assert.Equal("Jo Park", results.Single().Task!.Requester);
        Assert.Single(_store.All(direction: null));
    }

    [Fact]
    public void An_unflagged_sent_mail_whose_ask_names_no_one_makes_nothing()
    {
        var m = Sent(to: [Sam, Jo]);

        Assert.Equal(IngestOutcome.Unresolved, Ingest(_svc, m, false, Ask(m, null)).Single().Outcome);
        Assert.Empty(_store.All(direction: null));
    }

    [Fact]
    public void Off_a_flagged_sent_mail_is_a_task_the_owner_owes_as_today()
    {
        using var store = TaskStore.InMemory();
        var off = new TaskService(store, On with { TrackWaiting = false }, _clock);
        var m = Sent();

        var t = Ingest(off, m, true, new ExtractedAsk(m.SourceId, true, "Quarterly deck", "Alex Rivera", null, Effort.Unknown, 1.0)).Single().Task!;

        Assert.Equal((TaskDirection.Owed, "Alex Rivera", m.SourceId), (t.Direction, t.Requester, t.SourceIds.Single()));
    }

    [Fact]
    public void Only_a_flagged_sent_mail_with_no_text_with_the_option_on_skips_the_model()
    {
        var empty = Sent(body: " ");
        Assert.True(_svc.SentSubjectOnly(empty, flagged: true));
        Assert.False(_svc.SentSubjectOnly(empty, flagged: false));
        Assert.False(_svc.SentSubjectOnly(Sent(), flagged: true));
        Assert.False(_svc.SentSubjectOnly(empty with { Kind = SourceKind.Email }, flagged: true));
        using var store = TaskStore.InMemory();
        Assert.False(new TaskService(store, On with { TrackWaiting = false }, _clock).SentSubjectOnly(empty, flagged: true));
    }

    // ---- A flag reopens a closed waiting task afresh ----

    [Fact]
    public void A_new_flag_reopens_a_closed_waiting_task_and_starts_its_wait_over()
    {
        var m = Sent();
        var t = Ingest(_svc, m, true, SubjectAsk(m)).Single().Task!;
        _store.Save(t with { AnsweredAt = T10.AddHours(1), Chases = 2 }, TaskEventCause.Mail, T10);
        _svc.Done(t.Id);
        _clock.Set(T10.AddDays(7)); // Wednesday a week on

        var back = Ingest(_svc, m, true, SubjectAsk(m)).Single();

        Assert.Equal(IngestOutcome.Reopened, back.Outcome);
        var r = back.Task!;
        Assert.Equal((TaskState.Active, (DateTimeOffset?)null, 0), (r.State, r.AnsweredAt, r.Chases));
        Assert.Equal(T10.AddDays(12), r.ChaseAt); // three working days after the flag (Wednesday to Monday)
        Assert.Equal(("Sam Rivers", TaskDirection.Waiting), (r.Requester, r.Direction));
    }

    [Fact]
    public void Without_a_new_flag_a_closed_waiting_task_stays_closed()
    {
        var m = Sent();
        var t = Ingest(_svc, m, true, SubjectAsk(m)).Single().Task!;
        _svc.Done(t.Id);

        Assert.Equal(IngestOutcome.AlreadySeen, Ingest(_svc, m, false, Ask(m, "Sam")).Single().Outcome);
        Assert.Equal(TaskState.Done, _store.Get(t.Id)!.State);
    }

    // ---- Search, export, history ----

    [Fact]
    public void Search_keeps_owed_and_waiting_apart_and_closed_search_finds_both_while_waiting_shows()
    {
        var owed = Fx.Task("Quarterly deck for Sam");
        var active = Fx.Task("Quarterly deck from Sam") with { Direction = TaskDirection.Waiting };
        var fresh = Fx.Task("Quarterly deck again", state: TaskState.New) with { Direction = TaskDirection.Waiting };
        var closedOwed = Fx.Task("Quarterly deck old", state: TaskState.Done) with { ClosedAt = T10 };
        var closedWaiting = Fx.Task("Quarterly deck older", state: TaskState.Done) with { ClosedAt = T10, Direction = TaskDirection.Waiting };
        foreach (var t in new[] { owed, active, fresh, closedOwed, closedWaiting }) _store.Save(t);

        Assert.Equal([owed.Id], _svc.SearchOpen("quarterly").Select(h => h.Item.Id)); // owed only: the waiting ones are SearchWaiting's
        Assert.Equal([active.Id, fresh.Id], _svc.SearchWaiting("quarterly").Select(h => h.Item.Id)); // active first, then the others
        Assert.Equal(new[] { closedOwed.Id, closedWaiting.Id }.Order(), _svc.SearchClosed("quarterly", null, 10).Items.Select(t => t.Id).Order());
        Assert.Equal(3, _store.Search("quarterly", null, closed: false, direction: null).Count);

        // Waiting off: no waiting task in any search, and the history is the owner's own, as before F7.
        var off = new TaskService(_store, On with { TrackWaiting = false }, _clock);
        Assert.Empty(off.SearchWaiting("quarterly"));
        Assert.Equal([closedOwed.Id], off.SearchClosed("quarterly", null, 10).Items.Select(t => t.Id));
    }

    [Fact]
    public void Export_says_who_owes_whom_when_it_holds_a_waiting_task()
    {
        var owed = Fx.Task("Owed one");
        var waiting = Fx.Task("Waiting one", requester: "Sam Rivers") with { Direction = TaskDirection.Waiting };
        var none = new Dictionary<Guid, string>();

        var rows = TaskExport.ToCsv([owed, waiting], none, TimeZoneInfo.Utc).Split("\r\n");

        Assert.Equal("Summary,State,Status,Direction,Requester,Due,Effort,Source,Asked,Closed,Notes", rows[0]);
        Assert.Contains(rows, r => r.StartsWith("Owed one,Active,,Owed,Sam Rivers,"));
        Assert.Contains(rows, r => r.StartsWith("Waiting one,Active,,Waiting,Sam Rivers,"));
        var md = TaskExport.ToMarkdown([owed, waiting], none, TimeZoneInfo.Utc, T10);
        Assert.Contains("| Summary | Status | Direction | Requester |", md);
        Assert.Contains("| Waiting one |  | Waiting | Sam Rivers |", md);
    }

    [Fact]
    public void Export_with_no_waiting_task_keeps_the_columns_it_always_had()
    {
        var none = new Dictionary<Guid, string>();

        var rows = TaskExport.ToCsv([Fx.Task("Owed one")], none, TimeZoneInfo.Utc).Split("\r\n");

        Assert.Equal("Summary,State,Status,Requester,Due,Effort,Source,Asked,Closed,Notes", rows[0]);
        Assert.StartsWith("Owed one,Active,,Sam Rivers,", rows[1]);
        var md = TaskExport.ToMarkdown([Fx.Task("Owed one")], none, TimeZoneInfo.Utc, T10);
        Assert.DoesNotContain("Direction", md);
        Assert.Contains("| Owed one |  | Sam Rivers |", md);
    }

    [Fact]
    public void History_records_direction_chase_and_answer_changes()
    {
        var t = Fx.Task();
        var now = t with { Direction = TaskDirection.Waiting, ChaseAt = T10.AddDays(3), Chases = 1, AnsweredAt = T10 };

        var lines = TaskEvent.Diff(t, now, TaskEventCause.Mail, T10, "m1", T10);

        Assert.Equal([TaskEventKind.Direction, TaskEventKind.Chase, TaskEventKind.Chases, TaskEventKind.Answered], lines.Select(l => l.Kind));
        Assert.Equal(("owed", "waiting"), (lines[0].Old, lines[0].New));
        Assert.Equal(("0", "1"), (lines[2].Old, lines[2].New));
        Assert.Empty(TaskEvent.Diff(now, now, TaskEventCause.Mail, T10, null, null));
    }

    [Fact]
    public void A_reply_from_the_person_owing_is_in_the_history()
    {
        var m = Sent();
        var t = Ingest(_svc, m, true, SubjectAsk(m)).Single().Task!;
        var reply = Fx.Msg(conversation: "c1", at: T10.AddHours(2));

        Assert.Equal(1, _svc.NoteIncoming(reply));

        Assert.Contains(_svc.History(t.Id), e => e.Kind == TaskEventKind.Answered && e.Cause == TaskEventCause.Mail);
    }
}
