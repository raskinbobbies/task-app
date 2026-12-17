using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>
/// Waiting on others, resurfacing and ranking (docs/SENT-ITEMS.md, F7 "Resurfacing" and "Ranking alongside the owner's
/// own tasks"): when a chase is due, "Still waiting", the manual-chase reset, the waiting score and its explanation, and
/// the one-slot cap in Now. Every rule has its off case.
/// </summary>
public class WaitingRulesTests : IDisposable
{
    private static readonly DateTimeOffset Wed = Fx.Wed10am; // Wed 10 Dec 2025, 10:00 UTC+0
    private const string Owner = "alex@example.test";
    private const string Sam = "Sam Rivers <sam@example.test>";

    private static readonly CoreOptions On = new() { OwnerName = "Alex Rivera", OwnerAddresses = [Owner], TrackWaiting = true };
    private static readonly CoreOptions Off = On with { TrackWaiting = false };

    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Wed);
    public void Dispose() => _store.Dispose();

    private TaskService Svc(CoreOptions? o = null) => new(_store, o ?? On, _clock);
    private Ranker Rk(CoreOptions? o = null, Func<Guid, Contact?>? contacts = null) => new(o ?? On, _clock, contacts);

    private TaskItem Waiting(DateTimeOffset? chase, int chases = 0, DateTimeOffset? asked = null, DateTimeOffset? due = null,
        TaskState state = TaskState.Active, DateTimeOffset? answered = null, string requester = "Sam Rivers") =>
        Fx.Task(requester: requester, asked: asked ?? Wed.AddDays(-3), due: due, state: state) with
        {
            Direction = TaskDirection.Waiting, SourceKind = SourceKind.Sent, ChaseAt = chase, Chases = chases, AnsweredAt = answered,
        };

    private TaskItem Saved(TaskItem t) { _store.Save(t); return t; }

    // ---- When a chase is due ----

    [Fact]
    public void A_chase_is_due_from_the_local_day_of_chase_at()
    {
        var r = Rk();
        Assert.False(r.ChaseDue(Waiting(Wed.AddHours(14)), Wed));               // tomorrow 00:00: not yet
        Assert.True(r.ChaseDue(Waiting(Wed.AddHours(6)), Wed));               // later today counts: the whole day
        Assert.True(r.ChaseDue(Waiting(Wed.AddDays(-2)), Wed));
        Assert.False(r.ChaseDue(Waiting(null), Wed));
    }

    [Fact]
    public void An_answered_snoozed_or_closed_task_has_no_chase_due_and_an_owed_task_never_does()
    {
        var r = Rk();
        var past = Wed.AddDays(-1);
        Assert.False(r.ChaseDue(Waiting(past, answered: Wed.AddHours(-2)), Wed));
        Assert.False(r.ChaseDue(Waiting(past, state: TaskState.Snoozed), Wed));
        Assert.False(r.ChaseDue(Waiting(past, state: TaskState.Done), Wed));
        Assert.False(r.ChaseDue(Fx.Task() with { ChaseAt = past }, Wed));
    }

    [Fact]
    public void After_three_unanswered_comebacks_it_stops_taking_a_now_slot()
    {
        var r = Rk();
        var past = Wed.AddDays(-1);
        Assert.True(r.TakesNowSlot(Waiting(past, chases: 2), Wed));
        Assert.False(r.TakesNowSlot(Waiting(past, chases: 3), Wed));
        Assert.True(r.ChaseDue(Waiting(past, chases: 3), Wed)); // still due: it just stays quietly in the list
    }

    // ---- Score and explanation ----

    [Fact]
    public void A_due_chase_scores_base_plus_days_past_plus_due_points()
    {
        var r = Rk();
        Assert.Equal(10, r.Score(Waiting(Wed)).Score);                              // due today: 10
        Assert.Equal(10 + 2 * 3, r.Score(Waiting(Wed.AddDays(-2))).Score);          // 2 days past: +6
        Assert.Equal(10 + 10 * 3, r.Score(Waiting(Wed.AddDays(-30))).Score);        // capped at 10 days
        var due = new DateTimeOffset(2025, 12, 12, 23, 59, 59, TimeSpan.Zero);      // due in 2 days: 25
        Assert.Equal(10 + 6 + 25, r.Score(Waiting(Wed.AddDays(-2), due: due)).Score);
    }

    [Fact]
    public void Contact_weight_effort_age_and_the_waiting_status_do_not_change_a_waiting_score()
    {
        var contact = new Contact { Id = Guid.NewGuid(), DisplayName = "Sam Rivers", Weight = 3, CreatedAt = Wed, UpdatedAt = Wed };
        var r = Rk(contacts: id => id == contact.Id ? contact : null);
        var t = Waiting(Wed.AddDays(-1), asked: Wed.AddDays(-9));
        var plain = r.Score(t).Score;
        Assert.Equal(13, plain);
        Assert.Equal(plain, r.Score(t with { ContactId = contact.Id }).Score);
        Assert.Equal(plain, r.Score(t with { Effort = Effort.Quick, Progress = TaskProgress.Waiting }, energyLow: true).Score);
    }

    [Fact]
    public void A_chase_not_yet_due_or_used_up_scores_zero_and_is_no_nudge()
    {
        var r = Rk();
        foreach (var t in new[] { Waiting(Wed.AddDays(2)), Waiting(Wed.AddDays(-1), chases: 3), Waiting(Wed.AddDays(-1), answered: Wed) })
        {
            var s = r.Score(t);
            Assert.Equal((0.0, false, null), (s.Score, s.Nudge, s.NudgeText));
        }
    }

    [Fact]
    public void The_explanation_and_nudge_line_read_as_the_doc_gives_them()
    {
        var r = Rk();
        var asked = Wed.AddDays(-4);
        var friday = new DateTimeOffset(2025, 12, 12, 23, 59, 59, TimeSpan.Zero);
        var s = r.Score(Waiting(Wed.AddDays(-1), asked: asked, due: friday));
        Assert.Equal("Waiting on Sam Rivers · asked 4 days ago · due Friday", s.Explanation);
        Assert.Equal("No reply from Sam Rivers · asked 4 days ago", s.NudgeText);
        Assert.True(s.Nudge);

        Assert.Equal("Waiting on Sam Rivers · asked today", r.Score(Waiting(Wed.AddDays(2), asked: Wed)).Explanation);
        Assert.Equal("Waiting on Sam Rivers · asked today · overdue 1 day",
            r.Score(Waiting(Wed.AddDays(2), asked: Wed, due: Wed.AddDays(-1))).Explanation);
        Assert.Equal("Waiting on Sam Rivers · asked 1 day ago · due 24 Dec",
            r.Score(Waiting(Wed.AddDays(2), asked: Wed.AddDays(-1), due: new DateTimeOffset(2025, 12, 24, 23, 59, 59, TimeSpan.Zero))).Explanation);
    }

    [Fact]
    public void Once_the_comebacks_are_used_up_the_explanation_says_how_long_it_has_been()
    {
        var s = Rk().Score(Waiting(Wed.AddDays(-1), chases: 3, asked: Wed.AddDays(-9)));
        Assert.Equal("Waiting on Sam Rivers · No reply in 9 days", s.Explanation);
        Assert.Null(s.NudgeText);
    }

    [Fact]
    public void A_group_task_names_its_people_and_a_nameless_one_says_someone()
    {
        var r = Rk();
        Assert.Equal("No reply from Sam, Jo · asked 3 days ago", r.Score(Waiting(Wed, requester: "To: Sam, Jo")).NudgeText);
        Assert.Equal("Waiting on someone · asked 3 days ago", r.Score(Waiting(Wed) with { Requester = null }).Explanation);
        Assert.Equal("No reply · asked 3 days ago", r.Score(Waiting(Wed) with { Requester = null }).NudgeText);
    }

    // ---- Still waiting ----

    [Fact]
    public void Still_waiting_moves_the_chase_two_working_days_on_and_counts_it()
    {
        var friday = new DateTimeOffset(2025, 12, 12, 10, 0, 0, TimeSpan.Zero);
        _clock.Set(friday);
        var t = Saved(Waiting(friday.AddDays(-1)));

        var after = Svc().StillWaiting(t.Id);

        Assert.Equal(new DateTimeOffset(2025, 12, 16, 10, 0, 0, TimeSpan.Zero), after.ChaseAt); // Fri + 2 working days = Tue
        Assert.Equal(1, after.Chases);
        Assert.Equal(friday, after.LastTouchedAt); // an owner action
        Assert.Equal(1, _store.Get(t.Id)!.Chases);
    }

    [Fact]
    public void Still_waiting_three_times_uses_up_the_comebacks_and_undo_puts_one_back()
    {
        var svc = Svc();
        var t = Saved(Waiting(Wed.AddDays(-1)));
        var copies = new List<TaskItem> { t };
        for (var i = 0; i < 3; i++) copies.Add(svc.StillWaiting(t.Id));
        Assert.Equal(3, _store.Get(t.Id)!.Chases);
        Assert.False(Rk().TakesNowSlot(_store.Get(t.Id)!, Wed.AddDays(30)));

        var restored = svc.Restore(copies[2]); // the copy taken before the third press
        Assert.Equal((2, copies[2].ChaseAt), (restored.Chases, restored.ChaseAt));
    }

    [Fact]
    public void Still_waiting_refuses_a_task_the_owner_owes_and_ignores_a_closed_one()
    {
        var owed = Saved(Fx.Task());
        Assert.Throws<InvalidOperationException>(() => Svc().StillWaiting(owed.Id));
        var done = Saved(Waiting(Wed.AddDays(-1), state: TaskState.Done));
        Assert.Equal(done.ChaseAt, Svc().StillWaiting(done.Id).ChaseAt);
        Assert.Equal(0, _store.Get(done.Id)!.Chases);
    }

    [Fact]
    public void Off_still_waiting_changes_nothing()
    {
        var t = Saved(Waiting(Wed.AddDays(-1)));
        var after = Svc(Off).StillWaiting(t.Id);
        Assert.Equal((t.ChaseAt, 0), (after.ChaseAt, after.Chases));
        Assert.Equal(t.LastTouchedAt, _store.Get(t.Id)!.LastTouchedAt);
    }

    // ---- Manual chase reset ----

    [Fact]
    public void A_later_sent_mail_to_the_same_person_starts_the_wait_over_with_the_comebacks_restored()
    {
        var svc = Svc();
        SourceMessage Mail(string id, DateTimeOffset at) =>
            new(id, SourceKind.Sent, "Alex Rivera", Owner, [Sam], [], "Quarterly deck", "Could you send the deck?", at, "c1");
        IngestResult Send(SourceMessage m) => svc.Ingest(m, new ExtractionResult(m.SourceId, ExtractionStatus.Completed,
            [new ExtractedAsk(m.SourceId, true, "Send the quarterly deck", null, null, Effort.Medium, 0.9, "Sam")])).Single();

        var task = Send(Mail("sent-1", Wed)).Task!;
        _clock.Set(Wed.AddDays(5)); // Mon 15 Dec
        svc.StillWaiting(task.Id);
        svc.StillWaiting(task.Id);
        Assert.Equal(2, _store.Get(task.Id)!.Chases);

        var chaser = Wed.AddDays(5).AddHours(1);
        var merged = Send(Mail("sent-2", chaser)).Task!;

        Assert.Equal(task.Id, merged.Id);
        Assert.Equal((0, chaser, TaskService.AddWorkingDays(chaser, 3, _clock.LocalTimeZone)), (merged.Chases, merged.AskedAt, merged.ChaseAt!.Value));
    }

    [Fact]
    public void A_mail_read_late_does_not_reset_the_comebacks()
    {
        var svc = Svc();
        var t = Saved(Waiting(Wed.AddDays(2), chases: 2, asked: Wed) with
        {
            ConversationId = "c1", RequesterAddress = "sam@example.test", SourceIds = ["sent-9#to-x"],
        });
        var older = new SourceMessage("sent-0", SourceKind.Sent, "Alex Rivera", Owner, [Sam], [], "Quarterly deck", "Deck please", Wed.AddDays(-1), "c1");
        svc.Ingest(older, new ExtractionResult(older.SourceId, ExtractionStatus.Completed,
            [new ExtractedAsk(older.SourceId, true, "Send the quarterly deck", null, null, Effort.Medium, 0.9, "Sam")]));
        Assert.Equal(2, _store.Get(t.Id)!.Chases);
    }

    // ---- The Waiting on list ----

    [Fact]
    public void The_waiting_list_is_by_chase_date_and_holds_only_active_waiting_tasks()
    {
        var later = Saved(Waiting(Wed.AddDays(3)));
        var sooner = Saved(Waiting(Wed.AddDays(-1)));
        var middle = Saved(Waiting(Wed.AddDays(1)));
        Saved(Waiting(Wed.AddDays(-5), state: TaskState.Done));
        Saved(Fx.Task());

        Assert.Equal([sooner.Id, middle.Id, later.Id], Svc().RankWaiting().Select(r => r.Item.Id));
        Assert.Equal([sooner.Id], Svc().WaitingDue().Select(r => r.Item.Id));
    }

    [Fact]
    public void The_waiting_list_wakes_a_snoozed_waiting_task_whose_time_has_come()
    {
        var t = Saved(Waiting(Wed.AddDays(-1), state: TaskState.Snoozed) with { SnoozedUntil = Wed.AddHours(-1) });
        Assert.Equal([t.Id], Svc().RankWaiting().Select(r => r.Item.Id));
    }

    [Fact]
    public void Off_there_is_no_waiting_list_and_no_due_chases()
    {
        Saved(Waiting(Wed.AddDays(-1)));
        Assert.Empty(Svc(Off).RankWaiting());
        Assert.Empty(Svc(Off).WaitingDue());
    }

    // ---- Now slots ----

    [Fact]
    public void A_due_waiting_task_takes_a_now_slot_by_its_score_and_never_enters_the_owed_ranking()
    {
        var calm = Saved(Fx.Task("Calm", asked: Wed));
        var urgent = Saved(Fx.Task("Urgent", asked: Wed, due: Wed.AddHours(1)));
        var chase = Saved(Waiting(Wed.AddDays(-4))); // 10 + 12 = 22: above "calm" (13), below "urgent"

        var now = Svc().Now();

        Assert.Equal(urgent.Id, now.Top!.Item.Id);
        Assert.Equal([chase.Id, calm.Id], now.Next.Select(r => r.Item.Id));
        Assert.DoesNotContain(Svc().RankActive(), r => r.Item.Id == chase.Id);
        Assert.DoesNotContain(Svc().EndOfDay(), r => r.Item.Id == chase.Id);
    }

    [Fact]
    public void At_most_one_waiting_task_is_in_the_now_card_and_the_next_two()
    {
        var a = Saved(Waiting(Wed.AddDays(-4)));
        var b = Saved(Waiting(Wed.AddDays(-8)));
        var mine = Saved(Fx.Task("Mine"));
        var mine2 = Saved(Fx.Task("Mine too", asked: Wed.AddDays(-1)));

        var now = Svc().Now();
        var shown = new[] { now.Top!, now.Next[0], now.Next[1] };

        Assert.Equal(1, shown.Count(r => r.Item.Direction == TaskDirection.Waiting));
        Assert.Equal(b.Id, shown.Single(r => r.Item.Direction == TaskDirection.Waiting).Item.Id); // the more overdue one
        Assert.DoesNotContain(shown, r => r.Item.Id == a.Id);
        Assert.Equal(2, shown.Count(r => r.Item.Direction == TaskDirection.Owed));
        _ = (mine, mine2);
    }

    [Fact]
    public void A_waiting_task_alone_is_the_now_card_and_a_used_up_one_never_is()
    {
        var t = Saved(Waiting(Wed.AddDays(-1)));
        Assert.Equal(t.Id, Svc().Now().Top!.Item.Id);

        _store.Save(t with { Chases = 3 });
        Assert.Null(Svc().Now().Top);
    }

    [Fact]
    public void Off_now_is_the_owners_ranking_and_a_due_waiting_task_does_not_show()
    {
        Saved(Waiting(Wed.AddDays(-4)));
        var mine = Saved(Fx.Task("Mine"));
        var svc = Svc(Off);

        var now = svc.Now();

        Assert.Equal(mine.Id, now.Top!.Item.Id);
        Assert.Empty(now.Next);
        Assert.Equal(svc.RankActive().Select(r => r.Item.Id), new[] { now.Top }.Concat(now.Next).Select(r => r!.Item.Id));
    }

    [Fact]
    public void On_with_nothing_waiting_now_is_unchanged()
    {
        var tasks = Enumerable.Range(0, 5).Select(i => Saved(Fx.Task($"T{i}", asked: Wed.AddDays(-i)))).ToList();
        var on = Svc().Now();
        var off = Svc(Off).Now();
        Assert.Equal(off.Top!.Item.Id, on.Top!.Item.Id);
        Assert.Equal(off.Next.Select(r => r.Item.Id), on.Next.Select(r => r.Item.Id));
        _ = tasks;
    }

    // ---- A reply, then the owner says "still waiting" ----

    [Fact]
    public void A_reply_the_owner_has_acted_on_no_longer_stops_the_chase_and_a_newer_reply_does()
    {
        var r = Rk();
        var past = Wed.AddDays(-1);
        var replied = Waiting(past, answered: Wed.AddHours(-3));
        Assert.True(Ranker.Answered(replied));
        Assert.False(r.ChaseDue(replied, Wed));

        var acted = replied with { LastTouchedAt = Wed.AddHours(-2) };            // Not yet, Still waiting, any action
        Assert.False(Ranker.Answered(acted));
        Assert.True(r.ChaseDue(acted, Wed));

        Assert.True(Ranker.Answered(acted with { AnsweredAt = Wed.AddHours(-1) })); // news again
    }

    [Fact]
    public void Answered_then_still_waiting_comes_back_due_again()
    {
        var friday = new DateTimeOffset(2025, 12, 12, 10, 0, 0, TimeSpan.Zero);
        _clock.Set(friday);
        var svc = Svc();
        var t = Saved(Waiting(friday.AddDays(-1), answered: friday.AddHours(-2))); // "I'll look next week"
        Assert.Empty(svc.WaitingDue());

        svc.StillWaiting(t.Id);
        Assert.Empty(svc.WaitingDue());               // not before the next chase
        _clock.Set(friday.AddDays(4));                // Tue 16 Dec
        Assert.Equal([t.Id], svc.WaitingDue().Select(r => r.Item.Id));
        Assert.Equal(t.Id, svc.Now().Top!.Item.Id);
    }

    [Fact]
    public void Answered_then_not_yet_brings_the_chase_back()
    {
        var svc = Svc();
        var t = Saved(Waiting(Wed.AddDays(-1), answered: Wed.AddHours(-2)));
        Assert.Empty(svc.WaitingDue());
        _clock.Advance(TimeSpan.FromHours(1));
        svc.NotYet(t.Id);
        Assert.Equal([t.Id], svc.WaitingDue().Select(r => r.Item.Id));
    }

    // ---- Comebacks advance by themselves ----

    [Fact]
    public void A_due_chase_that_was_shown_and_left_alone_counts_a_comeback_the_next_day()
    {
        var svc = Svc();
        var t = Saved(Waiting(Wed));
        Assert.Equal(t.Id, svc.Now().Top!.Item.Id);
        svc.MarkSurfaced(t.Id);

        _clock.Advance(TimeSpan.FromHours(5)); // still Wednesday
        Assert.Equal(0, svc.RankWaiting().Single().Item.Chases);

        _clock.Set(Wed.AddDays(1));            // Thursday
        var after = svc.RankWaiting().Single().Item;
        Assert.Equal((1, TaskService.AddWorkingDays(Wed.AddDays(1), 2, _clock.LocalTimeZone)), (after.Chases, after.ChaseAt!.Value));
        Assert.Equal(t.LastTouchedAt, after.LastTouchedAt); // a sweep, not an owner action
        Assert.Null(svc.Now().Top);                          // quiet until its next chase
    }

    [Fact]
    public void Undo_of_an_owner_action_keeps_a_comeback_swept_after_it()
    {
        var svc = Svc();
        var t = Saved(Waiting(Wed, answered: Wed.AddHours(-2)));
        _clock.Advance(TimeSpan.FromHours(1));
        var copy = _store.Get(t.Id)!;   // the copy the UI takes before "Not yet"
        svc.NotYet(t.Id);
        svc.MarkSurfaced(svc.Now().Top!.Item.Id);

        _clock.Set(Wed.AddDays(1));     // Thursday: one comeback, a sweep after the action
        var swept = svc.RankWaiting().Single().Item;
        Assert.Equal(1, swept.Chases);

        var restored = svc.Restore(copy);
        Assert.Equal((1, swept.ChaseAt), (restored.Chases, restored.ChaseAt)); // the comeback stays
        Assert.Equal(copy.LastTouchedAt, restored.LastTouchedAt);              // the action is undone
    }

    [Fact]
    public void Undo_still_puts_back_a_comeback_swept_before_the_copy()
    {
        var svc = Svc();
        var t = Saved(Waiting(Wed));
        svc.MarkSurfaced(svc.Now().Top!.Item.Id);
        _clock.Set(Wed.AddDays(1));
        svc.RankWaiting();              // the comeback is in the copy
        var copy = _store.Get(t.Id)!;
        _clock.Advance(TimeSpan.FromMinutes(5));
        svc.StillWaiting(t.Id);

        var restored = svc.Restore(copy);
        Assert.Equal((1, copy.ChaseAt), (restored.Chases, restored.ChaseAt));
    }

    [Fact]
    public void A_chase_nobody_saw_does_not_count_a_comeback()
    {
        var svc = Svc();
        var t = Saved(Waiting(Wed));
        _clock.Set(Wed.AddDays(3));
        Assert.Equal((0, Wed), (svc.RankWaiting().Single().Item.Chases, svc.Get(t.Id)!.ChaseAt!.Value));
    }

    [Fact]
    public void After_three_comebacks_nobody_acted_on_it_stays_quietly_in_the_list()
    {
        var svc = Svc();
        var t = Saved(Waiting(Wed));
        for (var i = 0; i < 3; i++)
        {
            svc.MarkSurfaced(svc.Now().Top!.Item.Id);   // shown on the day it is due
            _clock.Advance(TimeSpan.FromDays(1));
            svc.RankWaiting();                          // a day later: one comeback, the next chase 2 working days on
            Assert.Equal(i + 1, _store.Get(t.Id)!.Chases);
            _clock.Set(_store.Get(t.Id)!.ChaseAt!.Value); // and the next chase comes
        }

        var end = svc.RankWaiting().Single();
        Assert.Equal(3, end.Item.Chases);
        Assert.False(end.Nudge);
        Assert.Null(svc.Now().Top);
        Assert.StartsWith("Waiting on Sam Rivers · No reply in", end.Explanation);
        _clock.Advance(TimeSpan.FromDays(30));
        Assert.Equal(3, svc.RankWaiting().Single().Item.Chases); // it stays at three
    }

    [Fact]
    public void Off_a_shown_chase_never_advances()
    {
        var t = Saved(Waiting(Wed) with { LastSurfacedAt = Wed });
        _clock.Set(Wed.AddDays(2));
        Svc(Off).RankWaiting();
        Svc(Off).Now();
        Assert.Equal((0, Wed), (_store.Get(t.Id)!.Chases, _store.Get(t.Id)!.ChaseAt!.Value));
    }

    // ---- History, and a clock that is not UTC ----

    [Fact]
    public void Still_waiting_and_the_manual_chase_reset_write_chase_events_with_their_cause()
    {
        var svc = Svc();
        var m = new SourceMessage("sent-1", SourceKind.Sent, "Alex Rivera", Owner, [Sam], [], "Quarterly deck", "Deck please", Wed, "c1");
        IngestResult Send(SourceMessage x) => svc.Ingest(x, new ExtractionResult(x.SourceId, ExtractionStatus.Completed,
            [new ExtractedAsk(x.SourceId, true, "Send the quarterly deck", null, null, Effort.Medium, 0.9, "Sam")])).Single();
        var task = Send(m).Task!;

        _clock.Set(Wed.AddDays(5));
        svc.StillWaiting(task.Id);
        Assert.Contains(svc.History(task.Id), e => e.Kind == TaskEventKind.Chase && e.Cause == TaskEventCause.Owner);
        Assert.Contains(svc.History(task.Id), e => e.Kind == TaskEventKind.Chases && e.Cause == TaskEventCause.Owner && e.New == "1");

        Send(new SourceMessage("sent-2", SourceKind.Sent, "Alex Rivera", Owner, [Sam], [], "Quarterly deck", "Any news?",
            Wed.AddDays(5).AddHours(1), "c1"));
        var reset = svc.History(task.Id).Where(e => e.Kind == TaskEventKind.Chases && e.Cause == TaskEventCause.Mail).ToList();
        Assert.Equal("0", Assert.Single(reset).New);
        Assert.Contains(svc.History(task.Id), e => e.Kind == TaskEventKind.Chase && e.Cause == TaskEventCause.Mail);
    }

    [Fact]
    public void Due_by_the_local_day_when_the_clock_is_not_utc()
    {
        var local = new FakeClock(new DateTimeOffset(2025, 12, 10, 8, 0, 0, TimeSpan.Zero), TimeSpan.FromHours(1)); // 09:00 local
        var r = new Ranker(On, local);
        // 23:30 UTC the day before is 00:30 local today: due. 23:30 UTC today is 00:30 local tomorrow: not yet.
        Assert.True(r.ChaseDue(Waiting(new DateTimeOffset(2025, 12, 9, 23, 30, 0, TimeSpan.Zero)), local.GetUtcNow()));
        Assert.False(r.ChaseDue(Waiting(new DateTimeOffset(2025, 12, 10, 23, 30, 0, TimeSpan.Zero)), local.GetUtcNow()));
        Assert.Equal(10, r.Score(Waiting(new DateTimeOffset(2025, 12, 9, 23, 30, 0, TimeSpan.Zero))).Score); // 0 days past locally, not 1
    }

    [Fact]
    public void A_due_waiting_task_in_the_next_two_rows_counts_as_shown_and_comes_back_once()
    {
        var svc = Svc();
        Saved(Fx.Task("Urgent A", asked: Wed, due: Wed.AddHours(1)));
        Saved(Fx.Task("Urgent B", asked: Wed, due: Wed.AddHours(2)));
        var chase = Saved(Waiting(Wed.AddDays(-5))); // 10 + 15 = 25: third in the slots, never the top card

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(chase.Id, svc.Now().Next.Last().Item.Id);   // several calls on the same day
            Assert.Equal(0, _store.Get(chase.Id)!.Chases);
        }
        Assert.Equal(Wed, _store.Get(chase.Id)!.LastSurfacedAt);

        _clock.Set(Wed.AddDays(1)); // Thursday: the same three calls give one comeback, not three
        for (var i = 0; i < 3; i++) svc.Now();

        var after = _store.Get(chase.Id)!;
        Assert.Equal((1, TaskService.AddWorkingDays(Wed.AddDays(1), 2, _clock.LocalTimeZone)), (after.Chases, after.ChaseAt!.Value));
        Assert.DoesNotContain(svc.Now().Next, r => r.Item.Id == chase.Id); // quiet until its next chase
    }

    [Fact]
    public void A_waiting_task_that_misses_the_slots_is_not_counted_as_shown()
    {
        var svc = Svc();
        for (var i = 0; i < 3; i++) Saved(Fx.Task($"Urgent {i}", asked: Wed, due: Wed.AddHours(i + 1)));
        var chase = Saved(Waiting(Wed.AddDays(-1))); // 13: below all three
        svc.Now();
        Assert.Null(_store.Get(chase.Id)!.LastSurfacedAt);
    }

    // ---- One contact's waiting tasks and the search (S9b) ----

    [Fact]
    public void One_contacts_waiting_tasks_come_in_the_lists_order_and_search_finds_the_open_ones_by_the_same_words()
    {
        var contacts = new ContactStore(_store);
        Guid Person(string name)
        {
            var c = new Contact { Id = Guid.NewGuid(), DisplayName = name, CreatedAt = Wed, UpdatedAt = Wed };
            contacts.Add(c);
            return c.Id;
        }
        var (sam, jo) = (Person("Sam Rivers"), Person("Jo Park"));
        var later = Saved(Waiting(Wed.AddDays(2)) with { Summary = "Budget sign-off", ContactId = sam });
        var sooner = Saved(Waiting(Wed.AddDays(-1)) with { Summary = "Budget numbers", ContactId = sam });
        Saved(Waiting(Wed.AddDays(-1)) with { Summary = "Budget for Jo", ContactId = jo });
        var snoozed = Saved(Waiting(null, state: TaskState.Snoozed) with { Summary = "Budget later", ContactId = sam, SnoozedUntil = Wed.AddDays(5) });
        Saved(Waiting(Wed.AddDays(-1), state: TaskState.Done) with { Summary = "Budget done", ContactId = sam, ClosedAt = Wed });
        var svc = Svc();

        Assert.Equal([sooner.Id, later.Id], svc.RankWaiting(sam).Select(r => r.Item.Id));
        Assert.Equal([sooner.Id, later.Id, snoozed.Id], svc.SearchWaiting("budget", sam).Select(h => h.Item.Id));
        Assert.Equal([snoozed.Id], svc.SearchWaiting("later", sam).Select(h => h.Item.Id));
        Assert.Equal(4, svc.SearchWaiting(null).Count); // blank text matches every open waiting task
        Assert.Empty(Svc(Off).RankWaiting(sam));
        Assert.Empty(Svc(Off).SearchWaiting("budget", sam));
    }

    [Fact]
    public void NoteIncoming_falls_back_to_contact_name_when_address_unmatched_and_records_source_on_answered_event()
    {
        var contacts = new ContactStore(_store);
        var sam = new Contact { Id = Guid.NewGuid(), DisplayName = "Sam Rivers", CreatedAt = Wed, UpdatedAt = Wed };
        contacts.Add(sam);
        contacts.AddKey(new ContactKey(sam.Id, ContactKeyKind.Name, "Sam Rivers", ContactKeyOrigin.Auto, Wed));

        var waiting = Saved(Waiting(Wed.AddDays(2)) with
        {
            ConversationId = "conv-name-fallback",
            AskedAt = Wed.AddHours(-2),
            Requester = "Sam Rivers",
            RequesterAddress = "sam.old@example.test",
            ContactId = sam.Id,
        });

        var replyTime = Wed.AddHours(-1);
        var incoming = new SourceMessage("reply-42", SourceKind.Email, "Sam Rivers", "sam.new@example.test",
            ["owner@example.test"], [], "Re: Budget", "Here are the numbers.", replyTime, "conv-name-fallback");

        var svc = Svc();
        Assert.Equal(1, svc.NoteIncoming(incoming));

        var updated = _store.Get(waiting.Id)!;
        Assert.Equal(replyTime, updated.AnsweredAt);
        Assert.Equal("reply-42", updated.AnsweredId);

        var answeredEvent = Assert.Single(_store.Events(waiting.Id), e => e.Kind == TaskEventKind.Answered);
        Assert.Equal((TaskEventCause.Mail, "reply-42", (DateTimeOffset?)replyTime),
            (answeredEvent.Cause, answeredEvent.SourceId, answeredEvent.SourceAt));
    }
}
