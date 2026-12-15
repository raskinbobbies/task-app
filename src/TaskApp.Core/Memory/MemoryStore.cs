using Microsoft.Data.Sqlite;

namespace TaskApp.Core;

/// <summary>
/// The work memory in the <see cref="TaskStore"/> file (docs/CONTACTS-PROFILE.md, "Work memory"). Every call runs in
/// <see cref="TaskStore.Atomic{T}"/>. <paramref name="log"/> gets counts only: never note text, names or task text.
/// </summary>
public sealed partial class MemoryStore(TaskStore store, TimeProvider clock, Action<string>? log = null)
{
    public const int ModelCap = 60;
    public const int OwnerCap = 40;
    private const double NewStrength = 0.4;
    private const double Reinforcement = 0.2;
    private const double ForgetBelow = 0.15;
    private const double HalfLifeDays = 60;
    private const int EffortFactSupport = 3;
    public const int EffortFactCap = 10;

    private const string Columns =
        "id, kind, contact_id, topic, name, gloss, text, key, origin, pinned, strength, created_at, confirmed_at";

    /// <summary>
    /// Adds an owner's note or a learned one; effort facts come only from <see cref="Refresh"/>. Notes with the same
    /// key are one note. An owner add takes over that note and clears the key's tombstone. A model add needs evidence,
    /// is refused for a key the owner deleted, and never changes an owner's or pinned note. A <paramref name="weak"/> new
    /// note starts at half the strength, so it fades in about 25 days unless it is reinforced. A person note whose contact
    /// is gone, or a model add whose tasks are all gone, is <see cref="MemoryWrite.Missing"/>.
    /// </summary>
    public MemoryResult Add(
        NoteFields fields, MemoryOrigin origin, IReadOnlyList<MemoryEvidence>? evidence = null, bool weak = false)
    {
        if (origin == MemoryOrigin.Code) throw new ArgumentException("Code notes come from Refresh.", nameof(origin));
        fields = Check(fields);
        if (origin == MemoryOrigin.Model && (fields.Kind == MemoryKind.Role || evidence is not { Count: > 0 }))
            throw new ArgumentException("A learned note needs evidence and can't be a role.", nameof(fields));
        var key = MemoryText.Key(fields);
        var now = clock.GetUtcNow();
        return store.Atomic(() =>
        {
            if (!ContactExists(fields.ContactId)
                || (origin == MemoryOrigin.Model && !evidence!.Any(e => TaskExists(e.TaskId))))
                return new MemoryResult(MemoryWrite.Missing);
            var held = key is null ? null : Notes("WHERE key = $key", ("$key", key)).SingleOrDefault();
            if (origin == MemoryOrigin.Owner)
            {
                if (held?.Origin != MemoryOrigin.Owner && OwnerCount() >= OwnerCap) return new(MemoryWrite.Full, held?.Id);
                if (key is not null) Exec("DELETE FROM memory_tombstones WHERE key = $key;", ("$key", key));
            }
            else if (held is not null && (held.Origin == MemoryOrigin.Owner || held.Pinned))
                return new(MemoryWrite.Unchanged, held.Id);
            else if (held is null && IsDeleted(key!))
                return new MemoryResult(MemoryWrite.Deleted);

            var note = new MemoryNote
            {
                Id = held?.Id ?? Guid.NewGuid(),
                Fields = fields,
                Origin = origin,
                Pinned = held?.Pinned ?? false,
                Strength = origin == MemoryOrigin.Owner ? 1
                    : held is null ? (weak ? WeakStrength : NewStrength) : Math.Min(1, Strength(held, now) + Reinforcement),
                CreatedAt = held?.CreatedAt ?? now,
                ConfirmedAt = now,
            };
            Write(note, key);
            AddEvidence(note.Id, evidence ?? []);
            if (origin == MemoryOrigin.Model) Trim(now);
            if (held is not null) return new(MemoryWrite.Merged, note.Id);
            return Get(note.Id) is null ? new(MemoryWrite.Full) : new MemoryResult(MemoryWrite.Added, note.Id);
        });
    }

