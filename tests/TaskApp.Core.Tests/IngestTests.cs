using TaskApp.Core;

namespace TaskApp.Core.Tests;

public class IngestTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am.AddHours(1));
    private readonly TaskService _svc;

    public IngestTests() => _svc = new TaskService(_store, new CoreOptions(), _clock);
    public void Dispose() => _store.Dispose();

    private IngestResult In(SourceMessage m, ExtractedAsk? a = null) => _svc.Ingest(m, a ?? Fx.Ask(m));

    [Fact]
    public void An_ask_creates_a_new_task_for_triage()
    {
        var m = Fx.Msg(conversation: "c1");
        var due = Fx.Wed10am.AddDays(2);
        var r = In(m, Fx.Ask(m, due: due, effort: Effort.Quick));

        Assert.Equal(IngestOutcome.Created, r.Outcome);
        var t = _store.Get(r.Task!.Id)!;
        Assert.Equal(TaskState.New, t.State);
        Assert.Equal("Send the quarterly deck", t.Summary);
        Assert.Equal("Sam Rivers", t.Requester);
        Assert.Equal([m.SourceId], t.SourceIds);
        Assert.Equal("c1", t.ConversationId);
        Assert.Equal(m.ReceivedAt, t.AskedAt);
        Assert.Equal(_clock.GetUtcNow(), t.CreatedAt);
        Assert.Equal(due, t.DueAt);
        Assert.Equal(Effort.Quick, t.Effort);
    }

    [Fact]
    public void Extractor_requester_wins_over_sender_and_subject_fills_a_missing_summary()
    {
        var m = Fx.Msg(from: "Team Inbox", subject: "Budget numbers");
        var t = In(m, Fx.Ask(m, summary: " ", requester: "Priya Nair")).Task!;
        Assert.Equal("Priya Nair", t.Requester);
        Assert.Equal("Budget numbers", t.Summary);
    }

    [Fact]
    public void Non_asks_and_low_confidence_asks_are_ignored()
    {
        var m1 = Fx.Msg();
        Assert.Equal(IngestOutcome.NotAnAsk, In(m1, Fx.Ask(m1, isAsk: false)).Outcome);
        var m2 = Fx.Msg();
        Assert.Equal(IngestOutcome.LowConfidence, In(m2, Fx.Ask(m2, confidence: 0.59)).Outcome);
        var m3 = Fx.Msg();
        Assert.Equal(IngestOutcome.Created, In(m3, Fx.Ask(m3, confidence: 0.6)).Outcome);
        Assert.Single(_store.All(TaskDirection.Owed));
    }

    [Fact]
    public void Confidence_threshold_is_configurable()
    {
        _svc.Options = new CoreOptions { MinConfidence = 0.3 };
        var m = Fx.Msg();
        Assert.Equal(IngestOutcome.Created, In(m, Fx.Ask(m, confidence: 0.35)).Outcome);
    }

    [Fact]
    public void Same_source_message_twice_is_not_duplicated()
    {
        var m = Fx.Msg(conversation: "c1");
        var first = In(m);
        var again = In(m);
        Assert.Equal(IngestOutcome.AlreadySeen, again.Outcome);
        Assert.Equal(first.Task!.Id, again.Task!.Id);
        Assert.Single(_store.All(TaskDirection.Owed));
    }

    [Fact]
    public void Follow_up_in_the_same_conversation_updates_instead_of_duplicating()
    {
        var first = In(Fx.Msg(conversation: "c1")).Task!;
        var m2 = Fx.Msg(conversation: "c1", at: Fx.Wed10am.AddHours(3));
        var r = In(m2, Fx.Ask(m2, summary: "Any update on the deck?"));

        Assert.Equal(IngestOutcome.Updated, r.Outcome);
        Assert.Single(_store.All(TaskDirection.Owed));
        var t = _store.Get(first.Id)!;
        Assert.Equal(2, t.SourceIds.Count);
        Assert.Equal("Send the quarterly deck", t.Summary);
        Assert.Equal(first.AskedAt, t.AskedAt);
    }

    [Fact]
    public void Messages_without_a_conversation_are_never_merged()
    {
        In(Fx.Msg());
        In(Fx.Msg());
        Assert.Equal(2, _store.All(TaskDirection.Owed).Count);
    }

    [Fact]
    public void A_later_message_with_an_earlier_due_date_raises_urgency()
    {
        var m1 = Fx.Msg(conversation: "c1");
        var id = In(m1, Fx.Ask(m1, due: Fx.Wed10am.AddDays(7))).Task!.Id;
        var m2 = Fx.Msg(conversation: "c1");
        In(m2, Fx.Ask(m2, due: Fx.Wed10am.AddDays(1)));
        Assert.Equal(Fx.Wed10am.AddDays(1), _store.Get(id)!.DueAt);

        // A later, looser deadline doesn't push it back out.
        var m3 = Fx.Msg(conversation: "c1");
        In(m3, Fx.Ask(m3, due: Fx.Wed10am.AddDays(10)));
        Assert.Equal(Fx.Wed10am.AddDays(1), _store.Get(id)!.DueAt);
    }

    [Fact]
    public void A_due_date_on_a_follow_up_fills_a_task_that_had_none()
    {
        var id = In(Fx.Msg(conversation: "c1")).Task!.Id;
        var m2 = Fx.Msg(conversation: "c1");
        In(m2, Fx.Ask(m2, due: Fx.Wed10am.AddDays(3)));
        Assert.Equal(Fx.Wed10am.AddDays(3), _store.Get(id)!.DueAt);
    }

    [Fact]
    public void Urgency_raised_on_a_snoozed_task_wakes_it()
    {
        var m1 = Fx.Msg(conversation: "c1");
        var id = In(m1, Fx.Ask(m1, due: Fx.Wed10am.AddDays(7))).Task!.Id;
        _svc.Keep(id);
        _svc.Snooze(id, Fx.Wed10am.AddDays(5));

        var m2 = Fx.Msg(conversation: "c1");
        In(m2, Fx.Ask(m2, due: Fx.Wed10am.AddDays(1)));
        var t = _store.Get(id)!;
        Assert.Equal(TaskState.Active, t.State);
        Assert.Null(t.SnoozedUntil);
    }

    [Fact]
    public void Follow_up_without_new_urgency_leaves_a_snooze_alone()
    {
        var id = In(Fx.Msg(conversation: "c1")).Task!.Id;
        _svc.Snooze(id, Fx.Wed10am.AddDays(2));
        In(Fx.Msg(conversation: "c1"));
        Assert.Equal(TaskState.Snoozed, _store.Get(id)!.State);
    }

    [Fact]
    public void A_new_ask_after_done_starts_a_new_task()
    {
        var id = In(Fx.Msg(conversation: "c1")).Task!.Id;
        _svc.Done(id);
        var r = In(Fx.Msg(conversation: "c1", at: _clock.GetUtcNow().AddMinutes(1)));
        Assert.Equal(IngestOutcome.Created, r.Outcome);
        Assert.NotEqual(id, r.Task!.Id);
    }

    // Moving a mail between the Inbox and one of its subfolders gives it a new Outlook entry id (Exchange and PST),
    // so Task reads it again as a "new" message: the conversation merge must keep it to the one task.
    [Fact]
    public void A_mail_moved_to_a_subfolder_with_a_new_id_joins_its_task_without_a_duplicate_or_a_chaser()
    {
        var inInbox = Fx.Msg(id: "inbox-entry", conversation: "c1");
        var id = In(inInbox).Task!.Id;
        _clock.Advance(TimeSpan.FromHours(1));
        var moved = inInbox with { SourceId = "subfolder-entry" };
        var r = In(moved);

        Assert.Equal(IngestOutcome.Updated, r.Outcome);
        var t = Assert.Single(_store.All(TaskDirection.Owed));
        Assert.Equal(id, t.Id);
        Assert.Equal(["inbox-entry", "subfolder-entry"], t.SourceIds); // the live id last, for Open in Outlook
        Assert.Null(t.ChasedAt); // same received time as the task's mail: not an "any update?"
        Assert.Equal(inInbox.ReceivedAt, t.AskedAt);
    }

    [Fact]
    public void A_mail_moved_after_its_task_was_done_attaches_without_reopening()
    {
        var inInbox = Fx.Msg(id: "inbox-entry-2", conversation: "c2");
        var id = In(inInbox).Task!.Id;
        _svc.Done(id);
        var r = In(inInbox with { SourceId = "subfolder-entry-2" });

        Assert.Equal(IngestOutcome.AttachedToClosed, r.Outcome);
        Assert.False(Assert.Single(_store.All(TaskDirection.Owed)).IsOpen);
    }

    [Fact]
    public void A_message_sent_before_done_but_ingested_late_attaches_without_reopening()
    {
        var id = In(Fx.Msg(conversation: "c1")).Task!.Id;
        _svc.Done(id);
        var late = Fx.Msg(conversation: "c1", at: _clock.GetUtcNow().AddMinutes(-10));
        var r = In(late);

        Assert.Equal(IngestOutcome.AttachedToClosed, r.Outcome);
        Assert.Equal(id, r.Task!.Id);
        Assert.Single(_store.All(TaskDirection.Owed));
        Assert.Equal(TaskState.Done, _store.Get(id)!.State);
        Assert.Equal(IngestOutcome.AlreadySeen, In(late).Outcome);
    }

    [Fact]
    public void Asked_at_is_the_earliest_message_even_if_ingested_out_of_order()
    {
        var id = In(Fx.Msg(conversation: "c1", at: Fx.Wed10am)).Task!.Id;
        In(Fx.Msg(conversation: "c1", at: Fx.Wed10am.AddDays(-2)));
        Assert.Equal(Fx.Wed10am.AddDays(-2), _store.Get(id)!.AskedAt);
    }

    [Fact]
    public void A_chaser_on_a_snoozed_task_wakes_it_with_a_nudge()
    {
        var id = In(Fx.Msg(conversation: "c1")).Task!.Id;
        _svc.Keep(id);
        _svc.Snooze(id, Fx.Wed10am.AddDays(5));
        _clock.Advance(TimeSpan.FromDays(1));

        var r = In(Fx.Msg(conversation: "c1", at: _clock.GetUtcNow()), null);
        Assert.Equal(TaskState.Active, r.Task!.State);
        Assert.Equal(_clock.GetUtcNow(), r.Task.ChasedAt);
        var top = _svc.Now().Top!;
        Assert.Equal(id, top.Item.Id);
        Assert.True(top.Nudge);
        Assert.Equal("Sam Rivers asked again today", top.NudgeText);

        // Acting on it clears the chase nudge.
        _svc.Keep(id);
        Assert.False(_svc.Now().Top!.Nudge);
    }

    [Fact]
    public void An_old_message_arriving_late_is_not_a_chaser()
    {
        var id = In(Fx.Msg(conversation: "c1")).Task!.Id;
        _svc.Snooze(id, Fx.Wed10am.AddDays(5));
        In(Fx.Msg(conversation: "c1", at: Fx.Wed10am.AddMinutes(30)));
        var t = _store.Get(id)!;
        Assert.Equal(TaskState.Snoozed, t.State);
        Assert.Null(t.ChasedAt);
    }

    // ---- A message older than the task's newest one (late sweep, "Read older mail") ----

    private static readonly DateTimeOffset Day20 = Fx.Wed10am.AddDays(10);

    /// <summary>A task whose newest message (2 days old) set the due date to the 20th, snoozed by the owner.</summary>
    private Guid SnoozedTaskDueOn20th(out SourceMessage newer)
    {
        _clock.Advance(TimeSpan.FromDays(8)); // now: Fri 19 Dec
        newer = Fx.Msg(conversation: "c1", at: _clock.GetUtcNow().AddDays(-2));
        var id = In(newer, Fx.Ask(newer, due: Day20)).Task!.Id;
        _svc.Snooze(id, _clock.GetUtcNow().AddDays(3));
        return id;
    }

    [Fact]
    public void An_older_message_with_an_earlier_due_date_changes_nothing_but_the_sources()
    {
        var id = SnoozedTaskDueOn20th(out var newer);
        var before = _store.Get(id)!;
        var old = Fx.Msg(conversation: "c1", at: _clock.GetUtcNow().AddDays(-10));

        var r = In(old, Fx.Ask(old, summary: "Old wording", due: _clock.GetUtcNow().AddDays(-5), effort: Effort.Large));

        Assert.Equal(IngestOutcome.Updated, r.Outcome);
        var t = _store.Get(id)!;
        Assert.Equal((Day20, TaskState.Snoozed, before.SnoozedUntil, before.Summary), (t.DueAt, t.State, t.SnoozedUntil, t.Summary));
        Assert.Equal(before.NewestSourceAt, t.NewestSourceAt);
        Assert.Equal(before.ChasedAt, t.ChasedAt);
        Assert.Equal(old.ReceivedAt, t.AskedAt); // when the ask was first made still moves back
        Assert.Equal([old.SourceId, newer.SourceId], t.SourceIds); // the newest stays last
        Assert.Equal(IngestOutcome.AlreadySeen, In(old).Outcome); // and it is deduplicated like any source
    }

    [Fact]
    public void An_older_message_received_after_the_owners_last_action_is_still_no_chaser()
    {
        var newest = Fx.Msg(conversation: "c1", at: Fx.Wed10am.AddHours(3));
        var id = In(newest, Fx.Ask(newest, due: Day20)).Task!.Id;
        _svc.Snooze(id, Fx.Wed10am.AddDays(5)); // touched at 11:00
        var old = Fx.Msg(conversation: "c1", at: Fx.Wed10am.AddHours(2)); // after the touch, before the newest

        var t = In(old, Fx.Ask(old, due: Fx.Wed10am.AddDays(1))).Task!;

        Assert.Equal((TaskState.Snoozed, Day20, null), (t.State, t.DueAt, t.ChasedAt));
    }

    [Fact]
    public void Several_older_messages_keep_the_newest_id_last()
    {
        var id = SnoozedTaskDueOn20th(out var newer);
        var a = Fx.Msg(conversation: "c1", at: newer.ReceivedAt.AddDays(-1));
        var b = Fx.Msg(conversation: "c1", at: newer.ReceivedAt.AddDays(-5));
        In(a);
        In(b);
        var t = _store.Get(id)!;
        Assert.Equal(newer.SourceId, t.SourceIds[^1]);
        Assert.Equal([a.SourceId, b.SourceId, newer.SourceId], t.SourceIds); // each late one goes in just before the newest
        Assert.Equal(3, t.SourceIds.Distinct().Count());
        Assert.Equal(newer.ReceivedAt, t.NewestSourceAt);
    }

    [Fact]
    public void A_message_with_the_same_time_as_the_newest_still_pulls_the_due_date_in()
    {
        var id = SnoozedTaskDueOn20th(out var newer);
        var twin = Fx.Msg(conversation: "c1", at: newer.ReceivedAt);
        var earlier = Day20.AddDays(-4);

        var t = In(twin, Fx.Ask(twin, due: earlier)).Task!;

        Assert.Equal((earlier, TaskState.Active, null), (t.DueAt, t.State, t.SnoozedUntil));
        Assert.Equal([newer.SourceId, twin.SourceId], t.SourceIds);
    }

    [Fact]
    public void A_newer_message_pulls_the_due_date_in_wakes_the_task_and_goes_last()
    {
        var id = SnoozedTaskDueOn20th(out var newer);
        var later = Fx.Msg(conversation: "c1", at: _clock.GetUtcNow().AddHours(-1));
        var earlier = Day20.AddDays(-4);

        var t = In(later, Fx.Ask(later, due: earlier)).Task!;

        Assert.Equal((earlier, TaskState.Active, null), (t.DueAt, t.State, t.SnoozedUntil));
        Assert.Equal([newer.SourceId, later.SourceId], t.SourceIds);
        Assert.Equal(later.ReceivedAt, t.NewestSourceAt);
        // Now the 2-day-old one is the older one.
        var middle = Fx.Msg(conversation: "c1", at: newer.ReceivedAt.AddHours(1));
        Assert.Equal([newer.SourceId, middle.SourceId, later.SourceId], In(middle, Fx.Ask(middle, due: Day20.AddDays(-9))).Task!.SourceIds);
        Assert.Equal(earlier, _store.Get(id)!.DueAt);
    }

    [Fact]
    public void An_older_mail_attached_to_a_closed_task_goes_before_the_newest_source()
    {
        var m = Fx.Msg(conversation: "c1", at: Fx.Wed10am);
        var id = In(m).Task!.Id;
        var second = Fx.Msg(conversation: "c1", at: Fx.Wed10am.AddHours(1));
        In(second);
        _clock.Advance(TimeSpan.FromDays(1));
        _svc.Done(id);
        var old = Fx.Msg(conversation: "c1", at: Fx.Wed10am.AddMinutes(30));

        Assert.Equal(IngestOutcome.AttachedToClosed, In(old).Outcome);

        Assert.Equal([m.SourceId, old.SourceId, second.SourceId], _store.Get(id)!.SourceIds);
    }

    [Fact]
    public void A_flag_on_an_older_mail_reopens_the_task_without_taking_its_ask()
    {
        var m = Fx.Msg(conversation: "c1", at: Fx.Wed10am.AddDays(2));
        var id = In(m, Fx.Ask(m, summary: "New wording", due: Day20)).Task!.Id;
        _svc.Done(id);
        var old = Fx.Msg(conversation: "c1", at: Fx.Wed10am);

        var r = Flagged(old);

        Assert.Equal(IngestOutcome.Reopened, r.Outcome);
        var t = _store.Get(id)!;
        Assert.Equal((TaskState.Active, "New wording", Day20), (t.State, t.Summary, t.DueAt));
        Assert.Equal([old.SourceId, m.SourceId], t.SourceIds);
        Assert.NotNull(t.FlaggedAt);
    }

    [Fact]
    public void An_older_message_fills_a_missing_due_date_without_waking_the_task()
    {
        _clock.Advance(TimeSpan.FromDays(8));
        var newer = Fx.Msg(conversation: "c1", at: _clock.GetUtcNow().AddDays(-2));
        var id = In(newer, Fx.Ask(newer)).Task!.Id; // no due date
        _svc.Snooze(id, _clock.GetUtcNow().AddDays(3));
        var old = Fx.Msg(conversation: "c1", at: _clock.GetUtcNow().AddDays(-10));
        var due = _clock.GetUtcNow().AddDays(-5);

        var t = In(old, Fx.Ask(old, due: due)).Task!;

        Assert.Equal((due, TaskState.Snoozed, null), (t.DueAt, t.State, t.ChasedAt));
        Assert.Equal([old.SourceId, newer.SourceId], t.SourceIds);
    }

    /// <summary>A task saved before <c>NewestSourceAt</c> existed (null): asked 1 Dec, a non-chaser follow-up on 5 Dec.</summary>
    private Guid LegacyTask()
    {
        var t = Fx.Task(asked: Fx.Wed10am.AddDays(-9), due: Day20, state: TaskState.Snoozed) with
        {
            ConversationId = "legacy", SourceIds = ["leg-1", "leg-2"], SnoozedUntil = Fx.Wed10am.AddDays(5),
            LastTouchedAt = Fx.Wed10am.AddDays(-8),
        };
        _store.Save(t);
        return t.Id;
    }

    [Fact]
    public void A_task_without_a_newest_source_time_falls_back_to_when_it_was_asked()
    {
        var id = LegacyTask();
        var old = Fx.Msg(conversation: "legacy", at: Fx.Wed10am.AddDays(-12)); // before AskedAt: late
        var t = In(old, Fx.Ask(old, due: Fx.Wed10am.AddDays(-11))).Task!;

        Assert.Equal((Day20, TaskState.Snoozed), (t.DueAt, t.State));
        Assert.Equal(["leg-1", old.SourceId, "leg-2"], t.SourceIds);
        Assert.Equal(Fx.Wed10am.AddDays(-9), t.NewestSourceAt); // kept at the fallback, not guessed
    }

    [Fact]
    public void A_legacy_task_with_an_uncounted_follow_up_treats_a_mail_in_between_as_newer_as_before()
    {
        // Real newest was 5 Dec (not stored: it wasn't a chaser), so a 3 Dec mail is late in fact, but Core only knows 1 Dec.
        var id = LegacyTask();
        var between = Fx.Msg(conversation: "legacy", at: Fx.Wed10am.AddDays(-7));
        var due = Day20.AddDays(-4);

        var t = In(between, Fx.Ask(between, due: due)).Task!;

        Assert.Equal((due, TaskState.Active), (t.DueAt, t.State)); // the old behaviour, never worse
        Assert.Equal(between.ReceivedAt, t.NewestSourceAt);
        Assert.Equal(["leg-1", "leg-2", between.SourceId], t.SourceIds);
    }

    [Fact]
    public void A_late_flagged_mail_on_a_not_mine_task_reopens_it_without_taking_its_ask()
    {
        var m = Fx.Msg(conversation: "c1", at: Fx.Wed10am.AddDays(2));
        var id = In(m, Fx.Ask(m, summary: "New wording", due: Day20)).Task!.Id;
        _svc.NotMine(id);
        var old = Fx.Msg(conversation: "c1", at: Fx.Wed10am);

        var r = Flagged(old);

        Assert.Equal(IngestOutcome.Reopened, r.Outcome);
        var t = _store.Get(id)!;
        Assert.Equal((TaskState.Active, false, "New wording", Day20), (t.State, t.NotMine, t.Summary, t.DueAt));
        Assert.Equal([old.SourceId, m.SourceId], t.SourceIds);
    }

    [Fact]
    public void The_body_of_a_late_flagged_mail_does_not_change_the_due_date_of_a_snoozed_task()
    {
        var first = Fx.Msg(conversation: "conv-v", subject: "Venue", at: Fx.Wed10am);
        var thread = In(first, Fx.Ask(first, summary: "Book the venue", effort: Effort.Medium)).Task!;
        var flagged = Fx.Msg(conversation: "conv-v", subject: "Re: Venue", at: Fx.Wed10am.AddMinutes(30));
        _svc.Ingest(flagged, Result(flagged, Fx.Ask(flagged, summary: "Re: Venue")), ownerFlagged: true);
        var newest = Fx.Msg(conversation: "conv-v", at: Fx.Wed10am.AddHours(2));
        In(newest, Fx.Ask(newest, due: Day20));
        _svc.Snooze(thread.Id, Fx.Wed10am.AddDays(5));
        var before = _store.Get(thread.Id)!;

        var body = Fx.Ask(flagged, summary: "Book the venue", due: Fx.Wed10am.AddDays(1), effort: Effort.Quick);
        var r = _svc.Ingest(flagged, Result(flagged, body), bodyOfSubjectTask: true).Single();

        Assert.Equal(thread.Id, r.Task!.Id);
        var t = _store.Get(thread.Id)!;
        Assert.Equal((Day20, TaskState.Snoozed), (t.DueAt, t.State));
        Assert.Equal(before.SourceIds, t.SourceIds);
    }

    [Fact]
    public void Concurrent_ingest_and_owner_actions_lose_no_updates()
    {
        var id = In(Fx.Msg(conversation: "c1")).Task!.Id;
        _svc.Keep(id);
        const int n = 200;
        var followUps = Enumerable.Range(0, n).Select(i => Fx.Msg(id: $"fu-{i}", conversation: "c1")).ToList();

        Parallel.Invoke(
            () => Parallel.ForEach(followUps, m => In(m)),
            () => Parallel.For(0, n, i => _svc.SetNotes(id, $"note {i}")),
            () => Parallel.For(0, n, _ => _svc.Now()));

        var t = _store.Get(id)!;
        Assert.Equal(n + 1, t.SourceIds.Count);
        Assert.Single(_store.All(TaskDirection.Owed));
        Assert.Equal(TaskState.Active, t.State);
    }

    [Fact]
    public void Not_mine_keeps_flag_attaches_backlog_and_ingests_newer_asks_on_same_thread()
    {
        var first = Fx.Msg(conversation: "c1", at: _clock.GetUtcNow().AddMinutes(-10));
        var id = In(first).Task!.Id;
        var closed = _svc.NotMine(id);
        Assert.Equal((TaskState.Dropped, true), (closed.State, closed.NotMine));
        Assert.NotNull(closed.ClosedAt);

        // Older backlog email (ReceivedAt <= ClosedAt) attaches cleanly without creating a duplicate task.
        var backlog = Fx.Msg(conversation: "c1", at: closed.ClosedAt.Value.AddMinutes(-5));
        var attached = In(backlog);
        Assert.Equal((IngestOutcome.AttachedToClosed, id), (attached.Outcome, attached.Task!.Id));
        Assert.Single(_store.All(TaskDirection.Owed));

        // Newer email (ReceivedAt > ClosedAt) with a fresh ask for the owner ingests normally.
        var newer = Fx.Msg(conversation: "c1", at: closed.ClosedAt.Value.AddMinutes(5));
        var created = In(newer, Fx.Ask(newer, "Please send the updated numbers"));
        Assert.Equal(IngestOutcome.Created, created.Outcome);
        Assert.NotEqual(id, created.Task!.Id);
        Assert.Equal((TaskState.New, false, (Guid?)null), (created.Task.State, created.Task.NotMine, created.Task.FollowsTaskId));
        Assert.Equal(2, _store.All(TaskDirection.Owed).Count);
    }

    [Fact]
    public void Mismatched_source_ids_throw()
    {
        var m = Fx.Msg();
        Assert.Throws<ArgumentException>(() => _svc.Ingest(m, Fx.Ask(Fx.Msg())));
    }

    [Fact]
    public void The_body_of_a_subject_task_that_merged_into_its_thread_merges_in_as_a_follow_up()
    {
        var first = Fx.Msg(conversation: "conv-venue", subject: "Venue booking");
        var thread = In(first, Fx.Ask(first, summary: "Book the venue", effort: Effort.Unknown)).Task!;
        var flagged = Fx.Msg(conversation: "conv-venue", subject: "Re: Venue booking", at: Fx.Wed10am.AddMinutes(30));
        var subjectOnly = Fx.Ask(flagged, summary: "Re: Venue booking", effort: Effort.Unknown);
        Assert.Equal(IngestOutcome.Updated, _svc.Ingest(flagged, Result(flagged, subjectOnly), ownerFlagged: true).Single().Outcome);

        var due = Fx.Wed10am.AddDays(2);
        var body = Fx.Ask(flagged, summary: "Book the venue by Friday", due: due, effort: Effort.Quick);
        var r = _svc.Ingest(flagged, Result(flagged, body), bodyOfSubjectTask: true).Single();

        Assert.Equal((IngestOutcome.Updated, thread.Id), (r.Outcome, r.Task!.Id));
        var t = _store.Get(thread.Id)!;
        Assert.Equal((due, Effort.Quick, "Book the venue", 2), (t.DueAt, t.Effort, t.Summary, t.SourceIds.Count));
        Assert.Single(_store.All(TaskDirection.Owed));
    }

    [Fact]
    public void A_digest_with_one_chat_ask_does_not_merge_into_an_earlier_digest_task()
    {
        var earlier = Fx.Msg(conversation: "teams-digest", kind: SourceKind.TeamsDigest);
        _svc.Ingest(earlier, Result(earlier, Fx.Ask(earlier, summary: "Review the rota") with { SourceId = $"{earlier.SourceId}#1" }));
        var later = Fx.Msg(conversation: "teams-digest", kind: SourceKind.TeamsDigest, at: Fx.Wed10am.AddHours(1));
        var r = _svc.Ingest(later, Result(later, Fx.Ask(later, summary: "Share the minutes") with { SourceId = $"{later.SourceId}#2" })).Single();

        Assert.Equal(IngestOutcome.Created, r.Outcome);
        Assert.Equal(2, _store.All(TaskDirection.Owed).Count);
    }

    private static ExtractionResult Result(SourceMessage m, params ExtractedAsk[] asks) =>
        new(m.SourceId, ExtractionStatus.Completed, asks);

    [Fact]
    public void A_completed_result_with_one_ask_behaves_like_a_single_ask()
    {
        var first = In(Fx.Msg(conversation: "c1")).Task!;
        var m2 = Fx.Msg(conversation: "c1");
        var r = _svc.Ingest(m2, Result(m2, Fx.Ask(m2)));
        Assert.Equal(IngestOutcome.Updated, Assert.Single(r).Outcome);
        Assert.Equal([first.SourceIds[0], m2.SourceId], _store.Get(first.Id)!.SourceIds);
    }

    [Fact]
    public void A_completed_result_with_no_asks_creates_nothing()
    {
        var m = Fx.Msg();
        Assert.Empty(_svc.Ingest(m, Result(m)));
        Assert.Empty(_store.All(TaskDirection.Owed));
    }

    [Fact]
    public void A_digest_with_several_asks_makes_one_task_each_and_dedupes_on_replay()
    {
        var m = Fx.Msg(conversation: "teams-digest", kind: SourceKind.TeamsDigest);
        var result = Result(m,
            Fx.Ask(m, summary: "Review the rota", requester: "Jo Park"),
            Fx.Ask(m, summary: "Not an ask", isAsk: false),
            Fx.Ask(m, summary: "Share the minutes", requester: "Lee Chen"));

        var r = _svc.Ingest(m, result);
        Assert.Equal([IngestOutcome.Created, IngestOutcome.NotAnAsk, IngestOutcome.Created], r.Select(x => x.Outcome));
        var tasks = _store.All(TaskDirection.Owed);
        Assert.Equal(2, tasks.Count);
        Assert.All(tasks, t => Assert.Null(t.ConversationId));
        Assert.Equal([m.SourceId], tasks.Single(t => t.Summary == "Review the rota").SourceIds);
        Assert.Equal([TaskService.AskKey(m.SourceId, 2)], tasks.Single(t => t.Summary == "Share the minutes").SourceIds);

        var again = _svc.Ingest(m, result);
        Assert.Equal([IngestOutcome.AlreadySeen, IngestOutcome.NotAnAsk, IngestOutcome.AlreadySeen],
            again.Select(x => x.Outcome));
        Assert.Equal(2, _store.All(TaskDirection.Owed).Count);
    }

    [Theory]
    [InlineData(ExtractionStatus.RetryLater)]
    [InlineData(ExtractionStatus.Failed)]
    public void Only_completed_results_are_ingested(ExtractionStatus status)
    {
        var m = Fx.Msg();
        Assert.Throws<ArgumentException>(() => _svc.Ingest(m, new ExtractionResult(m.SourceId, status, [], "busy")));
    }

    [Fact]
    public void Result_with_mismatched_source_ids_throws()
    {
        var m = Fx.Msg();
        var other = Fx.Msg();
        Assert.Throws<ArgumentException>(() => _svc.Ingest(m, Result(other, Fx.Ask(other))));
        Assert.Throws<ArgumentException>(() => _svc.Ingest(m, Result(m, Fx.Ask(other))));
    }

    // ---- Owner-flagged mail ----

    private IngestResult Flagged(SourceMessage m) => Assert.Single(_svc.Ingest(m, Result(m, Fx.Ask(m)), ownerFlagged: true));

    [Fact]
    public void A_flag_on_a_late_message_in_a_not_mine_conversation_reopens_that_task()
    {
        var id = In(Fx.Msg(conversation: "c1")).Task!.Id;
        _svc.NotMine(id);
        var late = Fx.Msg(conversation: "c1", at: _clock.GetUtcNow().AddMinutes(-1));
        Assert.Equal(IngestOutcome.AttachedToClosed, In(Fx.Msg(conversation: "c1", at: late.ReceivedAt)).Outcome); // unflagged backlog: attaches

        _clock.Advance(TimeSpan.FromMinutes(2));
        var r = Flagged(late);

        Assert.Equal(IngestOutcome.Reopened, r.Outcome);
        var t = _store.Get(id)!;
        Assert.Equal((TaskState.Active, false, null), (t.State, t.NotMine, t.ClosedAt));
        Assert.Equal(_clock.GetUtcNow(), t.FlaggedAt);
        Assert.Contains(late.SourceId, t.SourceIds);
        Assert.Equal(IngestOutcome.Updated, In(Fx.Msg(conversation: "c1", at: _clock.GetUtcNow())).Outcome);
    }

    [Fact]
    public void A_flag_on_a_newer_message_in_a_not_mine_conversation_creates_a_task_for_that_message()
    {
        var first = Fx.Msg(conversation: "c2", subject: "Design doc");
        var id = Assert.Single(_svc.Ingest(first, Result(first, Fx.Ask(first, "Review the doc")))).Task!.Id;
        _svc.NotMine(id);
        var second = Fx.Msg(from: "Dana Okoye", conversation: "c2", at: _clock.GetUtcNow().AddMinutes(5), subject: "Workshop room");
        var friday = second.ReceivedAt.AddDays(2);

        var r = Assert.Single(_svc.Ingest(second,
            Result(second, Fx.Ask(second, "Book the room by Friday", due: friday, effort: Effort.Quick)), ownerFlagged: true));

        Assert.Equal(IngestOutcome.Created, r.Outcome);
        Assert.NotEqual(id, r.Task!.Id);
        var t = _store.Get(r.Task.Id)!;
        Assert.Equal(("Book the room by Friday", "Dana Okoye", friday, Effort.Quick, second.ReceivedAt),
            (t.Summary, t.Requester, t.DueAt, t.Effort, t.AskedAt));
        Assert.Equal([second.SourceId], t.SourceIds);
    }

    [Fact]
    public void A_flag_reopens_a_done_task_and_reads_flagged_again_until_the_owner_acts()
    {
        var m = Fx.Msg(conversation: "c1");
        var id = In(m).Task!.Id;
        _svc.Done(id);
        _clock.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(IngestOutcome.Reopened, Flagged(m).Outcome); // the same message, flagged later
        var top = _svc.Now().Top!;
        Assert.Equal((id, true, "Flagged again"), (top.Item.Id, top.Nudge, top.NudgeText));

        _clock.Advance(TimeSpan.FromMinutes(1));
        _svc.Keep(id);
        Assert.Null(_svc.Now().Top!.NudgeText);
        Assert.Equal(IngestOutcome.AlreadySeen, Flagged(m).Outcome); // open: nothing to reopen
    }

    [Fact]
    public void A_flag_on_a_late_message_reopens_the_closed_task_and_an_open_task_wins_over_not_mine()
    {
        var id = In(Fx.Msg(conversation: "c1")).Task!.Id;
        _svc.Drop(id);
        var late = Fx.Msg(conversation: "c1", at: _clock.GetUtcNow().AddMinutes(-10));
        Assert.Equal((IngestOutcome.Reopened, id), (Flagged(late).Outcome, Flagged(late).Task!.Id));

        var open = Fx.Msg(conversation: "c1", at: _clock.GetUtcNow().AddMinutes(1));
        Assert.Equal(IngestOutcome.Updated, Flagged(open).Outcome);
    }
}
