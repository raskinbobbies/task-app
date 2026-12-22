using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace TaskApp.Core;

/// <summary>
/// SQLite store for tasks. One connection, guarded by a lock. Schema version lives in <c>PRAGMA user_version</c>.
/// All times are stored as UTC ISO 8601 text, so they sort and compare correctly as strings.
/// </summary>
public sealed partial class TaskStore : IDisposable
{
    /// <summary>Migrations in order; index + 1 is the schema version they bring the file to.</summary>
    private static readonly string[] Migrations =
    [
        """
        CREATE TABLE tasks (
            id               TEXT PRIMARY KEY,
            summary          TEXT NOT NULL,
            requester        TEXT,
            source_kind      INTEGER NOT NULL,
            conversation_id  TEXT,
            created_at       TEXT NOT NULL,
            asked_at         TEXT NOT NULL,
            due_at           TEXT,
            effort           INTEGER NOT NULL,
            state            INTEGER NOT NULL,
            snoozed_until    TEXT,
            last_surfaced_at TEXT,
            last_touched_at  TEXT NOT NULL,
            chased_at        TEXT,
            closed_at        TEXT,
            not_mine         INTEGER NOT NULL DEFAULT 0,
            notes            TEXT
        );
        CREATE INDEX ix_tasks_conversation ON tasks(conversation_id);
        CREATE INDEX ix_tasks_state ON tasks(state);
        CREATE TABLE task_sources (
            source_id TEXT PRIMARY KEY,
            task_id   TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
            ordinal   INTEGER NOT NULL
        );
        CREATE INDEX ix_task_sources_task ON task_sources(task_id);
        """,
        // v2: the morning an end-of-day carry-over snoozed the task to (TaskItem.CarriedOverTo).
        "ALTER TABLE tasks ADD COLUMN carried_over_to TEXT;",
        // v3: when a flag reopened a closed task (TaskItem.FlaggedAt).
        "ALTER TABLE tasks ADD COLUMN flagged_at TEXT;",
        // v4: contacts (Contacts/ContactStore) and their task columns (docs/CONTACTS-PROFILE.md, "Data model").
        """
        CREATE TABLE contacts (
            id           TEXT PRIMARY KEY,
            display_name TEXT NOT NULL,
            is_owner     INTEGER NOT NULL DEFAULT 0,
            shared       INTEGER NOT NULL DEFAULT 0,
            weight       REAL CHECK (weight > 0),
            confirmed    INTEGER NOT NULL DEFAULT 0,
            created_at   TEXT NOT NULL,
            updated_at   TEXT NOT NULL
        );
        CREATE UNIQUE INDEX ux_contacts_owner ON contacts(is_owner) WHERE is_owner = 1;
        CREATE TABLE contact_keys (
            kind       TEXT NOT NULL CHECK (kind IN ('address', 'alias', 'name')),
            norm       TEXT NOT NULL,
            value      TEXT NOT NULL,
            contact_id TEXT NOT NULL REFERENCES contacts(id) ON DELETE CASCADE,
            origin     TEXT NOT NULL CHECK (origin IN ('auto', 'owner')),
            added_at   TEXT NOT NULL,
            PRIMARY KEY (kind, norm, contact_id)
        );
        CREATE UNIQUE INDEX ux_contact_keys_one_holder ON contact_keys(kind, norm) WHERE kind IN ('address', 'alias');
        CREATE INDEX ix_contact_keys_contact ON contact_keys(contact_id);
        CREATE TABLE contact_not_same (
            a          TEXT NOT NULL REFERENCES contacts(id) ON DELETE CASCADE,
            b          TEXT NOT NULL REFERENCES contacts(id) ON DELETE CASCADE,
            decided_at TEXT NOT NULL,
            PRIMARY KEY (a, b),
            CHECK (a < b)
        );
        CREATE INDEX ix_contact_not_same_b ON contact_not_same(b);
        CREATE TABLE meta (key TEXT NOT NULL PRIMARY KEY, value TEXT);
        -- The ContactKeys rules the stored norms were made with, so a later change to them can redo old keys.
        INSERT INTO meta (key, value) VALUES ('contact_keys_norm', '1');
        ALTER TABLE tasks ADD COLUMN contact_id TEXT REFERENCES contacts(id) ON DELETE SET NULL;
        ALTER TABLE tasks ADD COLUMN requester_address TEXT;
        ALTER TABLE tasks ADD COLUMN owner_snoozes INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE tasks ADD COLUMN model_effort INTEGER;
        CREATE INDEX ix_tasks_contact ON tasks(contact_id);
        """,
        // v5: work memory (Memory/MemoryStore; docs/CONTACTS-PROFILE.md, "Work memory").
        """
        CREATE TABLE memory (
            id           TEXT NOT NULL PRIMARY KEY,
            kind         TEXT NOT NULL CHECK (kind IN ('role', 'work', 'person', 'not_mine', 'term', 'effort_fact')),
            contact_id   TEXT REFERENCES contacts(id) ON DELETE CASCADE,
            topic        TEXT,
            name         TEXT,
            gloss        TEXT,
            text         TEXT,
            key          TEXT UNIQUE,
            origin       TEXT NOT NULL CHECK (origin IN ('owner', 'model', 'code')),
            pinned       INTEGER NOT NULL DEFAULT 0,
            strength     REAL NOT NULL,
            created_at   TEXT NOT NULL,
            confirmed_at TEXT NOT NULL
        );
        CREATE INDEX ix_memory_contact ON memory(contact_id);
        CREATE TABLE memory_evidence (
            memory_id TEXT NOT NULL REFERENCES memory(id) ON DELETE CASCADE,
            task_id   TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
            action    TEXT NOT NULL,
            at        TEXT NOT NULL,
            PRIMARY KEY (memory_id, task_id, action)
        );
        CREATE INDEX ix_memory_evidence_task ON memory_evidence(task_id);
        CREATE TABLE memory_tombstones (key TEXT NOT NULL PRIMARY KEY, deleted_at TEXT NOT NULL);
        CREATE TABLE memory_state (
            id             INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
            watermark      TEXT,
            paused         INTEGER NOT NULL DEFAULT 0,
            last_run_at    TEXT,
            last_run_tasks INTEGER NOT NULL DEFAULT 0,
            reset_at       TEXT
        );
        INSERT INTO memory_state (id) VALUES (1);
        -- The MemoryText.Words rules the stored keys were made with, so a later change to them can redo old keys.
        INSERT INTO meta (key, value) VALUES ('memory_keys_norm', '1');
        """,
        // v6: received time of the newest source message (TaskItem.NewestSourceAt). Old rows: the later of when it was
        // asked and its last chaser (times are fixed-format UTC text, so MAX compares them right).
        """
        ALTER TABLE tasks ADD COLUMN newest_source_at TEXT;
        UPDATE tasks SET newest_source_at = MAX(asked_at, COALESCE(chased_at, asked_at));
        """,
        // v7: task status and history (docs/TASK-UPDATES.md). The backfill rebuilds what the old columns still say,
        // with cause 'backfill': created (first source, received when asked); later sources at created_at with no
        // received time, except the newest one when its time is the last chaser's; the last chaser (a follow-up);
        // the reopen at flagged_at; the close at closed_at. Lost for good: past snoozes, due/summary/effort changes,
        // merge times and earlier state changes. Rows within a task are inserted in time order, so seq reads in order.
        """
        -- 0 none, 1 in progress, 2 waiting on someone. Checked in code, so a later status needs no table rebuild.
        ALTER TABLE tasks ADD COLUMN progress INTEGER NOT NULL DEFAULT 0;
        CREATE TABLE task_events (
            seq       INTEGER PRIMARY KEY AUTOINCREMENT,
            task_id   TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
            at        TEXT NOT NULL,
            kind      TEXT NOT NULL CHECK (kind IN ('created', 'source_added', 'reopened', 'state', 'due', 'snooze',
                                                    'effort', 'summary', 'requester', 'notes', 'progress', 'comment')),
            cause     TEXT NOT NULL CHECK (cause IN ('owner', 'mail', 'sweep', 'undo', 'backfill')),
            source_id TEXT,
            source_at TEXT,
            old       TEXT,
            new       TEXT,
            text      TEXT
        );
        CREATE INDEX ix_task_events_task ON task_events(task_id, seq);
        """ + BackfillV7,
        // v8: the v7 backfill again, for tasks made or changed by a build that had v7 but didn't write events yet
        // (between PR 1 and PR 2 of docs/TASK-UPDATES.md). It only fills tasks with no events at all.
        BackfillV7,
        // v9: close on reply (docs/SENT-ITEMS.md, "F6: close on reply"): when the owner last replied on a task's thread
        // and which sent mail it was (TaskItem.RepliedAt, ReplyId; null on old rows), and the replies read from Sent
        // Items, kept so one read before its task exists still counts. A reply is its entry id, thread and sent time;
        // rows older than 30 days are deleted by the code (ReplyRules.Keep).
        """
        ALTER TABLE tasks ADD COLUMN replied_at TEXT;
        ALTER TABLE tasks ADD COLUMN reply_id TEXT;
        CREATE TABLE owner_replies (
            entry_id        TEXT NOT NULL PRIMARY KEY,
            conversation_id TEXT NOT NULL,
            sent_at         TEXT NOT NULL,
            to_text         TEXT,
            read_at         TEXT NOT NULL
        );
        CREATE INDEX ix_owner_replies_conversation ON owner_replies(conversation_id, sent_at);
        CREATE INDEX ix_owner_replies_sent ON owner_replies(sent_at);
        -- Builds before this read the clock twice when they made a task, so last_touched_at ran a few microseconds past
        -- created_at: the owner had not acted. Made equal, as new tasks are, so "never acted on" (TaskItem.OwnerHasActed)
        -- holds for them too. A gap of a millisecond or more is left alone (the owner acted that fast: no).
        UPDATE tasks SET last_touched_at = created_at
        WHERE last_touched_at > created_at AND (julianday(last_touched_at) - julianday(created_at)) < 1.0 / 86400000;
        """,
        // v10: waiting on others (docs/SENT-ITEMS.md, "F7: waiting on others"): a direction on every task (0 owed by
        // the owner, every existing row; 1 waiting on someone), and for waiting tasks when one next comes back
        // unanswered, how many times it has, and the latest reply from the person owing.
        """
        ALTER TABLE tasks ADD COLUMN direction INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE tasks ADD COLUMN chase_at TEXT;
        ALTER TABLE tasks ADD COLUMN chases INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE tasks ADD COLUMN answered_at TEXT;
        CREATE INDEX ix_tasks_direction_state ON tasks(direction, state);
        """,
        // v11: history for waiting on others (docs/SENT-ITEMS.md, S7b): four more event kinds, for changes to a task's
        // direction, next chase, chase count and answer. SQLite can't change a CHECK, so the table is rebuilt with every
        // row (seq kept, so the order carries on) and AUTOINCREMENT's high-water mark, so a deleted comment's seq is never
        // used again.
        """
        CREATE TABLE task_events_v11 (
            seq       INTEGER PRIMARY KEY AUTOINCREMENT,
            task_id   TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
            at        TEXT NOT NULL,
            kind      TEXT NOT NULL CHECK (kind IN ('created', 'source_added', 'reopened', 'state', 'due', 'snooze',
                                                    'effort', 'summary', 'requester', 'notes', 'progress', 'comment',
                                                    'direction', 'chase', 'chases', 'answered')),
            cause     TEXT NOT NULL CHECK (cause IN ('owner', 'mail', 'sweep', 'undo', 'backfill')),
            source_id TEXT,
            source_at TEXT,
            old       TEXT,
            new       TEXT,
            text      TEXT
        );
        INSERT INTO task_events_v11 (seq, task_id, at, kind, cause, source_id, source_at, old, new, text)
        SELECT seq, task_id, at, kind, cause, source_id, source_at, old, new, text FROM task_events ORDER BY seq;
        INSERT INTO sqlite_sequence (name, seq)
        SELECT 'task_events_v11', seq FROM sqlite_sequence WHERE name = 'task_events'
            AND NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = 'task_events_v11');
        UPDATE sqlite_sequence SET seq = (SELECT MAX(seq) FROM sqlite_sequence WHERE name IN ('task_events', 'task_events_v11'))
        WHERE name = 'task_events_v11';
        DROP TABLE task_events;
        ALTER TABLE task_events_v11 RENAME TO task_events;
        CREATE INDEX ix_task_events_task ON task_events(task_id, seq);
        """,
        // v12: items pasted from Copilot (docs/COPILOT.md, "The proposals table"): what the owner hasn't decided yet,
        // and what they decided, so a dismissed item isn't proposed again. Dates are YYYY-MM-DD text as Copilot gave
        // them; raw is set only for lines Task couldn't read. Decided rows are deleted after 60 days by the code.
        """
        CREATE TABLE copilot_proposals (
            key           TEXT NOT NULL PRIMARY KEY,
            status        TEXT NOT NULL CHECK (status IN ('pending', 'kept', 'merged', 'dismissed', 'unreadable', 'ignored')),
            summary       TEXT,
            requester     TEXT,
            from_owner    INTEGER NOT NULL DEFAULT 0,
            from_address  TEXT,
            source        TEXT,
            asked_on      TEXT,
            due_on        TEXT,
            due_text      TEXT,
            link          TEXT,
            match_task_id TEXT,
            like_summary  TEXT,
            like_at       TEXT,
            created_at    TEXT NOT NULL,
            decided_at    TEXT,
            raw           TEXT,
            -- Keys of reworded lines this card took in (one per line, wrapped in line breaks): sources on Keep or Same as.
            absorbed      TEXT,
            -- What those lines said, one per line, in the same order ("Copilot also said: …").
            also_said     TEXT,
            -- The key of the dismissed proposal this card looks like (like_summary is its text).
            like_key      TEXT
        );
        CREATE INDEX ix_copilot_proposals_status ON copilot_proposals(status, created_at);
        """,
        // v13: link from a new ask after Done to the closed Done owed task it follows (TaskItem.FollowsTaskId).
        "ALTER TABLE tasks ADD COLUMN follows_task_id TEXT REFERENCES tasks(id) ON DELETE SET NULL;",
        // v14: the Outlook entry id of the incoming reply behind TaskItem.AnsweredAt ("Open reply" on a waiting task).
        "ALTER TABLE tasks ADD COLUMN answered_id TEXT;",
        // v15: sent items already classified for auto timeline & status updates, so repeat sweeps (even after the
        // owner deletes a comment) never re-classify or re-add them.
        """
        CREATE TABLE IF NOT EXISTS sent_updates (
            entry_id     TEXT NOT NULL PRIMARY KEY,
            task_id      TEXT,
            processed_at TEXT NOT NULL
        );
        """,
        // v16: history for owner replies on open owed email tasks ('replied' event kind). SQLite can't alter a CHECK,
        // so task_events is rebuilt preserving every row's seq and AUTOINCREMENT's high-water mark (like v11).
        """
        CREATE TABLE task_events_v16 (
            seq       INTEGER PRIMARY KEY AUTOINCREMENT,
            task_id   TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
            at        TEXT NOT NULL,
            kind      TEXT NOT NULL CHECK (kind IN ('created', 'source_added', 'reopened', 'state', 'due', 'snooze',
                                                    'effort', 'summary', 'requester', 'notes', 'progress', 'comment',
                                                    'direction', 'chase', 'chases', 'answered', 'replied')),
            cause     TEXT NOT NULL CHECK (cause IN ('owner', 'mail', 'sweep', 'undo', 'backfill')),
            source_id TEXT,
            source_at TEXT,
            old       TEXT,
            new       TEXT,
            text      TEXT
        );
        INSERT INTO task_events_v16 (seq, task_id, at, kind, cause, source_id, source_at, old, new, text)
        SELECT seq, task_id, at, kind, cause, source_id, source_at, old, new, text FROM task_events ORDER BY seq;
        INSERT INTO sqlite_sequence (name, seq)
        SELECT 'task_events_v16', seq FROM sqlite_sequence WHERE name = 'task_events'
            AND NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = 'task_events_v16');
        UPDATE sqlite_sequence SET seq = (SELECT MAX(seq) FROM sqlite_sequence WHERE name IN ('task_events', 'task_events_v16'))
        WHERE name = 'task_events_v16';
        DROP TABLE task_events;
        ALTER TABLE task_events_v16 RENAME TO task_events;
        CREATE INDEX ix_task_events_task ON task_events(task_id, seq);
        """,
        // v17: user-defined task categories and optional task.category_id.
        """
        CREATE TABLE task_categories (
            id         TEXT PRIMARY KEY,
            name       TEXT NOT NULL COLLATE NOCASE UNIQUE,
            created_at TEXT NOT NULL
        );
        ALTER TABLE tasks ADD COLUMN category_id TEXT NULL REFERENCES task_categories(id) ON DELETE SET NULL;
        CREATE INDEX ix_tasks_category ON tasks(category_id);
        """,
        // v18: track whether the owner explicitly set or cleared a task's category (TaskItem.CategoryManual).
        // Existing categorized rows default to manual so user-tagged tasks stay protected and feed few-shot examples.
        """
        ALTER TABLE tasks ADD COLUMN category_manual INTEGER NOT NULL DEFAULT 0;
        UPDATE tasks SET category_manual = 1 WHERE category_id IS NOT NULL;
        """,
        // v19: org details of a contact, read lazily from Outlook's address book; org_checked_at null = not looked up.
        """
        ALTER TABLE contacts ADD COLUMN department TEXT;
        ALTER TABLE contacts ADD COLUMN job_title TEXT;
        ALTER TABLE contacts ADD COLUMN company TEXT;
        ALTER TABLE contacts ADD COLUMN manager_address TEXT;
        ALTER TABLE contacts ADD COLUMN org_checked_at TEXT;
        """,
        // v20: owner's short personal memo on a contact (Contact.Memo), nullable.
        "ALTER TABLE contacts ADD COLUMN memo TEXT;",
        // v21: the cached model gist of a task's first mail (TaskItem.MailGist), nullable.
        "ALTER TABLE tasks ADD COLUMN mail_gist TEXT NULL;",
        // v22: the model's one-sentence summary of a mail, keyed by mail id (never the mail body), bounded in size.
        """
        CREATE TABLE IF NOT EXISTS mail_summaries (
            mail_id    TEXT PRIMARY KEY,
            summary    TEXT NOT NULL,
            created_at TEXT NOT NULL
        );
        """,
        // v23: recent mail headers for the checked list.
        """
        CREATE TABLE IF NOT EXISTS checked_emails (
            mail_id        TEXT PRIMARY KEY,
            sender_name    TEXT NOT NULL,
            sender_address TEXT,
            subject        TEXT NOT NULL,
            received_at    TEXT NOT NULL,
            checked_at     TEXT NOT NULL,
            kind           TEXT NOT NULL,
            marked_read_at TEXT,
            is_first_run   INTEGER NOT NULL DEFAULT 0
        );
        """,

        // v24: first successful open from the checked list, independent of Outlook read state.
        "ALTER TABLE checked_emails ADD COLUMN opened_at TEXT;",
    ];