    /// <summary>
    /// The owner's edit: the note becomes theirs and keeps its evidence. A learned or code note with the new key gives
    /// way; another of the owner's refuses it (<see cref="MemoryWrite.Unchanged"/>). The kind can't change, and effort
    /// facts can't be edited. <see cref="MemoryWrite.Missing"/> when the note or its contact is gone.
    /// </summary>
    public MemoryResult Edit(Guid id, NoteFields fields)
    {
        fields = Check(fields);
        var key = MemoryText.Key(fields);
        return store.Atomic(() =>
        {
            if (Get(id) is not { } note || !ContactExists(fields.ContactId)) return new MemoryResult(MemoryWrite.Missing);
            if (note.Fields.Kind == MemoryKind.EffortFact)
                throw new InvalidOperationException("An effort fact is computed, not edited.");
            if (note.Fields.Kind != fields.Kind) throw new ArgumentException("An edit can't change the kind.", nameof(fields));
            var other = key is null ? null : Notes("WHERE key = $key", ("$key", key)).SingleOrDefault(n => n.Id != id);
            if (other?.Origin == MemoryOrigin.Owner) return new(MemoryWrite.Unchanged, other.Id);
            if (note.Origin != MemoryOrigin.Owner && OwnerCount() >= OwnerCap) return new(MemoryWrite.Full, id);
            if (other is not null) Remove(other.Id);
            if (key is not null) Exec("DELETE FROM memory_tombstones WHERE key = $key;", ("$key", key));
            Write(note with
            {
                Fields = fields, Origin = MemoryOrigin.Owner, Strength = 1, ConfirmedAt = clock.GetUtcNow(),
            }, key);
            return new(MemoryWrite.Merged, id);
        });
    }

    /// <summary>
    /// A pinned note doesn't decay or change. Pinning keeps the strength it has faded to, and unpinning fades it on
    /// from there. False if there is none.
    /// </summary>
    public bool SetPinned(Guid id, bool pinned) => store.Atomic(() =>
    {
        if (Get(id) is not { } note) return false;
        var now = clock.GetUtcNow();
        return Exec(
            "UPDATE memory SET pinned = $pinned, strength = $strength, confirmed_at = $now WHERE id = $id;",
            ("$pinned", pinned ? 1 : 0), ("$strength", Strength(note, now)), ("$now", TaskStore.Write(now)),
            ("$id", id.ToString())) > 0;
    });

    /// <summary>Deletes the note and remembers its key, so it isn't learned again. False if there is none.</summary>
    public bool Delete(Guid id) => store.Atomic(() =>
    {
        Exec("""
            INSERT OR REPLACE INTO memory_tombstones (key, deleted_at)
            SELECT key, $now FROM memory WHERE id = $id AND key IS NOT NULL;
            """, ("$now", TaskStore.Write(clock.GetUtcNow())), ("$id", id.ToString()));
        return Remove(id);
    });

    /// <summary>
    /// Forgets every learned and code note and the tombstones, and starts learning from now. The owner's notes stay
    /// unless <paramref name="alsoMine"/>.
    /// </summary>
    public void Reset(bool alsoMine = false) => store.Atomic(() =>
    {
        var notes = Exec(alsoMine ? "DELETE FROM memory;" : "DELETE FROM memory WHERE origin <> 'owner';");
        Exec("DELETE FROM memory_tombstones;");
        Exec("UPDATE memory_state SET watermark = $now, reset_at = $now;", ("$now", TaskStore.Write(clock.GetUtcNow())));
        log?.Invoke($"memory reset: {notes} notes removed");
        return true;
    });

    /// <summary>
    /// Recomputes the effort facts, then forgets: learned notes left without evidence or faded away, and the weakest
    /// over the cap. Pinned notes are left alone.
    /// </summary>
    public void Refresh() => store.Atomic(() =>
    {
        var (added, removed) = RefreshEffortFacts();
        var now = clock.GetUtcNow();
        var gone = Exec("""
            DELETE FROM memory WHERE origin = 'model' AND pinned = 0
                AND NOT EXISTS (SELECT 1 FROM memory_evidence WHERE memory_id = memory.id);
            """);
        foreach (var faded in Notes("WHERE origin = 'model' AND pinned = 0").Where(n => Strength(n, now) < ForgetBelow))
            gone += Remove(faded.Id) ? 1 : 0;
        gone += Trim(now);
        log?.Invoke($"memory: effort facts {added} added, {removed} removed; {gone} learned notes forgotten");
        return true;
    });

    public MemoryNote? Get(Guid id) =>
        store.Atomic(() => Notes("WHERE id = $id", ("$id", id.ToString())).SingleOrDefault());

