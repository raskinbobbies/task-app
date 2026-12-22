using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TaskApp.Core;

namespace TaskApp.Pipeline;

public enum InboxState
{
    Pending = 0,
    RetryLater = 1,
    Extracted = 2,
    FilteredOut = 3,
    Failed = 4,
    /// <summary>The source withheld the body (guard/policy). Shown as unreadable; re-read when the source recovers.</summary>
    Withheld = 5,
    /// <summary>
    /// Failed, then "Try again" (or the retries migration): the body is purged, so the source's next sweeps look for
    /// it. Found, it is queued again; not found, it goes back to failed. <see cref="InboxEntry.Attempts"/> counts the
    /// sweeps that didn't return it.
    /// </summary>
    Retrying = 6,
}

/// <summary>
/// One queued message. <see cref="Message"/> (body and recipients) exists only while the message is Pending or
/// RetryLater; every terminal state keeps just the id, kind, sender name, subject, times and state.
/// </summary>
/// <param name="Detail">Filter reason, extractor error, or a short note on the outcome.</param>
/// <param name="Source">The pipeline source name that queued it ("mail").</param>
/// <param name="Flagged">The owner flagged it in the source: it becomes a task even if the model finds no ask.</param>
/// <param name="Attempts">Attempts that count toward giving up (<see cref="PipelineOptions.MaxAttempts"/>).</param>
/// <param name="SubjectTask">A task was made from its subject while its body was withheld; the body's read updates it.</param>
/// <param name="Retries">Times the model was busy or timed out on it, counted or not: these space out its next try.</param>
/// <param name="Reflagged">
/// Has a subject task, and the owner took the flag off and put it back since: the next ingest counts as a new flag.
/// </param>
/// <param name="Reread">
/// Flagged received mail once taken for sent mail, or a flagged digest read only in part, read again under the same
/// flag: a closed task it already has stays closed. Set at most once per flag; a new flag clears it.
/// </param>
public sealed record InboxEntry(
    string SourceId,
    string Source,
    bool Flagged,
    SourceKind Kind,
    string From,
    string Subject,
    DateTimeOffset ReceivedAt,
    InboxState State,
    int Attempts,
    DateTimeOffset? NextAttemptAt,
    string? Detail,
    SourceMessage? Message,
    int Retries = 0,
    bool SubjectTask = false,
    bool Reflagged = false,
    bool Reread = false,
    bool InitialScan = false);

