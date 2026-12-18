using System.Diagnostics;
using System.Reflection;
using Microsoft.Data.Sqlite;
using TaskApp.Core;
using Xunit.Abstractions;

namespace TaskApp.Core.Tests;

/// <summary>Schema v7: <c>task_events</c>, <c>tasks.progress</c>, the backfill and the store's event API.</summary>
public class TaskEventStoreTests(ITestOutputHelper output)
{
    private static string[] Steps => (string[])typeof(TaskStore)
        .GetField("Migrations", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    private static string V6 => string.Join("\n", Steps.Take(6)) + "\nPRAGMA user_version = 6;\n";

    private static string Id(int n) => $"6f1c2b1e-0000-4000-8000-{n:D12}";

    private static string T(int day, int hour = 9) => $"2025-12-{day:D2}T{hour:D2}:00:00.0000000+00:00";

    private static DateTimeOffset At(int day, int hour = 9) => new(2025, 12, day, hour, 0, 0, TimeSpan.Zero);

    private static string Row(int n, int state, string? closed = null, string? chased = null, string? flagged = null,
        int notMine = 0, string? newest = null, params string[] sources)
    {
        string Q(string? v) => v is null ? "NULL" : $"'{v}'";
        var sql = $"""
            INSERT INTO tasks (id, summary, source_kind, created_at, asked_at, effort, state, last_touched_at,
                chased_at, closed_at, flagged_at, not_mine, newest_source_at)
            VALUES ('{Id(n)}', 'Task {n}', 0, '{T(2)}', '{T(1)}', 0, {state}, '{T(2)}',
                {Q(chased)}, {Q(closed)}, {Q(flagged)}, {notMine}, {Q(newest ?? T(1))});
            """;
        for (var i = 0; i < sources.Length; i++)
            sql += $"INSERT INTO task_sources VALUES ('{sources[i]}', '{Id(n)}', {i});\n";
        return sql;
    }

    private sealed class TempDb : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"taskapp-test-{Guid.NewGuid():N}.db");

        public TempDb() { }

        /// <summary>A file another test owns (a backup): only read, never deleted from here.</summary>
        public TempDb(string path) => Path = path;