    /// <summary>Every note, the owner's first, then pinned, then strongest.</summary>
    public IReadOnlyList<MemoryEntry> All() => store.Atomic(() =>
    {
        var now = clock.GetUtcNow();
        var names = Read("SELECT id, display_name FROM contacts;", r => (Id: Guid.Parse(r.GetString(0)), Name: r.GetString(1)))
            .ToDictionary(c => c.Id, c => c.Name);
        var evidence = Read(
            """
            SELECT e.memory_id, e.task_id, e.action, e.at, t.effort, t.model_effort IS NOT NULL
            FROM memory_evidence e JOIN tasks t ON t.id = e.task_id ORDER BY e.at DESC, e.task_id, e.action;
            """,
            r => (Note: Guid.Parse(r.GetString(0)),
                Evidence: new MemoryEvidence(Guid.Parse(r.GetString(1)),
                    MemoryText.Parse<MemoryAction>(r.GetString(2)), TaskStore.ReadTime(r, 3)!.Value),
                Effort: (Effort)r.GetInt32(4), Corrected: r.GetInt32(5) != 0))
            .ToLookup(e => e.Note);

        return Notes("")
            .OrderBy(n => n.Origin == MemoryOrigin.Owner ? 0 : n.Pinned ? 1 : 2)
            .ThenByDescending(n => Strength(n, now))
            .ThenBy(n => n.Origin) // on a tie a learned sentence says more than an effort fact
            .ThenByDescending(n => evidence[n.Id].Count())
            .ThenByDescending(n => n.ConfirmedAt)
            .ThenBy(n => MemoryText.Key(n.Fields), StringComparer.Ordinal)
            .Select(n =>
            {
                var rows = evidence[n.Id].ToList();
                var corrections = rows.Where(e => e.Evidence.Action == MemoryAction.Effort && e.Corrected)
                    .Select(e => e.Effort).ToList();
                var tasks = rows.Where(e => n.Fields.Kind == MemoryKind.NotMine
                        ? e.Evidence.Action is MemoryAction.Dropped or MemoryAction.NotMine
                        : e.Evidence.Action == MemoryAction.Done)
                    .Select(e => e.Evidence.TaskId).Distinct().Count();
                var name = n.Fields.ContactId is { } c ? names.GetValueOrDefault(c) : null;
                return new MemoryEntry(n, MemoryText.Sentence(n.Fields, name, corrections, tasks),
                    rows.Select(e => e.Evidence).ToList());
            })
            .ToList();
    });

    /// <summary>
    /// <see cref="All"/> without near-duplicates: of two notes sharing more than half of each one's tasks, only the
    /// stronger. Owner's and pinned notes always show.
    /// </summary>
    public IReadOnlyList<MemoryEntry> List()
    {
        var shown = new List<(MemoryEntry Entry, HashSet<Guid> Tasks)>();
        foreach (var entry in All())
        {
            var tasks = entry.Evidence.Select(e => e.TaskId).ToHashSet();
            var kept = entry.Note.Origin == MemoryOrigin.Owner || entry.Note.Pinned;
            if (kept || !shown.Any(s => s.Tasks.Count(tasks.Contains) * 2 > Math.Max(s.Tasks.Count, tasks.Count)))
                shown.Add((entry, tasks));
        }
        return shown.Select(s => s.Entry).ToList();
    }

    public MemoryState State() => store.Atomic(() => Read(
        "SELECT watermark, paused, last_run_at, last_run_tasks, reset_at FROM memory_state;",
        r => new MemoryState(TaskStore.ReadTime(r, 0), r.GetInt32(1) != 0, TaskStore.ReadTime(r, 2), r.GetInt32(3),
            TaskStore.ReadTime(r, 4))).Single());

    public void SetPaused(bool paused) =>
        store.Atomic(() => Exec("UPDATE memory_state SET paused = $paused;", ("$paused", paused ? 1 : 0)));

    /// <summary>A learning pass ran now. The watermark only moves forward; null leaves it.</summary>
    public void RecordRun(DateTimeOffset? watermark, int tasks) => store.Atomic(() => Exec(
        """
        UPDATE memory_state SET last_run_at = $now, last_run_tasks = $tasks,
            watermark = CASE WHEN $mark IS NULL OR watermark >= $mark THEN watermark ELSE $mark END;
        """,
        ("$now", TaskStore.Write(clock.GetUtcNow())), ("$tasks", tasks), ("$mark", TaskStore.Write(watermark))));