    public static int LatestVersion => Migrations.Length;

    /// <summary>The v7 history backfill; it skips any task that already has events, so running it again adds nothing.</summary>
    private const string BackfillV7 = """
        WITH src AS (
            SELECT task_id, source_id, ordinal,
                   ordinal = MIN(ordinal) OVER w AS first, ordinal = MAX(ordinal) OVER w AS last
            FROM task_sources WINDOW w AS (PARTITION BY task_id)
        ),
        chaser AS (
            SELECT t.id AS task_id, src.source_id FROM tasks t JOIN src ON src.task_id = t.id
            WHERE src.last AND NOT src.first AND t.chased_at = t.newest_source_at
        ),
        ev (r, rank, ord, task_id, at, kind, source_id, source_at, new) AS (
            SELECT t.rowid, 0, 0, t.id, t.created_at, 'created',
                   (SELECT source_id FROM src WHERE src.task_id = t.id AND src.first),
                   -- A reopen moved asked_at to the flagged mail's time: the first source's time is lost.
                   CASE WHEN t.flagged_at IS NULL THEN t.asked_at END, NULL
            FROM tasks t
            UNION ALL
            SELECT t.rowid, 1, src.ordinal, t.id, t.created_at, 'source_added', src.source_id, NULL, NULL
            FROM tasks t JOIN src ON src.task_id = t.id
            WHERE NOT src.first AND src.source_id NOT IN (SELECT source_id FROM chaser)
            UNION ALL
            SELECT t.rowid, 2, 0, t.id, t.chased_at, 'source_added',
                   (SELECT source_id FROM chaser WHERE chaser.task_id = t.id), t.chased_at, NULL
            FROM tasks t WHERE t.chased_at IS NOT NULL
            UNION ALL
            SELECT t.rowid, 3, 0, t.id, t.flagged_at, 'reopened', NULL, NULL, NULL
            FROM tasks t WHERE t.flagged_at IS NOT NULL
            UNION ALL
            SELECT t.rowid, 4, 0, t.id, t.closed_at, 'state', NULL, NULL,
                   CASE WHEN t.not_mine THEN 'not_mine' WHEN t.state = 3 THEN 'done' ELSE 'dropped' END
            FROM tasks t WHERE t.closed_at IS NOT NULL AND t.state IN (3, 4)
        )
        INSERT INTO task_events (task_id, at, kind, cause, source_id, source_at, new)
        SELECT task_id, at, kind, 'backfill', source_id, source_at, new FROM ev
        WHERE NOT EXISTS (SELECT 1 FROM task_events e WHERE e.task_id = ev.task_id)
        -- created first: created_at is when Task read the mail, so older mail read later has earlier times.
        ORDER BY r, rank = 0 DESC, at, rank, ord;
        """;

