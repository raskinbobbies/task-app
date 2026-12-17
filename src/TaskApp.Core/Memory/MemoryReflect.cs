namespace TaskApp.Core;

/// <summary>What <see cref="MemoryStore.StoreLearned"/> did with one batch. Counts only, never note text.</summary>
/// <param name="Aborted">Reset ran since the pass started: nothing was written.</param>
/// <param name="Skipped">Candidates not stored, by reason (<c>shared-sender</c>, <c>first-time</c>, <c>cap</c>, <c>tombstone</c>, <c>kept</c>, <c>gone</c>, <c>full</c>).</param>
public sealed record StoredBatch(int Added, int Merged, IReadOnlyDictionary<string, int> Skipped, bool Aborted = false);

/// <summary>
/// The store side of the reflect pass (docs/CONTACTS-PROFILE.md, "Learning: the reflect pass"): which acted tasks feed
/// a pass, the undo sweep, and storing checked notes with the poisoning rules that need the task history.
/// </summary>
public sealed partial class MemoryStore
{
    /// <summary>A contact is established for a note when it has a task, outside the note's evidence, asked this long
    /// before its earliest evidence task. Evidence from fewer than two such contacts makes a weak new note.</summary>
    public static readonly TimeSpan EstablishedAfter = TimeSpan.FromDays(7);

    private const double WeakStrength = 0.2;

    /// <summary>
    /// Acted tasks a pass can learn from, oldest first (<see cref="TaskItem.LastTouchedAt"/>, then id): Done, Dropped
    /// ("not mine" when flagged) or with the effort corrected, touched after the watermark and the last Reset, and
    /// without evidence yet for that action. Evidence of code notes (effort facts) doesn't count, or it would hide
    /// corrected tasks from the pass. Tasks snoozed 3 or more times are not selected: no note kind accepts them.
    /// </summary>
    public IReadOnlyList<ReflectTask> SelectActed(int limit = int.MaxValue) => store.Atomic(() =>
    {
        var state = State();
        var since = new[] { state.Watermark, state.ResetAt }.Max();
        var used = Read(
            "SELECT e.task_id, e.action FROM memory_evidence e JOIN memory m ON m.id = e.memory_id WHERE m.origin <> 'code';",
            r => (r.GetString(0), r.GetString(1))).ToHashSet();
        // Direction 0 only: waiting-on-others tasks never feed memory (docs/SENT-ITEMS.md, F7).
        return Read(
                $"""
                SELECT t.id, t.state, t.not_mine, t.effort, t.model_effort, t.contact_id, t.summary, t.last_touched_at,
                       c.display_name
                FROM tasks t LEFT JOIN contacts c ON c.id = t.contact_id
                WHERE t.direction = 0
                  AND (t.state = {(int)TaskState.Done} OR (t.state = {(int)TaskState.Dropped} AND t.not_mine = 1) OR t.model_effort IS NOT NULL)
                  AND ($since IS NULL OR t.last_touched_at > $since)
                ORDER BY t.last_touched_at, t.id;
                """,
                r => new ReflectTask(
                    Guid.Parse(r.GetString(0)),
                    (TaskState)r.GetInt32(1) switch
                    {
                        TaskState.Done => MemoryAction.Done,
                        TaskState.Dropped => r.GetInt32(2) != 0 ? MemoryAction.NotMine : MemoryAction.Dropped,
                        _ => null,
                    },
                    (Effort)r.GetInt32(3), r.IsDBNull(4) ? null : (Effort)r.GetInt32(4),
                    r.IsDBNull(5) ? null : Guid.Parse(r.GetString(5)), r.GetString(6), TaskStore.ReadTime(r, 7)!.Value,
                    r.IsDBNull(8) ? null : r.GetString(8)),
                ("$since", TaskStore.Write(since)))
            .Where(t => t.Actions.Any(a => !used.Contains((t.TaskId.ToString(), MemoryText.Stored(a)))))
            .Take(limit).ToList();
    });

    /// <summary>
    /// First time learning is on: the watermark becomes now, so the pass learns from tasks acted on from here, not from
    /// the whole history. Does nothing once there is a watermark (or after a Reset, which sets one).
    /// </summary>
    public void BeginLearning() => store.Atomic(() => Exec(
        "UPDATE memory_state SET watermark = $now WHERE watermark IS NULL;", ("$now", TaskStore.Write(clock.GetUtcNow()))));

    /// <summary>Every contact's name, for the checks that keep a name out of a topic.</summary>
    public IReadOnlyList<string> ContactNames() =>
        store.Atomic(() => Read("SELECT display_name FROM contacts;", r => r.GetString(0)));

    /// <summary>
    /// Deletes evidence whose task no longer matches its action (Done or Dropped undone, "not mine" taken back, effort
    /// reset), then forgets what is left without evidence (<see cref="Refresh"/>). Returns the evidence removed.
    /// </summary>
    public int SweepUndone() => store.Atomic(() =>
    {
        var removed = Exec($"""
            DELETE FROM memory_evidence WHERE
                (action = 'done' AND task_id IN (SELECT id FROM tasks WHERE state <> {(int)TaskState.Done}))
                OR (action = 'dropped' AND task_id IN (SELECT id FROM tasks WHERE state <> {(int)TaskState.Dropped}))
                OR (action = 'not_mine' AND task_id IN
                    (SELECT id FROM tasks WHERE state <> {(int)TaskState.Dropped} OR not_mine = 0))
                OR (action = 'effort' AND task_id IN (SELECT id FROM tasks WHERE model_effort IS NULL));
            """);
        Refresh();
        log?.Invoke($"memory: {removed} evidence rows undone");
        return removed;
    });

