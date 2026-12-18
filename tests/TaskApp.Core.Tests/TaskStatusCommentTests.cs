using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>Status (In progress, Waiting on someone) and comments on a task, and their history (docs/TASK-UPDATES.md).</summary>
public class TaskStatusCommentTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am.AddHours(1));
    private readonly TaskService _svc;

    public TaskStatusCommentTests() => _svc = new TaskService(_store, new CoreOptions(), _clock);
    public void Dispose() => _store.Dispose();

    private TaskItem In(SourceMessage m) =>
        _svc.Ingest(m, new ExtractionResult(m.SourceId, ExtractionStatus.Completed, [Fx.Ask(m)])).Single().Task!;

    private List<(TaskEventKind, TaskEventCause, string?, string?)> Lines(Guid id, TaskEventKind kind) =>
        _svc.History(id).Where(e => e.Kind == kind).Reverse().Select(e => (e.Kind, e.Cause, e.Old, e.New)).ToList();

    [Fact]
    public void Setting_a_status_saves_it_and_writes_one_progress_line()
    {
        var t = In(Fx.Msg());

        var waiting = _svc.SetProgress(t.Id, TaskProgress.Waiting);
        _svc.SetProgress(t.Id, TaskProgress.Waiting); // same status: nothing

        Assert.Equal(TaskProgress.Waiting, waiting.Progress);
        Assert.Equal(TaskProgress.Waiting, _store.Get(t.Id)!.Progress);
        Assert.Equal(_clock.GetUtcNow(), waiting.LastTouchedAt);
        Assert.Equal([(TaskEventKind.Progress, TaskEventCause.Owner, "none", "waiting")], Lines(t.Id, TaskEventKind.Progress));
    }

    [Fact]
    public void A_closed_task_takes_no_status_and_closing_resets_it()
    {
        var t = In(Fx.Msg());
        _svc.SetProgress(t.Id, TaskProgress.InProgress);

        var done = _svc.Done(t.Id);
        _svc.SetProgress(t.Id, TaskProgress.Waiting);

        Assert.Equal(TaskProgress.None, done.Progress);
        Assert.Equal(TaskProgress.None, _store.Get(t.Id)!.Progress);
        Assert.Equal([
            (TaskEventKind.Progress, TaskEventCause.Owner, "none", "in_progress"),
            (TaskEventKind.Progress, TaskEventCause.Owner, "in_progress", "none"),
        ], Lines(t.Id, TaskEventKind.Progress));
    }

    [Fact]
    public void Undo_of_a_status_change_puts_the_status_back()
    {
        var t = _svc.SetProgress(In(Fx.Msg()).Id, TaskProgress.InProgress);

        _svc.SetProgress(t.Id, TaskProgress.Waiting);
        var undone = _svc.Restore(t);

        Assert.Equal(TaskProgress.InProgress, undone.Progress);
        Assert.Equal(TaskProgress.InProgress, _store.Get(t.Id)!.Progress);
        Assert.Equal((TaskEventKind.Progress, TaskEventCause.Undo, "waiting", "in_progress"), Lines(t.Id, TaskEventKind.Progress)[^1]);
    }

    [Fact]
    public void Undo_of_done_brings_back_the_status_it_reset()
    {
        var t = _svc.SetProgress(In(Fx.Msg()).Id, TaskProgress.Waiting);
        _svc.Done(t.Id);

        Assert.Equal(TaskProgress.Waiting, _svc.Restore(t).Progress);
    }

    [Fact]
    public void A_new_mail_in_the_thread_clears_waiting_and_history_names_the_mail()
    {
        var t = In(Fx.Msg(conversation: "c-wait", at: Fx.Wed10am));
        _svc.SetProgress(t.Id, TaskProgress.Waiting);
        var reply = Fx.Msg(conversation: "c-wait", at: _clock.GetUtcNow().AddMinutes(30));
        _clock.Advance(TimeSpan.FromMinutes(35));

        In(reply);

        Assert.Equal(TaskProgress.None, _store.Get(t.Id)!.Progress);
        var line = _svc.History(t.Id).First(e => e.Kind == TaskEventKind.Progress);
        Assert.Equal((TaskEventCause.Mail, "waiting", "none", reply.SourceId, reply.ReceivedAt),
            (line.Cause, line.Old, line.New, line.SourceId, line.SourceAt));
    }

    [Fact]
    public void A_late_mail_or_in_progress_is_left_alone()
    {
        var waiting = In(Fx.Msg(conversation: "c-late", at: Fx.Wed10am));
        _svc.SetProgress(waiting.Id, TaskProgress.Waiting);
        var working = In(Fx.Msg(conversation: "c-work", at: Fx.Wed10am));
        _svc.SetProgress(working.Id, TaskProgress.InProgress);

        In(Fx.Msg(conversation: "c-late", at: Fx.Wed10am.AddHours(-1)));
        In(Fx.Msg(conversation: "c-work", at: Fx.Wed10am.AddMinutes(30)));

        Assert.Equal(TaskProgress.Waiting, _store.Get(waiting.Id)!.Progress);
        Assert.Equal(TaskProgress.InProgress, _store.Get(working.Id)!.Progress);
    }

    [Fact]
    public void A_mail_received_before_waiting_was_set_but_read_after_leaves_it()
    {
        var t = In(Fx.Msg(conversation: "c-before", at: Fx.Wed10am));
        _clock.Set(Fx.Wed10am.AddHours(2));
        _svc.SetProgress(t.Id, TaskProgress.Waiting);
        _clock.Advance(TimeSpan.FromMinutes(5));

        In(Fx.Msg(conversation: "c-before", at: Fx.Wed10am.AddHours(1.9))); // received 6 min before Waiting was set

        Assert.Equal(TaskProgress.Waiting, _store.Get(t.Id)!.Progress);
        Assert.Single(Lines(t.Id, TaskEventKind.Progress));
    }

    [Fact]
    public void The_owners_own_sent_mail_leaves_waiting()
    {
        var t = In(Fx.Msg(conversation: "c-sent", at: Fx.Wed10am));
        _svc.SetProgress(t.Id, TaskProgress.Waiting);

        var sent = Fx.Msg(conversation: "c-sent", at: _clock.GetUtcNow().AddMinutes(5), kind: SourceKind.Sent);
        _clock.Advance(TimeSpan.FromMinutes(10));
        In(sent);

        Assert.Contains(sent.SourceId, _store.Get(t.Id)!.SourceIds);
        Assert.Equal(TaskProgress.Waiting, _store.Get(t.Id)!.Progress);
    }

    [Fact]
    public void Undo_after_a_mail_cleared_waiting_puts_the_old_status_back()
    {
        var t = In(Fx.Msg(conversation: "c-undo", at: Fx.Wed10am));
        var before = _svc.SetProgress(t.Id, TaskProgress.InProgress);
        _svc.SetProgress(t.Id, TaskProgress.Waiting);
        var reply = Fx.Msg(conversation: "c-undo", at: _clock.GetUtcNow().AddMinutes(5));
        _clock.Advance(TimeSpan.FromMinutes(10));
        In(reply);

        var undone = _svc.Restore(before);

        Assert.Equal(TaskProgress.InProgress, undone.Progress);
        Assert.Contains(reply.SourceId, undone.SourceIds); // the mail itself stays
        Assert.Equal([
            (TaskEventKind.Progress, TaskEventCause.Owner, "none", "in_progress"),
            (TaskEventKind.Progress, TaskEventCause.Owner, "in_progress", "waiting"),
            (TaskEventKind.Progress, TaskEventCause.Mail, "waiting", "none"),
            (TaskEventKind.Progress, TaskEventCause.Undo, "none", "in_progress"),
        ], Lines(t.Id, TaskEventKind.Progress));
    }

    [Fact]
    public void A_closed_task_takes_a_comment()
    {
        var t = _svc.Done(In(Fx.Msg()).Id);
        _clock.Advance(TimeSpan.FromHours(1));

        var c = _svc.AddComment(t.Id, "Sent the final copy");

        Assert.Equal((c.Seq, "Sent the final copy"), (_svc.History(t.Id)[0].Seq, _svc.History(t.Id)[0].Text));
        Assert.Equal(TaskState.Done, _store.Get(t.Id)!.State);
        Assert.Equal(_clock.GetUtcNow(), _store.Get(t.Id)!.LastTouchedAt);
    }

    [Fact]
    public void A_comment_is_stored_trimmed_and_cut_and_counts_as_an_owner_action()
    {
        var t = In(Fx.Msg());
        _clock.Advance(TimeSpan.FromHours(1));

        var c = _svc.AddComment(t.Id, "  Asked the venue for a quote  ");
        var longOne = _svc.AddComment(t.Id, new string('x', CaptureText.NotesLength + 50));

        Assert.True(c.Seq > 0);
        Assert.Equal((TaskEventKind.Comment, TaskEventCause.Owner, "Asked the venue for a quote", _clock.GetUtcNow()),
            (c.Kind, c.Cause, c.Text, c.At));
        Assert.True(longOne.Text!.Length <= CaptureText.NotesLength);
        Assert.Equal(_clock.GetUtcNow(), _store.Get(t.Id)!.LastTouchedAt);
        Assert.Equal([longOne.Seq, c.Seq], _svc.History(t.Id).Where(e => e.Kind == TaskEventKind.Comment).Select(e => e.Seq));
    }

    [Fact]
    public void A_blank_comment_or_unknown_task_is_refused()
    {
        var t = In(Fx.Msg());
        Assert.Throws<ArgumentException>(() => _svc.AddComment(t.Id, "   "));
        Assert.Throws<KeyNotFoundException>(() => _svc.AddComment(Guid.NewGuid(), "Hello"));
        Assert.DoesNotContain(_svc.History(t.Id), e => e.Kind == TaskEventKind.Comment);
    }

    [Fact]
    public void Deleting_a_comment_removes_only_that_comment()
    {
        var t = In(Fx.Msg());
        var keep = _svc.AddComment(t.Id, "Draft sent for review");
        var gone = _svc.AddComment(t.Id, "Called the supplier");
        var created = _svc.History(t.Id).Single(e => e.Kind == TaskEventKind.Created);

        Assert.True(_svc.DeleteComment(t.Id, gone.Seq));
        Assert.False(_svc.DeleteComment(t.Id, gone.Seq));
        Assert.False(_svc.DeleteComment(t.Id, created.Seq)); // not a comment
        Assert.False(_svc.DeleteComment(Guid.NewGuid(), keep.Seq)); // another task's

        Assert.Equal([keep.Seq, created.Seq], _svc.History(t.Id).Select(e => e.Seq));
    }

    [Fact]
    public void EditComment_rewrites_the_owners_comment_in_place_trimmed_and_counts_as_an_owner_action()
    {
        var t = In(Fx.Msg());
        var first = _svc.AddComment(t.Id, "Asked the venue for a quote");
        var other = _svc.AddComment(t.Id, "Called the supplier");
        _clock.Advance(TimeSpan.FromHours(1));

        Assert.True(_svc.EditComment(t.Id, first.Seq, "  Asked the venue for two quotes  "));

        var edited = _svc.History(t.Id).Single(e => e.Seq == first.Seq);
        Assert.Equal((TaskEventKind.Comment, TaskEventCause.Owner, "Asked the venue for two quotes", first.At),
            (edited.Kind, edited.Cause, edited.Text, edited.At)); // same time and place
        Assert.Equal("Called the supplier", _svc.History(t.Id).Single(e => e.Seq == other.Seq).Text);
        Assert.Equal(_clock.GetUtcNow(), _store.Get(t.Id)!.LastTouchedAt);
        Assert.Equal([other.Seq, first.Seq], _svc.History(t.Id).Where(e => e.Kind == TaskEventKind.Comment).Select(e => e.Seq));

        Assert.True(_svc.EditComment(t.Id, first.Seq, new string('x', CaptureText.NotesLength + 50)));
        Assert.True(_svc.History(t.Id).Single(e => e.Seq == first.Seq).Text!.Length <= CaptureText.NotesLength);
    }

    [Fact]
    public void EditComment_rejects_blank_text_and_leaves_the_comment()
    {
        var t = In(Fx.Msg());
        var c = _svc.AddComment(t.Id, "Draft sent for review");

        Assert.Throws<ArgumentException>(() => _svc.EditComment(t.Id, c.Seq, "   "));
        Assert.Throws<ArgumentException>(() => _svc.EditComment(t.Id, c.Seq, ""));
        Assert.Equal("Draft sent for review", _svc.History(t.Id).Single(e => e.Seq == c.Seq).Text);
    }

    [Fact]
    public void EditComment_refuses_system_lines_mail_comments_and_missing_or_other_tasks_comments()
    {
        var t = In(Fx.Msg());
        var c = _svc.AddComment(t.Id, "Draft sent for review");
        var created = _svc.History(t.Id).Single(e => e.Kind == TaskEventKind.Created);
        var mailSeq = _store.Atomic(() => _store.AppendEvent(new TaskEvent
        {
            TaskId = t.Id, At = _clock.GetUtcNow(), Kind = TaskEventKind.Comment, Cause = TaskEventCause.Mail,
            SourceId = "fake-sent-1", Text = "Sent the draft to Sam",
        }));
        var touched = _store.Get(t.Id)!.LastTouchedAt;
        _clock.Advance(TimeSpan.FromHours(1));

        Assert.False(_svc.EditComment(t.Id, created.Seq, "Hijacked")); // a system line
        Assert.False(_svc.EditComment(t.Id, mailSeq, "Hijacked")); // taken from a sent mail, not the owner's
        Assert.False(_svc.EditComment(Guid.NewGuid(), c.Seq, "Hijacked")); // another task's
        Assert.True(_svc.DeleteComment(t.Id, c.Seq));
        Assert.False(_svc.EditComment(t.Id, c.Seq, "Hijacked")); // gone

        Assert.DoesNotContain(_svc.History(t.Id), e => e.Text == "Hijacked");
        Assert.Equal("Sent the draft to Sam", _svc.History(t.Id).Single(e => e.Seq == mailSeq).Text);
        Assert.Equal(touched, _store.Get(t.Id)!.LastTouchedAt); // a refused edit is no owner action
    }

    [Fact]
    public void History_is_newest_first_by_seq_not_by_time()
    {
        var t = In(Fx.Msg());
        _svc.AddComment(t.Id, "First");
        _clock.Advance(TimeSpan.FromHours(-2)); // a clock that went back must not reorder the history
        _svc.SetProgress(t.Id, TaskProgress.InProgress);
        _svc.AddComment(t.Id, "Second");

        var history = _svc.History(t.Id);

        Assert.Equal(history.Select(e => e.Seq).OrderDescending(), history.Select(e => e.Seq));
        Assert.Equal([TaskEventKind.Comment, TaskEventKind.Progress, TaskEventKind.Comment, TaskEventKind.Created],
            history.Select(e => e.Kind));
        Assert.Equal("Second", history[0].Text);
    }

    [Fact]
    public void Waiting_ranks_lower_says_so_and_gets_no_time_nudge()
    {
        var clock = new FakeClock(Fx.Wed10am.AddDays(5));
        var ranker = new Ranker(new CoreOptions(), clock);
        var plain = Fx.Task(asked: Fx.Wed10am);
        var waiting = plain with { Id = Guid.NewGuid(), Progress = TaskProgress.Waiting };

        var p = ranker.Score(plain);
        var w = ranker.Score(waiting);

        Assert.True(p.Nudge);
        Assert.False(w.Nudge);
        Assert.Equal((p.Score - Ranker.NudgeBonus) * Ranker.WaitingFactor, w.Score, 6);
        Assert.Contains("waiting on someone", w.Explanation);
        Assert.Equal([plain.Id, waiting.Id], ranker.Rank([waiting, plain]).Select(r => r.Item.Id));
        Assert.True(ranker.Score(waiting with { ChasedAt = clock.GetUtcNow() }).Nudge); // a chaser still nudges
    }

    [Fact]
    public void Search_matches_comment_text_and_forgets_a_deleted_comment()
    {
        var t = In(Fx.Msg());
        In(Fx.Msg(conversation: "c-other")); // a task with no comment
        var c = _svc.AddComment(t.Id, "Waiting for the Café invoice");

        Assert.Equal([t.Id], _svc.SearchOpen("cafe invoice").Select(h => h.Item.Id));
        _svc.Done(t.Id);
        Assert.Equal([t.Id], _svc.SearchClosed("CAFÉ", null, 10).Items.Select(i => i.Id));

        _svc.DeleteComment(t.Id, c.Seq);
        Assert.Empty(_svc.SearchClosed("invoice", null, 10).Items);
    }

    [Fact]
    public void A_stored_status_out_of_range_reads_as_none()
    {
        var t = In(Fx.Msg());
        _store.Exec("UPDATE tasks SET progress = 7 WHERE id = $id;", ("$id", t.Id.ToString()));
        Assert.Equal(TaskProgress.None, _store.Get(t.Id)!.Progress);
    }
}