/// <summary>
/// The pipeline's queue and source watermarks, in their own SQLite file (<c>pipeline.db</c>), not in the task DB:
/// the queue is a cache of source data with its own schema version, it can be deleted to re-read sources without
/// losing tasks, and it doesn't contend with <see cref="TaskStore"/>'s single connection. Crash safety doesn't need
/// one transaction across both files: ingest is idempotent by source id, so a message ingested but not yet marked
/// extracted is simply ingested again as "already seen".
/// One connection guarded by a lock; times are fixed-width UTC text so they compare as strings.
/// Purged bodies must not survive anywhere in the files: <c>secure_delete</c> overwrites freed content, and WAL mode
/// (instead of a rollback journal, which copies old pages out) plus a <c>wal_checkpoint(TRUNCATE)</c> after each
/// purge empties the log that still holds the pre-purge page.
/// </summary>
public sealed class InboxStore : IDisposable
{
    // Migration 1 was edited before any pipeline.db shipped; from now on every schema change is a new migration.
    // Migration 2 is the first: dev builds of this branch made schema-1 files without first_read.
    private static readonly string[] Migrations =
    [
        """
        CREATE TABLE inbox (
            source_id    TEXT PRIMARY KEY,
            source       TEXT NOT NULL,
            flagged      INTEGER NOT NULL DEFAULT 0,
            kind         INTEGER NOT NULL,
            sender       TEXT NOT NULL,
            subject      TEXT NOT NULL,
            received_at  TEXT NOT NULL,
            message_json TEXT,
            state        INTEGER NOT NULL,
            attempts     INTEGER NOT NULL DEFAULT 0,
            next_at      TEXT,
            detail       TEXT,
            enqueued_at  TEXT NOT NULL,
            updated_at   TEXT NOT NULL
        );
        CREATE INDEX ix_inbox_due ON inbox(state, next_at);
        CREATE TABLE watermarks (
            source    TEXT PRIMARY KEY,
            last_read TEXT NOT NULL
        );
        """,
        // Null for sources first read before this column existed: their sweeps aren't clamped.
        "ALTER TABLE watermarks ADD COLUMN first_read TEXT;",
        // Retries (model busy or timed out) are counted apart from attempts. Until this migration they shared one
        // counter, so about 15 minutes of model trouble failed every queued message for good. Those rows say
        // "Gave up after N tries: ..."; their bodies are purged, so they become "retrying", which the source's next
        // sweeps re-read and requeue (IngestPipeline.SweepAsync). Rows the app crashed on stay failed.
        """
        ALTER TABLE inbox ADD COLUMN retries INTEGER NOT NULL DEFAULT 0;
        UPDATE inbox SET state = 6, attempts = 0, detail = 'Trying again',
            updated_at = strftime('%Y-%m-%dT%H:%M:%f0000Z', 'now')
        WHERE state = 4 AND detail LIKE 'Gave up after % tries: %'
            AND detail NOT LIKE '%the app stopped while reading it';
        """,
        // A flagged mail whose body was withheld got a task from its subject: its body's read updates that task
        // instead of counting as a new flag (IngestPipeline). Kept through retries and failures; a new flag clears it.
        "ALTER TABLE inbox ADD COLUMN subject_task INTEGER NOT NULL DEFAULT 0;",
        // Only builds from #49's branch, before that column, marked such a row in its detail text alone.
        "UPDATE inbox SET subject_task = 1 WHERE detail LIKE 'Task made from the subject%';",
        // Mail queued by "Read older mail": the model reads it only when no newer mail is due (NextDue).
        "ALTER TABLE inbox ADD COLUMN backlog INTEGER NOT NULL DEFAULT 0;",
        // Flagged received mail taken for sent mail gets one more read per flag (Enqueue), which is not a new flag.
        "ALTER TABLE inbox ADD COLUMN reread INTEGER NOT NULL DEFAULT 0;",
        "ALTER TABLE inbox ADD COLUMN initial_scan INTEGER NOT NULL DEFAULT 0;",
        "ALTER TABLE watermarks ADD COLUMN initial_pending INTEGER NOT NULL DEFAULT 0;",
    ];

    private const string Columns =
        "source_id, kind, sender, subject, received_at, state, attempts, next_at, detail, message_json, source, flagged, retries, subject_task, reread, initial_scan";

    private readonly SqliteConnection _db;
    private readonly object _gate = new();

    private InboxStore(string connectionString)
    {
        _db = new SqliteConnection(connectionString);
        try
        {
            _db.Open();
            Exec("PRAGMA secure_delete = ON;");
            Exec("PRAGMA journal_mode = WAL;");
            Migrate();
        }
        catch
        {
            _db.Dispose();
            throw;
        }
    }

    /// <summary>Opens (or creates) the file. Use <see cref="PipelinePaths.ResolveDatabasePath(Action{string})"/> in the app.</summary>
    /// <exception cref="ArgumentException">The path is inside a OneDrive-synced folder.</exception>
    public static InboxStore Open(string path)
    {
        var full = Path.GetFullPath(path);
        if (PipelinePaths.IsUnderSyncedFolder(full, PipelinePaths.SyncedRoots()))
            throw new ArgumentException($"Refusing to keep work mail in a synced folder: {full}", nameof(path));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        return new(new SqliteConnectionStringBuilder { DataSource = full, Pooling = false }.ToString());
    }

    public static InboxStore InMemory() => new("Data Source=:memory:");

