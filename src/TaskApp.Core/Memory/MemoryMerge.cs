namespace TaskApp.Core;

/// <summary>
/// What a contact merge did to memory, in memory only, held by <see cref="MergeUndo"/>: the rows it changed as they
/// were (<see cref="Notes"/>, <see cref="Evidence"/>, <see cref="Tombstones"/>), so undo puts them back exactly, and
/// what it wrote (<see cref="After"/>, <see cref="TombstonesAdded"/>), so undo can see that nothing changed since.
/// </summary>
internal sealed record MemoryMove(
    IReadOnlyList<object[]> Notes, IReadOnlyList<object[]> Evidence, IReadOnlyList<object[]> Tombstones,
    IReadOnlyList<NoteState> After, IReadOnlyList<object[]> TombstonesAdded);

/// <summary>A note row as a merge left it, with its evidence rows (task, action, at).</summary>
internal sealed record NoteState(object[] Row, IReadOnlyList<object[]> Evidence);

public sealed partial class MemoryStore
{
    private const string NoteColumns =
        "id, kind, contact_id, topic, name, gloss, text, key, origin, pinned, strength, created_at, confirmed_at";
    private const string EvidenceColumns = "memory_id, task_id, action, at";

    /// <summary>
    /// Moves the notes and tombstones of <paramref name="from"/> to <paramref name="to"/>, re-keyed, before
    /// <paramref name="from"/> is deleted (its notes would cascade). A moved model or code note whose new key has a
    /// tombstone is dropped (the owner deleted it); a moved owner note clears that tombstone. A moved note whose key a
    /// note of <paramref name="to"/> holds folds into it: the row keeps the kept note's id and takes the fields and
    /// origin of the owner's note if only one of the two is the owner's, else the kept note's; it gains the evidence of
    /// both, stays pinned if either was, and takes the stronger of the two strengths as of now. A tombstone whose new key
    /// a live note holds is dropped. Inside the caller's transaction.
    /// </summary>
    internal MemoryMove MoveContact(Guid from, Guid to) => store.Atomic(() =>
    {
        var now = clock.GetUtcNow();
        var rows = Rows($"SELECT {NoteColumns} FROM memory WHERE contact_id = $id;", ("$id", from.ToString()));
        var before = new List<object[]>(rows);
        var evidence = rows.SelectMany(EvidenceOf).ToList(); // before anything changes
        var tombstones = new List<object[]>();
        var surviving = new List<string>();
        foreach (var row in rows)
        {
            var id = (string)row[0];
            if (row[7] is not string oldKey)
            {
                Exec("UPDATE memory SET contact_id = $to WHERE id = $id;", ("$to", to.ToString()), ("$id", id));
                surviving.Add(id);
                continue;
            }
            var key = MemoryText.Rekey(oldKey, to);
            var moved = Notes("WHERE id = $id", ("$id", id)).Single();
            var held = Notes("WHERE key = $key", ("$key", key)).SingleOrDefault();
            if (held is null)
            {
                if (IsDeleted(key))
                {
                    if (moved.Origin != MemoryOrigin.Owner)
                    {
                        Remove(moved.Id);
                        continue;
                    }
                    tombstones.AddRange(Rows("SELECT key, deleted_at FROM memory_tombstones WHERE key = $key;", ("$key", key)));
                    Exec("DELETE FROM memory_tombstones WHERE key = $key;", ("$key", key));
                }
                Exec("UPDATE memory SET contact_id = $to, key = $key WHERE id = $id;",
                    ("$to", to.ToString()), ("$key", key), ("$id", id));
                surviving.Add(id);
                continue;
            }

            before.Add(Rows($"SELECT {NoteColumns} FROM memory WHERE id = $id;", ("$id", held.Id.ToString())).Single());
            evidence.AddRange(EvidenceOf([held.Id.ToString()]));
            var winner = moved.Origin == MemoryOrigin.Owner && held.Origin != MemoryOrigin.Owner ? moved : held;
            var pinned = held.Pinned || moved.Pinned;
            Exec($"""
                INSERT OR IGNORE INTO memory_evidence ({EvidenceColumns})
                SELECT $held, task_id, action, at FROM memory_evidence WHERE memory_id = $id;
                """, ("$held", held.Id.ToString()), ("$id", id));
            Remove(moved.Id); // first: the row below takes its key
            Write(held with
            {
                Fields = winner.Fields with { ContactId = to },
                Origin = winner.Origin,
                Pinned = pinned,
                Strength = Math.Max(Strength(held, now), Strength(moved, now)),
                ConfirmedAt = now,
            }, key);
            surviving.Add(held.Id.ToString());
        }

        var added = new List<object[]>();
        foreach (var row in Rows("SELECT key, deleted_at FROM memory_tombstones WHERE key LIKE '%|' || $id || '|%';",
                     ("$id", from.ToString())).Where(r => MemoryText.KeyContact((string)r[0]) == from))
        {
            tombstones.Add(row);
            var key = MemoryText.Rekey((string)row[0], to);
            Exec("DELETE FROM memory_tombstones WHERE key = $key;", ("$key", row[0]));
            if (Exec("""
                INSERT OR IGNORE INTO memory_tombstones (key, deleted_at)
                SELECT $key, $at WHERE NOT EXISTS (SELECT 1 FROM memory WHERE key = $key);
                """, ("$key", key), ("$at", row[1])) > 0)
                added.Add([key, row[1]]);
        }

        var after = surviving.Distinct().Select(id => State(id)!).ToList();
        return new MemoryMove(before, evidence, tombstones, after, added);
    });