    private const string Columns =
        "id, summary, requester, source_kind, conversation_id, created_at, asked_at, due_at, effort, state, " +
        "snoozed_until, last_surfaced_at, last_touched_at, chased_at, closed_at, not_mine, notes, carried_over_to, flagged_at, " +
        "contact_id, requester_address, owner_snoozes, model_effort, newest_source_at, progress, replied_at, reply_id, " +
        "direction, chase_at, chases, answered_at, follows_task_id, answered_id, category_id, category_manual, mail_gist";

    private readonly SqliteConnection _db;
    private readonly object _gate = new();
    private SqliteTransaction? _tx;
    private List<Action>? _afterCommit;

    /// <summary>Raised after a committed save changes a task's <see cref="TaskState"/> (outside the store lock).</summary>
    public event Action<Guid, TaskState, TaskState>? TaskStateChanged;

    /// <summary>Raised after a committed save inserts a new task (outside the store lock).</summary>
    public event Action<TaskItem>? TaskCreated;

    private readonly string? _path;

    private readonly Func<string, long> _freeSpace;

    private TaskStore(string connectionString, string? path = null, Func<string, long>? freeSpace = null)
    {
        _path = path;
        _freeSpace = freeSpace ?? (p => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(p))!).AvailableFreeSpace);
        _db = new SqliteConnection(connectionString);
        try
        {
            _db.Open();
            // Wait up to 5 s when another handle briefly holds a SQLite lock instead of failing immediately.
            Exec("PRAGMA busy_timeout = 5000;");
            // Case and accents are folded in C#: SQLite's own lower() and LIKE only handle plain ASCII letters.
            _db.CreateFunction("task_fold", (string? text) => text is null ? null : TaskSearch.Fold(text), isDeterministic: true);
            // Deleted and overwritten text (a comment, a note, a contact) is zeroed in the file, not left readable in its
            // free space. Per connection, so it is set on every open, before anything is written.
            Exec("PRAGMA secure_delete = ON;");
            // Off while migrating, so a table-rebuild migration can't cascade deletes (the bundled SQLite starts with them
            // on). Set outside the migrations: the pragma is a no-op inside a transaction.
            Exec("PRAGMA foreign_keys = OFF;");
            var opened = SchemaVersion;
            Migrate();
            Exec("PRAGMA foreign_keys = ON;");
            // Enable WAL on file-backed databases (skip :memory:) if not already set, after schema check/migration so a
            // refused newer-schema file is never modified.
            if (_path is not null && !string.Equals(Scalar("PRAGMA journal_mode;") as string, "wal", StringComparison.OrdinalIgnoreCase))
                Exec("PRAGMA journal_mode = WAL;");
            // Only when this start had nothing to create or migrate, so the upgrade's own start keeps its backup. Before
            // the wipe, because removing them may free the room it needs.
            if (opened == LatestVersion) RemoveOldBackups();
            WipeOldFreeSpace(created: opened == 0);
        }
        catch
        {
            _db.Dispose(); // don't leave the file locked (Windows) when the schema is refused
            throw;
        }
    }

    /// <summary>Opens (or creates) the database file at <paramref name="path"/>.</summary>
    public static TaskStore Open(string path) => Open(path, null);

    /// <summary>For tests: <paramref name="freeSpace"/> stands in for the free bytes on the file's drive.</summary>
    internal static TaskStore Open(string path, Func<string, long>? freeSpace) =>
        new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString(), path, freeSpace);

    /// <summary>A private in-memory database, gone when disposed. For tests.</summary>
    public static TaskStore InMemory() => new("Data Source=:memory:");

    public int SchemaVersion
    {
        get { lock (_gate) return Convert.ToInt32(Scalar("PRAGMA user_version;"), CultureInfo.InvariantCulture); }
    }

    /// <summary>For tests: whether this connection checks foreign keys.</summary>
    internal bool ForeignKeysOn
    {
        get { lock (_gate) return Convert.ToInt32(Scalar("PRAGMA foreign_keys;"), CultureInfo.InvariantCulture) == 1; }
    }

    /// <summary>For tests: current SQLite journal mode (e.g. "wal" for file-backed stores, "memory" for in-memory).</summary>
    internal string JournalMode
    {
        get { lock (_gate) return Convert.ToString(Scalar("PRAGMA journal_mode;"), CultureInfo.InvariantCulture) ?? string.Empty; }
    }

    /// <summary>For tests: SQLite busy_timeout in milliseconds.</summary>
    internal int BusyTimeoutMs
    {
        get { lock (_gate) return Convert.ToInt32(Scalar("PRAGMA busy_timeout;"), CultureInfo.InvariantCulture); }
    }

    /// <summary>What opening this file did to it ("schema v6 -> v7 in 40 ms", "created at schema v7", "free space wiped
    /// in 30 ms", "removed old backups: task.db.v6.bak"), for the app log; null if nothing.</summary>
    public string? MigrationNote { get; private set; }

    private void Note(string note) => MigrationNote = MigrationNote is null ? note : $"{MigrationNote}; {note}";

    private void Migrate()
    {
        var version = SchemaVersion;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (version > LatestVersion)
            throw new InvalidOperationException(
                $"Database schema v{version} is newer than this app understands (v{LatestVersion}).");
        // A migration is one way: keep a copy of the old file, so an older Task (a downgrade) can be put back by hand.
        // Best effort: a full disk or a locked folder mustn't stop Task opening its data.
        var backupNote = version > 0 && version < LatestVersion && _path is not null ? KeepCopy(version) : null;
        for (var v = version; v < LatestVersion; v++)
        {
            using var tx = _db.BeginTransaction();
            _tx = tx;
            try
            {
                Exec(Migrations[v]);
                if (Scalar("PRAGMA foreign_key_check;") is not null)
                    throw new InvalidOperationException($"Migration to v{v + 1} broke a foreign key.");
                Exec($"PRAGMA user_version = {v + 1};");
                tx.Commit();
            }
            finally
            {
                _tx = null;
            }
        }
        if (version == 0)
            MigrationNote = $"created at schema v{LatestVersion}";
        else if (version < LatestVersion)
            MigrationNote = $"schema v{version} -> v{LatestVersion} in {clock.ElapsedMilliseconds} ms" +
                (backupNote is null ? "" : $"; {backupNote}");
    }

    /// <summary>How old a pre-upgrade copy must be, by its file time, before it is removed.</summary>
    private static readonly TimeSpan BackupKeptFor = TimeSpan.FromDays(7);

    /// <summary>How long a copy stands for the next try of the same upgrade (<see cref="KeepCopy"/>).</summary>
    private static readonly TimeSpan CopyCountsFor = TimeSpan.FromHours(24);

    /// <summary>
    /// The files beside the database that are copies of it: <c>task.db.v&lt;N&gt;.bak</c>, the dated
    /// <c>task.db.v&lt;N&gt;.&lt;yyyyMMddHHmmss&gt;.bak</c>, and either with <c>.tmp</c> (a copy that was cut short).
    /// </summary>
    private List<(FileInfo File, int Version, bool Whole)> Backups()
    {
        var db = new FileInfo(_path!);
        return (from f in db.Directory!.GetFiles(db.Name + ".v*.bak*")
                let m = Regex.Match(f.Name[db.Name.Length..], @"^\.v(\d{1,9})(\.\d{14})?\.bak(\.tmp)?$")
                where m.Success
                select (f, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), !m.Groups[3].Success)).ToList();
    }

    /// <summary>
    /// Copies the file before it is upgraded from <paramref name="version"/>, unless a copy of that version is there that
    /// was made in the last <see cref="CopyCountsFor"/> and since the file last changed (an upgrade that failed is tried
    /// on every start, so it makes at most one a day). The file time alone proves nothing: a task.db copied or restored
    /// into the folder keeps its old one, and the copy beside it may be of the file it replaced. An existing copy is
    /// left alone and the new one gets a dated name. Returns the note for the log.
    /// </summary>
    private string? KeepCopy(int version)
    {
        var backup = $"{_path}.v{version}.bak";
        try
        {
            var changed = File.GetLastWriteTimeUtc(_path!);
            var recent = DateTime.UtcNow - CopyCountsFor;
            if (Backups().Any(b => b.Whole && b.Version == version
                    && b.File.LastWriteTimeUtc >= changed && b.File.LastWriteTimeUtc >= recent))
                return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"backup failed: {e.Message}";
        }
        if (File.Exists(backup))
            backup = $"{_path}.v{version}.{DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}.bak";
        return Backup(backup);
    }

    /// <summary>The <c>meta</c> key with the time this file was created; files made before it was written have none.</summary>
    internal const string CreatedKey = "db_created_at";

    /// <summary>
    /// Deletes the pre-upgrade copies (<see cref="Backups"/>), which still hold text the owner has deleted since. Only
    /// copies older than this schema and at least <see cref="BackupKeptFor"/> old (a restart soon after an upgrade is
    /// no proof that nothing was lost), and only if the database passes SQLite's own check: a damaged one may need them.
    /// A copy older than the database itself is kept: it belongs to an earlier task.db that was lost or moved aside, and
    /// may be all that is left of it. Best effort.
    /// </summary>
    private void RemoveOldBackups()
    {
        if (_path is null) return;
        try
        {
            var born = DateTime.MinValue;
            using (var cmd = Command("SELECT value FROM meta WHERE key = $key;", ("$key", CreatedKey)))
                if (cmd.ExecuteScalar() is string at)
                    born = DateTimeOffset.ParseExact(at, "o", CultureInfo.InvariantCulture).UtcDateTime;
            var newest = DateTime.UtcNow - BackupKeptFor;
            var old = Backups()
                .Where(b => b.Version < LatestVersion && b.File.LastWriteTimeUtc >= born && b.File.LastWriteTimeUtc <= newest)
                .Select(b => b.File)
                .ToList();
            if (old.Count == 0) return;
            if (Scalar("PRAGMA quick_check;") is not "ok")
            {
                Note("old backups kept: the database check failed");
                return;
            }
            var removed = new List<string>();
            foreach (var f in old)
            {
                try
                {
                    f.Delete();
                    removed.Add(f.Name);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Note($"old backup not removed: {f.Name}");
                }
            }
            if (removed.Count > 0) Note($"removed old backups: {string.Join(", ", removed)}");
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
        {
            Note("old backups kept: they couldn't be checked");
        }
    }

    /// <summary>The <c>meta</c> key that says this file's free space was wiped once (<see cref="WipeOldFreeSpace"/>).</summary>
    internal const string WipedKey = "secure_delete_vacuum";

    /// <summary>
    /// Once per file: <c>VACUUM</c> a file written before <c>secure_delete</c> was on, so text deleted back then isn't
    /// left in its free pages or in the free space inside pages. VACUUM is atomic (a quit mid-way leaves the old file,
    /// and the next open tries again); the meta row is written after it. A new file has nothing to wipe. Best effort:
    /// a full disk mustn't stop Task opening its data, so without room for it (VACUUM can need twice the file's size)
    /// it is skipped, and a failure is noted; both are tried again next time.
    /// </summary>
    private void WipeOldFreeSpace(bool created)
    {
        if (_path is null) return;
        using (var cmd = Command("SELECT 1 FROM meta WHERE key = $key;", ("$key", WipedKey)))
            if (cmd.ExecuteScalar() is not null) return;
        if (!created && !RoomToVacuum()) return;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (!created) Exec("VACUUM;");
            var took = clock.ElapsedMilliseconds;
            // Before the wipe mark: that one ends this method on later starts, so a failure between them would leave
            // the file without its creation time for good.
            if (created) Mark(CreatedKey);
            Mark(WipedKey);
            if (!created) Note($"free space wiped in {took} ms");
        }
        catch (SqliteException e)
        {
            Note($"free space not wiped: {e.Message}");
        }

        void Mark(string key)
        {
            using var cmd = Command("INSERT OR REPLACE INTO meta (key, value) VALUES ($key, $at);",
                ("$key", key), ("$at", Write(DateTimeOffset.UtcNow)));
            cmd.ExecuteNonQuery();
        }
    }

    private bool RoomToVacuum()
    {
        try
        {
            return _freeSpace(_path!) >= 2 * new FileInfo(_path!).Length;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return true; // no free-space figure (a network path): let VACUUM find out
        }
    }

    /// <summary>
    /// Copies the database to <paramref name="backup"/> through a <c>.tmp</c> file that is moved into place only when
    /// whole, so a crash or a full disk never leaves a broken backup that would stop the next try. Returns the note
    /// for the log.
    /// </summary>
    private string Backup(string backup)
    {
        var tmp = backup + ".tmp";
        try
        {
            File.Delete(tmp); // a leftover from a copy that was cut short
            Exec($"VACUUM INTO '{tmp.Replace("'", "''", StringComparison.Ordinal)}';");
            File.Move(tmp, backup);
            return $"backup ok: {Path.GetFileName(backup)}";
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
        {
            try { File.Delete(tmp); }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException) { }
            return $"backup failed: {e.Message}";
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> under the store lock in one transaction: other threads can't read or write
    /// in between, and a failure rolls everything back. Nested calls join the outer transaction.
    /// </summary>
    public T Atomic<T>(Func<T> work)
    {
        List<Action>? after = null;
        T result;
        lock (_gate)
        {
            if (_tx is not null) return work();
            using var tx = _db.BeginTransaction();
            _tx = tx;
            try
            {
                result = work();
                tx.Commit();
                after = _afterCommit;
                _afterCommit = null;
            }
            finally
            {
                _tx = null; // disposing an uncommitted transaction rolls it back
                _afterCommit = null;
            }
        }
        if (after is not null)
        {
            foreach (var action in after) action();
        }
        return result;
    }

    /// <summary>
    /// Inserts or updates, and appends to the task's history what changed against the stored row
    /// (<see cref="TaskEvent.Diff"/>), in the same transaction. <paramref name="at"/> is when, <paramref name="cause"/>
    /// who; <paramref name="sourceId"/> and <paramref name="sourceAt"/> name the mail behind a mail change. The only way
    /// a task's own fields are written (a test checks that no other code runs <c>UPDATE tasks</c>).
    /// A <see cref="TaskItem.ContactId"/> whose contact is gone (an old copy kept for Undo) is
    /// stored as null, as deleting the contact would have left it.
    /// </summary>
    public void Save(TaskItem task, TaskEventCause cause, DateTimeOffset at, string? sourceId = null,
        DateTimeOffset? sourceAt = null) => Atomic(() =>
    {
        var existing = Get(task.Id);
        var events = TaskEvent.Diff(existing, task, cause, at, sourceId, sourceAt);
        Exec($"""
            INSERT INTO tasks ({Columns}) VALUES ($id, $summary, $requester, $kind, $conv, $created, $asked,
                $due, $effort, $state, $snoozed, $surfaced, $touched, $chased, $closed, $notMine, $notes, $carried, $flagged,
                (SELECT id FROM contacts WHERE id = $contact), $address, $snoozes, $modelEffort, $newest, $progress, $repliedAt, $replyId,
                $direction, $chaseAt, $chases, $answeredAt, (SELECT id FROM tasks WHERE id = $follows), $answeredId,
                (SELECT id FROM task_categories WHERE id = $category), $categoryManual, $gist)
            ON CONFLICT(id) DO UPDATE SET summary = $summary, requester = $requester, source_kind = $kind,
                conversation_id = $conv, created_at = $created, asked_at = $asked, due_at = $due,
                effort = $effort, state = $state, snoozed_until = $snoozed, last_surfaced_at = $surfaced,
                last_touched_at = $touched, chased_at = $chased, closed_at = $closed, not_mine = $notMine,
                notes = $notes, carried_over_to = $carried, flagged_at = $flagged,
                contact_id = excluded.contact_id, requester_address = $address, owner_snoozes = $snoozes,
                model_effort = $modelEffort, newest_source_at = $newest, progress = $progress,
                replied_at = $repliedAt, reply_id = $replyId, direction = $direction, chase_at = $chaseAt,
                chases = $chases, answered_at = $answeredAt, follows_task_id = excluded.follows_task_id,
                answered_id = $answeredId, category_id = excluded.category_id, category_manual = $categoryManual,
                mail_gist = COALESCE($gist, mail_gist);
            """,
            ("$id", task.Id.ToString()),
            ("$summary", task.Summary),
            ("$requester", (object?)task.Requester ?? DBNull.Value),
            ("$kind", (int)task.SourceKind),
            ("$conv", (object?)task.ConversationId ?? DBNull.Value),
            ("$created", Write(task.CreatedAt)),
            ("$asked", Write(task.AskedAt)),
            ("$due", Write(task.DueAt)),
            ("$effort", (int)task.Effort),
            ("$state", (int)task.State),
            ("$snoozed", Write(task.SnoozedUntil)),
            ("$surfaced", Write(task.LastSurfacedAt)),
            ("$touched", Write(task.LastTouchedAt)),
            ("$chased", Write(task.ChasedAt)),
            ("$closed", Write(task.ClosedAt)),
            ("$notMine", task.NotMine ? 1 : 0),
            ("$notes", (object?)task.Notes ?? DBNull.Value),
            ("$carried", Write(task.CarriedOverTo)),
            ("$flagged", Write(task.FlaggedAt)),
            ("$contact", (object?)task.ContactId?.ToString() ?? DBNull.Value),
            ("$address", (object?)task.RequesterAddress ?? DBNull.Value),
            ("$snoozes", task.OwnerSnoozes),
            ("$modelEffort", task.ModelEffort is { } m ? (int)m : DBNull.Value),
            ("$newest", Write(task.NewestSourceAt)),
            ("$progress", (int)task.Progress),
            ("$repliedAt", Write(task.RepliedAt)),
            ("$replyId", (object?)task.ReplyId ?? DBNull.Value),
            ("$direction", (int)task.Direction),
            ("$chaseAt", Write(task.ChaseAt)),
            ("$chases", task.Chases),
            ("$answeredAt", Write(task.AnsweredAt)),
            ("$follows", (object?)task.FollowsTaskId?.ToString() ?? DBNull.Value),
            ("$answeredId", (object?)task.AnsweredId ?? DBNull.Value),
            ("$category", (object?)task.CategoryId?.ToString() ?? DBNull.Value),
            ("$categoryManual", task.CategoryManual ? 1 : 0),
            ("$gist", (object?)task.MailGist ?? DBNull.Value));

        Exec("DELETE FROM task_sources WHERE task_id = $id;", ("$id", task.Id.ToString()));
        for (var i = 0; i < task.SourceIds.Count; i++)
            Exec("INSERT INTO task_sources (source_id, task_id, ordinal) VALUES ($s, $id, $o);",
                ("$s", task.SourceIds[i]), ("$id", task.Id.ToString()), ("$o", i));
        foreach (var e in events) AppendEvent(e);
        if (existing is null)
        {
            var created = task;
            (_afterCommit ??= []).Add(() => TaskCreated?.Invoke(created));
        }
        else if (existing.State != task.State)
        {
            var oldState = existing.State;
            var newState = task.State;
            var id = task.Id;
            (_afterCommit ??= []).Add(() => TaskStateChanged?.Invoke(id, oldState, newState));
        }
        return true;
    });

    /// <summary>
    /// Appends <paramref name="e"/> to its task's history and returns its seq. Only inside <see cref="Atomic{T}"/>,
    /// with the change it records, so both commit or roll back together.
    /// </summary>
    internal long AppendEvent(TaskEvent e)
    {
        if (_tx is null || !Monitor.IsEntered(_gate))
            throw new InvalidOperationException("A task event is appended inside Atomic, with the change it records.");
        using var cmd = Command("""
            INSERT INTO task_events (task_id, at, kind, cause, source_id, source_at, old, new, text)
            VALUES ($task, $at, $kind, $cause, $source, $sourceAt, $old, $new, $text) RETURNING seq;
            """,
            ("$task", e.TaskId.ToString()),
            ("$at", Write(e.At)),
            ("$kind", TaskEvent.Name(e.Kind)),
            ("$cause", TaskEvent.Name(e.Cause)),
            ("$source", (object?)e.SourceId ?? DBNull.Value),
            ("$sourceAt", Write(e.SourceAt)),
            ("$old", (object?)e.Old ?? DBNull.Value),
            ("$new", (object?)e.New ?? DBNull.Value),
            ("$text", (object?)e.Text ?? DBNull.Value));
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>A task's history, oldest first (in the order it was written).</summary>
    internal IReadOnlyList<TaskEvent> Events(Guid taskId)
    {
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT seq, at, kind, cause, source_id, source_at, old, new, text FROM task_events
                WHERE task_id = $task ORDER BY seq;
                """, ("$task", taskId.ToString()));
            using var r = cmd.ExecuteReader();
            var events = new List<TaskEvent>();
            while (r.Read())
                events.Add(new TaskEvent
                {
                    Seq = r.GetInt64(0),
                    TaskId = taskId,
                    At = ReadTime(r, 1)!.Value,
                    Kind = TaskEvent.ParseKind(r.GetString(2)),
                    Cause = TaskEvent.ParseCause(r.GetString(3)),
                    SourceId = r.IsDBNull(4) ? null : r.GetString(4),
                    SourceAt = ReadTime(r, 5),
                    Old = r.IsDBNull(6) ? null : r.GetString(6),
                    New = r.IsDBNull(7) ? null : r.GetString(7),
                    Text = r.IsDBNull(8) ? null : r.GetString(8),
                });
            return events;
        }
    }

    /// <summary>Deletes one comment of a task for good. False if there is no such comment (other kinds never go).</summary>
    internal bool DeleteComment(Guid taskId, long seq) => Atomic(() =>
        Exec("DELETE FROM task_events WHERE seq = $seq AND task_id = $task AND kind = 'comment';",
            ("$seq", seq), ("$task", taskId.ToString())) == 1);

    /// <summary>Rewrites the text of one of the owner's own comments (kind 'comment', cause 'owner'), keeping its seq, time
    /// and place. False for blank text, no such comment, a mail-sourced comment or any other kind of line.</summary>
    internal bool UpdateComment(Guid taskId, long seq, string text)
    {
        var trimmed = text?.Trim() ?? string.Empty;
        if (trimmed.Length == 0) return false;
        return Atomic(() =>
            Exec("UPDATE task_events SET text = $text WHERE seq = $seq AND task_id = $task AND kind = 'comment' AND cause = 'owner';",
                ("$text", trimmed), ("$seq", seq), ("$task", taskId.ToString())) == 1);
    }

    /// <summary>Puts a deleted comment back under its own seq (AUTOINCREMENT never hands it out again), so it keeps its
    /// place in the history. False for anything but a comment, or one that is still there.</summary>
    internal bool RestoreComment(TaskEvent e) => e.Kind == TaskEventKind.Comment && Atomic(() =>
        Exec("INSERT OR IGNORE INTO task_events (seq, task_id, at, kind, cause, source_id, source_at, text) VALUES ($seq, $task, $at, 'comment', $cause, $source, $sourceAt, $text);",
            ("$seq", e.Seq), ("$task", e.TaskId.ToString()), ("$at", Write(e.At)), ("$cause", TaskEvent.Name(e.Cause)),
            ("$source", (object?)e.SourceId ?? DBNull.Value), ("$sourceAt", Write(e.SourceAt)),
            ("$text", (object?)e.Text ?? DBNull.Value)) == 1);

    public TaskItem? Get(Guid id) =>
        Query("WHERE id = $id", ("$id", id.ToString())).SingleOrDefault();

    /// <summary>The task a source message already fed, if any.</summary>
    public TaskItem? FindBySourceId(string sourceId) =>
        Query("WHERE id = (SELECT task_id FROM task_sources WHERE source_id = $s)", ("$s", sourceId))
            .SingleOrDefault();

    /// <summary>
    /// A task holding a source key that starts with <paramref name="prefix"/>, or null; the first such key in byte
    /// order wins. A range on the <c>task_sources</c> primary key, so it reads the index, never the whole table. The
    /// prefix must end in an ASCII character other than DEL (as "#to-" does): the range's top is that character + 1,
    /// which is only the next string up in SQLite's BINARY (UTF-8 byte) order for ASCII.
    /// </summary>
    public TaskItem? FindBySourceIdPrefix(string prefix)
    {
        ArgumentException.ThrowIfNullOrEmpty(prefix);
        var last = prefix[^1];
        if (last >= 0x7F) throw new ArgumentException("The prefix must end in an ASCII character.", nameof(prefix));
        var end = prefix[..^1] + (char)(last + 1);
        return Query("WHERE id = (SELECT task_id FROM task_sources WHERE source_id >= $lo AND source_id < $hi " +
                     "ORDER BY source_id LIMIT 1)", ("$lo", prefix), ("$hi", end))
            .SingleOrDefault();
    }

    /// <summary>All tasks in a conversation of one <paramref name="direction"/> (null: both), newest first. Ingest passes
    /// null and picks for itself: a thread can hold tasks the owner owes and tasks waiting on others.</summary>
    public IReadOnlyList<TaskItem> FindByConversation(string conversationId, TaskDirection? direction) =>
        Query("WHERE conversation_id = $c" + (direction is null ? "" : " AND direction = $dir"),
                ("$c", conversationId), ("$dir", (int)(direction ?? 0)))
            .OrderByDescending(t => t.CreatedAt).ToList();

    /// <summary>Tasks in any of <paramref name="states"/> (none: every state) of one <paramref name="direction"/>; null
    /// is both.</summary>
    public IReadOnlyList<TaskItem> ListByState(TaskDirection? direction, params TaskState[] states)
    {
        var names = states.Select((_, i) => $"$st{i}").ToArray();
        var args = states.Select((s, i) => (names[i], (object)(int)s)).ToList();
        var where = new List<string>();
        if (states.Length > 0) where.Add($"state IN ({string.Join(", ", names)})");
        if (direction is { } d)
        {
            where.Add("direction = $dir");
            args.Add(("$dir", (int)d));
        }
        return Query(where.Count == 0 ? "" : "WHERE " + string.Join(" AND ", where), args.ToArray());
    }

    /// <summary>Every task of one <paramref name="direction"/>; null is both.</summary>
    public IReadOnlyList<TaskItem> All(TaskDirection? direction) => ListByState(direction);

    /// <summary>Done tasks closed from <paramref name="from"/> (inclusive) to <paramref name="to"/> (exclusive), newest
    /// first. Times are stored as fixed-format UTC text, so this compares as text; the bounds travel as parameters.</summary>
    public IReadOnlyList<TaskItem> ClosedBetween(DateTimeOffset from, DateTimeOffset to) =>
        Query("WHERE state = $done AND closed_at >= $from AND closed_at < $to ORDER BY closed_at DESC, id",
            ("$done", (int)TaskState.Done), ("$from", Write(from)), ("$to", Write(to)));

    /// <summary>The earliest time any owed task holds: when it was asked, closed, or (if still open) due. Null: none.</summary>
    public DateTimeOffset? OldestTaskTime()
    {
        lock (_gate)
        {
            var text = Scalar(
                "SELECT MIN(t) FROM (SELECT MIN(asked_at) AS t FROM tasks WHERE direction = 0 UNION ALL SELECT MIN(closed_at) " +
                "FROM tasks WHERE direction = 0 UNION ALL SELECT MIN(due_at) FROM tasks WHERE state IN (0, 1, 2) AND direction = 0);") as string;
            return text is null ? null : DateTimeOffset.ParseExact(text, "o", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>The store holds at least one task, in any state. Reads no rows.</summary>
    public bool Any()
    {
        lock (_gate) return Convert.ToInt64(Scalar("SELECT EXISTS(SELECT 1 FROM tasks);"), CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>
    /// Tasks whose text, note, comments, requester or contact (name, aliases, addresses) contain every word of
    /// <paramref name="text"/>, ignoring case and accents. Blank text matches every task. <paramref name="closed"/>
    /// picks Done and Dropped (newest closed first) or the open ones (New, Active, Snoozed; in no particular order).
    /// The words only ever travel as parameters; <paramref name="limit"/> and <paramref name="offset"/> page the closed ones.
    /// <paramref name="direction"/> (null: both) keeps one side of F7's owed / waiting split.
    /// </summary>
    public IReadOnlyList<TaskItem> Search(string? text, Guid? contactId, bool closed, TaskDirection? direction, int limit = int.MaxValue,
        int offset = 0, Guid? categoryId = null)
    {
        var states = closed ? (TaskState[])[TaskState.Done, TaskState.Dropped] : [TaskState.New, TaskState.Active, TaskState.Snoozed];
        var args = new List<(string Name, object Value)>();
        var sql = new StringBuilder($"WHERE state IN ({string.Join(", ", states.Select(s => (int)s))})");
        if (direction is { } d)
        {
            sql.Append(" AND direction = $dir");
            args.Add(("$dir", (int)d));
        }
        if (contactId is { } contact)
        {
            sql.Append(" AND contact_id = $contact");
            args.Add(("$contact", contact.ToString()));
        }
        if (categoryId is { } category)
        {
            sql.Append(" AND category_id = $category");
            args.Add(("$category", category.ToString()));
        }
        foreach (var (word, i) in TaskSearch.Words(text).Select((w, i) => (w, i)))
        {
            var like = $"LIKE $w{i} ESCAPE '\\'";
            sql.Append(
                $" AND (task_fold(summary) {like} OR task_fold(notes) {like} OR task_fold(requester) {like}" +
                $" OR task_fold(requester_address) {like}" +
                $" OR EXISTS (SELECT 1 FROM task_events e WHERE e.task_id = tasks.id AND e.kind = 'comment' AND task_fold(e.text) {like})" +
                $" OR EXISTS (SELECT 1 FROM contacts c WHERE c.id = tasks.contact_id AND task_fold(c.display_name) {like})" +
                $" OR EXISTS (SELECT 1 FROM contact_keys k WHERE k.contact_id = tasks.contact_id AND task_fold(k.value) {like}))");
            args.Add(($"$w{i}", TaskSearch.LikePattern(word)));
        }
        if (closed) sql.Append(" ORDER BY closed_at DESC, id");
        if (limit != int.MaxValue) sql.Append($" LIMIT {Math.Max(limit, 0)} OFFSET {Math.Max(offset, 0)}");
        return Query(sql.ToString(), [.. args]);
    }

    // ---- Owner replies (F6) ----

    /// <summary>
    /// Keeps a reply. False when its entry id is already stored (the read hands the same mail over again; the first
    /// copy stands).
    /// </summary>
    public bool AddOwnerReply(OwnerReply reply) => Atomic(() =>
        Exec("""
            INSERT OR IGNORE INTO owner_replies (entry_id, conversation_id, sent_at, to_text, read_at)
            VALUES ($id, $conv, $sent, $to, $read);
            """,
            ("$id", reply.EntryId), ("$conv", reply.ConversationId), ("$sent", Write(reply.SentAt)),
            ("$to", (object?)reply.ToText ?? DBNull.Value), ("$read", Write(reply.ReadAt))) == 1);

    /// <summary>The replies kept for a thread, oldest sent first.</summary>
    public IReadOnlyList<OwnerReply> OwnerRepliesIn(string conversationId)
    {
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT entry_id, conversation_id, sent_at, to_text, read_at FROM owner_replies
                WHERE conversation_id = $c ORDER BY sent_at, entry_id;
                """, ("$c", conversationId));
            using var r = cmd.ExecuteReader();
            var replies = new List<OwnerReply>();
            while (r.Read())
                replies.Add(new OwnerReply(r.GetString(0), r.GetString(1), ReadTime(r, 2)!.Value,
                    r.IsDBNull(3) ? null : r.GetString(3), ReadTime(r, 4)!.Value));
            return replies;
        }
    }

    /// <summary>Deletes the replies sent before <paramref name="before"/>. Returns how many.</summary>
    public int PurgeOwnerReplies(DateTimeOffset before) => Atomic(() =>
        Exec("DELETE FROM owner_replies WHERE sent_at < $t;", ("$t", Write(before))));

    // ---- Sent updates ----

    /// <summary>True when this sent mail entry id has already been processed for auto timeline/status updates.</summary>
    public bool HasSentUpdate(string entryId)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT EXISTS(SELECT 1 FROM sent_updates WHERE entry_id = $id);", ("$id", entryId));
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
        }
    }

    /// <summary>Records a sent mail entry id as processed (idempotent via <c>INSERT OR IGNORE</c>).</summary>
    public bool MarkSentUpdate(string entryId, Guid? taskId, DateTimeOffset at) => Atomic(() =>
        Exec("""
            INSERT OR IGNORE INTO sent_updates (entry_id, task_id, processed_at)
            VALUES ($id, $task, $at);
            """,
            ("$id", entryId),
            ("$task", taskId is { } id ? id.ToString() : DBNull.Value),
            ("$at", Write(at))) == 1);

    // ---- Categories ----

    public const int MaxCategoryNameLength = 60;

    /// <summary>All user-defined categories, ordered by name (Unicode case-insensitive).</summary>
    public IReadOnlyList<TaskCategory> ListCategories()
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT id, name, created_at FROM task_categories;");
            using var r = cmd.ExecuteReader();
            var list = new List<TaskCategory>();
            while (r.Read()) list.Add(ReadCategory(r));
            list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name) is var c && c != 0 ? c : a.Id.CompareTo(b.Id));
            return list;
        }
    }

    public TaskCategory? GetCategory(Guid id)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT id, name, created_at FROM task_categories WHERE id = $id;", ("$id", id.ToString()));
            using var r = cmd.ExecuteReader();
            return r.Read() ? ReadCategory(r) : null;
        }
    }

    public TaskCategory AddCategory(string name, DateTimeOffset? createdAt = null)
    {
        var clean = CleanCategoryName(name);
        return Atomic(() =>
        {
            EnsureUniqueCategory(clean, excludeId: null);
            var cat = new TaskCategory(Guid.NewGuid(), clean, (createdAt ?? DateTimeOffset.UtcNow).ToUniversalTime());
            Exec("INSERT INTO task_categories (id, name, created_at) VALUES ($id, $name, $at);",
                ("$id", cat.Id.ToString()), ("$name", cat.Name), ("$at", Write(cat.CreatedAt)));
            return cat;
        });
    }

    public TaskCategory RenameCategory(Guid id, string newName)
    {
        var clean = CleanCategoryName(newName);
        return Atomic(() =>
        {
            var existing = GetCategory(id) ?? throw new KeyNotFoundException($"No category {id}.");
            EnsureUniqueCategory(clean, excludeId: id);
            Exec("UPDATE task_categories SET name = $name WHERE id = $id;", ("$name", clean), ("$id", id.ToString()));
            return existing with { Name = clean };
        });
    }

    /// <summary>Deletes a category; SQLite's <c>ON DELETE SET NULL</c> clears <c>tasks.category_id</c> cleanly.</summary>
    public bool DeleteCategory(Guid id) => Atomic(() =>
        Exec("DELETE FROM task_categories WHERE id = $id;", ("$id", id.ToString())) == 1);

    /// <summary>Sets or clears a task's category via <see cref="Save"/>, marking it manual and touching the task.</summary>
    public TaskItem SetCategory(Guid taskId, Guid? categoryId, DateTimeOffset? at = null) => Atomic(() =>
    {
        var task = Get(taskId) ?? throw new KeyNotFoundException($"No task {taskId}.");
        if (categoryId is { } cid && GetCategory(cid) is null) throw new KeyNotFoundException($"No category {cid}.");
        if (task.CategoryId == categoryId && task.CategoryManual) return task;
        var now = at ?? DateTimeOffset.UtcNow;
        var updated = task with { CategoryId = categoryId, CategoryManual = true, LastTouchedAt = now };
        Save(updated, TaskEventCause.Owner, now);
        return updated;
    });

    /// <summary>The longest <see cref="TaskItem.MailGist"/> kept: a sentence or two, never a mail body.</summary>
    public const int MaxMailGistLength = 300;

    /// <summary>
    /// Caches the model's gist of the task's first mail (<see cref="TaskItem.MailGist"/>): line breaks and runs of space
    /// collapsed, cut to <see cref="MaxMailGistLength"/>. Through <see cref="Save"/> with the stored row otherwise
    /// unchanged, so it writes no history and leaves <see cref="TaskItem.LastTouchedAt"/> alone. False: blank text, no
    /// such task, or the same gist already kept.
    /// </summary>
    public bool SetMailGist(Guid id, string gist) => Atomic(() =>
    {
        var clean = CleanMailGist(gist);
        if (clean is null || Get(id) is not { } task || task.MailGist == clean) return false;
        Save(task with { MailGist = clean }, TaskEventCause.Mail, DateTimeOffset.UtcNow);
        return true;
    });

    public static string? CleanMailGist(string? gist)
    {
        if (string.IsNullOrWhiteSpace(gist)) return null;
        var one = Regex.Replace(gist, @"[\s\p{Cc}]+", " ").Trim();
        if (one.Length == 0) return null;
        return one.Length <= MaxMailGistLength ? one : one[..(MaxMailGistLength - 1)].TrimEnd() + "…";
    }

    /// <summary>The most mail summaries kept in <c>mail_summaries</c>; the oldest go first.</summary>
    public const int MaxMailSummaries = 1000;

    /// <summary>The kept model summary of a mail (<see cref="SetMailSummary"/>), or null: blank id or none kept.</summary>
    public string? GetMailSummary(string mailId)
    {
        if (string.IsNullOrWhiteSpace(mailId)) return null;
        return Atomic(() =>
        {
            using var cmd = Command("SELECT summary FROM mail_summaries WHERE mail_id = $id;", ("$id", mailId));
            return cmd.ExecuteScalar() as string;
        });
    }

    /// <summary>
    /// Keeps the model's short summary of a mail (cleaned like <see cref="CleanMailGist"/>), so it is made once per mail.
    /// Never the mail body. Overwrites and re-dates an existing row; keeps at most <see cref="MaxMailSummaries"/> rows,
    /// dropping the oldest. Does nothing for a blank id or summary.
    /// </summary>
    public void SetMailSummary(string mailId, string summary, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(mailId)) return;
        var clean = CleanMailGist(summary);
        if (string.IsNullOrEmpty(clean)) return;
        Atomic(() =>
        {
            Exec("""
                INSERT INTO mail_summaries (mail_id, summary, created_at) VALUES ($id, $summary, $at)
                ON CONFLICT(mail_id) DO UPDATE SET summary = excluded.summary, created_at = excluded.created_at;
                """, ("$id", mailId), ("$summary", clean), ("$at", Write(at)));
            Exec("""
                DELETE FROM mail_summaries WHERE mail_id IN (
                    SELECT mail_id FROM mail_summaries ORDER BY created_at ASC, mail_id ASC
                    LIMIT MAX(0, (SELECT COUNT(*) FROM mail_summaries) - $max));
                """, ("$max", MaxMailSummaries));
            return 0;
        });
    }

    /// <summary>Up to <paramref name="limit"/> recent manually categorized tasks (excluding "not mine") for few-shot classification.</summary>
    public IReadOnlyList<CategorizedTaskExample> RecentCategorizedExamples(int limit = 12)
    {
        if (limit <= 0) return [];
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT t.summary, t.requester, c.name
                FROM tasks t
                JOIN task_categories c ON c.id = t.category_id
                WHERE t.category_id IS NOT NULL AND t.category_manual = 1 AND t.not_mine = 0
                ORDER BY t.last_touched_at DESC, t.created_at DESC, t.id
                LIMIT $limit;
                """, ("$limit", limit));
            using var r = cmd.ExecuteReader();
            var list = new List<CategorizedTaskExample>();
            while (r.Read())
                list.Add(new CategorizedTaskExample(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2)));
            return list;
        }
    }

    private static TaskCategory ReadCategory(SqliteDataReader r) =>
        new(Guid.Parse(r.GetString(0)), r.GetString(1), ReadTime(r, 2)!.Value);

    private void EnsureUniqueCategory(string clean, Guid? excludeId)
    {
        var exclude = excludeId?.ToString();
        using var cmd = Command("SELECT id, name FROM task_categories;");
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (exclude is not null && string.Equals(r.GetString(0), exclude, StringComparison.OrdinalIgnoreCase))
                continue;
            if (StringComparer.OrdinalIgnoreCase.Equals(r.GetString(1), clean))
                throw new InvalidOperationException($"Category “{clean}” already exists.");
        }
    }

    private static string CleanCategoryName(string name)
    {
        if (string.IsNullOrEmpty(name)) throw new InvalidOperationException("Category name can't be blank.");
        var sb = new StringBuilder(name.Length);
        var pendingSpace = false;
        foreach (var ch in name)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }
            if (char.IsControl(ch)) continue;
            if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
            sb.Append(ch);
        }
        var clean = sb.ToString();
        if (clean.Length == 0) throw new InvalidOperationException("Category name can't be blank.");
        if (clean.Length > MaxCategoryNameLength) throw new InvalidOperationException($"Category name can't exceed {MaxCategoryNameLength} characters.");
        return clean;
    }

    private List<TaskItem> Query(string where, params (string Name, object Value)[] args)
    {
        lock (_gate)
        {
            var rows = new List<TaskItem>();
            using (var cmd = Command($"SELECT {Columns} FROM tasks {where};", args))
            using (var r = cmd.ExecuteReader())
            {
                while (r.Read())
                {
                    rows.Add(new TaskItem
                    {
                        Id = Guid.Parse(r.GetString(0)),
                        Summary = r.GetString(1),
                        Requester = r.IsDBNull(2) ? null : r.GetString(2),
                        SourceKind = (SourceKind)r.GetInt32(3),
                        ConversationId = r.IsDBNull(4) ? null : r.GetString(4),
                        CreatedAt = ReadTime(r, 5)!.Value,
                        AskedAt = ReadTime(r, 6)!.Value,
                        DueAt = ReadTime(r, 7),
                        Effort = (Effort)r.GetInt32(8),
                        State = (TaskState)r.GetInt32(9),
                        SnoozedUntil = ReadTime(r, 10),
                        LastSurfacedAt = ReadTime(r, 11),
                        LastTouchedAt = ReadTime(r, 12)!.Value,
                        ChasedAt = ReadTime(r, 13),
                        ClosedAt = ReadTime(r, 14),
                        NotMine = r.GetInt32(15) != 0,
                        Notes = r.IsDBNull(16) ? null : r.GetString(16),
                        CarriedOverTo = ReadTime(r, 17),
                        FlaggedAt = ReadTime(r, 18),
                        ContactId = r.IsDBNull(19) ? null : Guid.Parse(r.GetString(19)),
                        RequesterAddress = r.IsDBNull(20) ? null : r.GetString(20),
                        OwnerSnoozes = r.GetInt32(21),
                        ModelEffort = r.IsDBNull(22) ? null : (Effort)r.GetInt32(22),
                        NewestSourceAt = ReadTime(r, 23),
                        Progress = r.GetInt32(24) is var p and >= 0 and <= (int)TaskProgress.Waiting ? (TaskProgress)p : TaskProgress.None,
                        RepliedAt = ReadTime(r, 25),
                        ReplyId = r.IsDBNull(26) ? null : r.GetString(26),
                        Direction = r.GetInt32(27) is var d and >= 0 and <= (int)TaskDirection.Waiting ? (TaskDirection)d : TaskDirection.Owed,
                        ChaseAt = ReadTime(r, 28),
                        Chases = r.GetInt32(29),
                        AnsweredAt = ReadTime(r, 30),
                        FollowsTaskId = r.IsDBNull(31) ? null : Guid.Parse(r.GetString(31)),
                        AnsweredId = r.IsDBNull(32) ? null : r.GetString(32),
                        CategoryId = r.IsDBNull(33) ? null : Guid.Parse(r.GetString(33)),
                        CategoryManual = r.GetInt32(34) != 0,
                        MailGist = r.IsDBNull(35) ? null : r.GetString(35),
                    });
                }
            }

            return rows.Select(t => t with { SourceIds = SourceIdsOf(t.Id) }).ToList();
        }
    }

    private List<string> SourceIdsOf(Guid id)
    {
        using var cmd = Command("SELECT source_id FROM task_sources WHERE task_id = $id ORDER BY ordinal;",
            ("$id", id.ToString()));
        using var r = cmd.ExecuteReader();
        var ids = new List<string>();
        while (r.Read()) ids.Add(r.GetString(0));
        return ids;
    }

    /// <summary>Only inside <see cref="Atomic{T}"/>: the connection isn't thread safe.</summary>
    internal SqliteCommand Command(string sql, params (string Name, object Value)[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.Transaction = _tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    /// <summary>Returns the rows changed. Only inside <see cref="Atomic{T}"/>.</summary>
    internal int Exec(string sql, params (string Name, object Value)[] args)
    {
        using var cmd = Command(sql, args);
        return cmd.ExecuteNonQuery();
    }

    private object? Scalar(string sql)
    {
        using var cmd = Command(sql);
        return cmd.ExecuteScalar();
    }

    internal static object Write(DateTimeOffset? t) =>
        t is { } v ? v.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture) : DBNull.Value;

    /// <summary>Reads back as UTC; the instant is exact, the original offset isn't kept.</summary>
    internal static DateTimeOffset? ReadTime(SqliteDataReader r, int i) =>
        r.IsDBNull(i) ? null : DateTimeOffset.ParseExact(r.GetString(i), "o", CultureInfo.InvariantCulture);

    /// <summary>How long <see cref="Dispose()"/> waits for the store lock before giving up so shutdown cannot deadlock.</summary>
    internal static readonly TimeSpan DefaultDisposeTimeout = TimeSpan.FromSeconds(2);

    public void Dispose() => TryDispose(DefaultDisposeTimeout);

    /// <summary>
    /// Disposes the underlying SQLite connection if the store lock is acquired within <paramref name="timeout"/>.
    /// Returns false if a writer still holds the lock so UI-thread shutdown never deadlocks on a stuck background writer.
    /// </summary>
    internal bool TryDispose(TimeSpan timeout)
    {
        if (!Monitor.TryEnter(_gate, timeout))
            return false;
        try
        {
            _db.Dispose();
            return true;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }
}
