namespace TaskApp.Core;

/// <summary>What <see cref="TaskService.FoldInto"/> changed, kept in memory for <see cref="TaskService.UndoFold"/>.</summary>
public sealed record FoldUndo(
    TaskItem SourceBefore, TaskItem SourceAfter, TaskItem TargetBefore, TaskItem TargetAfter,
    IReadOnlyList<string> MovedSourceIds, IReadOnlyList<long> TargetCommentSeqs, long SourceCommentSeq)
{
    public Guid SourceId => SourceBefore.Id;
    public Guid TargetId => TargetBefore.Id;
}

public sealed partial class TaskService
{
    /// <summary>
    /// Folds an open task (<paramref name="sourceId"/>) into another open task (<paramref name="targetId"/>): moves any
    /// sources not already on the target, appends <c>"Folded: …"</c> (plus any owner comments from the folded task, in
    /// order) on the target, and closes the folded task as Dropped (<c>NotMine = false</c>) with <c>"Folded into: …"</c>.
    /// </summary>
    public FoldUndo FoldInto(Guid sourceId, Guid targetId)
    {
        if (sourceId == targetId) throw new ArgumentException("A task cannot be folded into itself.", nameof(targetId));

        return store.Atomic(() =>
        {
            var source = Require(sourceId);
            var target = Require(targetId);
            if (!source.IsOpen) throw new InvalidOperationException("Only an open task can be folded.");
            if (!target.IsOpen) throw new InvalidOperationException("A task can only be folded into an open task.");
            if (source.Direction != target.Direction) throw new InvalidOperationException("Cannot fold tasks with different directions.");

            var sourceEvents = store.Events(sourceId);
            var sourceTimes = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            foreach (var e in sourceEvents)
                if (e.SourceId is { Length: > 0 } sid && e.SourceAt is { } sat) sourceTimes.TryAdd(sid, sat);
            var ownerComments = sourceEvents
                .Where(e => e.Kind == TaskEventKind.Comment && e.Cause == TaskEventCause.Owner && !string.IsNullOrWhiteSpace(e.Text))
                .ToList();

            var targetSources = target.SourceIds.ToHashSet(StringComparer.Ordinal);
            var movedSources = source.SourceIds.Where(s => !targetSources.Contains(s)).ToList();
            var movedSet = movedSources.ToHashSet(StringComparer.Ordinal);

            // Close source first so task_sources.source_id primary keys are released before attaching to target.
            var sourceAfter = Act(sourceId, t => t with
            {
                State = TaskState.Dropped, SnoozedUntil = null, ClosedAt = UtcNow, CarriedOverTo = null,
                Progress = TaskProgress.None, NotMine = false, SourceIds = t.SourceIds.Where(s => !movedSet.Contains(s)).ToList(),
            });
            var sourceCommentSeq = AppendOwnerComment(sourceId, $"Folded into: {target.Summary}");

            var targetAfter = Act(targetId, t => t);
            foreach (var sid in movedSources)
            {
                if (targetAfter.SourceIds.Contains(sid)) continue;
                var sat = sourceTimes.TryGetValue(sid, out var at) ? at : source.NewestSourceAt ?? source.AskedAt;
                targetAfter = WithSource(targetAfter, sid, sat);
                Save(targetAfter, TaskEventCause.Owner, sid, sat);
            }

            var targetCommentSeqs = ownerComments.Select(c => AppendOwnerComment(targetId, c.Text!)).ToList();
            targetCommentSeqs.Add(AppendOwnerComment(targetId, $"Folded: {source.Summary}"));
            return new FoldUndo(source, sourceAfter, target, targetAfter, movedSources, targetCommentSeqs, sourceCommentSeq);
        });
    }

    /// <summary>Undoes <see cref="FoldInto"/>, restoring both tasks, their sources and removing the fold comments.</summary>
    public bool UndoFold(FoldUndo undo)
    {
        ArgumentNullException.ThrowIfNull(undo);
        return store.Atomic(() =>
        {
            var nowSource = store.Get(undo.SourceId);
            var nowTarget = store.Get(undo.TargetId);
            if (nowSource is null || nowTarget is null) return false;
            if (nowSource.State != undo.SourceAfter.State || nowSource.LastTouchedAt != undo.SourceAfter.LastTouchedAt
                || nowSource.ClosedAt != undo.SourceAfter.ClosedAt)
                return false;

            foreach (var sid in undo.MovedSourceIds)
            {
                var owner = store.FindBySourceId(sid);
                if (owner is not null && owner.Id != undo.TargetId && owner.Id != undo.SourceId)
                    return false;
            }

            var movedSet = undo.MovedSourceIds.ToHashSet(StringComparer.Ordinal);
            var remaining = nowTarget.SourceIds.Where(s => !movedSet.Contains(s)).ToList();
            var targetNewest = nowTarget.NewestSourceAt == undo.TargetAfter.NewestSourceAt
                ? undo.TargetBefore.NewestSourceAt : nowTarget.NewestSourceAt;
            var targetTouched = nowTarget.LastTouchedAt == undo.TargetAfter.LastTouchedAt
                ? undo.TargetBefore.LastTouchedAt : nowTarget.LastTouchedAt;
            if (remaining.Count != nowTarget.SourceIds.Count || targetNewest != nowTarget.NewestSourceAt
                || targetTouched != nowTarget.LastTouchedAt)
                Save(nowTarget with { SourceIds = remaining, NewestSourceAt = targetNewest, LastTouchedAt = targetTouched }, TaskEventCause.Undo);
            foreach (var seq in undo.TargetCommentSeqs) store.DeleteComment(undo.TargetId, seq);

            var restoredSource = Restore(undo.SourceBefore);
            if (undo.MovedSourceIds.Count > 0)
            {
                var current = restoredSource.SourceIds.ToHashSet(StringComparer.Ordinal);
                var back = undo.SourceBefore.SourceIds
                    .Where(s => current.Contains(s) || (movedSet.Contains(s) && store.FindBySourceId(s) is null))
                    .Concat(restoredSource.SourceIds.Where(s => !undo.SourceBefore.SourceIds.Contains(s))).ToList();
                if (!back.SequenceEqual(restoredSource.SourceIds)) Save(restoredSource with { SourceIds = back }, TaskEventCause.Undo);
            }
            store.DeleteComment(undo.SourceId, undo.SourceCommentSeq);
            return true;
        });
    }

    private long AppendOwnerComment(Guid taskId, string text) => store.AppendEvent(new TaskEvent
    {
        TaskId = taskId, At = UtcNow, Kind = TaskEventKind.Comment, Cause = TaskEventCause.Owner,
        Text = CaptureText.Cut(text, CaptureText.NotesLength, CaptureText.CutMarker),
    });
}