        private SqliteConnection Connect()
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString());
            db.Open();
            return db;
        }

        public void Run(string sql)
        {
            using var db = Connect();
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        public object? Scalar(string sql)
        {
            using var db = Connect();
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar();
        }

        public void Dispose()
        {
            foreach (var p in new[] { Path, Path + "-wal", Path + "-shm", Path + "-journal" }) File.Delete(p);
            foreach (var p in Directory.GetFiles(System.IO.Path.GetDirectoryName(Path)!, System.IO.Path.GetFileName(Path) + ".v*.bak*"))
                File.Delete(p);
        }
    }

    private static (TaskEventKind, string?, DateTimeOffset, DateTimeOffset?, string?) Line(TaskEvent e) =>
        (e.Kind, e.SourceId, e.At, e.SourceAt, e.New);

    [Fact]
    public void Migrating_a_v6_file_backfills_the_history_each_task_still_shows()
    {
        using var file = new TempDb();
        file.Run(V6
            // Open, a later source: no received time for it.
            + Row(1, state: 1, sources: ["a1", "a2"])
            // Done, chased: the newest source is the chaser (its time is chased_at), the middle one has no time.
            + Row(2, state: 3, closed: T(6), chased: T(4), newest: T(4), sources: ["b1", "b2", "b3"])
            // Not mine, reopened by a flag before it was closed again.
            + Row(3, state: 4, closed: T(7), flagged: T(5), notMine: 1, sources: ["c1"])
            // Chased, but a newer mail came after: the chaser's source is unknown.
            + Row(4, state: 1, chased: T(3), newest: T(4), sources: ["d1", "d2"])
            // Dropped, no sources at all.
            + Row(5, state: 4, closed: T(3))
            // Older mail read later (Read older mail): the chaser was received before Task created the task.
            + Row(6, state: 1, chased: T(1, 12), newest: T(1, 12), sources: ["e1", "e2"]));

        using var store = TaskStore.Open(file.Path);

        Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
        Assert.StartsWith($"schema v6 -> v{TaskStore.LatestVersion} in ", store.MigrationNote);
        // The v6 file is kept once, for a downgrade by hand.
        Assert.Equal(6L, new TempDb(file.Path + ".v6.bak").Scalar("PRAGMA user_version;"));
        Assert.Equal(6, store.All(TaskDirection.Owed).Count);
        Assert.Equal(0L, file.Scalar("SELECT COUNT(*) FROM tasks WHERE progress <> 0;"));
        Assert.All(Enumerable.Range(1, 6).SelectMany(n => store.Events(Guid.Parse(Id(n)))),
            e => Assert.Equal(TaskEventCause.Backfill, e.Cause));

        Assert.Equal([
            (TaskEventKind.Created, "a1", At(2), At(1), null),
            (TaskEventKind.SourceAdded, "a2", At(2), null, null),
        ], store.Events(Guid.Parse(Id(1))).Select(Line));
        Assert.Equal([
            (TaskEventKind.Created, "b1", At(2), At(1), null),
            (TaskEventKind.SourceAdded, "b2", At(2), null, null),
            (TaskEventKind.SourceAdded, "b3", At(4), At(4), null),
            (TaskEventKind.State, null, At(6), null, "done"),
        ], store.Events(Guid.Parse(Id(2))).Select(Line));
        Assert.Equal([
            (TaskEventKind.Created, "c1", At(2), null, null), // the flag moved asked_at: first source's time lost
            (TaskEventKind.Reopened, null, At(5), null, null),
            (TaskEventKind.State, null, At(7), null, "not_mine"),
        ], store.Events(Guid.Parse(Id(3))).Select(Line));
        Assert.Equal([
            (TaskEventKind.Created, "d1", At(2), At(1), null),
            (TaskEventKind.SourceAdded, "d2", At(2), null, null),
            (TaskEventKind.SourceAdded, null, At(3), At(3), null),
        ], store.Events(Guid.Parse(Id(4))).Select(Line));
        Assert.Equal([
            (TaskEventKind.Created, null, At(2), At(1), null),
            (TaskEventKind.State, null, At(3), null, "dropped"),
        ], store.Events(Guid.Parse(Id(5))).Select(Line));
        Assert.Equal([
            (TaskEventKind.Created, "e1", At(2), At(1), null),
            (TaskEventKind.SourceAdded, "e2", At(1, 12), At(1, 12), null),
        ], store.Events(Guid.Parse(Id(6))).Select(Line));
    }

    [Fact]
    public void A_v7_migration_that_fails_part_way_leaves_the_file_at_v6()
    {
        using var file = new TempDb();
        // The index name is taken, so the step fails after it has added the column and the table.
        file.Run(V6 + Row(1, state: 3, closed: T(6), sources: ["a1", "a2"]) + "CREATE INDEX ix_task_events_task ON tasks(id);");

        Assert.Throws<SqliteException>(() => TaskStore.Open(file.Path));

        Assert.Equal(6L, file.Scalar("PRAGMA user_version;"));
        Assert.Equal(0L, file.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'task_events';"));
        Assert.Equal(0L, file.Scalar("SELECT COUNT(*) FROM pragma_table_info('tasks') WHERE name = 'progress';"));
        Assert.Equal("Task 1", file.Scalar($"SELECT summary FROM tasks WHERE id = '{Id(1)}';"));
        Assert.Equal(2L, file.Scalar("SELECT COUNT(*) FROM task_sources;"));
    }

    [Fact]
    public void Opening_a_v7_file_again_or_rerunning_the_backfill_adds_nothing()
    {
        using var file = new TempDb();
        file.Run(V6 + Row(1, state: 3, closed: T(6), sources: ["a1", "a2"]));
        TaskStore.Open(file.Path).Dispose();
        var migrated = File.ReadAllBytes(file.Path);

        using (var store = TaskStore.Open(file.Path))
        {
            Assert.Null(store.MigrationNote);
            var backfill = (string)typeof(TaskStore)
                .GetField("BackfillV7", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            Assert.Equal(0, store.Atomic(() => store.Exec(backfill)));
            Assert.Equal(3, store.Events(Guid.Parse(Id(1))).Count);
        }
        Assert.Equal(3L, file.Scalar("SELECT COUNT(*) FROM task_events;"));
        TaskStore.Open(file.Path).Dispose();
        Assert.Equal(migrated, File.ReadAllBytes(file.Path));
    }

    [Fact]
    public void V8_backfills_only_the_tasks_a_v7_build_left_without_history()
    {
        using var file = new TempDb();
        // A v7 build: task 1 was backfilled (and commented on since), task 2 was made after the migration, with no events.
        file.Run(string.Join("\n", Steps.Take(7)) + "\nPRAGMA user_version = 7;\n"
            + Row(1, state: 1, sources: ["a1"]) + Row(2, state: 3, closed: T(6), sources: ["b1", "b2"]) + $"""
            INSERT INTO task_events (task_id, at, kind, cause, text) VALUES ('{Id(1)}', '{T(3)}', 'comment', 'owner', 'Called Sam');
            """);

        using var store = TaskStore.Open(file.Path);

        Assert.StartsWith($"schema v7 -> v{TaskStore.LatestVersion} in ", store.MigrationNote);
        Assert.Equal([TaskEventKind.Comment], store.Events(Guid.Parse(Id(1))).Select(e => e.Kind));
        Assert.Equal([
            (TaskEventKind.Created, "b1", At(2), At(1), null),
            (TaskEventKind.SourceAdded, "b2", At(2), null, null),
            (TaskEventKind.State, null, At(6), null, "done"),
        ], store.Events(Guid.Parse(Id(2))).Select(Line));
    }

    [Fact]
    public void A_leftover_backup_tmp_is_replaced_and_a_failed_backup_leaves_no_file_to_skip_a_retry()
    {
        using var file = new TempDb();
        file.Run(V6 + Row(1, state: 1, sources: ["a1"]));
        var (bak, tmp) = (file.Path + ".v6.bak", file.Path + ".v6.bak.tmp");
        File.WriteAllBytes(tmp, [1, 2, 3]); // a copy cut short by a crash
        using (var store = TaskStore.Open(file.Path))
            Assert.Contains("; backup ok: " + Path.GetFileName(bak), store.MigrationNote);
        Assert.Equal(6L, new TempDb(bak).Scalar("PRAGMA user_version;"));
        Assert.False(File.Exists(tmp));

        using var other = new TempDb();
        other.Run(V6 + Row(1, state: 1, sources: ["a1"]));
        var blocked = other.Path + ".v6.bak.tmp";
        Directory.CreateDirectory(blocked); // the copy can't be written
        try
        {
            using (var store = TaskStore.Open(other.Path))
            {
                Assert.Contains("; backup failed: ", store.MigrationNote);
                Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion); // the migration still ran
            }
            Assert.False(File.Exists(other.Path + ".v6.bak")); // nothing that would stop the next bump trying again
        }
        finally
        {
            Directory.Delete(blocked);
        }
    }

    [Fact]
    public void A_fresh_store_starts_at_the_latest_version_with_an_empty_history_and_the_index()
    {
        using var file = new TempDb();
        using (var store = TaskStore.Open(file.Path))
            Assert.Equal((TaskStore.LatestVersion, $"created at schema v{TaskStore.LatestVersion}"), (store.SchemaVersion, store.MigrationNote));
        Assert.Equal(0L, file.Scalar("SELECT COUNT(*) FROM task_events;"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file.Path)!, Path.GetFileName(file.Path) + ".v*.bak"));
        Assert.Equal("CREATE INDEX ix_task_events_task ON task_events(task_id, seq)",
            file.Scalar("SELECT sql FROM sqlite_master WHERE name = 'ix_task_events_task';"));
        Assert.Equal("0", file.Scalar("SELECT dflt_value FROM pragma_table_info('tasks') WHERE name = 'progress';"));
    }

    [Fact]
    public void Refuses_a_newer_file_and_leaves_it_untouched()
    {
        using var file = new TempDb();
        file.Run(V6 + Row(1, state: 1, sources: ["a1"]));
        TaskStore.Open(file.Path).Dispose();
        file.Run($"PRAGMA user_version = {TaskStore.LatestVersion + 1};");
        var before = File.ReadAllBytes(file.Path);

        var ex = Assert.Throws<InvalidOperationException>(() => TaskStore.Open(file.Path));

        Assert.Contains($"v{TaskStore.LatestVersion + 1} is newer", ex.Message);
        Assert.Equal(before, File.ReadAllBytes(file.Path));
    }

    private static TaskItem NewTask() => new()
    {
        Id = Guid.NewGuid(),
        Summary = "Send the venue list",
        SourceKind = SourceKind.Email,
        SourceIds = ["m-1"],
        CreatedAt = At(2),
        AskedAt = At(1),
        Effort = Effort.Quick,
        State = TaskState.Active,
        LastTouchedAt = At(2),
    };

    private static TaskEvent Comment(Guid task, string text) =>
        new() { TaskId = task, At = At(3), Kind = TaskEventKind.Comment, Cause = TaskEventCause.Owner, Text = text };

    [Fact]
    public void Appends_and_reads_events_in_order_with_every_field()
    {
        using var store = TaskStore.InMemory();
        var task = NewTask();
        store.Save(task);
        var due = new TaskEvent
        {
            TaskId = task.Id, At = At(3, 10), Kind = TaskEventKind.Due, Cause = TaskEventCause.Mail,
            SourceId = "m-2", SourceAt = At(3, 8), Old = T(9), New = T(5),
        };

        var seqs = store.Atomic(() => new[] { store.AppendEvent(due), store.AppendEvent(Comment(task.Id, "Asked Sam")) });

        var events = store.Events(task.Id).Skip(1).ToList(); // after the line saving it wrote
        Assert.Equal(seqs, events.Select(e => e.Seq));
        Assert.Equal(due with { Seq = seqs[0] }, events[0]);
        Assert.Equal(("Asked Sam", TaskEventKind.Comment), (events[1].Text, events[1].Kind));
        Assert.Empty(store.Events(Guid.NewGuid()));
    }

    [Fact]
    public void An_event_is_appended_only_inside_Atomic_and_rolls_back_with_it()
    {
        using var store = TaskStore.InMemory();
        var task = NewTask();
        store.Save(task);

        Assert.Throws<InvalidOperationException>(() => store.AppendEvent(Comment(task.Id, "Outside")));
        Assert.Throws<TimeoutException>(() => store.Atomic<bool>(() =>
        {
            store.AppendEvent(Comment(task.Id, "Rolled back"));
            throw new TimeoutException();
        }));

        Assert.Equal([TaskEventKind.Created], store.Events(task.Id).Select(e => e.Kind));
    }

    [Fact]
    public void Foreign_keys_and_checks_refuse_bad_events_and_deleting_a_task_takes_its_history()
    {
        using var store = TaskStore.InMemory();
        var task = NewTask();
        store.Save(task);

        Assert.Throws<SqliteException>(() => store.Atomic(() => store.AppendEvent(Comment(Guid.NewGuid(), "No task"))));
        foreach (var (kind, cause) in new[] { ("bogus", "owner"), ("comment", "bogus") })
            Assert.Throws<SqliteException>(() => store.Atomic(() => store.Exec(
                "INSERT INTO task_events (task_id, at, kind, cause) VALUES ($t, $at, $k, $c);",
                ("$t", task.Id.ToString()), ("$at", T(3)), ("$k", kind), ("$c", cause))));
        // Every kind and cause the code can write passes the CHECKs.
        store.Atomic(() =>
        {
            foreach (var kind in Enum.GetValues<TaskEventKind>())
                foreach (var cause in Enum.GetValues<TaskEventCause>())
                    store.AppendEvent(new TaskEvent { TaskId = task.Id, At = At(3), Kind = kind, Cause = cause });
            return true;
        });
        Assert.Equal(1 + Enum.GetValues<TaskEventKind>().Length * Enum.GetValues<TaskEventCause>().Length, store.Events(task.Id).Count);

        store.Atomic(() => store.AppendEvent(Comment(task.Id, "Kept until the task goes")));
        store.Atomic(() => store.Exec("DELETE FROM tasks WHERE id = $t;", ("$t", task.Id.ToString())));

        Assert.Empty(store.Events(task.Id));
    }

    [Fact]
    public void Deletes_only_the_named_comment_of_its_own_task()
    {
        using var store = TaskStore.InMemory();
        var task = NewTask();
        var other = NewTask() with { SourceIds = ["m-9"] };
        store.Save(task);
        store.Save(other);
        var (comment, state) = store.Atomic(() => (
            store.AppendEvent(Comment(task.Id, "Wrong number, call back")),
            store.AppendEvent(new TaskEvent
            {
                TaskId = task.Id, At = At(4), Kind = TaskEventKind.State, Cause = TaskEventCause.Owner, Old = "active", New = "done",
            })));

        Assert.False(store.DeleteComment(other.Id, comment));
        Assert.False(store.DeleteComment(task.Id, state));
        Assert.True(store.DeleteComment(task.Id, comment));
        Assert.False(store.DeleteComment(task.Id, comment));

        Assert.Equal([state], store.Events(task.Id).Skip(1).Select(e => e.Seq));
    }

    [Fact]
    public void Backfills_five_thousand_tasks_quickly()
    {
        using var file = new TempDb();
        // Every task has two sources; every third is done and chased by its second, every fifth was reopened by a flag.
        file.Run(V6 + $"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 5000)
            INSERT INTO tasks (id, summary, source_kind, created_at, asked_at, effort, state, last_touched_at,
                chased_at, closed_at, flagged_at, newest_source_at)
            SELECT printf('6f1c2b1e-0000-4000-8000-%012d', i), 'Task ' || i, 0, '{T(2)}', '{T(1)}', 0,
                CASE WHEN i % 3 = 0 THEN 3 ELSE 1 END, '{T(2)}',
                CASE WHEN i % 3 = 0 THEN '{T(4)}' END, CASE WHEN i % 3 = 0 THEN '{T(6)}' END,
                CASE WHEN i % 5 = 0 THEN '{T(5)}' END, CASE WHEN i % 3 = 0 THEN '{T(4)}' ELSE '{T(1)}' END
            FROM n;
            INSERT INTO task_sources SELECT 's1-' || id, id, 0 FROM tasks;
            INSERT INTO task_sources SELECT 's2-' || id, id, 1 FROM tasks;
            """);

        var clock = Stopwatch.StartNew();
        using var store = TaskStore.Open(file.Path);
        clock.Stop();
        output.WriteLine($"Opened and backfilled 5,000 tasks in {clock.ElapsedMilliseconds} ms.");

        // Shared CI runners are slower than a dev PC; still catches an order-of-magnitude regression.
        var ceiling = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" ? 30 : 10;
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(ceiling), $"Migration took {clock.Elapsed}.");
        // created + source_added each (a chased task's second source is its chaser); done: + state; flagged: + reopened.
        Assert.Equal(5000L * 2 + 1666 + 1000, Convert.ToInt64(file.Scalar("SELECT COUNT(*) FROM task_events;")));
        Assert.Equal(4, store.Events(Guid.Parse(Id(15))).Count); // done, chased (its second source) and flagged
    }
}