    private void Migrate()
    {
        var version = Convert.ToInt32(Scalar("PRAGMA user_version;"), CultureInfo.InvariantCulture);
        if (version > Migrations.Length)
            throw new InvalidOperationException($"pipeline.db is schema {version}, newer than this app ({Migrations.Length}).");
        for (var v = version; v < Migrations.Length; v++)
        {
            // A schema-1 file from a dev build that already had first_read in migration 1: only bump the version.
            var done = v == 1 && Convert.ToInt32(Scalar(
                "SELECT COUNT(*) FROM pragma_table_info('watermarks') WHERE name = 'first_read';"), CultureInfo.InvariantCulture) == 1;
            done |= v == 7 && Convert.ToInt32(Scalar(
                "SELECT COUNT(*) FROM pragma_table_info('inbox') WHERE name = 'initial_scan';"), CultureInfo.InvariantCulture) == 1;
            done |= v == 8 && Convert.ToInt32(Scalar(
                "SELECT COUNT(*) FROM pragma_table_info('watermarks') WHERE name = 'initial_pending';"), CultureInfo.InvariantCulture) == 1;
            using var tx = _db.BeginTransaction();
            Exec((done ? "" : Migrations[v]) + $"\nPRAGMA user_version = {v + 1};", tx);
            tx.Commit();
        }
    }