    /// <summary>
    /// A telling word (<see cref="MemoryText.IsCommon"/> ones are not) in 3 or more corrected summaries, all corrected
    /// to the same effort. At most <see cref="EffortFactCap"/> facts, pinned ones included, then by most tasks.
    /// </summary>
    private (int Added, int Removed) RefreshEffortFacts()
    {
        var since = State().ResetAt;
        var corrected = Read(
            "SELECT id, summary, effort, last_touched_at FROM tasks WHERE model_effort IS NOT NULL AND direction = 0;",
            r => (Id: Guid.Parse(r.GetString(0)), Summary: r.GetString(1), Effort: r.GetInt32(2),
                At: TaskStore.ReadTime(r, 3)!.Value))
            .Where(t => since is null || t.At > since);
        // By the stored key, not one made again from the fields: the rules for words may change.
        var held = Read("SELECT key, id, pinned FROM memory WHERE kind = 'effort_fact';",
                r => (Key: r.GetString(0), Id: Guid.Parse(r.GetString(1)), Pinned: r.GetInt32(2) != 0))
            .ToDictionary(n => n.Key);
        var facts = corrected
            .SelectMany(t => MemoryText.Words(t.Summary).Distinct()
                .Where(w => w.Any(char.IsLetter) && !MemoryText.IsCommon(w))
                .Select(w => (Word: w, Task: t)))
            .GroupBy(x => x.Word, x => x.Task)
            .Where(g => g.Count() >= EffortFactSupport && g.Select(t => t.Effort).Distinct().Count() == 1)
            .Select(g => (Key: MemoryText.Key(new NoteFields(MemoryKind.EffortFact, g.Key)), Word: g.Key, Tasks: g.ToList()))
            .Where(f => f.Key is not null && !(held.TryGetValue(f.Key, out var n) && n.Pinned) && !IsDeleted(f.Key))
            .DistinctBy(f => f.Key)
            .OrderByDescending(f => f.Tasks.Count).ThenByDescending(f => f.Tasks.Max(t => t.At))
            .ThenBy(f => f.Word, StringComparer.Ordinal)
            .Take(Math.Max(0, EffortFactCap - held.Values.Count(n => n.Pinned)))
            .ToDictionary(f => f.Key!);

        var now = clock.GetUtcNow();
        var (added, removed) = (0, 0);
        foreach (var (key, note) in held)
            if (!note.Pinned && !facts.ContainsKey(key))
                removed += Remove(note.Id) ? 1 : 0;
        foreach (var (key, fact) in facts)
        {
            var id = held.TryGetValue(key!, out var existing) ? existing.Id : Guid.NewGuid();
            if (existing.Key is null)
            {
                Write(new MemoryNote
                {
                    Id = id, Fields = new(MemoryKind.EffortFact, fact.Word), Origin = MemoryOrigin.Code,
                    Strength = NewStrength, CreatedAt = now, ConfirmedAt = now,
                }, key);
                added++;
            }
            Exec("DELETE FROM memory_evidence WHERE memory_id = $id;", ("$id", id.ToString()));
            AddEvidence(id, fact.Tasks.Select(t => new MemoryEvidence(t.Id, MemoryAction.Effort, t.At)));
        }
        return (added, removed);
    }

    /// <summary>Removes the weakest unpinned learned notes over the cap.</summary>
    private int Trim(DateTimeOffset now)
    {
        var learned = Notes("WHERE origin = 'model'");
        return learned.Where(n => !n.Pinned)
            .OrderBy(n => Strength(n, now)).ThenBy(n => n.ConfirmedAt)
            .Take(Math.Max(0, learned.Count - ModelCap))
            .Count(n => Remove(n.Id));
    }

    private static double Strength(MemoryNote note, DateTimeOffset now) =>
        note.Origin != MemoryOrigin.Model || note.Pinned
            ? note.Strength
            : note.Strength * Math.Pow(0.5, Math.Max(0, (now - note.ConfirmedAt).TotalDays) / HalfLifeDays);

    /// <summary>The fields trimmed, with only those the kind uses.</summary>
    private static NoteFields Check(NoteFields f)
    {
        if (f.Kind == MemoryKind.EffortFact) throw new ArgumentException("Effort facts come from Refresh.", nameof(f));
        var clean = f.Kind switch
        {
            MemoryKind.Role => new NoteFields(f.Kind, Text: Need(f.Text)),
            MemoryKind.Term => new NoteFields(f.Kind, Name: Need(f.Name), Gloss: Need(f.Gloss)),
            MemoryKind.Person => new NoteFields(f.Kind, Need(f.Topic),
                f.ContactId ?? throw new ArgumentException("A person note needs a contact.", nameof(f))),
            _ => new NoteFields(f.Kind, Need(f.Topic)),
        };
        if (clean.Kind != MemoryKind.Role && MemoryText.Key(clean) is null)
            throw new ArgumentException("The topic or name has no usable word.", nameof(f));
        return clean;

        static string Need(string? value) => string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("A note field is missing.", nameof(f))
            : value.Trim();
    }