    /// <summary>
    /// Stores one batch's checked notes in one transaction, with the watermark moved past the batch, so a batch is
    /// stored whole or not at all. On top of <see cref="Add"/>:
    /// a reinforcement of a <c>work</c>, <c>not_mine</c> or <c>term</c> note whose evidence shares a sender with the
    /// note's own evidence doesn't count (a <c>person</c> note's evidence is one sender by definition); a new
    /// <c>work</c> or <c>not_mine</c> note whose evidence lacks 2 established contacts (<see cref="EstablishedAfter"/>)
    /// is weak, and doesn't reinforce; notes with established evidence go first under the <paramref name="addsLeft"/>
    /// cap; nothing is pinned. Does nothing when Reset ran since <paramref name="resetAt"/>.
    /// </summary>
    /// <param name="mark">The watermark after this batch; null leaves it.</param>
    /// <param name="tasksSoFar">Tasks this pass has read, for <see cref="MemoryState.LastRunTasks"/>.</param>
    public StoredBatch StoreLearned(
        IReadOnlyList<ReflectTask> batch, IReadOnlyList<LearnedNote> notes, int addsLeft, DateTimeOffset? mark,
        int tasksSoFar, DateTimeOffset? resetAt) => store.Atomic(() =>
    {
        if (State().ResetAt != resetAt) return new StoredBatch(0, 0, new Dictionary<string, int>(), Aborted: true);
        var byTask = batch.ToDictionary(t => t.TaskId);
        var (added, merged, skipped) = (0, 0, new Dictionary<string, int>());
        void Skip(string why) => skipped[why] = skipped.GetValueOrDefault(why) + 1;

        var ranked = notes.Select(n =>
        {
            var tasks = n.Evidence.Where(e => byTask.ContainsKey(e.TaskId)).Select(e => byTask[e.TaskId])
                .DistinctBy(t => t.TaskId).ToList();
            return (Note: n, Tasks: tasks, Established: EstablishedContacts(tasks).Count,
                InBatch: tasks.Count == n.Evidence.Select(e => e.TaskId).Distinct().Count());
        }).OrderByDescending(x => x.Established >= 2).ToList();

        foreach (var (note, tasks, established, inBatch) in ranked)
        {
            if (!inBatch) { Skip("gone"); continue; }
            var key = MemoryText.Key(note.Fields);
            var held = key is null ? null : Notes("WHERE key = $key", ("$key", key)).SingleOrDefault();
            var weak = note.Fields.Kind is MemoryKind.Work or MemoryKind.NotMine && established < 2;
            if (held is null && addsLeft - added <= 0) { Skip("cap"); continue; }
            if (held is not null && weak) { Skip("first-time"); continue; }
            // A person note has one sender by definition, so only the others can be told apart.
            if (held is not null && note.Fields.Kind != MemoryKind.Person && SharesSender(held.Id, tasks)) { Skip("shared-sender"); continue; }
            try
            {
                switch (Add(note.Fields, MemoryOrigin.Model, note.Evidence, weak).Outcome)
                {
                    case MemoryWrite.Added: added++; break;
                    case MemoryWrite.Merged: merged++; break;
                    case MemoryWrite.Deleted: Skip("tombstone"); break;
                    case MemoryWrite.Unchanged: Skip("kept"); break;
                    case MemoryWrite.Missing: Skip("gone"); break;
                    default: Skip("full"); break;
                }
            }
            catch (ArgumentException) { Skip("gone"); }
        }
        RecordRun(mark, tasksSoFar);
        return new StoredBatch(added, merged, skipped);
    });

    /// <summary>Contacts among <paramref name="tasks"/> with an older task of their own (inside the transaction).</summary>
    private HashSet<Guid> EstablishedContacts(IReadOnlyList<ReflectTask> tasks)
    {
        var ids = tasks.Select(t => t.TaskId).ToHashSet();
        var established = new HashSet<Guid>();
        foreach (var group in tasks.Where(t => t.ContactId is not null).GroupBy(t => t.ContactId!.Value))
        {
            var asked = group.SelectMany(t => Read("SELECT asked_at FROM tasks WHERE id = $id;",
                r => TaskStore.ReadTime(r, 0)!.Value, ("$id", t.TaskId.ToString()))).ToList();
            if (asked.Count == 0) continue; // the tasks are gone
            var cutoff = asked.Min() - EstablishedAfter;
            if (Read("SELECT id FROM tasks WHERE contact_id = $c AND direction = 0 AND asked_at <= $cutoff;",
                    r => Guid.Parse(r.GetString(0)), ("$c", group.Key.ToString()), ("$cutoff", TaskStore.Write(cutoff)))
                .Any(id => !ids.Contains(id)))
                established.Add(group.Key);
        }
        return established;
    }

    private bool SharesSender(Guid noteId, IReadOnlyList<ReflectTask> tasks)
    {
        var senders = tasks.Select(t => t.ContactId).OfType<Guid>().ToHashSet();
        return senders.Count > 0 && Read(
                "SELECT DISTINCT t.contact_id FROM memory_evidence e JOIN tasks t ON t.id = e.task_id WHERE e.memory_id = $id AND t.contact_id IS NOT NULL;",
                r => Guid.Parse(r.GetString(0)), ("$id", noteId.ToString()))
            .Any(senders.Contains);
    }
}