    /// <summary>
    /// Adds a message as pending, due now; true if it was added. A message seen before is left alone, except that one
    /// the owner has since flagged is requeued (with its body again) when it had already finished without the flag,
    /// and, with <paramref name="releaseWithheld"/>, a withheld or retrying one is requeued with the body it was just
    /// re-read with (a retrying one starts at <paramref name="retriedAttempts"/>, so it gets fewer tries than a new one).
    /// </summary>
    /// <param name="flagged">
    /// Null when the source can't tell. False clears the stored flag of a finished or withheld message, so flagging it
    /// again later reads it again.
    /// </param>
    /// <param name="backlog">A new row is marked as backlog (older mail the owner asked for): <see cref="NextDue"/> takes it after any other due row.</param>
    /// <param name="clearBacklog">A message seen before that is still queued loses its backlog mark (the main poll reads it: it is new mail).</param>
    public bool Enqueue(SourceMessage m, string source, bool? flagged, DateTimeOffset now, bool releaseWithheld = false,
        int retriedAttempts = 0, bool backlog = false, bool clearBacklog = false, bool initialScan = false)
    {
        lock (_gate)
        {
            (string, object?)[] args =
            [
                ("$id", m.SourceId), ("$source", source), ("$flagged", flagged == true ? 1 : 0), ("$kind", (int)m.Kind),
                ("$from", m.From), ("$subject", m.Subject), ("$received", T(m.ReceivedAt)),
                ("$json", JsonSerializer.Serialize(m)), ("$now", T(now)), ("$retried", retriedAttempts),
                ("$initial", initialScan), ("$backlog", backlog ? 1 : 0), ("$sent", (int)SourceKind.Sent),
            ];
            if (Exec("""
                INSERT OR IGNORE INTO inbox (source_id, source, flagged, kind, sender, subject, received_at,
                    message_json, state, next_at, enqueued_at, updated_at, backlog, initial_scan)
                VALUES ($id, $source, $flagged, $kind, $from, $subject, $received, $json, 0, $now, $now, $now, $backlog, $initial);
                """, null, args) == 1)
                return true;
            if (clearBacklog) Exec("UPDATE inbox SET backlog = 0 WHERE source_id = $id AND backlog = 1 AND state IN (0, 1);", null, args);
            if (releaseWithheld && Exec("""
                UPDATE inbox SET flagged = MAX(flagged, $flagged), state = 0, initial_scan = MAX(initial_scan, $initial),
                    attempts = CASE WHEN state = 6 THEN $retried ELSE 0 END, retries = 0, next_at = $now,
                    message_json = $json, detail = NULL, updated_at = $now,
                    subject_task = CASE WHEN subject_task = 1 AND flagged = 0 AND $flagged = 1 THEN 2 ELSE subject_task END,
                    reread = CASE WHEN flagged = 0 AND $flagged = 1 THEN 0
                        WHEN state = 5 AND flagged = 1 AND subject_task = 0 AND $kind <> $sent THEN 1 ELSE reread END
                WHERE source_id = $id AND state IN (5, 6);
                """, null, args) == 1)
                return true;
            if (flagged is null) return false;
            if (flagged == false)
            {
                // The owner took the flag off: forget it, so a later flag counts as new. Only once the message has
                // finished or been withheld, so one still queued as flagged is read as flagged.
                Exec("UPDATE inbox SET flagged = 0 WHERE source_id = $id AND flagged = 1 AND state IN (2, 3, 4, 5);", null, args);
                return false;
            }
            // Flagged received mail that was skipped as sent mail, or withheld as sent mail while the guard hid its sender
            // (an older build took MailItem.Sent for "the owner sent it"; after 14 days it gave such a row up), now read as
            // received: its flag hasn't been acted on, so it is read once more, as the mail source's. Once per flag (reread), because a mail can turn
            // between sent and received with the guard's gate (docs/SENT-ITEMS.md, "Flagged sent mail").
            if (m.Kind != SourceKind.Sent && Exec("""
                UPDATE inbox SET source = $source, kind = $kind, sender = $from, reread = 1, state = 0, attempts = 0,
                    retries = 0, next_at = $now, message_json = $json, backlog = 0, detail = 'Flagged by owner', updated_at = $now
                WHERE source_id = $id AND flagged = 1 AND reread = 0 AND ((state = 5 AND subject_task = 0)
                    OR (state = 4 AND subject_task = 0 AND detail LIKE $unreadable)
                    OR (state = 3 AND (detail = $notOwner OR (detail = $notExtracted AND source <> $source))));
                """, null, [.. args, ("$notOwner", TaskService.NotOwnerReason), ("$notExtracted", IngestPipeline.NotExtracted),
                    ("$unreadable", IngestPipeline.StillUnreadable + "%")]) == 1)
                return true;
            // Still queued: just mark it flagged. Finished: run it again as an owner-flagged ask.
            // A withheld mail keeps its subject task marked, so the body's read still updates it (2: and a new flag).
            Exec("UPDATE inbox SET flagged = 1, backlog = 0, reread = 0, subject_task = MIN(subject_task * 2, 2) " +
                 "WHERE source_id = $id AND flagged = 0 AND state IN (0, 1);", null, args);
            return Exec("""
                UPDATE inbox SET flagged = 1, reread = 0, subject_task = CASE WHEN state = 5 THEN MIN(subject_task * 2, 2) ELSE 0 END, state = 0, attempts = 0, retries = 0, next_at = $now, message_json = $json, backlog = 0,
                    detail = 'Flagged by owner', updated_at = $now
                WHERE source_id = $id AND flagged = 0 AND state IN (2, 3, 4, 5, 6);
                """, null, args) == 1;
        }
    }

    /// <summary>
    /// The pending or retrying message due soonest (oldest received first), if any is due at <paramref name="now"/>.
    /// Backlog rows (<see cref="Enqueue"/>) come after every other due row of any source, so neither new mail nor
    /// other sources' rows are stuck behind a "Read older mail" backlog. With <paramref name="first"/>, a due row of
    /// that source is taken before any other source's due row; within a source the order is unchanged.
    /// </summary>
    public InboxEntry? NextDue(DateTimeOffset now, string? first = null)
    {
        lock (_gate)
            return Query($"SELECT {Columns} FROM inbox WHERE state IN (0, 1) AND next_at <= $now " +
                         "ORDER BY backlog, source IS NOT $first, next_at, received_at LIMIT 1;",
                ("$now", T(now)), ("$first", first)).FirstOrDefault();
    }

    /// <summary>How many pending or retrying messages are due at <paramref name="now"/> (the rest wait out a back-off).</summary>
    public int CountDue(DateTimeOffset now)
    {
        lock (_gate)
            return Convert.ToInt32(Scalar("SELECT COUNT(*) FROM inbox WHERE state IN (0, 1) AND next_at <= $now;",
                ("$now", T(now))), CultureInfo.InvariantCulture);
    }

