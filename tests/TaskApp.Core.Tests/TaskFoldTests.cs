using TaskApp.Core;

namespace TaskApp.Core.Tests;

public class TaskFoldTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am);
    private readonly TaskService _svc;

    public TaskFoldTests() => _svc = new TaskService(_store, new CoreOptions(), _clock);
    public void Dispose() => _store.Dispose();

    private TaskItem Add(string summary, string? conv = null, string? srcId = null, DateTimeOffset? at = null)
    {
        var m = Fx.Msg(id: srcId, conversation: conv, at: at ?? _clock.GetUtcNow());
        return _svc.Keep(_svc.Ingest(m, Fx.Ask(m, summary: summary)).Task!.Id);
    }

    [Fact]
    public void FoldInto_moves_sources_copies_owner_comments_in_order_and_closes_source_without_NotMine()
    {
        var source = Add("Sub-ask on Q3 numbers", conv: "conv-sub", srcId: "s1", at: Fx.Wed10am.AddHours(-2));
        var followUp = Fx.Msg(id: "s2", conversation: "conv-sub", at: Fx.Wed10am.AddHours(-1));
        _svc.Ingest(followUp, Fx.Ask(followUp, summary: "Sub-ask follow-up"));
        _svc.SetProgress(source.Id, TaskProgress.InProgress);
        _svc.AddComment(source.Id, "First owner note");
        _clock.Advance(TimeSpan.FromMinutes(5));
        _svc.AddComment(source.Id, "Second owner note");
        _svc.ApplySentUpdate(source.Id, Fx.Msg(id: "sent-1", conversation: "conv-sub", kind: SourceKind.Sent), null, "Auto mail note");

        var target = Add("Finish Q3 budget deck", conv: "conv-main", srcId: "t1", at: Fx.Wed10am.AddHours(-3));
        _clock.Advance(TimeSpan.FromMinutes(10));

        var undo = _svc.FoldInto(source.Id, target.Id);

        Assert.Equal((source.Id, target.Id), (undo.SourceId, undo.TargetId));
        var folded = _svc.Get(source.Id)!;
        Assert.Equal((TaskState.Dropped, false, TaskProgress.None), (folded.State, folded.NotMine, folded.Progress));
        Assert.NotNull(folded.ClosedAt);
        Assert.Empty(folded.SourceIds);
        Assert.Contains(_svc.History(source.Id), e => e.Kind == TaskEventKind.Comment && e.Text == "Folded into: Finish Q3 budget deck");

        var merged = _svc.Get(target.Id)!;
        Assert.Equal(["t1", "s1", "s2"], merged.SourceIds);
        Assert.Equal((target.Id, target.Id), (_store.FindBySourceId("s1")!.Id, _store.FindBySourceId("s2")!.Id));
        Assert.Equal(["Folded: Sub-ask on Q3 numbers", "Second owner note", "First owner note"],
            _svc.History(target.Id).Where(e => e.Kind == TaskEventKind.Comment).Select(e => e.Text).ToList());

        // Thread is not muted (NotMine == false): a later ask creates a fresh task.
        _clock.Advance(TimeSpan.FromHours(1));
        var later = Fx.Msg(id: "s3", conversation: "conv-sub", at: _clock.GetUtcNow());
        Assert.Equal(IngestOutcome.Created, _svc.Ingest(later, Fx.Ask(later, summary: "Fresh ask on old thread")).Outcome);
    }

    [Fact]
    public void FoldInto_rejects_self_fold_missing_tasks_and_closed_tasks()
    {
        var openA = Add("Task A");
        var openB = Add("Task B");
        var done = _svc.Done(Add("Done task").Id);
        var dropped = _svc.Drop(Add("Dropped task").Id);

        Assert.Throws<ArgumentException>(() => _svc.FoldInto(openA.Id, openA.Id));
        Assert.Throws<KeyNotFoundException>(() => _svc.FoldInto(Guid.NewGuid(), openB.Id));
        Assert.Throws<KeyNotFoundException>(() => _svc.FoldInto(openA.Id, Guid.NewGuid()));
        Assert.Throws<InvalidOperationException>(() => _svc.FoldInto(done.Id, openB.Id));
        Assert.Throws<InvalidOperationException>(() => _svc.FoldInto(dropped.Id, openB.Id));
        Assert.Throws<InvalidOperationException>(() => _svc.FoldInto(openA.Id, done.Id));
        Assert.Throws<InvalidOperationException>(() => _svc.FoldInto(openA.Id, dropped.Id));
    }

    [Fact]
    public void UndoFold_restores_source_and_target_sources_state_and_removes_fold_comments()
    {
        var source = Add("Sub-ask", srcId: "src-1", at: Fx.Wed10am.AddHours(-1));
        _svc.SetProgress(source.Id, TaskProgress.Waiting);
        var wake = Fx.Wed10am.AddDays(2);
        _svc.Snooze(source.Id, wake);
        _svc.AddComment(source.Id, "Owner note on source");
        var target = _svc.Get(Add("Main task", srcId: "tgt-1", at: Fx.Wed10am.AddHours(-2)).Id)!;

        _clock.Advance(TimeSpan.FromMinutes(15));
        var undo = _svc.FoldInto(source.Id, target.Id);
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.True(_svc.UndoFold(undo));

        var restoredSource = _svc.Get(source.Id)!;
        Assert.Equal((TaskState.Snoozed, (DateTimeOffset?)wake, TaskProgress.Waiting, (DateTimeOffset?)null, false),
            (restoredSource.State, restoredSource.SnoozedUntil, restoredSource.Progress, restoredSource.ClosedAt, restoredSource.NotMine));
        Assert.Equal(["src-1"], restoredSource.SourceIds);
        Assert.Equal(source.Id, _store.FindBySourceId("src-1")!.Id);
        Assert.DoesNotContain(_svc.History(source.Id), e => e.Kind == TaskEventKind.Comment && e.Text!.StartsWith("Folded into:"));

        var restoredTarget = _svc.Get(target.Id)!;
        Assert.Equal(["tgt-1"], restoredTarget.SourceIds);
        Assert.Equal(target.NewestSourceAt, restoredTarget.NewestSourceAt);
        Assert.DoesNotContain(_svc.History(target.Id), e => e.Kind == TaskEventKind.Comment);
        Assert.False(_svc.UndoFold(undo));
    }

    [Fact]
    public void UndoFold_returns_false_when_source_was_changed_elsewhere()
    {
        var source = Add("Sub-ask", srcId: "s-stale");
        var target = Add("Main task", srcId: "t-stale");
        var undo = _svc.FoldInto(source.Id, target.Id);
        _clock.Advance(TimeSpan.FromMinutes(5));
        _svc.Keep(source.Id);

        Assert.False(_svc.UndoFold(undo));
        Assert.Contains(_svc.History(target.Id), e => e.Kind == TaskEventKind.Comment && e.Text == "Folded: Sub-ask");
    }

    [Fact]
    public void FoldInto_rejects_folding_across_directions()
    {
        var owed = Add("Owed task", srcId: "owed-1");
        var waiting = Fx.Task("Waiting task", state: TaskState.Active) with { Direction = TaskDirection.Waiting, SourceIds = ["wait-1"] };
        _store.Save(waiting);

        Assert.Throws<InvalidOperationException>(() => _svc.FoldInto(owed.Id, waiting.Id));
        Assert.Throws<InvalidOperationException>(() => _svc.FoldInto(waiting.Id, owed.Id));
    }

    [Fact]
    public void UndoFold_returns_false_when_moved_source_was_rehomed_by_chained_fold()
    {
        var a = Add("Task A", srcId: "src-a");
        var b = Add("Task B", srcId: "src-b");
        var c = Add("Task C", srcId: "src-c");

        _clock.Advance(TimeSpan.FromMinutes(5));
        var undoAB = _svc.FoldInto(a.Id, b.Id);
        _clock.Advance(TimeSpan.FromMinutes(5));
        _svc.FoldInto(b.Id, c.Id);

        Assert.False(_svc.UndoFold(undoAB));
        Assert.Equal(TaskState.Dropped, _svc.Get(a.Id)!.State);
        Assert.Equal(c.Id, _store.FindBySourceId("src-a")!.Id);
    }

    [Fact]
    public void UndoFold_preserves_non_owner_target_updates_and_only_reverts_last_touched()
    {
        var source = Add("Sub-ask", srcId: "src-wake", at: Fx.Wed10am.AddHours(-1));
        var target = Add("Main task", srcId: "tgt-wake", at: Fx.Wed10am.AddHours(-2));
        var wakeAt = _clock.GetUtcNow().AddHours(2);
        target = _svc.Snooze(target.Id, wakeAt);

        _clock.Advance(TimeSpan.FromMinutes(10));
        var undo = _svc.FoldInto(source.Id, target.Id);

        // Non-owner sweep wakes target without bumping LastTouchedAt.
        _clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(1, _svc.WakeSnoozed());
        Assert.Equal(TaskState.Active, _svc.Get(target.Id)!.State);

        Assert.True(_svc.UndoFold(undo));
        var afterTarget = _svc.Get(target.Id)!;
        Assert.Equal(TaskState.Active, afterTarget.State);
        Assert.Null(afterTarget.SnoozedUntil);
        Assert.Equal(undo.TargetBefore.LastTouchedAt, afterTarget.LastTouchedAt);
        Assert.Equal(undo.TargetBefore.NewestSourceAt, afterTarget.NewestSourceAt);
        Assert.Equal(["tgt-wake"], afterTarget.SourceIds);
        Assert.Equal(["src-wake"], _svc.Get(source.Id)!.SourceIds);
    }
}
