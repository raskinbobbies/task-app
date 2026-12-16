using System.Text.RegularExpressions;
using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>
/// Close on reply (docs/SENT-ITEMS.md, "F6: close on reply"): replies are kept and matched to open tasks on read and
/// on ingest (rules 1 to 5), a test for each row of "False-match cases", the offer rule, and the audit of what sets
/// <see cref="TaskItem.LastTouchedAt"/>.
/// </summary>
public class CloseOnReplyTests : IDisposable
{
    private static readonly DateTimeOffset T10 = Fx.Wed10am;

    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am); // 10:00: tasks are made as their ask arrives
    private readonly TaskService _svc;

    public CloseOnReplyTests() => _svc = new TaskService(_store, new CoreOptions { OfferDoneOnReply = true }, _clock);
    public void Dispose() => _store.Dispose();

    private static SourceMessage Sent(string id, string? conversation, DateTimeOffset at, string subject = "RE: Quarterly deck",
        string? fromAddress = null, string[]? to = null) =>
        new(id, SourceKind.Sent, "", fromAddress, to ?? [], [], subject, "", at, conversation);

    private TaskItem Ask(string conversation = "c1", DateTimeOffset? at = null, string subject = "Quarterly deck",
        SourceKind kind = SourceKind.Email, string? summary = null)
    {
        var m = Fx.Msg(conversation: conversation, at: at ?? T10, subject: subject, kind: kind);
        return _svc.Ingest(m, Fx.Ask(m, summary: summary ?? "Send the quarterly deck")).Task!;
    }

    private TaskItem Get(TaskItem t) => _store.Get(t.Id)!;

    /// <summary>Records are equal field by field, but a list is compared by reference: compare the ids on their own.</summary>
    private static void AssertSame(TaskItem expected, TaskItem actual)
    {
        Assert.Equal(expected.SourceIds, actual.SourceIds);
        Assert.Equal(expected with { SourceIds = [] }, actual with { SourceIds = [] });
    }

    private int Reply(string id, DateTimeOffset at, string conversation = "c1", string subject = "RE: Quarterly deck") =>
        _svc.NoteOwnerReply(Sent(id, conversation, at, subject));

    // ---- Matching on read ----

    [Fact]
    public void A_reply_on_the_thread_sets_replied_at_and_reply_id_appends_a_replied_event_and_changes_nothing_else()
    {
        var created = Ask();
        _clock.Advance(TimeSpan.FromMinutes(1));
        var task = _svc.Keep(created.Id);
        var events = _svc.History(task.Id).Count;
        var before = Get(task);

        Assert.Equal(1, Reply("sent-1", T10.AddMinutes(30)));

        var after = Get(task);
        Assert.Equal((T10.AddMinutes(30), "sent-1"), (after.RepliedAt, after.ReplyId));
        AssertSame(before with { RepliedAt = after.RepliedAt, ReplyId = after.ReplyId }, after); // state, snooze, touch, chaser: as they were
        var history = _svc.History(task.Id);
        Assert.Equal(events + 1, history.Count);
        Assert.Equal((TaskEventKind.Replied, TaskEventCause.Mail, "sent-1", (DateTimeOffset?)T10.AddMinutes(30)),
            (history[0].Kind, history[0].Cause, history[0].SourceId, history[0].SourceAt));
    }

    [Fact]
    public void Repeat_sweeps_do_not_duplicate_the_replied_timeline_event()
    {
        var task = Ask();
        var sent = Sent("sent-dup", "c1", T10.AddMinutes(30), to: ["Sam Rivers <sam@example.test>"]);

        Assert.Equal(1, _svc.NoteOwnerReply(sent));
        Assert.Equal(0, _svc.NoteOwnerReply(sent));

        // Even if the task is reopened/rematched later via WithReplies, the same SourceId is never appended twice.
        var followUp = Fx.Msg(conversation: "c1", at: T10.AddMinutes(35));
        _svc.Ingest(followUp, Fx.Ask(followUp));

        var replied = Assert.Single(_svc.History(task.Id), e => e.Kind == TaskEventKind.Replied);
        Assert.Equal((TaskEventCause.Mail, "sent-dup", (DateTimeOffset?)T10.AddMinutes(30), "Sam Rivers"),
            (replied.Cause, replied.SourceId, replied.SourceAt, replied.Text));
    }

    [Fact]
    public void Multiple_replies_on_the_same_thread_each_record_their_own_replied_event()
    {
        var task = Ask();

        Assert.Equal(1, Reply("sent-1", T10.AddMinutes(20)));
        Assert.Equal(1, Reply("sent-2", T10.AddMinutes(40)));
        Assert.Equal(1, Reply("sent-3", T10.AddMinutes(60)));

        var replied = _svc.History(task.Id).Where(e => e.Kind == TaskEventKind.Replied).ToList();
        Assert.Equal(["sent-3", "sent-2", "sent-1"], replied.Select(e => e.SourceId));
        Assert.Equal([T10.AddMinutes(60), T10.AddMinutes(40), T10.AddMinutes(20)], replied.Select(e => e.SourceAt));
        Assert.All(replied, e => Assert.Equal(TaskEventCause.Mail, e.Cause));
    }

    [Fact]
    public void A_snoozed_task_takes_the_reply_and_stays_snoozed()
    {
        var created = Ask();
        _clock.Advance(TimeSpan.FromMinutes(1));
        var task = _svc.Snooze(created.Id, T10.AddDays(2));

        Reply("sent-1", T10.AddMinutes(30));

        var after = Get(task);
        Assert.Equal((TaskState.Snoozed, T10.AddDays(2), "sent-1"), (after.State, after.SnoozedUntil, after.ReplyId));
    }

    [Theory]
    [InlineData(TaskState.Done)]
    [InlineData(TaskState.Dropped)]
    public void A_closed_task_takes_no_reply(TaskState closed)
    {
        var task = Ask();
        _ = closed == TaskState.Done ? _svc.Done(task.Id) : _svc.Drop(task.Id);

        Assert.Equal(0, Reply("sent-1", T10.AddHours(2)));

        Assert.Null(Get(task).RepliedAt);
    }

    [Fact]
    public void Rule_2_a_reply_sent_before_the_ask_arrived_doesnt_match_and_one_at_the_same_second_does()
    {
        var task = Ask(at: T10);

        Assert.Equal(0, Reply("sent-early", T10.AddSeconds(-1)));
        Assert.Null(Get(task).RepliedAt);
        Assert.Equal(1, Reply("sent-same", T10));
        Assert.Equal("sent-same", Get(task).ReplyId);
    }

    [Fact]
    public void A_newer_reply_replaces_the_older_and_an_older_one_read_later_changes_nothing()
    {
        var task = Ask();
        Reply("sent-2", T10.AddMinutes(40));
        Assert.Equal(0, Reply("sent-1", T10.AddMinutes(20))); // read late (a sweep): the newer reply stands

        Assert.Equal((T10.AddMinutes(40), "sent-2"), (Get(task).RepliedAt, Get(task).ReplyId));

        Assert.Equal(1, Reply("sent-3", T10.AddMinutes(50)));
        Assert.Equal((T10.AddMinutes(50), "sent-3"), (Get(task).RepliedAt, Get(task).ReplyId));
    }

    [Fact]
    public void Reading_the_same_item_again_changes_nothing_and_doesnt_bring_back_a_dismissed_offer()
    {
        var task = Ask();
        Reply("sent-1", T10.AddMinutes(30));
        Assert.True(_svc.ReplyOffered(Get(task)));

        _clock.Advance(TimeSpan.FromHours(1)); // 11:00
        _svc.AddComment(task.Id, "Not yet"); // an owner action, as "Not yet" will be
        Assert.False(_svc.ReplyOffered(Get(task)));
        var saved = Get(task);

        Assert.Equal(0, Reply("sent-1", T10.AddMinutes(30))); // the poll's overlap hands it over again

        AssertSame(saved, Get(task));
        Assert.False(_svc.ReplyOffered(Get(task)));
    }

    [Fact]
    public void Replies_are_kept_once_by_entry_id_and_rows_older_than_thirty_days_are_deleted()
    {
        Ask();
        Reply("sent-1", T10.AddMinutes(30));
        Reply("sent-1", T10.AddMinutes(30));
        Assert.Single(_store.OwnerRepliesIn("c1"));

        _clock.Advance(TimeSpan.FromDays(31));
        Assert.Equal(0, Reply("sent-old", T10.AddHours(20))); // more than 30 days old by now: not kept
        Reply("sent-new", _clock.GetUtcNow().AddMinutes(-5), "c2");

        Assert.Empty(_store.OwnerRepliesIn("c1")); // the first one expired with the next read
        Assert.Single(_store.OwnerRepliesIn("c2"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_sent_mail_without_a_thread_is_not_kept(string? conversation)
    {
        Ask();
        Assert.Equal(0, _svc.NoteOwnerReply(Sent("sent-1", conversation, T10.AddMinutes(5))));
        Assert.Empty(_store.OwnerRepliesIn("c1"));
    }

    [Fact]
    public void Only_sent_mail_counts_as_a_reply()
    {
        var task = Ask();
        var incoming = Sent("not-sent", "c1", T10.AddMinutes(5)) with { Kind = SourceKind.Email };

        Assert.Equal(0, _svc.NoteOwnerReply(incoming));

        Assert.Null(Get(task).RepliedAt);
    }

    // ---- The false-match table, one test per row ----

    [Fact]
    public void Row_will_do_next_week__the_offer_shows_and_Not_yet_clears_it()
    {
        var task = Ask();
        Reply("sent-1", T10.AddMinutes(30), subject: "RE: Quarterly deck"); // "Will do next week" reads the same: no text is read

        Assert.True(_svc.ReplyOffered(Get(task)));

        _clock.Advance(TimeSpan.FromHours(1));
        _svc.AddComment(task.Id, "Not yet");
        Assert.False(_svc.ReplyOffered(Get(task)));
    }

    [Fact]
    public void Row_reply_answers_a_different_ask_on_the_same_thread__the_offer_is_on_the_one_task()
    {
        var first = Ask(at: T10, summary: "Send the quarterly deck");
        var second = Fx.Msg(conversation: "c1", at: T10.AddMinutes(10));
        var merged = _svc.Ingest(second, Fx.Ask(second, summary: "Also book the room")).Task!;
        Assert.Equal(first.Id, merged.Id); // asks on a thread merge into one task

        Reply("sent-1", T10.AddMinutes(30));

        var task = Get(first);
        Assert.Single(_store.All(TaskDirection.Owed));
        Assert.True(_svc.ReplyOffered(task));
    }

    [Fact]
    public void Row_someone_else_replies_to_all__it_is_a_chaser_not_a_reply()
    {
        var task = Ask();
        var theirs = Fx.Msg(conversation: "c1", at: T10.AddMinutes(20), from: "Priya Nair", subject: "RE: Quarterly deck");

        _svc.Ingest(theirs, Fx.Ask(theirs));

        var after = Get(task);
        Assert.Null(after.RepliedAt);
        Assert.Equal(T10.AddMinutes(20), after.ChasedAt);
        Assert.False(after.ReplyOffered);
    }

    [Fact]
    public void Row_owner_replies_then_the_requester_chases__asked_again_replaces_the_offer()
    {
        var task = Ask();
        Reply("sent-1", T10.AddMinutes(30));
        Assert.True(Get(task).ReplyOffered);

        var chaser = Fx.Msg(conversation: "c1", at: T10.AddMinutes(45));
        _svc.Ingest(chaser, Fx.Ask(chaser));

        var after = Get(task);
        Assert.Equal(T10.AddMinutes(45), after.ChasedAt);
        Assert.False(after.ReplyOffered);

        Reply("sent-2", T10.AddMinutes(50)); // the owner answers the chaser: the offer is back
        Assert.True(Get(task).ReplyOffered);
    }

    [Fact]
    public void Row_owner_replied_before_Task_made_the_task__it_is_matched_when_the_task_is_created()
    {
        Assert.Equal(0, Reply("sent-1", T10.AddMinutes(30))); // the model backlog still holds the ask: no task yet
        Assert.Single(_store.OwnerRepliesIn("c1"));

        var task = Ask(at: T10); // created at 11:00, after the reply

        Assert.Equal((T10.AddMinutes(30), "sent-1"), (task.RepliedAt, task.ReplyId));
        Assert.True(task.ReplyOffered); // a task nobody has acted on counts as untouched, whenever the reply was sent
        Assert.True(_svc.ReplyOffered(Get(task)));
    }

    [Theory]
    [InlineData("FW: Quarterly deck")]
    [InlineData("Fwd: Quarterly deck")]
    [InlineData("  fw : Quarterly deck")]
    [InlineData("WG: Quarterly deck")]
    [InlineData("TR : Quarterly deck")]
    [InlineData("RV: Quarterly deck")]
    [InlineData("ENC: Quarterly deck")]
    public void Row_owner_forwards_the_mail__a_forward_prefix_is_no_reply(string subject)
    {
        var task = Ask();

        Assert.Equal(0, Reply("sent-1", T10.AddMinutes(30), subject: subject));

        Assert.Null(Get(task).RepliedAt);
        Assert.Empty(_store.OwnerRepliesIn("c1")); // not kept, so a task made later doesn't pick it up either
    }

    [Theory]
    [InlineData("RE: FW: Quarterly deck")] // a reply to a forward is a reply
    [InlineData("Fwdnote: Quarterly deck")]
    [InlineData("Forward planning")]
    public void A_reply_whose_first_word_isnt_a_forward_prefix_matches(string subject)
    {
        var task = Ask();

        Assert.Equal(1, Reply("sent-1", T10.AddMinutes(30), subject: subject));

        Assert.NotNull(Get(task).RepliedAt);
    }

    [Fact]
    public void Row_owner_edits_the_subject__it_matches_by_thread_so_only_a_surviving_conversation_id_counts()
    {
        var task = Ask();

        Assert.Equal(1, Reply("sent-edited", T10.AddMinutes(30), "c1", "RE: Something else entirely"));
        Assert.Equal("sent-edited", Get(task).ReplyId);

        Assert.Equal(0, Reply("sent-new-thread", T10.AddMinutes(40), "c-other", "RE: Quarterly deck")); // Outlook started a thread: a miss, never a wrong close
        Assert.Equal("sent-edited", Get(task).ReplyId);
    }

    [Fact]
    public void Row_delegate_replied_for_the_owner__a_sender_that_isnt_the_owner_gives_no_offer_and_no_read_sender_skips_the_rule()
    {
        _svc.Options = new CoreOptions { OfferDoneOnReply = true, OwnerAddresses = ["me@example.test"] };
        var task = Ask();

        // Guarded fields read, sender is someone else.
        Assert.Equal(0, _svc.NoteOwnerReply(Sent("sent-delegate", "c1", T10.AddMinutes(30), fromAddress: "assistant@example.test")));
        Assert.Null(Get(task).RepliedAt);

        // The owner's own address, in any case.
        Assert.Equal(1, _svc.NoteOwnerReply(Sent("sent-owner", "c1", T10.AddMinutes(31), fromAddress: "ME@Example.test")));
        Assert.Equal("sent-owner", Get(task).ReplyId);

        // Nothing guarded read (the unguarded read gives no sender): the rule is skipped, never failed.
        Assert.Equal(1, _svc.NoteOwnerReply(Sent("sent-unknown", "c1", T10.AddMinutes(32))));
        Assert.Equal("sent-unknown", Get(task).ReplyId);
    }

    [Fact]
    public void Row_owner_wrote_for_a_manager__the_source_puts_the_manager_in_from_so_no_offer()
    {
        _svc.Options = new CoreOptions { OfferDoneOnReply = true, OwnerAddresses = ["me@example.test"] };
        var task = Ask();
        Assert.Equal(0, _svc.NoteOwnerReply(Sent("sent-for-boss", "c1", T10.AddMinutes(30), fromAddress: "boss@example.test")));
        Assert.Null(Get(task).RepliedAt);
    }

    [Fact]
    public void Recipients_read_are_kept_as_names_so_the_line_can_say_who()
    {
        var task = Ask();
        Assert.Equal(1, _svc.NoteOwnerReply(Sent("sent-to", "c1", T10.AddMinutes(30), fromAddress: "me@example.test",
            to: ["Sam Rivers <sam@example.test>", "pat@example.test", " <lee@example.test>", "\"Kim, Jo\" <kim@example.test>"])));
        Assert.Equal("Sam Rivers; pat@example.test; lee@example.test; Kim, Jo", _svc.ReplyRecipients(Get(task)));
    }

    [Theory]
    [InlineData("Sam Rivers <sam@example.test>", "Sam Rivers")]
    [InlineData("Sam Rivers", "Sam Rivers")]
    [InlineData("sam@example.test", "sam@example.test")]
    [InlineData("<sam@example.test>", "sam@example.test")]
    [InlineData("'Sam Rivers' <sam@example.test>", "Sam Rivers")]
    public void Recipient_name_drops_the_address(string recipient, string name) =>
        Assert.Equal(name, ReplyRules.RecipientName(recipient));

    [Fact]
    public void With_no_owner_addresses_configured_a_sender_isnt_checked()
    {
        var task = Ask();

        Assert.Equal(1, _svc.NoteOwnerReply(Sent("sent-1", "c1", T10.AddMinutes(30), fromAddress: "anyone@example.test")));

        Assert.Equal("sent-1", Get(task).ReplyId);
    }

    [Fact]
    public void Row_two_open_tasks_on_the_thread__the_latest_ask_gets_the_reply()
    {
        var older = SeedOpen("c1", T10);
        var newer = SeedOpen("c1", T10.AddHours(1));

        Assert.Equal(1, Reply("sent-1", T10.AddHours(2)));

        Assert.Null(Get(older).RepliedAt);
        Assert.Equal("sent-1", Get(newer).ReplyId);
    }

    [Fact]
    public void Two_open_tasks__a_reply_sent_before_the_later_ask_goes_to_the_earlier_one()
    {
        var older = SeedOpen("c1", T10);
        var newer = SeedOpen("c1", T10.AddHours(1));

        Reply("sent-1", T10.AddMinutes(30));

        Assert.Equal("sent-1", Get(older).ReplyId);
        Assert.Null(Get(newer).RepliedAt);
    }

    [Fact]
    public void Two_open_tasks_asked_at_the_same_time__the_lowest_id_gets_it()
    {
        var high = SeedOpen("c1", T10, new Guid("ffffffff-0000-4000-8000-000000000001"));
        var low = SeedOpen("c1", T10, new Guid("00000000-0000-4000-8000-000000000002"));

        Reply("sent-1", T10.AddMinutes(30));

        Assert.Equal("sent-1", Get(low).ReplyId);
        Assert.Null(Get(high).RepliedAt);
    }

    [Theory]
    [InlineData(SourceKind.TeamsDigest)]
    [InlineData(SourceKind.Meeting)]
    [InlineData(SourceKind.ManualCapture)]
    [InlineData(SourceKind.Voice)]
    [InlineData(SourceKind.ScreenCapture)]
    public void Row_teams_digest_task__and_every_other_kind_but_email_is_excluded(SourceKind kind)
    {
        var task = SeedOpen("c1", T10, kind: kind);

        Assert.Equal(0, Reply("sent-1", T10.AddMinutes(30)));

        Assert.Null(Get(task).RepliedAt);
    }

    [Fact]
    public void Row_reply_sent_while_F6_was_off__nothing_is_kept_or_matched_and_nothing_offers_later()
    {
        _svc.Options = new CoreOptions { OfferDoneOnReply = false };
        var task = Ask();

        Assert.Equal(0, Reply("sent-1", T10.AddMinutes(30)));
        Assert.Empty(_store.OwnerRepliesIn("c1"));

        _svc.Options = new CoreOptions { OfferDoneOnReply = true };
        Assert.Null(Get(task).RepliedAt);
        Assert.False(_svc.ReplyOffered(Get(task)));
        var again = Ask(conversation: "c1", at: T10.AddMinutes(60)); // the next ask on the thread
        Assert.Null(again.RepliedAt);
    }

    [Fact]
    public void Switching_off_hides_the_offer_without_touching_the_data()
    {
        var task = Ask();
        Reply("sent-1", T10.AddMinutes(30));
        Assert.True(_svc.ReplyOffered(Get(task)));

        _svc.Options = new CoreOptions { OfferDoneOnReply = false };

        Assert.False(_svc.ReplyOffered(Get(task)));
        Assert.Equal("sent-1", Get(task).ReplyId);
    }

    // ---- Matching on ingest: create, merge, reopen ----

    [Fact]
    public void A_follow_up_ingested_after_the_reply_takes_the_replies_kept_for_the_thread()
    {
        var task = Ask(at: T10);
        Reply("sent-1", T10.AddMinutes(30));
        var chaser = Fx.Msg(conversation: "c1", at: T10.AddMinutes(40));

        var result = _svc.Ingest(chaser, Fx.Ask(chaser));

        Assert.Equal(IngestOutcome.Updated, result.Outcome);
        Assert.Equal("sent-1", result.Task!.ReplyId); // the result carries the match too
        Assert.False(result.Task.ReplyOffered); // and the chaser is newer
        Assert.Equal(task.Id, result.Task.Id);
    }

    [Fact]
    public void A_flagged_reopen_with_a_new_ask_drops_the_reply_to_the_old_one_and_matches_the_replies_since()
    {
        var task = Ask(at: T10);
        Reply("sent-old", T10.AddMinutes(30));
        _clock.Advance(TimeSpan.FromHours(1)); // 11:00
        _svc.Done(task.Id);
        Assert.Equal("sent-old", Get(task).ReplyId);

        // The owner flags a mail of the thread that was sent before they closed the task: it comes back with that ask.
        var flagged = Fx.Msg(conversation: "c1", at: T10.AddMinutes(50), subject: "Quarterly deck again");
        _clock.Advance(TimeSpan.FromMinutes(10));
        var reopened = _svc.Ingest(flagged, new ExtractionResult(flagged.SourceId, ExtractionStatus.Completed, [Fx.Ask(flagged)]),
            ownerFlagged: true).Single();

        Assert.Equal(IngestOutcome.Reopened, reopened.Outcome);
        Assert.Equal(task.Id, reopened.Task!.Id);
        Assert.Null(reopened.Task.RepliedAt); // the old reply (10:30) answered the closed ask (10:00), not this one (10:50)
        Assert.Null(Get(task).ReplyId);

        Assert.Equal(1, Reply("sent-new", T10.AddMinutes(90))); // 11:30, after the owner's Done
        Assert.True(Get(task).ReplyOffered);
    }

    [Fact]
    public void A_reply_read_while_the_task_was_closed_matches_when_a_flag_reopens_it_but_offers_nothing_older_than_the_done()
    {
        var task = Ask(at: T10);
        _clock.Advance(TimeSpan.FromHours(1));
        _svc.Done(task.Id); // 11:00
        Reply("sent-1", T10.AddMinutes(30)); // read after the Done, sent before it: not matched (closed)
        Assert.Null(Get(task).RepliedAt);

        var same = Fx.Msg(id: task.SourceIds[0], conversation: "c1", at: T10); // the same mail, flagged again
        var flaggedAgain = _svc.Ingest(same, new ExtractionResult(same.SourceId, ExtractionStatus.Completed, [Fx.Ask(same)]),
            ownerFlagged: true).Single();

        Assert.Equal(IngestOutcome.Reopened, flaggedAgain.Outcome);
        var back = Get(task);
        Assert.Equal("sent-1", back.ReplyId); // matched at the reopen...
        Assert.False(back.ReplyOffered); // ...but older than the owner's last action, so no offer
    }

    // ---- Offer rule ----

    [Fact]
    public void An_untouched_task_offers_whenever_the_reply_was_sent_and_any_owner_action_clears_it()
    {
        var task = Ask();
        Assert.False(task.OwnerHasActed);
        Reply("sent-1", T10.AddMinutes(30));
        Assert.True(Get(task).ReplyOffered);

        _clock.Advance(TimeSpan.FromHours(1)); // 11:00, after the reply
        var kept = _svc.Keep(task.Id);

        Assert.True(kept.OwnerHasActed);
        Assert.False(kept.ReplyOffered);
    }

    [Fact]
    public void A_reply_newer_than_the_owners_last_action_offers_again()
    {
        var task = Ask();
        _clock.Advance(TimeSpan.FromMinutes(30)); // 10:30
        _svc.Keep(task.Id);
        Reply("sent-before", T10.AddMinutes(20)); // 10:20, before the action
        Assert.False(Get(task).ReplyOffered);

        Reply("sent-after", T10.AddMinutes(40)); // 10:40

        Assert.True(Get(task).ReplyOffered);
    }

    [Fact]
    public void A_closed_task_never_offers()
    {
        var task = Ask();
        Reply("sent-1", T10.AddMinutes(30));

        Assert.False(_svc.Done(task.Id).ReplyOffered);
    }

    [Fact]
    public void A_reply_at_the_same_instant_as_the_chaser_is_not_older_than_it()
    {
        var task = Ask();
        var chaser = Fx.Msg(conversation: "c1", at: T10.AddMinutes(30));
        _svc.Ingest(chaser, Fx.Ask(chaser));

        Reply("sent-1", T10.AddMinutes(30));

        Assert.True(Get(task).ReplyOffered);
    }

    // ---- Undo ----

    [Fact]
    public void Restore_keeps_the_reply_ingest_found_and_Undo_of_Done_brings_the_offer_back()
    {
        var task = Ask();
        Reply("sent-1", T10.AddMinutes(30));
        var before = Get(task); // what the UI copied before Done
        Assert.True(before.ReplyOffered);

        _clock.Advance(TimeSpan.FromHours(1));
        Assert.False(_svc.Done(task.Id).ReplyOffered);

        var restored = _svc.Restore(before);

        Assert.Equal(TaskState.New, restored.State);
        Assert.Equal(before.LastTouchedAt, restored.LastTouchedAt);
        Assert.True(restored.ReplyOffered); // the old LastTouchedAt brings the offer back by itself
    }

    [Fact]
    public void Restore_doesnt_roll_back_a_newer_reply()
    {
        var task = Ask();
        var before = Get(task); // no reply yet
        _clock.Advance(TimeSpan.FromMinutes(5));
        _svc.Keep(task.Id);
        Reply("sent-1", T10.AddMinutes(20)); // after the action

        var restored = _svc.Restore(before);

        Assert.Equal((T10.AddMinutes(20), "sent-1"), (restored.RepliedAt, restored.ReplyId)); // a copy would have rolled it back
        Assert.True(restored.ReplyOffered);
    }

    [Fact]
    public void Undo_of_Done_matches_a_reply_read_while_the_task_was_closed()
    {
        var task = Ask();
        var before = Get(task);
        _clock.Advance(TimeSpan.FromMinutes(31)); // 10:31
        _svc.Done(task.Id);
        Assert.Equal(0, Reply("sent-1", T10.AddMinutes(30))); // sent 10:30, read after the Done: stored, not matched (closed)
        Assert.Null(Get(task).RepliedAt);
        _clock.Advance(TimeSpan.FromMinutes(2));

        var restored = _svc.Restore(before);

        Assert.Equal("sent-1", restored.ReplyId); // the result carries it
        Assert.Equal("sent-1", Get(task).ReplyId);
        Assert.True(_svc.ReplyOffered(Get(task))); // the doc: Undo brings the offer back
    }

    [Fact]
    public void Row_Done_then_a_reply_then_flagged_again__the_task_comes_back_with_the_offer_and_Not_yet_clears_it()
    {
        var task = Ask(at: T10);
        _clock.Advance(TimeSpan.FromMinutes(5));
        _svc.Done(task.Id); // 10:05
        Reply("sent-1", T10.AddMinutes(20)); // the owner answered after closing it: stored, the task is closed
        _clock.Advance(TimeSpan.FromMinutes(30));
        var same = Fx.Msg(id: task.SourceIds[0], conversation: "c1", at: T10);

        var flagged = _svc.Ingest(same, new ExtractionResult(same.SourceId, ExtractionStatus.Completed, [Fx.Ask(same)]),
            ownerFlagged: true).Single();

        // Intended: the reply is newer than the Done (the last owner action), so the offer shows with "Flagged again";
        // "Not yet" is one tap. An older reply (before the Done) never offers: see the closed-task test above.
        Assert.Equal(IngestOutcome.Reopened, flagged.Outcome);
        Assert.True(_svc.ReplyOffered(Get(task)));
        _clock.Advance(TimeSpan.FromMinutes(1));
        _svc.AddComment(task.Id, "Not yet");
        Assert.False(_svc.ReplyOffered(Get(task)));
    }

    [Fact]
    public void Replies_expire_after_thirty_days_even_with_the_switch_off()
    {
        Ask();
        Reply("sent-1", T10.AddMinutes(30));
        Assert.Single(_store.OwnerRepliesIn("c1"));
        _svc.Options = new CoreOptions { OfferDoneOnReply = false };

        _clock.Advance(TimeSpan.FromDays(29));
        _svc.WakeSnoozed(); // any list the UI loads
        Assert.Single(_store.OwnerRepliesIn("c1")); // not yet

        _clock.Advance(TimeSpan.FromDays(2));
        _svc.WakeSnoozed();
        Assert.Empty(_store.OwnerRepliesIn("c1"));
    }

    [Fact]
    public void The_purge_from_the_lists_runs_at_most_once_an_hour()
    {
        Ask();
        Reply("sent-1", T10.AddMinutes(30));
        _clock.Advance(TimeSpan.FromDays(31));
        _svc.WakeSnoozed(); // purges: the last purge was a read 31 days ago
        Assert.Empty(_store.OwnerRepliesIn("c1"));
        _store.AddOwnerReply(new OwnerReply("e2", "c1", T10, null, T10)); // an expired row slipped in
        _clock.Advance(TimeSpan.FromMinutes(10));
        _svc.WakeSnoozed();
        Assert.Single(_store.OwnerRepliesIn("c1")); // not within the hour
        _clock.Advance(TimeSpan.FromHours(1));
        _svc.WakeSnoozed();
        Assert.Empty(_store.OwnerRepliesIn("c1"));
    }

    // ---- The LastTouchedAt audit ----

    /// <summary>A clock that moves on every read, so two reads in one operation would differ.</summary>
    private sealed class TickingClock(DateTimeOffset start) : TimeProvider
    {
        private long _ticks;
        public override DateTimeOffset GetUtcNow() => start.AddTicks(Interlocked.Increment(ref _ticks));
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    [Fact]
    public void A_task_made_by_ingest_has_last_touched_exactly_at_created_even_when_the_clock_moves()
    {
        using var store = TaskStore.InMemory();
        var svc = new TaskService(store, new CoreOptions(), new TickingClock(T10));
        var m = Fx.Msg(conversation: "c1");

        var task = svc.Ingest(m, Fx.Ask(m)).Task!;

        Assert.Equal(m.ReceivedAt, task.LastTouchedAt); // the ask's own time, not the read time
        Assert.False(task.OwnerHasActed);
    }

    [Fact]
    public void Nothing_but_an_owner_action_or_Undo_moves_last_touched()
    {
        var task = Ask(at: T10.AddMinutes(-10));
        var touched = task.LastTouchedAt;
        void StillUntouched(string what)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            Assert.True(touched == Get(task).LastTouchedAt, $"{what} moved LastTouchedAt");
        }

        var chaser = Fx.Msg(conversation: "c1", at: _clock.GetUtcNow());
        _svc.Ingest(chaser, Fx.Ask(chaser)); // a merge
        StillUntouched("a merge");
        Reply("sent-1", _clock.GetUtcNow().AddSeconds(5));
        StillUntouched("a reply");
        _svc.MarkSurfaced(task.Id);
        StillUntouched("MarkSurfaced");
        _svc.CarryOverToTomorrow(); // active tasks only: none yet
        _svc.Keep(task.Id);
        touched = Get(task).LastTouchedAt;
        _svc.CarryOverToTomorrow();
        StillUntouched("CarryOverToTomorrow");
        _clock.Advance(TimeSpan.FromDays(2));
        _svc.WakeSnoozed();
        Assert.Equal(touched, Get(task).LastTouchedAt); // WakeSnoozed

        // Every owner action moves it.
        foreach (var (name, act) in new (string, Func<TaskItem>)[]
                 {
                     ("Keep", () => _svc.Keep(task.Id)),
                     ("Snooze", () => _svc.Snooze(task.Id, _clock.GetUtcNow().AddDays(1))),
                     ("SetEffort", () => _svc.SetEffort(task.Id, Get(task).Effort == Effort.Quick ? Effort.Large : Effort.Quick)),
                     ("SetNotes", () => _svc.SetNotes(task.Id, "note")),
                     ("SetProgress", () => _svc.SetProgress(task.Id, TaskProgress.InProgress)),
                     ("AddComment", () => { _svc.AddComment(task.Id, "hi"); return Get(task); }),
                     ("Done", () => _svc.Done(task.Id)),
                 })
        {
            var was = Get(task).LastTouchedAt;
            _clock.Advance(TimeSpan.FromMinutes(1));
            Assert.True(act().LastTouchedAt > was, $"{name} didn't move LastTouchedAt");
        }
    }

    [Fact]
    public void Drop_and_NotMine_are_owner_actions_too()
    {
        var a = Ask("ca");
        var b = Ask("cb");
        _clock.Advance(TimeSpan.FromMinutes(1));

        Assert.True(_svc.Drop(a.Id).OwnerHasActed);
        Assert.True(_svc.NotMine(b.Id).OwnerHasActed);
    }

    [Fact]
    public void A_flagged_reopen_leaves_last_touched_as_the_owner_left_it()
    {
        var task = Ask(at: T10);
        _clock.Advance(TimeSpan.FromMinutes(5));
        var done = _svc.Done(task.Id);
        _clock.Advance(TimeSpan.FromMinutes(5));
        var flagged = Fx.Msg(conversation: "c1", at: T10.AddMinutes(3)); // sent before the owner closed it

        var reopened = _svc.Ingest(flagged, new ExtractionResult(flagged.SourceId, ExtractionStatus.Completed, [Fx.Ask(flagged)]),
            ownerFlagged: true).Single().Task!;

        Assert.Equal(done.LastTouchedAt, reopened.LastTouchedAt);
        Assert.NotNull(reopened.FlaggedAt);
    }

    /// <summary>The audit as a check on the code: only these places in <c>src</c> assign <c>LastTouchedAt</c>.</summary>
    [Fact]
    public void Only_four_places_in_TaskService_assign_last_touched_and_each_is_an_owner_path()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "TaskApp.sln"))) root = Path.GetDirectoryName(root)!;
        var assign = new Regex(@"\bLastTouchedAt\s*=(?!=)|\blast_touched_at\s*=(?!=)", RegexOptions.IgnoreCase);
        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
            foreach (var (line, n) in File.ReadLines(file).Select((l, i) => (l, i + 1)))
                if (assign.IsMatch(line) && !line.TrimStart().StartsWith("///", StringComparison.Ordinal))
                    found.Add($"{Path.GetFileName(file)}: {line.Trim()}");

        // TaskService: the creation (the ask's own time, clamped to now), Restore (Undo puts one back), Act (every owner action) and
        // a triage Keep that leaves a chase standing.
        // TaskService.Waiting: a waiting task's creation, the same one clock read. TaskStore: the row, written as given,
        // and read back. Nothing else.
        Assert.Equal(4, found.Count(f => f.StartsWith("TaskService.cs", StringComparison.Ordinal)));
        Assert.Equal(["TaskService.Waiting.cs: LastTouchedAt = now,"],
            found.Where(f => f.StartsWith("TaskService.Waiting.cs", StringComparison.Ordinal)));
        Assert.Contains(found, f => f.Contains("LastTouchedAt = message.ReceivedAt < now", StringComparison.Ordinal));
        Assert.Contains(found, f => f.Contains("LastTouchedAt = before.LastTouchedAt", StringComparison.Ordinal));
        Assert.Contains(found, f => f.Contains("with { LastTouchedAt = UtcNow }", StringComparison.Ordinal));
        Assert.DoesNotContain(found, f => !f.StartsWith("TaskService.", StringComparison.Ordinal) && !f.StartsWith("TaskStore.cs", StringComparison.Ordinal));
    }

    // ---- Helpers ----

    /// <summary>An open task seeded straight into the store (two open tasks on one thread come only from reopens).</summary>
    private TaskItem SeedOpen(string conversation, DateTimeOffset asked, Guid? id = null, SourceKind kind = SourceKind.Email)
    {
        var task = Fx.Task(asked: asked, state: TaskState.Active) with
        {
            Id = id ?? Guid.NewGuid(), ConversationId = conversation, SourceKind = kind, CreatedAt = asked, LastTouchedAt = asked,
        };
        _store.Save(task);
        return task;
    }
}