    /// <summary>When the next pending or retrying message falls due, or null when the queue is empty.</summary>
    public DateTimeOffset? EarliestDue()
    {
        lock (_gate)
            return Scalar("SELECT MIN(next_at) FROM inbox WHERE state IN (0, 1);") is string s ? P(s) : null;
    }

    public InboxEntry? Get(string sourceId)
    {
        lock (_gate)
            return Query($"SELECT {Columns} FROM inbox WHERE source_id = $id;", ("$id", sourceId)).FirstOrDefault();
    }

    internal InboxEntry? PromoteReadBack(string sourceId)
    {
        lock (_gate)
        {
            var entry = Get(sourceId);
            if (entry is { InitialScan: false, State: InboxState.Pending or InboxState.RetryLater or InboxState.Retrying or InboxState.Withheld })
                Exec("UPDATE inbox SET initial_scan = 1 WHERE source_id = $id;", null, ("$id", sourceId));
            return entry;
        }
    }

    internal IReadOnlyList<InboxEntry> ListRecentCheckedCandidates(DateTimeOffset since)
    {
        lock (_gate)
            return Query($"""
                SELECT {Columns} FROM inbox
                WHERE kind = $email AND received_at >= $since AND state IN ($extracted, $filtered)
                ORDER BY received_at DESC, source_id DESC;
                """, ("$email", (int)SourceKind.Email), ("$since", T(since)),
                ("$extracted", (int)InboxState.Extracted), ("$filtered", (int)InboxState.FilteredOut));
    }

    public IReadOnlyList<InboxEntry> List(params InboxState[] states)
    {
        lock (_gate)
            return Query($"SELECT {Columns} FROM inbox WHERE state IN ({string.Join(",", states.Select(s => (int)s))}) " +
                         "ORDER BY received_at DESC;");
    }

    /// <summary>The newest <paramref name="limit"/> messages in a state.</summary>
    public IReadOnlyList<InboxEntry> Newest(InboxState state, int limit)
    {
        lock (_gate)
            return Query($"SELECT {Columns} FROM inbox WHERE state = {(int)state} ORDER BY received_at DESC LIMIT {limit};");
    }

