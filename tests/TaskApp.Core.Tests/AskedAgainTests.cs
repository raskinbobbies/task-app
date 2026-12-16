using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>"Asked again" in Core: backlog chasers, Keep, Start, reply, bumps with no ask, and triage order.</summary>
public class AskedAgainTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am.AddHours(1));
    private readonly TaskService _svc;

    public AskedAgainTests() =>
        _svc = new TaskService(_store, new CoreOptions { OfferDoneOnReply = true, OwnerAddresses = ["me@example.test"] }, _clock);

    public void Dispose() => _store.Dispose();

    private TaskItem Make(string conversation = "c1", DateTimeOffset? at = null)
    {
        var m = Fx.Msg(conversation: conversation, at: at ?? Fx.Wed10am);
        return _svc.Ingest(m, Fx.Ask(m)).Task!;
    }

    private SourceMessage Bump(string conversation = "c1", DateTimeOffset? at = null, string body = "Any update?",
        string? address = "sam@example.test", string from = "Sam Rivers") =>
        Fx.Msg(conversation: conversation, at: at ?? _clock.GetUtcNow()) with { Body = body, FromAddress = address, From = from };

    private TaskItem Get(TaskItem t) => _store.Get(t.Id)!;

    // ---- 1. Backlog chaser ----

    [Fact]
    public void A_new_mail_task_starts_touched_at_its_ask_so_it_has_not_been_acted_on()
    {
        var t = Get(Make(at: Fx.Wed10am));
        Assert.Equal(Fx.Wed10am, t.LastTouchedAt);
        Assert.False(t.OwnerHasActed);
        Assert.False(t.AskedAgain);
    }

    [Fact]
    public void A_future_dated_mail_never_puts_last_touched_in_the_future()
    {
        var t = Get(Make(at: _clock.GetUtcNow().AddDays(1)));
        Assert.Equal(_clock.GetUtcNow(), t.LastTouchedAt);
        Assert.False(t.OwnerHasActed);
    }

    [Fact]
    public void A_follow_up_that_came_before_Task_ran_is_a_chaser_on_the_backlog()
    {
        // Ask 10:00, follow-up 10:30, both read at 11:00.
        var id = Make(at: Fx.Wed10am).Id;
        var m = Fx.Msg(conversation: "c1", at: Fx.Wed10am.AddMinutes(30));
        _svc.Ingest(m, Fx.Ask(m));
        var t = _store.Get(id)!;
        Assert.Equal(m.ReceivedAt, t.ChasedAt);
        Assert.True(t.AskedAgain);
    }

    [Fact]
    public void An_untouched_old_ask_is_not_a_nudge_by_age()
    {
        _svc.Options = new CoreOptions { NudgeAfterDays = 3 };
        var t = Get(Make(at: Fx.Wed10am.AddDays(-10)));
        Assert.False(t.OwnerHasActed);
        Assert.Equal(Fx.Wed10am.AddDays(-10), t.LastTouchedAt);
        Assert.False(new Ranker(_svc.Options, _clock).IsNudge(t with { State = TaskState.Active }, _clock.GetUtcNow()));
    }

    // ---- 2. Keep / Start / reply ----

    [Fact]
    public void Keep_in_triage_preserves_asked_again()
    {
        var id = Make().Id;
        _clock.Advance(TimeSpan.FromHours(1));
        _svc.NoteChase(Bump());
        var kept = _svc.Keep(id);
        Assert.Equal(TaskState.Active, kept.State);
        Assert.True(_store.Get(id)!.AskedAgain);
        Assert.True(_svc.Now().Top!.Item.AskedAgain);
    }

    [Fact]
    public void Keep_in_triage_preserves_a_mail_after_done()
    {
        var first = Make();
        _svc.Done(first.Id);
        _clock.Advance(TimeSpan.FromHours(1));
        var m = Fx.Msg(conversation: "c1", at: _clock.GetUtcNow());
        var again = _svc.Ingest(m, Fx.Ask(m)).Task!;
        Assert.True(again.AskedAgain);
        Assert.True(_svc.Keep(again.Id).AskedAgain);
    }

    [Fact]
    public void Keep_of_an_unchased_task_is_still_an_owner_action()
    {
        var id = Make().Id;
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.True(_svc.Keep(id).OwnerHasActed);
    }

    [Fact]
    public void Start_clears_asked_again_after_a_kept_chase()
    {
        var id = Make().Id;
        _clock.Advance(TimeSpan.FromHours(1));
        _svc.NoteChase(Bump());
        _svc.Keep(id);
        _clock.Advance(TimeSpan.FromMinutes(5));
        var started = _svc.Touch(id);
        Assert.Equal(_clock.GetUtcNow(), started.LastTouchedAt);
        Assert.False(_store.Get(id)!.AskedAgain);
    }

    [Fact]
    public void Touch_does_nothing_to_a_closed_task()
    {
        var id = Make().Id;
        _svc.Done(id);
        _clock.Advance(TimeSpan.FromHours(1));
        var before = _store.Get(id)!.LastTouchedAt;
        Assert.Equal(before, _svc.Touch(id).LastTouchedAt);
    }

    [Fact]
    public void An_outlook_reply_after_the_chase_clears_asked_again()
    {
        var id = Make().Id;
        _clock.Advance(TimeSpan.FromHours(1));
        _svc.NoteChase(Bump());
        _svc.Keep(id);
        Assert.True(_store.Get(id)!.AskedAgain);
        _clock.Advance(TimeSpan.FromMinutes(10));
        var reply = new SourceMessage("sent-1", SourceKind.Sent, "", "me@example.test", [], [], "RE: Quarterly deck", "",
            _clock.GetUtcNow(), "c1");
        Assert.Equal(1, _svc.NoteOwnerReply(reply));
        Assert.False(_store.Get(id)!.AskedAgain);
    }

    [Fact]
    public void A_reply_before_the_chase_leaves_asked_again()
    {
        var id = Make().Id;
        _clock.Advance(TimeSpan.FromHours(1));
        _svc.NoteOwnerReply(new SourceMessage("sent-1", SourceKind.Sent, "", "me@example.test", [], [], "RE: Quarterly deck", "",
            _clock.GetUtcNow().AddMinutes(-30), "c1"));
        _svc.NoteChase(Bump());
        Assert.True(_store.Get(id)!.AskedAgain);
    }

    // ---- 3. Short bumps ----

    [Theory]
    [InlineData("Any update?")]
    [InlineData("Following up")]
    [InlineData("Gentle reminder")]
    [InlineData("Checking in")]
    [InlineData("Bumping this")]
    [InlineData("?")]
    public void A_short_bump_with_no_ask_chases_the_open_task_without_a_duplicate(string body)
    {
        var id = Make().Id;
        _clock.Advance(TimeSpan.FromHours(1));
        var m = Bump(body: body);
        var results = _svc.Ingest(m, new ExtractionResult(m.SourceId, ExtractionStatus.Completed, [], null));
        Assert.Equal(IngestOutcome.Updated, Assert.Single(results).Outcome);
        Assert.Single(_store.All(TaskDirection.Owed));
        var t = _store.Get(id)!;
        Assert.Equal(m.ReceivedAt, t.ChasedAt);
        Assert.True(t.AskedAgain);
    }

    [Fact]
    public void A_bump_the_model_calls_not_an_ask_still_chases()
    {
        var id = Make().Id;
        _clock.Advance(TimeSpan.FromHours(1));
        var m = Bump();
        Assert.Equal(IngestOutcome.Updated, _svc.Ingest(m, Fx.Ask(m, isAsk: false)).Outcome);
        Assert.True(_store.Get(id)!.AskedAgain);
    }

    [Fact]
    public void A_repeated_bump_is_idempotent()
    {
        Make();
        _clock.Advance(TimeSpan.FromHours(1));
        var m = Bump();
        Assert.NotNull(_svc.NoteChase(m));
        var events = _store.Events(_store.All(TaskDirection.Owed).Single().Id).Count;
        Assert.Null(_svc.NoteChase(m));
        Assert.Equal(events, _store.Events(_store.All(TaskDirection.Owed).Single().Id).Count);
    }

    [Fact]
    public void A_bump_wakes_a_snoozed_task()
    {
        var id = Make().Id;
        _svc.Keep(id);
        _svc.Snooze(id, Fx.Wed10am.AddDays(5));
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(TaskState.Active, _svc.NoteChase(Bump())!.State);
    }

    [Fact]
    public void A_bump_ignores_owner_automated_bulk_and_older_mail()
    {
        var id = Make().Id;
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Null(_svc.NoteChase(Bump(address: "me@example.test")));
        Assert.Null(_svc.NoteChase(Bump(address: "no-reply@example.test")));
        Assert.Null(_svc.NoteChase(Bump(body: "unsubscribe here. View in browser. List-Unsubscribe")));
        Assert.Null(_svc.NoteChase(Bump(at: Fx.Wed10am)));
        Assert.Null(_svc.NoteChase(Bump(conversation: "other")));
        Assert.Null(_svc.NoteChase(Bump() with { Kind = SourceKind.Sent }));
        Assert.Null(_store.Get(id)!.ChasedAt);
    }

    [Fact]
    public void A_bump_on_a_done_or_waiting_thread_does_nothing()
    {
        var id = Make().Id;
        _svc.Done(id);
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Null(_svc.NoteChase(Bump()));
        Assert.Null(_store.Get(id)!.ChasedAt);
    }

    // ---- Review fixes ----

    [Theory]
    [InlineData("Automatic reply: Quarterly deck", "I am away until Monday.")]
    [InlineData("Accepted: Quarterly deck review", "")]
    [InlineData("Undeliverable: Quarterly deck", "Your message could not be delivered.")]
    [InlineData("RE: Quarterly deck", "I am out of the office until 5 Jan with limited access to email.")]
    public void Auto_replies_calendar_responses_and_bounces_are_not_chases(string subject, string body)
    {
        var id = Make().Id;
        _svc.Keep(id);
        _svc.Snooze(id, Fx.Wed10am.AddDays(5));
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Null(_svc.NoteChase(Bump(body: body) with { Subject = subject }));
        var t = _store.Get(id)!;
        Assert.Null(t.ChasedAt);
        Assert.Equal(TaskState.Snoozed, t.State);
        Assert.False(t.AskedAgain);
    }

    [Fact]
    public void A_bump_older_than_the_owners_last_action_does_not_wake_or_clear_waiting()
    {
        var id = Make().Id;
        _clock.Advance(TimeSpan.FromHours(2));
        var bumpAt = _clock.GetUtcNow().AddMinutes(-30);
        _clock.Advance(TimeSpan.FromMinutes(10));
        _svc.Keep(id);
        _svc.SetProgress(id, TaskProgress.Waiting);
        _svc.Snooze(id, Fx.Wed10am.AddDays(5));
        Assert.Null(_svc.NoteChase(Bump(at: bumpAt)));
        var t = _store.Get(id)!;
        Assert.Equal(TaskState.Snoozed, t.State);
        Assert.Equal(TaskProgress.Waiting, t.Progress);
        Assert.Null(t.ChasedAt);
    }

    [Fact]
    public void An_outlook_reply_clears_asked_again_on_a_kept_mail_after_done()
    {
        var first = Make();
        _svc.Done(first.Id);
        _clock.Advance(TimeSpan.FromHours(1));
        var m = Fx.Msg(conversation: "c1", at: _clock.GetUtcNow());
        var again = _svc.Ingest(m, Fx.Ask(m)).Task!;
        _svc.Keep(again.Id);
        Assert.True(_store.Get(again.Id)!.AskedAgain);
        _clock.Advance(TimeSpan.FromMinutes(10));
        _svc.NoteOwnerReply(new SourceMessage("sent-2", SourceKind.Sent, "", "me@example.test", [], [], "RE: Quarterly deck", "",
            _clock.GetUtcNow(), "c1"));
        var t = _store.Get(again.Id)!;
        Assert.False(t.AskedAgain);
        Assert.Null(t.AskedAgainAt);
    }
    // ---- 4. Triage order ----

    [Fact]
    public void Triage_lists_chased_asks_first_newest_chase_first()
    {
        var plain = Make("c0", Fx.Wed10am.AddHours(-5));
        var a = Make("c1", Fx.Wed10am.AddHours(-3));
        var b = Make("c2", Fx.Wed10am.AddHours(-2));
        _clock.Advance(TimeSpan.FromHours(2));
        _svc.NoteChase(Bump("c1", _clock.GetUtcNow().AddMinutes(-30)));
        _svc.NoteChase(Bump("c2", _clock.GetUtcNow().AddMinutes(-10)));
        Assert.Equal([b.Id, a.Id, plain.Id], _svc.TriageQueue().Select(t => t.Id).ToArray());
    }
}
