using TaskApp.Core;

namespace TaskApp.Core.Tests;

public class SentUpdateTests : IDisposable
{
    private static readonly DateTimeOffset T10 = Fx.Wed10am;

    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am);
    private readonly TaskService _svc;

    public SentUpdateTests() =>
        _svc = new TaskService(_store, new CoreOptions
        {
            OfferDoneOnReply = true,
            OwnerAddresses = ["owner@contoso.example"],
        }, _clock);

    public void Dispose() => _store.Dispose();

    private static SourceMessage Sent(
        string id = "sent-1",
        string? conversation = "c1",
        DateTimeOffset? at = null,
        string subject = "RE: Quarterly deck",
        string body = "Shared the draft numbers with Sam, awaiting sign-off.",
        string? fromAddress = "owner@contoso.example",
        SourceKind kind = SourceKind.Sent) =>
        new(id, kind, "Owner", fromAddress, ["Sam Rivers"], [], subject, body, at ?? T10.AddMinutes(30), conversation);

    private TaskItem Ask(
        string conversation = "c1",
        DateTimeOffset? at = null,
        SourceKind kind = SourceKind.Email,
        string summary = "Send the quarterly deck")
    {
        var m = Fx.Msg(conversation: conversation, at: at ?? T10, kind: kind);
        return _svc.Ingest(m, Fx.Ask(m, summary: summary)).Task!;
    }

    // ---- FindSentUpdateTarget ----

    [Fact]
    public void FindSentUpdateTarget_picks_newest_asked_open_owed_email_task_at_or_before_sent()
    {
        var older = Fx.Task() with { ConversationId = "c1", SourceKind = SourceKind.Email, Direction = TaskDirection.Owed, AskedAt = T10, Summary = "Older ask" };
        var newer = Fx.Task() with { ConversationId = "c1", SourceKind = SourceKind.Email, Direction = TaskDirection.Owed, AskedAt = T10.AddMinutes(10), Summary = "Newer ask" };
        var future = Fx.Task() with { ConversationId = "c1", SourceKind = SourceKind.Email, Direction = TaskDirection.Owed, AskedAt = T10.AddHours(1), Summary = "Asked after sent" };
        _store.Save(older);
        _store.Save(newer);
        _store.Save(future);

        var target = _svc.FindSentUpdateTarget(Sent(at: T10.AddMinutes(30)));

        Assert.NotNull(target);
        Assert.Equal(newer.Id, target!.Id);
        Assert.NotEqual(older.Id, target.Id);
    }

    [Fact]
    public void FindSentUpdateTarget_enforces_all_guards()
    {
        var task = Ask(at: T10);

        // Both OfferDoneOnReply and TrackWaiting off
        var offSvc = new TaskService(_store, new CoreOptions { OfferDoneOnReply = false, TrackWaiting = false }, _clock);
        Assert.Null(offSvc.FindSentUpdateTarget(Sent()));

        // TrackWaiting on alone (OfferDoneOnReply off) still targets sent updates
        var waitingOnlySvc = new TaskService(_store, new CoreOptions
        {
            OfferDoneOnReply = false,
            TrackWaiting = true,
            OwnerAddresses = ["owner@contoso.example"],
        }, _clock);
        Assert.Equal(task.Id, waitingOnlySvc.FindSentUpdateTarget(Sent())!.Id);

        // Wrong kind, blank body, blank conversation, bare forward (no owner text), wrong sender
        Assert.Null(_svc.FindSentUpdateTarget(Sent(kind: SourceKind.Email)));
        Assert.Null(_svc.FindSentUpdateTarget(Sent(body: "   ")));
        Assert.Null(_svc.FindSentUpdateTarget(Sent(conversation: null)));
        Assert.Null(_svc.FindSentUpdateTarget(Sent(subject: "FW: Quarterly deck", body: "   ")));
        Assert.Null(_svc.FindSentUpdateTarget(Sent(fromAddress: "other@contoso.example")));

        // Forward with owner text above the forward header matches FindSentUpdateTarget without triggering NoteOwnerReply
        var fwd = Sent(id: "sent-fwd", subject: "FW: Quarterly deck", body: "Sam, can you take this over?");
        Assert.Equal(task.Id, _svc.FindSentUpdateTarget(fwd)!.Id);
        Assert.Equal(0, _svc.NoteOwnerReply(fwd));
        Assert.False(_svc.ReplyOffered(_store.Get(task.Id)!));

        // OfferDoneOnReplySince gate
        var sinceSvc = new TaskService(_store, new CoreOptions
        {
            OfferDoneOnReply = true,
            OwnerAddresses = ["owner@contoso.example"],
            OfferDoneOnReplySince = T10.AddHours(1),
        }, _clock);
        Assert.Null(sinceSvc.FindSentUpdateTarget(Sent(at: T10.AddMinutes(30))));
        Assert.Equal(task.Id, sinceSvc.FindSentUpdateTarget(Sent(at: T10.AddHours(1)))!.Id);

        // Already processed in sent_updates
        _store.MarkSentUpdate("sent-seen", task.Id, T10.AddMinutes(35));
        Assert.Null(_svc.FindSentUpdateTarget(Sent(id: "sent-seen")));
    }

    [Fact]
    public void FindSentUpdateTarget_ignores_closed_non_email_and_waiting_direction_tasks()
    {
        var closed = Ask(conversation: "c-closed", at: T10);
        _svc.Done(closed.Id);
        Assert.Null(_svc.FindSentUpdateTarget(Sent(id: "s-closed", conversation: "c-closed")));

        _ = Ask(conversation: "c-teams", at: T10, kind: SourceKind.TeamsDigest);
        Assert.Null(_svc.FindSentUpdateTarget(Sent(id: "s-teams", conversation: "c-teams")));

        var waitingTask = Fx.Task() with
        {
            ConversationId = "c-wait",
            SourceKind = SourceKind.Email,
            Direction = TaskDirection.Waiting,
            AskedAt = T10,
        };
        _store.Save(waitingTask);
        Assert.Null(_svc.FindSentUpdateTarget(Sent(id: "s-wait", conversation: "c-wait")));
    }

    // ---- ApplySentUpdate ----

    [Fact]
    public void ApplySentUpdate_advances_progress_appends_mail_comment_and_leaves_LastTouchedAt_unchanged()
    {
        var task = Ask(at: T10);
        var originalTouched = task.LastTouchedAt;
        _clock.Advance(TimeSpan.FromHours(1));
        var sentAt = T10.AddMinutes(25);
        var sent = Sent(id: "sent-1", at: sentAt);

        var applied = _svc.ApplySentUpdate(task.Id, sent, TaskProgress.Waiting, "  Shared draft Q1 numbers with Sam, awaiting sign-off  ");

        Assert.True(applied);
        var updated = _store.Get(task.Id)!;
        Assert.Equal(TaskProgress.Waiting, updated.Progress);
        Assert.Equal(originalTouched, updated.LastTouchedAt);
        Assert.False(updated.OwnerHasActed);
        Assert.True(_store.HasSentUpdate("sent-1"));

        var history = _svc.History(task.Id);
        var comment = Assert.Single(history, e => e.Kind == TaskEventKind.Comment);
        Assert.Equal(TaskEventCause.Mail, comment.Cause);
        Assert.Equal("sent-1", comment.SourceId);
        Assert.Equal(sentAt, comment.SourceAt);
        Assert.Equal("Shared draft Q1 numbers with Sam, awaiting sign-off", comment.Text);

        var progressEvent = Assert.Single(history, e => e.Kind == TaskEventKind.Progress);
        Assert.Equal(TaskEventCause.Mail, progressEvent.Cause);
        Assert.Equal("none", progressEvent.Old);
        Assert.Equal("waiting", progressEvent.New);
        Assert.Equal("sent-1", progressEvent.SourceId);
        Assert.Equal(sentAt, progressEvent.SourceAt);
    }

    [Fact]
    public void ApplySentUpdate_is_idempotent_and_deleted_comment_is_not_resurrected()
    {
        var task = Ask(at: T10);
        var sent = Sent(id: "sent-dup");

        Assert.True(_svc.ApplySentUpdate(task.Id, sent, TaskProgress.InProgress, "Working on Q1 numbers"));
        Assert.False(_svc.ApplySentUpdate(task.Id, sent, TaskProgress.Waiting, "Duplicate summary"));

        var comment = Assert.Single(_svc.History(task.Id), e => e.Kind == TaskEventKind.Comment);
        Assert.True(_svc.DeleteComment(task.Id, comment.Seq));
        Assert.DoesNotContain(_svc.History(task.Id), e => e.Kind == TaskEventKind.Comment);

        // Repeat sweep must not re-target or resurrect the deleted comment.
        Assert.Null(_svc.FindSentUpdateTarget(sent));
        Assert.False(_svc.ApplySentUpdate(task.Id, sent, TaskProgress.Waiting, "Working on Q1 numbers"));
        Assert.DoesNotContain(_svc.History(task.Id), e => e.Kind == TaskEventKind.Comment);
    }

    [Fact]
    public void ApplySentUpdate_progress_transitions_allow_resuming_from_waiting_and_never_clear()
    {
        var t1 = Ask(conversation: "c-t1", at: T10);
        // None -> InProgress
        Assert.True(_svc.ApplySentUpdate(t1.Id, Sent(id: "s1", conversation: "c-t1"), TaskProgress.InProgress, null));
        Assert.Equal(TaskProgress.InProgress, _store.Get(t1.Id)!.Progress);

        // InProgress -> InProgress (no-op)
        Assert.False(_svc.ApplySentUpdate(t1.Id, Sent(id: "s2", conversation: "c-t1"), TaskProgress.InProgress, null));
        Assert.Equal(TaskProgress.InProgress, _store.Get(t1.Id)!.Progress);

        // InProgress -> Waiting
        Assert.True(_svc.ApplySentUpdate(t1.Id, Sent(id: "s3", conversation: "c-t1"), TaskProgress.Waiting, null));
        Assert.Equal(TaskProgress.Waiting, _store.Get(t1.Id)!.Progress);

        // Waiting -> InProgress (owner resumes work)
        Assert.True(_svc.ApplySentUpdate(t1.Id, Sent(id: "s4", conversation: "c-t1"), TaskProgress.InProgress, null));
        Assert.Equal(TaskProgress.InProgress, _store.Get(t1.Id)!.Progress);

        // InProgress -> None (never clear)
        Assert.False(_svc.ApplySentUpdate(t1.Id, Sent(id: "s5", conversation: "c-t1"), TaskProgress.None, null));
        Assert.Equal(TaskProgress.InProgress, _store.Get(t1.Id)!.Progress);

        // Null progress with summary still appends comment without changing progress
        Assert.True(_svc.ApplySentUpdate(t1.Id, Sent(id: "s6", conversation: "c-t1"), null, "Sent a follow-up"));
        Assert.Equal(TaskProgress.InProgress, _store.Get(t1.Id)!.Progress);
        Assert.Single(_svc.History(t1.Id), e => e.Kind == TaskEventKind.Comment);
    }

    [Theory]
    [InlineData(TaskState.Done)]
    [InlineData(TaskState.Dropped)]
    public void ApplySentUpdate_ignores_closed_task_and_marks_sent_update(TaskState closed)
    {
        var task = Ask(at: T10);
        _ = closed == TaskState.Done ? _svc.Done(task.Id) : _svc.Drop(task.Id);
        var eventsBefore = _svc.History(task.Id).Count;

        var applied = _svc.ApplySentUpdate(task.Id, Sent(id: "sent-closed"), TaskProgress.Waiting, "Should not apply");

        Assert.False(applied);
        Assert.True(_store.HasSentUpdate("sent-closed"));
        Assert.Equal(eventsBefore, _svc.History(task.Id).Count);
        Assert.Equal(TaskProgress.None, _store.Get(task.Id)!.Progress);
    }
}