    private void Write(MemoryNote n, string? key) => Exec($"""
        INSERT INTO memory ({Columns}) VALUES ($id, $kind, $contact, $topic, $name, $gloss, $text, $key, $origin,
            $pinned, $strength, $created, $confirmed)
        ON CONFLICT(id) DO UPDATE SET kind = $kind, contact_id = $contact, topic = $topic, name = $name,
            gloss = $gloss, text = $text, key = $key, origin = $origin, pinned = $pinned, strength = $strength,
            confirmed_at = $confirmed;
        """,
        ("$id", n.Id.ToString()), ("$kind", MemoryText.Stored(n.Fields.Kind)), ("$contact", Db(n.Fields.ContactId?.ToString())),
        ("$topic", Db(n.Fields.Topic)), ("$name", Db(n.Fields.Name)), ("$gloss", Db(n.Fields.Gloss)),
        ("$text", Db(n.Fields.Text)), ("$key", Db(key)), ("$origin", MemoryText.Stored(n.Origin)),
        ("$pinned", n.Pinned ? 1 : 0), ("$strength", n.Strength), ("$created", TaskStore.Write(n.CreatedAt)),
        ("$confirmed", TaskStore.Write(n.ConfirmedAt)));

    /// <summary>Evidence for a task that no longer exists is skipped.</summary>
    private void AddEvidence(Guid id, IEnumerable<MemoryEvidence> evidence)
    {
        foreach (var e in evidence)
            Exec("""
                INSERT OR IGNORE INTO memory_evidence (memory_id, task_id, action, at)
                SELECT $id, id, $action, $at FROM tasks WHERE id = $task;
                """,
                ("$id", id.ToString()), ("$task", e.TaskId.ToString()),
                ("$action", MemoryText.Stored(e.Action)), ("$at", TaskStore.Write(e.At)));
    }

    private IReadOnlyList<MemoryNote> Notes(string where, params (string Name, object Value)[] args) => Read(
        $"SELECT {Columns} FROM memory {where};",
        r => new MemoryNote
        {
            Id = Guid.Parse(r.GetString(0)),
            Fields = new NoteFields(
                MemoryText.Parse<MemoryKind>(r.GetString(1)),
                Text(r, 3), r.IsDBNull(2) ? null : Guid.Parse(r.GetString(2)), Text(r, 4), Text(r, 5), Text(r, 6)),
            Origin = MemoryText.Parse<MemoryOrigin>(r.GetString(8)),
            Pinned = r.GetInt32(9) != 0,
            Strength = r.GetDouble(10),
            CreatedAt = TaskStore.ReadTime(r, 11)!.Value,
            ConfirmedAt = TaskStore.ReadTime(r, 12)!.Value,
        },
        args);

    /// <summary>Only inside <see cref="TaskStore.Atomic{T}"/>, like <see cref="Exec"/>.</summary>
    private List<T> Read<T>(string sql, Func<SqliteDataReader, T> row, params (string Name, object Value)[] args)
    {
        using var cmd = store.Command(sql, args);
        using var r = cmd.ExecuteReader();
        var rows = new List<T>();
        while (r.Read()) rows.Add(row(r));
        return rows;
    }

    private int Exec(string sql, params (string Name, object Value)[] args) => store.Exec(sql, args);

    private bool Remove(Guid id) => Exec("DELETE FROM memory WHERE id = $id;", ("$id", id.ToString())) > 0;

    /// <summary>True when the owner deleted a note with these fields' key, so a learned one may not come back.
    /// A key that holds every word of a deleted one (same kind and contact, accents folded) counts as deleted too, so
    /// "prícing proposals" or "pricing proposals Northgate" can't bring "pricing proposals" back. Keys are unchanged.</summary>
    public bool IsDeleted(NoteFields fields) =>
        MemoryText.Key(fields) is { } key && store.Atomic(() => IsDeleted(key)
            || Read("SELECT key FROM memory_tombstones;", r => r.GetString(0)).Any(t => MemoryText.Covers(key, t)));

    private bool IsDeleted(string key) =>
        Read("SELECT 1 FROM memory_tombstones WHERE key = $key;", _ => true, ("$key", key)).Count > 0;

    private bool ContactExists(Guid? id) => id is null ||
        Read("SELECT 1 FROM contacts WHERE id = $id;", _ => true, ("$id", id.Value.ToString())).Count > 0;

    private bool TaskExists(Guid id) =>
        Read("SELECT 1 FROM tasks WHERE id = $id;", _ => true, ("$id", id.ToString())).Count > 0;

    private long OwnerCount() =>
        Read("SELECT COUNT(*) FROM memory WHERE origin = 'owner';", r => r.GetInt64(0)).Single();

    private static object Db(string? value) => (object?)value ?? DBNull.Value;

    private static string? Text(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
}