    /// <summary>
    /// Whether <see cref="UndoMove"/> can put <paramref name="move"/> back: false once a note or tombstone the merge
    /// wrote has changed since (fields, origin, strength, pinned, times, evidence, a tombstone's time, or it is gone),
    /// or a key undo would restore is held by another note. Evidence lost with a deleted task doesn't count. Reads only.
    /// </summary>
    internal bool CanUndoMove(MemoryMove move) => store.Atomic(() =>
    {
        foreach (var state in move.After)
            if (State((string)state.Row[0]) is not { } now || !Same(now.Row, state.Row)
                || !SameSet(now.Evidence, state.Evidence.Where(e => TaskExists(Guid.Parse((string)e[0])))))
                return false;
        foreach (var row in move.TombstonesAdded)
            if (Rows("SELECT key, deleted_at FROM memory_tombstones WHERE key = $key;", ("$key", row[0]))
                    .SingleOrDefault() is not { } now || !Same(now, row))
                return false;
        var ids = move.Notes.Select(r => (string)r[0]).ToHashSet();
        return move.Notes.Where(r => r[7] is string).All(r =>
            Rows("SELECT id FROM memory WHERE key = $key;", ("$key", r[7])).All(h => ids.Contains((string)h[0])));
    });

    /// <summary>Puts back what <see cref="MoveContact"/> changed; only after <see cref="CanUndoMove"/>. The folded
    /// contact must exist again. Evidence for a task deleted since is left out.</summary>
    internal void UndoMove(MemoryMove move) => store.Atomic(() =>
    {
        foreach (var row in move.TombstonesAdded) Exec("DELETE FROM memory_tombstones WHERE key = $key;", ("$key", row[0]));
        foreach (var row in move.Tombstones)
            Exec("INSERT OR REPLACE INTO memory_tombstones (key, deleted_at) VALUES ($k, $at);", ("$k", row[0]), ("$at", row[1]));
        foreach (var row in move.Notes) Remove(Guid.Parse((string)row[0])); // its evidence cascades
        var names = NoteColumns.Split(", ");
        foreach (var row in move.Notes)
            Exec($"INSERT INTO memory ({NoteColumns}) VALUES ({string.Join(", ", names.Select(n => "$" + n))});",
                names.Select((n, i) => ("$" + n, row[i])).ToArray());
        foreach (var row in move.Evidence)
            Exec($"""
                INSERT OR IGNORE INTO memory_evidence ({EvidenceColumns}) SELECT $m, $t, $a, $at
                WHERE EXISTS (SELECT 1 FROM tasks WHERE id = $t) AND EXISTS (SELECT 1 FROM memory WHERE id = $m);
                """, ("$m", row[0]), ("$t", row[1]), ("$a", row[2]), ("$at", row[3]));
        return 0;
    });

    private NoteState? State(string id) =>
        Rows($"SELECT {NoteColumns} FROM memory WHERE id = $id;", ("$id", id)).SingleOrDefault() is { } row
            ? new NoteState(row, Rows("SELECT task_id, action, at FROM memory_evidence WHERE memory_id = $id;", ("$id", id)))
            : null;

    private static bool Same(object[] a, object[] b) => a.Length == b.Length && a.Zip(b).All(p => Equals(p.First, p.Second));

    private static bool SameSet(IEnumerable<object[]> a, IEnumerable<object[]> b)
    {
        static string Line(object[] r) => string.Join("|", r.Select(Convert.ToString));
        return a.Select(Line).Order().SequenceEqual(b.Select(Line).Order());
    }

    private List<object[]> EvidenceOf(object[] note) =>
        Rows($"SELECT {EvidenceColumns} FROM memory_evidence WHERE memory_id = $id;", ("$id", note[0]));

    private List<object[]> Rows(string sql, params (string Name, object Value)[] args) => Read(sql, r =>
    {
        var row = new object[r.FieldCount];
        r.GetValues(row);
        return row;
    }, args);
}
