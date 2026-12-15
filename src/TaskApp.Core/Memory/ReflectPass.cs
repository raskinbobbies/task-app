namespace TaskApp.Core;

/// <summary>One reflect call (<c>ReflectPrompt.RunAsync</c> in Extraction): Core can't reference the model code.</summary>
/// <param name="ContactNames">Every contact's name, for the check that keeps names out of topics.</param>
public delegate Task<ReflectResult> ReflectCall(
    IReadOnlyList<ReflectTask> batch, IReadOnlyList<MemoryEntry> notes, Func<NoteFields, bool> isDeleted,
    IReadOnlyList<string> ContactNames, CancellationToken cancellationToken);

/// <param name="Stopped">Why the pass ended before its work was done (<c>paused</c>, <c>reset</c>, <c>cap</c>, or the
/// hold reason); null when it ran out of tasks or batches.</param>
public sealed record ReflectPassResult(int Batches, int Tasks, int Added, int Merged, string? Stopped);

/// <summary>
/// One learning pass (docs/CONTACTS-PROFILE.md, "Learning: the reflect pass (v2)"): the undo sweep, then up to
/// <see cref="MaxBatches"/> batches of acted tasks, each through the reflect call and stored in one transaction that
/// moves the watermark past it. Cancelling (pause, Reset, exit) throws between or inside a call and leaves everything
/// stored so far consistent: the watermark is only ever past batches that were stored whole. Logs counts, never text.
/// </summary>
/// <param name="hold">Asked before every batch, the first too: a reason to stop now (mail waiting, the run policy),
/// or null.</param>
public sealed class ReflectPass(MemoryStore memory, ReflectCall call, Func<string?>? hold = null, Action<string>? log = null)
{
    public const int MaxBatches = 3;
    public const int MaxAdds = 6;

    public async Task<ReflectPassResult> RunAsync(CancellationToken cancellationToken)
    {
        var start = memory.State();
        memory.SweepUndone(); // even while paused: undone actions shouldn't keep notes alive
        if (start.Paused) return new(0, 0, 0, 0, "paused");

        var picked = memory.SelectActed();
        // 24 tasks, and on past the tie when the 24th shares its time with the next: the watermark is a time, and a
        // task at a time it has passed would never be read.
        var take = Math.Min(picked.Count, MaxBatches * ReflectBatch.MaxTasks);
        while (take > 0 && take < picked.Count && picked[take].At == picked[take - 1].At) take++;
        var batches = Chunks(picked.Take(take).ToList());
        var names = memory.ContactNames();
        var (tasks, added, merged, ran) = (0, 0, 0, 0);
        string? stopped = null;

        foreach (var (batch, i) in batches.Select((b, i) => (b, i)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (memory.State().Paused) { stopped = "paused"; break; }
            if (hold?.Invoke() is { } why) { stopped = why; break; }

            var result = await call(batch, memory.All(), n => memory.IsDeleted(n), names, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested(); // a cancelled pass stores nothing from this batch

            var next = i + 1 < batches.Count ? batches[i + 1][0].At : picked.Skip(take).FirstOrDefault()?.At;
            var stored = memory.StoreLearned(
                batch, result.Notes, MaxAdds - added, Mark(batch, next), tasks + batch.Count, start.ResetAt);
            if (stored.Aborted) { stopped = "reset"; break; }
            (tasks, added, merged, ran) = (tasks + batch.Count, added + stored.Added, merged + stored.Merged, ran + 1);
            log?.Invoke($"reflect batch: {batch.Count} tasks, {result.Notes.Count} notes passed the checks "
                        + $"({Counts(result.Rejected.ToDictionary(r => r.Key.ToString(), r => r.Value))} rejected), "
                        + $"{stored.Added} added, {stored.Merged} reinforced ({Counts(stored.Skipped)} not stored)");
            if (added >= MaxAdds) { stopped = "cap"; break; }
        }
        return new(ran, tasks, added, merged, stopped);
    }

    /// <summary>Batches of up to 8 in time order. A last batch of one task takes one from the batch before it (7 and
    /// 2), so no task waits alone and a tie across a batch edge still ends the pass.</summary>
    private static List<IReadOnlyList<ReflectTask>> Chunks(IReadOnlyList<ReflectTask> tasks)
    {
        var chunks = tasks.Chunk(ReflectBatch.MaxTasks).Select(c => c.ToList()).ToList();
        if (chunks.Count >= 2 && chunks[^1].Count == 1)
        {
            chunks[^1].Insert(0, chunks[^2][^1]);
            chunks[^2].RemoveAt(chunks[^2].Count - 1);
        }
        return chunks.Where(c => c.Count >= 2).Select(c => (IReadOnlyList<ReflectTask>)c).ToList();
    }

    /// <summary>The watermark after a batch: its last time, unless the next batch starts at that same time, when it is
    /// the last earlier one (null if there is none), so a task with an equal time isn't passed over.</summary>
    private static DateTimeOffset? Mark(IReadOnlyList<ReflectTask> batch, DateTimeOffset? next)
    {
        var last = batch.Max(t => t.At);
        if (next is not { } n || n > last) return last;
        return batch.Where(t => t.At < last).Select(t => (DateTimeOffset?)t.At).Max();
    }

    private static string Counts(IReadOnlyDictionary<string, int> counts) =>
        counts.Count == 0 ? "none" : string.Join(", ", counts.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key} {c.Value}"));
}