    public int Count(params InboxState[] states)
    {
        lock (_gate)
            return Convert.ToInt32(Scalar(
                $"SELECT COUNT(*) FROM inbox WHERE state IN ({string.Join(",", states.Select(s => (int)s))});"),
                CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Extracted or filtered out (or, for a message read only in part, failed: <see cref="PartlyRead"/>): terminal, and
    /// the body and recipients are purged. A flagged one read in part is marked <see cref="InboxEntry.Reread"/>, so
    /// "Try again" isn't a new flag. <paramref name="flagged"/> is the
    /// flag state the message was read with. If the owner flagged it meanwhile (a poll ran during extraction), it is
    /// queued again instead, body kept, to be read as a flagged message; returns false then.
    /// </summary>
    public bool Finish(string sourceId, InboxState state, string? detail, int attempts, DateTimeOffset now, bool flagged)
    {
        if (state is not (InboxState.Extracted or InboxState.FilteredOut or InboxState.Failed))
            throw new ArgumentOutOfRangeException(nameof(state));
        lock (_gate)
        {
            (string, object?)[] args =
            [
                ("$s", (int)state), ("$a", attempts), ("$d", detail), ("$now", T(now)), ("$id", sourceId), ("$f", flagged ? 1 : 0),
            ];
            if (Exec("UPDATE inbox SET state = $s, attempts = $a, next_at = NULL, detail = $d, updated_at = $now, " +
                     "message_json = NULL, subject_task = MIN(subject_task, 1), reread = CASE WHEN $s = 4 AND flagged = 1 THEN 1 ELSE reread END " +
                     "WHERE source_id = $id AND flagged = $f;", null, args) == 1)
            {
                Checkpoint();
                return true;
            }
            if (Exec("UPDATE inbox SET state = 0, attempts = 0, retries = 0, next_at = $now, detail = 'Flagged by owner', backlog = 0, " +
                     "updated_at = $now WHERE source_id = $id;", null, args) != 1)
                throw new KeyNotFoundException($"No queued message {sourceId}.");
            return false;
        }
    }

    /// <summary>
    /// Records that a task was made from this message's subject (<see cref="InboxEntry.SubjectTask"/>), which uses up
    /// <see cref="InboxEntry.Reflagged"/>. Only for a queued row read as flagged: a poll can't re-flag that one
    /// meanwhile, so there is no newer mark to overwrite.
    /// </summary>
    public void MarkSubjectTask(string sourceId)
    {
        lock (_gate)
            Exec("UPDATE inbox SET subject_task = 1 WHERE source_id = $id;", null, ("$id", sourceId));
    }

    /// <summary>Starts the detail of a message the model read only in part (a Teams digest with chats left unread); what wasn't read follows.</summary>
    public const string PartlyRead = "Partly read: ";

    /// <summary>Why a retried message went back to skipped: its source no longer returns it. It isn't retried again.</summary>
    public const string GoneDetail = "No longer in the Inbox";

    // Failed rows "Try again" can still read: recent enough for a sweep to reach, and not already found missing.
    private const string Retryable = "state = 4 AND received_at >= $since AND (detail IS NULL OR detail NOT LIKE '" + GoneDetail + "%')";

    /// <summary>
    /// "Try again" for skipped messages. Their bodies are purged, so failed messages received since
    /// <paramref name="since"/> become <see cref="InboxState.Retrying"/>, and the source's next sweeps re-read and
    /// requeue them. Returns how many.
    /// </summary>
    public int RequeueFailed(DateTimeOffset since, DateTimeOffset now)
    {
        lock (_gate)
            return Exec("UPDATE inbox SET state = 6, attempts = 0, retries = 0, detail = 'Trying again', updated_at = $now " +
                        $"WHERE {Retryable};", null, ("$now", T(now)), ("$since", T(since)));
    }

    /// <summary>How many failed messages <see cref="RequeueFailed"/> would take.</summary>
    public int CountRetryable(DateTimeOffset since)
    {
        lock (_gate)
            return Convert.ToInt32(Scalar($"SELECT COUNT(*) FROM inbox WHERE {Retryable};", ("$since", T(since))),
                CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// "Clear" for skipped messages that can't be read again (too old, or gone from the source): they stop being
    /// listed. Kept as filtered out, so they aren't queued again as new. Returns how many.
    /// </summary>
    public int ClearUnretryable(DateTimeOffset since, DateTimeOffset now)
    {
        lock (_gate)
            return Exec("UPDATE inbox SET state = 3, detail = 'Cleared by owner: ' || COALESCE(detail, ''), updated_at = $now " +
                        $"WHERE state = 4 AND NOT ({Retryable});", null, ("$now", T(now)), ("$since", T(since)));
    }

    /// <summary>
    /// Retrying messages of a source untouched since <paramref name="before"/> go back to failed (still retryable).
    /// Returns how many.
    /// </summary>
    public int StopRetrying(string source, DateTimeOffset before, string detail, DateTimeOffset now)
    {
        lock (_gate)
            return Exec("UPDATE inbox SET state = 4, attempts = 0, detail = $d, updated_at = $now " +
                        "WHERE state = 6 AND source = $s AND updated_at < $before;", null,
                ("$d", detail), ("$now", T(now)), ("$s", source), ("$before", T(before)));
    }

    /// <summary>A sweep that should have returned a retrying message didn't: counts it in <see cref="InboxEntry.Attempts"/>.</summary>
    public void CountMiss(string sourceId, DateTimeOffset now)
    {
        lock (_gate)
            Exec("UPDATE inbox SET attempts = attempts + 1 WHERE source_id = $id AND state = 6;", null, ("$id", sourceId));
    }

    /// <summary>Failed: terminal and shown to the owner (sender, subject, reason). The body and recipients are purged.</summary>
    public void Fail(string sourceId, string detail, int attempts, DateTimeOffset now) =>
        Update(sourceId, InboxState.Failed, attempts, null, detail, now, keepMessage: false);

    /// <summary>
    /// The source withheld the body: shown as unreadable until a sweep re-reads it in full
    /// (<see cref="Enqueue"/> with <c>releaseWithheld</c>).
    /// </summary>
    public void Withhold(string sourceId, string detail, DateTimeOffset now) =>
        Update(sourceId, InboxState.Withheld, 0, null, detail, now, keepMessage: false);

    /// <summary>When the oldest of a source's withheld messages was received, or null when it has none.</summary>
    public DateTimeOffset? OldestWithheld(string source) => Oldest(source, InboxState.Withheld);

    /// <summary>When the oldest of a source's messages in <paramref name="state"/> was received, or null when it has none.</summary>
    public DateTimeOffset? Oldest(string source, InboxState state)
    {
        lock (_gate)
            return Scalar($"SELECT MIN(received_at) FROM inbox WHERE state = {(int)state} AND source = $s;", ("$s", source)) is string s
                ? P(s) : null;
    }

    /// <summary>
    /// Records an attempt before the extractor runs, due again at <paramref name="retryAt"/>: if the process dies
    /// mid-extraction the attempt still counts and the message goes to the back, so a poison message can't crash-loop.
    /// </summary>
    public void BeginAttempt(string sourceId, int attempts, DateTimeOffset retryAt, DateTimeOffset now)
    {
        lock (_gate)
            Exec("UPDATE inbox SET attempts = $a, next_at = $next, updated_at = $now WHERE source_id = $id;", null,
                ("$a", attempts), ("$next", T(retryAt)), ("$now", T(now)), ("$id", sourceId));
    }

    /// <summary>Undoes <see cref="BeginAttempt"/> when the attempt was cancelled by shutdown, not by the message.</summary>
    public void UndoAttempt(InboxEntry entry, DateTimeOffset now)
    {
        lock (_gate)
            Exec("UPDATE inbox SET attempts = $a, next_at = $next, updated_at = $now WHERE source_id = $id;", null,
                ("$a", entry.Attempts), ("$next", T(entry.NextAttemptAt ?? now)), ("$now", T(now)), ("$id", entry.SourceId));
    }

    public void Retry(string sourceId, int attempts, int retries, DateTimeOffset nextAt, string? detail, DateTimeOffset now) =>
        Update(sourceId, InboxState.RetryLater, attempts, nextAt, detail, now, keepMessage: true, retries);

    private void Update(string id, InboxState state, int attempts, DateTimeOffset? nextAt, string? detail,
        DateTimeOffset now, bool keepMessage, int? retries = null)
    {
        lock (_gate)
        {
            var sql = "UPDATE inbox SET state = $s, attempts = $a, next_at = $next, detail = $d, updated_at = $now" +
                      (keepMessage ? "" : ", message_json = NULL") + (retries is null ? "" : ", retries = $r") +
                      " WHERE source_id = $id;";
            if (Exec(sql, null, ("$s", (int)state), ("$a", attempts), ("$next", nextAt is { } n ? T(n) : null),
                    ("$d", detail), ("$now", T(now)), ("$id", id), ("$r", retries ?? 0)) != 1)
                throw new KeyNotFoundException($"No queued message {id}.");
            if (!keepMessage) Checkpoint();
        }
    }

    /// <summary>
    /// Checkpoints that couldn't empty the WAL (a reader held it), so a purged body may stay in the log until the next
    /// purge. There is only one connection, so this should stay 0.
    /// </summary>
    public int CheckpointsBusy { get; private set; }

    /// <summary>Empties the WAL; retries once if busy, then counts it in <see cref="CheckpointsBusy"/>.</summary>
    private void Checkpoint()
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var cmd = Command("PRAGMA wal_checkpoint(TRUNCATE);", null, []);
            using var r = cmd.ExecuteReader();
            if (!r.Read() || r.GetInt32(0) == 0) return; // one row: (busy, log frames, checkpointed frames)
            if (attempt == 0) Thread.Sleep(50); // let a passing reader finish
        }
        CheckpointsBusy++;
    }

    public DateTimeOffset? GetWatermark(string source)
    {
        lock (_gate)
            return Scalar("SELECT last_read FROM watermarks WHERE source = $s;", ("$s", source)) is string s ? P(s) : null;
    }

    /// <summary>Where the first read of a source started: sweeps never reach further back than this.</summary>
    public DateTimeOffset? GetFirstRead(string source)
    {
        lock (_gate)
            return Scalar("SELECT first_read FROM watermarks WHERE source = $s;", ("$s", source)) is string s ? P(s) : null;
    }

    /// <summary>Moves the watermark forward; never back. The first call also sets <see cref="GetFirstRead"/>.</summary>
    public void AdvanceWatermark(string source, DateTimeOffset to, bool initialPending = false)
    {
        lock (_gate)
            Exec("""
                INSERT INTO watermarks (source, last_read, first_read, initial_pending) VALUES ($s, $t, $t, $pending)
                ON CONFLICT(source) DO UPDATE SET last_read = MAX(last_read, excluded.last_read),
                    initial_pending = excluded.initial_pending;
                """, null, ("$s", source), ("$t", T(to)), ("$pending", initialPending));
    }

    internal bool InitialPending(string source)
    {
        lock (_gate)
            return Scalar("SELECT initial_pending FROM watermarks WHERE source = $s;", ("$s", source)) is 1L;
    }

    /// <summary>Moves a source's watermark and first read forward to <paramref name="to"/>; never back.</summary>
    public void ResetStart(string source, DateTimeOffset to)
    {
        lock (_gate)
            Exec("""
                INSERT INTO watermarks (source, last_read, first_read) VALUES ($s, $t, $t)
                ON CONFLICT(source) DO UPDATE SET last_read = MAX(last_read, excluded.last_read),
                    first_read = MAX(COALESCE(first_read, excluded.first_read), excluded.first_read);
                """, null, ("$s", source), ("$t", T(to)));
    }

    public void Dispose()
    {
        lock (_gate) _db.Dispose();
    }

    // ---- SQL helpers ----

    private static string T(DateTimeOffset t) =>
        t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static DateTimeOffset P(string s) =>
        DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private SqliteCommand Command(string sql, SqliteTransaction? tx, (string, object?)[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private int Exec(string sql, SqliteTransaction? tx = null, params (string, object?)[] args)
    {
        using var cmd = Command(sql, tx, args);
        return cmd.ExecuteNonQuery();
    }

    private object? Scalar(string sql, params (string, object?)[] args)
    {
        using var cmd = Command(sql, null, args);
        return cmd.ExecuteScalar() is var r and not DBNull ? r : null;
    }

    private List<InboxEntry> Query(string sql, params (string, object?)[] args)
    {
        using var cmd = Command(sql, null, args);
        using var r = cmd.ExecuteReader();
        var list = new List<InboxEntry>();
        while (r.Read())
            list.Add(new InboxEntry(
                r.GetString(0), r.GetString(10), r.GetInt32(11) != 0, (SourceKind)r.GetInt32(1), r.GetString(2), r.GetString(3), P(r.GetString(4)),
                (InboxState)r.GetInt32(5), r.GetInt32(6), r.IsDBNull(7) ? null : P(r.GetString(7)),
                r.IsDBNull(8) ? null : r.GetString(8),
                r.IsDBNull(9) ? null : JsonSerializer.Deserialize<SourceMessage>(r.GetString(9)), r.GetInt32(12),
                r.GetInt32(13) != 0, r.GetInt32(13) == 2, r.GetInt32(14) != 0, r.GetBoolean(15)));
        return list;
    }
}
