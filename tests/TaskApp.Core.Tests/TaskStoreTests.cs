using System.Reflection;
using Microsoft.Data.Sqlite;
using TaskApp.Core;

namespace TaskApp.Core.Tests;

public class TaskStoreTests
{
    [Fact]
    public void New_store_is_at_latest_schema_version()
    {
        using var store = TaskStore.InMemory();
        Assert.Equal(24, TaskStore.LatestVersion);
        Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
    }

    [Fact]
    public void Round_trips_every_field()
    {
        using var store = TaskStore.InMemory();
        var plus2 = TimeSpan.FromHours(2);
        var task = new TaskItem
        {
            Id = Guid.NewGuid(),
            Summary = "Book the team offsite room",
            Requester = "Alex Moreno",
            SourceKind = SourceKind.TeamsDigest,
            SourceIds = ["a-1", "a-2"],
            ConversationId = "conv-7",
            CreatedAt = new DateTimeOffset(2025, 12, 1, 8, 30, 0, plus2),
            AskedAt = new DateTimeOffset(2025, 11, 30, 17, 5, 12, TimeSpan.Zero).AddTicks(1234),
            DueAt = new DateTimeOffset(2025, 12, 5, 12, 0, 0, plus2),
            Effort = Effort.Large,
            State = TaskState.Snoozed,
            SnoozedUntil = new DateTimeOffset(2025, 12, 2, 9, 0, 0, plus2),
            LastSurfacedAt = new DateTimeOffset(2025, 12, 1, 9, 0, 0, plus2),
            LastTouchedAt = new DateTimeOffset(2025, 12, 1, 9, 1, 0, plus2),
            ChasedAt = new DateTimeOffset(2025, 12, 1, 12, 0, 0, plus2),
            ClosedAt = new DateTimeOffset(2025, 12, 3, 9, 0, 0, plus2),
            NotMine = true,
            Notes = "Ask facilities first",
            CarriedOverTo = new DateTimeOffset(2025, 12, 2, 9, 0, 0, plus2),
            ContactId = Guid.NewGuid(),
            RequesterAddress = "alex.moreno@contoso.example",
            OwnerSnoozes = 3,
            ModelEffort = Effort.Quick,
            NewestSourceAt = new DateTimeOffset(2025, 12, 1, 11, 0, 0, plus2),
            Direction = TaskDirection.Waiting,
            ChaseAt = new DateTimeOffset(2025, 12, 4, 9, 0, 0, plus2),
            Chases = 2,
            AnsweredAt = new DateTimeOffset(2025, 12, 2, 15, 0, 0, plus2),
            AnsweredId = "in-reply-42",
        };
        new ContactStore(store).Add(new Contact
        {
            Id = task.ContactId.Value, DisplayName = "Alex Moreno", CreatedAt = Fx.Wed10am, UpdatedAt = Fx.Wed10am,
        });

        store.Save(task);
        var back = store.Get(task.Id)!;

        Assert.Equal(task with { SourceIds = [] }, back with { SourceIds = [] });
        Assert.Equal(task.SourceIds, back.SourceIds);
        // Same instants; stored and read back as UTC.
        Assert.Equal(TimeSpan.Zero, back.DueAt!.Value.Offset);
        Assert.Equal(task.DueAt!.Value.UtcDateTime, back.DueAt.Value.UtcDateTime);
    }

    [Fact]
    public void Round_trips_the_sent_source_kind()
    {
        using var store = TaskStore.InMemory();
        var task = Fx.Task() with { SourceKind = SourceKind.Sent };
        store.Save(task);
        Assert.Equal(SourceKind.Sent, store.Get(task.Id)!.SourceKind);
    }

    [Fact]
    public void Round_trips_the_copilot_source_kind()
    {
        using var store = TaskStore.InMemory();
        var task = Fx.Task() with { SourceKind = SourceKind.Copilot, SourceIds = ["copilot:https://contoso.example/item?id=7"] };
        store.Save(task);
        var back = store.Get(task.Id)!;
        Assert.Equal(SourceKind.Copilot, back.SourceKind);
        Assert.Equal(task.SourceIds, back.SourceIds);
        Assert.Equal(task.Id, store.FindBySourceId("copilot:https://contoso.example/item?id=7")!.Id);
    }

    [Fact]
    public void Round_trips_nulls()
    {
        using var store = TaskStore.InMemory();
        var task = Fx.Task(requester: null);
        store.Save(task);
        var back = store.Get(task.Id)!;
        Assert.Null(back.Requester);
        Assert.Null(back.DueAt);
        Assert.Null(back.SnoozedUntil);
        Assert.Null(back.ConversationId);
        Assert.Null(back.Notes);
        Assert.False(back.NotMine);
    }

    [Fact]
    public void Atomic_rolls_back_on_failure()
    {
        using var store = TaskStore.InMemory();
        var task = Fx.Task();
        Assert.Throws<InvalidOperationException>(() => store.Atomic<bool>(() =>
        {
            store.Save(task);
            throw new InvalidOperationException("boom");
        }));
        Assert.Empty(store.All(TaskDirection.Owed));
    }

    [Fact]
    public void Save_updates_in_place_and_replaces_source_ids()
    {
        using var store = TaskStore.InMemory();
        var task = Fx.Task();
        store.Save(task);
        store.Save(task with { Summary = "Changed", SourceIds = [.. task.SourceIds, "extra"] });

        Assert.Single(store.All(TaskDirection.Owed));
        var back = store.Get(task.Id)!;
        Assert.Equal("Changed", back.Summary);
        Assert.Equal([task.SourceIds[0], "extra"], back.SourceIds);
        Assert.Equal(task.Id, store.FindBySourceId("extra")!.Id);
    }

    [Fact]
    public void Finds_by_source_conversation_and_state()
    {
        using var store = TaskStore.InMemory();
        var a = Fx.Task(state: TaskState.New) with { ConversationId = "c1" };
        var b = Fx.Task(state: TaskState.Done) with { ConversationId = "c1", CreatedAt = Fx.Wed10am.AddHours(1) };
        var c = Fx.Task(state: TaskState.Active);
        foreach (var t in new[] { a, b, c }) store.Save(t);

        Assert.Equal(a.Id, store.FindBySourceId(a.SourceIds[0])!.Id);
        Assert.Null(store.FindBySourceId("nope"));
        Assert.Equal([b.Id, a.Id], store.FindByConversation("c1", direction: null).Select(t => t.Id));
        Assert.Equal([c.Id], store.ListByState(TaskDirection.Owed, TaskState.Active).Select(t => t.Id));
        Assert.Equal(2, store.ListByState(TaskDirection.Owed, TaskState.New, TaskState.Done).Count);
        Assert.Equal(3, store.ListByState(TaskDirection.Owed).Count);
    }

    [Fact]
    public void File_store_survives_reopen()
    {
        var path = Path.Combine(Path.GetTempPath(), $"taskapp-test-{Guid.NewGuid():N}.db");
        try
        {
            var task = Fx.Task();
            using (var store = TaskStore.Open(path)) store.Save(task);
            using (var store = TaskStore.Open(path))
            {
                Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
                Assert.Equal(task.Summary, store.Get(task.Id)!.Summary);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Refuses_a_newer_schema()
    {
        var path = Path.Combine(Path.GetTempPath(), $"taskapp-test-{Guid.NewGuid():N}.db");
        try
        {
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "PRAGMA user_version = 99;";
                cmd.ExecuteNonQuery();
            }
            Assert.Throws<InvalidOperationException>(() => TaskStore.Open(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Any_says_whether_the_store_holds_a_task()
    {
        using var store = TaskStore.InMemory();
        Assert.False(store.Any());
        var task = Fx.Task(state: TaskState.Dropped);
        store.Save(task);
        Assert.True(store.Any());
    }

    private const string V1Schema = """
        CREATE TABLE tasks (id TEXT PRIMARY KEY, summary TEXT NOT NULL, requester TEXT,
            source_kind INTEGER NOT NULL, conversation_id TEXT, created_at TEXT NOT NULL,
            asked_at TEXT NOT NULL, due_at TEXT, effort INTEGER NOT NULL, state INTEGER NOT NULL,
            snoozed_until TEXT, last_surfaced_at TEXT, last_touched_at TEXT NOT NULL, chased_at TEXT,
            closed_at TEXT, not_mine INTEGER NOT NULL DEFAULT 0, notes TEXT);
        CREATE INDEX ix_tasks_conversation ON tasks(conversation_id);
        CREATE INDEX ix_tasks_state ON tasks(state);
        CREATE TABLE task_sources (source_id TEXT PRIMARY KEY,
            task_id TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE, ordinal INTEGER NOT NULL);
        CREATE INDEX ix_task_sources_task ON task_sources(task_id);
        PRAGMA user_version = 1;
        """;

    private const string OldId = "6f1c2b1e-0000-4000-8000-000000000001";

    private const string OldRow = $"""
        INSERT INTO tasks (id, summary, source_kind, created_at, asked_at, effort, state, last_touched_at)
            VALUES ('{OldId}', 'Old task', 0, '2025-12-01T08:00:00.0000000+00:00',
            '2025-12-01T08:00:00.0000000+00:00', 0, 1, '2025-12-01T08:00:00.0000000+00:00');
        INSERT INTO task_sources (source_id, task_id, ordinal) VALUES ('old-src', '{OldId}', 0);
        """;

    [Fact]
    public void Migration_from_v22_adds_only_checked_headers_and_state()
    {
        using var file = new TempDb();
        file.Run(string.Join('\n', MigrationSteps().Take(22)) + "PRAGMA user_version = 22;");
        using var store = TaskStore.Open(file.Path);
        Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
        Assert.Equal("mail_id,sender_name,sender_address,subject,received_at,checked_at,kind,marked_read_at,is_first_run,opened_at",
            file.Scalar("SELECT group_concat(name) FROM pragma_table_info('checked_emails');"));
    }

    /// <summary>A temp file path, deleted (with SQLite's side files) when disposed.</summary>
    internal sealed class TempDb : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"taskapp-test-{Guid.NewGuid():N}.db");

        public void Run(string sql)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        public object? Scalar(string sql)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar();
        }

        public void Dispose()
        {
            foreach (var p in new[] { Path, Path + "-wal", Path + "-shm", Path + "-journal" }) File.Delete(p);
            foreach (var p in Directory.GetFiles(System.IO.Path.GetDirectoryName(Path)!, System.IO.Path.GetFileName(Path) + ".v*.bak"))
                File.Delete(p); // the copy kept before migrating
        }
    }

    [Fact]
    public void Migrates_a_v1_file_and_keeps_its_tasks()
    {
        using var file = new TempDb();
        file.Run(V1Schema + OldRow);

        using var store = TaskStore.Open(file.Path);
        Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
        var back = store.Get(Guid.Parse(OldId))!;
        Assert.Equal("Old task", back.Summary);
        Assert.Equal(["old-src"], back.SourceIds);
        Assert.Null(back.CarriedOverTo);
    }

    [Fact]
    public void Migrates_an_empty_v1_file()
    {
        using var file = new TempDb();
        file.Run(V1Schema);

        using var store = TaskStore.Open(file.Path);
        Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
        Assert.False(store.Any());
        var task = Fx.Task() with { CarriedOverTo = Fx.Wed10am };
        store.Save(task);
        Assert.Equal(Fx.Wed10am, store.Get(task.Id)!.CarriedOverTo);
    }

    [Fact]
    public void Opening_a_migrated_file_again_changes_nothing()
    {
        using var file = new TempDb();
        file.Run(V1Schema + OldRow);
        var carried = new DateTimeOffset(2025, 12, 2, 9, 0, 0, TimeSpan.Zero);
        using (var store = TaskStore.Open(file.Path))
            store.Save(store.Get(Guid.Parse(OldId))! with { CarriedOverTo = carried });

        for (var i = 0; i < 2; i++)
        {
            using var store = TaskStore.Open(file.Path);
            Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
            Assert.Single(store.All(TaskDirection.Owed));
            Assert.Equal(carried, store.Get(Guid.Parse(OldId))!.CarriedOverTo);
        }
    }

    [Fact]
    public void Refuses_a_newer_schema_and_leaves_the_file_untouched()
    {
        using var file = new TempDb();
        file.Run(V1Schema + OldRow + "ALTER TABLE tasks ADD COLUMN carried_over_to TEXT; PRAGMA user_version = 99;");
        var before = File.ReadAllBytes(file.Path);

        Assert.Throws<InvalidOperationException>(() => TaskStore.Open(file.Path));

        Assert.Equal(before, File.ReadAllBytes(file.Path));
    }

    private const string V3Schema = V1Schema + """
        ALTER TABLE tasks ADD COLUMN carried_over_to TEXT;
        ALTER TABLE tasks ADD COLUMN flagged_at TEXT;
        PRAGMA user_version = 3;
        """;

    [Fact]
    public void Migrates_a_v3_file_to_v4_with_every_task_intact_and_only_once()
    {
        using var file = new TempDb();
        file.Run(V3Schema + OldRow + $"""
            UPDATE tasks SET requester = 'Sam Lee', notes = 'Bring figures', effort = 2,
                flagged_at = '2025-12-02T08:00:00.0000000+00:00' WHERE id = '{OldId}';
            """);

        TaskItem first;
        using (var store = TaskStore.Open(file.Path))
        {
            Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
            first = Assert.Single(store.All(TaskDirection.Owed));
        }

        Assert.Equal("Old task", first.Summary);
        Assert.Equal("Sam Lee", first.Requester);
        Assert.Equal("Bring figures", first.Notes);
        Assert.Equal(Effort.Medium, first.Effort);
        Assert.NotNull(first.FlaggedAt);
        Assert.Equal(["old-src"], first.SourceIds);
        Assert.Null(first.ContactId);
        Assert.Null(first.RequesterAddress);
        Assert.Null(first.ModelEffort);
        Assert.Equal(0, first.OwnerSnoozes);

        // A second open runs no step again: it would fail on the existing tables.
        using (var store = TaskStore.Open(file.Path)) Assert.Single(store.All(TaskDirection.Owed));
        Assert.Equal("contact_keys_norm=1,memory_keys_norm=1",
            file.Scalar($"SELECT group_concat(key || '=' || value) FROM (SELECT * FROM meta WHERE key <> '{TaskStore.WipedKey}' ORDER BY key);"));
    }

    [Fact]
    public void Foreign_keys_are_off_while_migrating_and_on_after()
    {
        using var file = new TempDb();
        // A child row that follows its parent's id only while foreign keys are on. The trigger changes the id during the
        // v6 step (it updates tasks) and puts the parent back, so the step's own foreign-key check passes either way.
        file.Run(string.Join('\n', MigrationSteps().Take(5)) + OldRow + """
            CREATE TABLE probe_parent (id INTEGER PRIMARY KEY);
            CREATE TABLE probe_child (parent INTEGER REFERENCES probe_parent(id) ON UPDATE CASCADE);
            INSERT INTO probe_parent VALUES (1);
            INSERT INTO probe_child VALUES (1);
            CREATE TRIGGER probe AFTER UPDATE ON tasks WHEN NOT EXISTS (SELECT 1 FROM probe_parent WHERE id = 2) BEGIN
                UPDATE probe_parent SET id = 2 WHERE id = 1;
                INSERT INTO probe_parent VALUES (1);
            END;
            PRAGMA user_version = 5;
            """);

        using var store = TaskStore.Open(file.Path);

        Assert.Equal(2L, file.Scalar("SELECT COUNT(*) FROM probe_parent;")); // the trigger ran
        Assert.Equal(1L, file.Scalar("SELECT parent FROM probe_child;"));
        Assert.True(store.ForeignKeysOn);
    }

    [Fact]
    public void A_failed_v4_migration_leaves_the_file_at_v3()
    {
        using var file = new TempDb();
        // The task index is the step's last statement, so everything before it has run when this name clash fails it.
        file.Run(V3Schema + OldRow + "CREATE TABLE ix_tasks_contact (x TEXT);");

        Assert.Throws<SqliteException>(() => TaskStore.Open(file.Path));

        Assert.Equal(3L, file.Scalar("PRAGMA user_version;"));
        Assert.Equal(0L, file.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('contacts', 'meta');"));
        Assert.Equal(0L, file.Scalar("SELECT COUNT(*) FROM pragma_table_info('tasks') WHERE name = 'contact_id';"));
        Assert.Equal(1L, file.Scalar("SELECT COUNT(*) FROM tasks;"));
    }

    /// <summary>A file as the v4 app left it, made by the real first four steps, with a contact on its task.</summary>
    private static void MakeV4(TempDb file)
    {
        var steps = (string[])typeof(TaskStore)
            .GetField("Migrations", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        file.Run(string.Join("\n", steps.Take(4)) + OldRow + $"""
            PRAGMA user_version = 4;
            INSERT INTO contacts (id, display_name, weight, created_at, updated_at)
                VALUES ('{SamId}', 'Sam Lee', 2, '2025-12-01T08:00:00.0000000+00:00', '2025-12-01T08:00:00.0000000+00:00');
            INSERT INTO contact_keys VALUES ('name', 'sam lee', 'Sam Lee', '{SamId}', 'auto', '2025-12-01T08:00:00.0000000+00:00');
            UPDATE tasks SET contact_id = '{SamId}', model_effort = 1, owner_snoozes = 2;
            """);
    }

    private const string SamId = "6f1c2b1e-0000-4000-8000-000000000002";

    [Fact]
    public void Migrates_a_v4_file_with_tasks_and_contacts_intact_and_only_once()
    {
        using var file = new TempDb();
        MakeV4(file);

        using (var store = TaskStore.Open(file.Path))
        {
            Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
            var task = Assert.Single(store.All(TaskDirection.Owed));
            Assert.Equal(("Old task", Guid.Parse(SamId), (Effort)1, 2),
                (task.Summary, task.ContactId!.Value, task.ModelEffort!.Value, task.OwnerSnoozes));
            Assert.Equal(["old-src"], task.SourceIds);
            var contacts = new ContactStore(store);
            Assert.Equal(("Sam Lee", 2.0), (contacts.Get(task.ContactId.Value)!.DisplayName, contacts.All()[0].Weight!.Value));
            Assert.Single(contacts.Keys(task.ContactId.Value));
        }
        var migrated = File.ReadAllBytes(file.Path);

        TaskStore.Open(file.Path).Dispose();

        Assert.Equal(migrated, File.ReadAllBytes(file.Path));
        Assert.Equal(1L, file.Scalar("SELECT COUNT(*) FROM memory_state;"));
    }

    [Fact]
    public void A_failed_v5_migration_leaves_the_file_at_v4()
    {
        using var file = new TempDb();
        MakeV4(file);
        file.Run("CREATE TABLE memory_state (x TEXT);"); // the step's last table, so the rest has run when it fails

        Assert.Throws<SqliteException>(() => TaskStore.Open(file.Path));

        Assert.Equal(4L, file.Scalar("PRAGMA user_version;"));
        Assert.Equal(0L, file.Scalar(
            "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('memory', 'memory_evidence', 'memory_tombstones');"));
        Assert.Equal(1L, file.Scalar("SELECT COUNT(*) FROM tasks;"));
    }

    [Fact]
    public void Migrating_to_v6_sets_the_newest_source_time_from_the_asked_time_or_the_last_chaser()
    {
        using var file = new TempDb();
        var steps = (string[])typeof(TaskStore)
            .GetField("Migrations", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        file.Run(string.Join("\n", steps.Take(5)) + OldRow + """
            PRAGMA user_version = 5;
            INSERT INTO tasks (id, summary, source_kind, created_at, asked_at, effort, state, last_touched_at, chased_at)
                VALUES ('6f1c2b1e-0000-4000-8000-000000000009', 'Chased task', 0, '2025-12-01T08:00:00.0000000+00:00',
                '2025-12-01T08:00:00.0000000+00:00', 0, 1, '2025-12-01T08:00:00.0000000+00:00', '2025-12-04T10:00:00.0000000+00:00');
            """);

        using (var store = TaskStore.Open(file.Path))
        {
            Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
            Assert.Equal(2, store.All(TaskDirection.Owed).Count);
            Assert.Equal(new DateTimeOffset(2025, 12, 1, 8, 0, 0, TimeSpan.Zero), store.Get(Guid.Parse(OldId))!.NewestSourceAt);
            Assert.Equal(new DateTimeOffset(2025, 12, 4, 10, 0, 0, TimeSpan.Zero),
                store.Get(Guid.Parse("6f1c2b1e-0000-4000-8000-000000000009"))!.NewestSourceAt);
            Assert.Equal(["old-src"], store.Get(Guid.Parse(OldId))!.SourceIds);
        }
        var migrated = File.ReadAllBytes(file.Path);

        TaskStore.Open(file.Path).Dispose();

        Assert.Equal(migrated, File.ReadAllBytes(file.Path));
    }
    internal static string[] MigrationSteps() => (string[])typeof(TaskStore)
        .GetField("Migrations", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    /// <summary>A file at schema v8 (the version before close on reply), with one old task.</summary>
    private static void MakeV8(TempDb file) =>
        file.Run(string.Join('\n', MigrationSteps().Take(8)) + OldRow + "\nPRAGMA user_version = 8;");

    [Fact]
    public void Migrating_a_v8_file_to_v9_adds_the_reply_columns_and_table_keeps_its_tasks_and_leaves_a_backup()
    {
        using var file = new TempDb();
        MakeV8(file);
        Assert.Contains("replied_at", MigrationSteps()[8]);

        using (var store = TaskStore.Open(file.Path))
        {
            Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
            Assert.StartsWith($"schema v8 -> v{TaskStore.LatestVersion}", store.MigrationNote);
            var old = store.Get(Guid.Parse(OldId))!;
            Assert.Equal("Old task", old.Summary);
            Assert.Equal(["old-src"], old.SourceIds);
            Assert.Null(old.RepliedAt); // old rows have no reply
            Assert.Null(old.ReplyId);

            var replied = new DateTimeOffset(2025, 12, 2, 9, 30, 0, TimeSpan.Zero);
            store.Save(old with { RepliedAt = replied, ReplyId = "sent-1" });
            Assert.Equal((replied, "sent-1"), (store.Get(old.Id)!.RepliedAt, store.Get(old.Id)!.ReplyId));
            Assert.True(store.AddOwnerReply(new OwnerReply("sent-1", "c1", replied, "Sam", replied)));
            Assert.False(store.AddOwnerReply(new OwnerReply("sent-1", "c-other", replied.AddDays(1), null, replied)));
            var kept = Assert.Single(store.OwnerRepliesIn("c1"));
            Assert.Equal(("Sam", replied), (kept.ToText, kept.SentAt));
            Assert.Empty(store.OwnerRepliesIn("c-other"));
        }

        Assert.True(File.Exists(file.Path + ".v8.bak")); // the copy kept before migrating
        var migrated = File.ReadAllBytes(file.Path);
        TaskStore.Open(file.Path).Dispose();
        Assert.Equal(migrated, File.ReadAllBytes(file.Path)); // opening again changes nothing
    }

    [Fact]
    public void Migrating_to_v9_makes_a_touch_time_a_few_microseconds_past_the_creation_equal_and_leaves_real_gaps()
    {
        using var file = new TempDb();
        file.Run(string.Join('\n', MigrationSteps().Take(8)) + "\n" + """
            INSERT INTO tasks (id, summary, source_kind, created_at, asked_at, effort, state, last_touched_at) VALUES
              ('6f1c2b1e-0000-4000-8000-0000000000a1', 'Two clock reads', 0, '2025-12-01T08:00:00.0000000+00:00',
               '2025-12-01T07:00:00.0000000+00:00', 0, 0, '2025-12-01T08:00:00.0000250+00:00'),
              ('6f1c2b1e-0000-4000-8000-0000000000a2', 'Acted two seconds later', 0, '2025-12-01T08:00:00.0000000+00:00',
               '2025-12-01T07:00:00.0000000+00:00', 0, 1, '2025-12-01T08:00:02.0000000+00:00'),
              ('6f1c2b1e-0000-4000-8000-0000000000a3', 'Same instant', 0, '2025-12-01T08:00:00.0000000+00:00',
               '2025-12-01T07:00:00.0000000+00:00', 0, 0, '2025-12-01T08:00:00.0000000+00:00'),
              ('6f1c2b1e-0000-4000-8000-0000000000a4', 'Touched before creation', 0, '2025-12-01T08:00:00.0000000+00:00',
               '2025-12-01T07:00:00.0000000+00:00', 0, 0, '2025-12-01T07:59:00.0000000+00:00');
            PRAGMA user_version = 8;
            """);

        using var store = TaskStore.Open(file.Path);

        TaskItem Get(string suffix) => store.Get(Guid.Parse("6f1c2b1e-0000-4000-8000-0000000000" + suffix))!;
        var created = new DateTimeOffset(2025, 12, 1, 8, 0, 0, TimeSpan.Zero);
        Assert.Equal(created, Get("a1").LastTouchedAt);
        Assert.False(Get("a1").OwnerHasActed);
        Assert.Equal(created.AddSeconds(2), Get("a2").LastTouchedAt);
        Assert.True(Get("a2").OwnerHasActed);
        Assert.Equal(created, Get("a3").LastTouchedAt);
        Assert.Equal(created.AddMinutes(-1), Get("a4").LastTouchedAt);
    }

    [Fact]
    public void A_failed_v9_migration_leaves_the_file_at_v8_with_no_new_columns()
    {
        using var file = new TempDb();
        MakeV8(file);
        file.Run("CREATE TABLE owner_replies (x TEXT);"); // the step's CREATE TABLE fails after its two ALTERs ran

        Assert.Throws<SqliteException>(() => TaskStore.Open(file.Path));

        Assert.Equal(8L, file.Scalar("PRAGMA user_version;"));
        Assert.Equal(0L, file.Scalar("SELECT COUNT(*) FROM pragma_table_info('tasks') WHERE name IN ('replied_at', 'reply_id');"));
        Assert.Equal(1L, file.Scalar("SELECT COUNT(*) FROM tasks;"));
    }

    [Fact]
    public void Migrating_a_v9_file_to_v10_makes_every_task_owed_and_changes_nothing_else()
    {
        using var file = new TempDb();
        file.Run(string.Join('\n', MigrationSteps().Take(9)) + OldRow + $"""
            UPDATE tasks SET requester = 'Sam Rivers', conversation_id = 'c1', due_at = '2025-12-05T12:00:00.0000000+00:00',
                chased_at = '2025-12-02T09:00:00.0000000+00:00', replied_at = '2025-12-02T10:00:00.0000000+00:00',
                reply_id = 'sent-1', owner_snoozes = 2, model_effort = 1 WHERE id = '{OldId}';
            PRAGMA user_version = 9;
            """);
        var before = Columns(file);

        using (var store = TaskStore.Open(file.Path))
        {
            Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
            Assert.StartsWith($"schema v9 -> v{TaskStore.LatestVersion}", store.MigrationNote);
            var old = store.Get(Guid.Parse(OldId))!;
            Assert.Equal((TaskDirection.Owed, null, 0, null), (old.Direction, old.ChaseAt, old.Chases, old.AnsweredAt));
            Assert.Equal(("Sam Rivers", "sent-1", 2), (old.Requester, old.ReplyId, old.OwnerSnoozes));
            Assert.Equal([Guid.Parse(OldId)], store.ListByState(TaskDirection.Owed, TaskState.Active).Select(t => t.Id));
        }

        var after = Columns(file);
        Assert.Equal(before, after[..before.Length]); // every old column as it was
        Assert.Equal(["0", "", "0", "", "", "", "", "0", ""], after[before.Length..]);
        Assert.Equal(1L, file.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'ix_tasks_direction_state';"));

        static string[] Columns(TempDb f)
        {
            using var c = new SqliteConnection($"Data Source={f.Path};Pooling=False");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT * FROM tasks;";
            using var r = cmd.ExecuteReader();
            Assert.True(r.Read());
            return Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i))!).ToArray();
        }
    }

    [Fact]
    public void Migrating_a_v10_file_to_v11_keeps_every_history_line_and_takes_the_waiting_kinds()
    {
        using var file = new TempDb();
        file.Run(string.Join('\n', MigrationSteps().Take(10)) + OldRow + $"""
            INSERT INTO task_events (task_id, at, kind, cause, source_id, source_at, old, new, text) VALUES
              ('{OldId}', '2025-12-01T08:00:00.0000000+00:00', 'state', 'owner', 'm1', '2025-12-01T07:00:00.0000000+00:00', 'new', 'active', NULL),
              ('{OldId}', '2025-12-01T09:00:00.0000000+00:00', 'comment', 'owner', NULL, NULL, NULL, NULL, 'Called Sam'),
              ('{OldId}', '2025-12-01T10:00:00.0000000+00:00', 'comment', 'owner', NULL, NULL, NULL, NULL, 'Deleted later');
            DELETE FROM task_events WHERE seq = 3;
            PRAGMA user_version = 10;
            """);
        const string all = "SELECT group_concat(seq || '|' || task_id || '|' || at || '|' || kind || '|' || cause || '|' || " +
            "IFNULL(source_id, '-') || '|' || IFNULL(source_at, '-') || '|' || IFNULL(old, '-') || '|' || IFNULL(new, '-') || '|' || " +
            "IFNULL(text, '-'), ';') FROM (SELECT * FROM task_events WHERE seq <= 3 ORDER BY seq);";
        var before = file.Scalar(all);

        using (var store = TaskStore.Open(file.Path))
        {
            Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
            var old = store.Get(Guid.Parse(OldId))!;
            store.Save(old with { Direction = TaskDirection.Waiting, AnsweredAt = old.AskedAt }, TaskEventCause.Mail, old.AskedAt);
            var events = store.Events(old.Id);
            Assert.Contains(events, e => e.Kind == TaskEventKind.Direction);
            Assert.Contains(events, e => e.Kind == TaskEventKind.Answered);
            Assert.True(events.Where(e => e.Kind is TaskEventKind.Direction).All(e => e.Seq > 3)); // the deleted comment's seq stays unused
        }

        Assert.Equal(before, file.Scalar(all));
        Assert.Equal(1L, file.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'ix_task_events_task';"));
        Assert.Equal(0L, file.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'task_events_v11';"));
        Assert.Equal(0L, file.Scalar("SELECT COUNT(*) FROM sqlite_sequence WHERE name = 'task_events_v11';"));
    }

    [Fact]
    public void Migrating_a_v11_file_to_v12_keeps_the_tasks_and_adds_copilot_proposals()
    {
        using var file = new TempDb();
        file.Run(string.Join('\n', MigrationSteps().Take(11)) + OldRow + "PRAGMA user_version = 11;");

        using (var store = TaskStore.Open(file.Path))
        {
            Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
            Assert.NotNull(store.Get(Guid.Parse(OldId)));
            // The upgraded file takes a proposal and gives it back, including the v12 columns.
            var at = new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
            var item = new TaskApp.Core.Copilot.CopilotItem(new DateOnly(2026, 12, 18), null, "Avery Quinn", null, false,
                TaskApp.Core.Copilot.CopilotSource.Teams, new DateOnly(2026, 12, 10), "Send the deck", null);
            store.PutProposal(new TaskApp.Core.Copilot.CopilotProposal("copilot:k1", TaskApp.Core.Copilot.CopilotProposalStatus.Pending, item, at)
            {
                Absorbed = ["copilot:k2"], AlsoSaid = ["Share the deck"], LikeKey = "copilot:k0",
            });
            var back = Assert.Single(store.Proposals(TaskApp.Core.Copilot.CopilotProposalStatus.Pending));
            Assert.Equal("copilot:k1", back.Key);
            Assert.Equal(item, back.Item);
            Assert.Equal(["copilot:k2"], back.Absorbed);
            Assert.Equal(["Share the deck"], back.AlsoSaid);
            Assert.Equal("copilot:k0", back.LikeKey);
            Assert.Equal(at, back.CreatedAt);
        }
        Assert.Equal(1L, file.Scalar("SELECT COUNT(*) FROM copilot_proposals;"));
        Assert.Equal(1L, file.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'ix_copilot_proposals_status';"));
    }

    [Fact]
    public void Migrating_a_v12_file_to_v13_keeps_the_tasks_backs_up_and_stores_follows_task_id()
    {
        using var file = new TempDb();
        file.Run(string.Join('\n', MigrationSteps().Take(12)) + OldRow + "PRAGMA user_version = 12;");

        using (var store = TaskStore.Open(file.Path))
        {
            Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
            Assert.StartsWith($"schema v12 -> v{TaskStore.LatestVersion} in ", store.MigrationNote);
            Assert.True(File.Exists($"{file.Path}.v12.bak"));
            var old = store.Get(Guid.Parse(OldId));
            Assert.NotNull(old);
            Assert.Null(old!.FollowsTaskId);

            var next = old with { Id = Guid.NewGuid(), SourceIds = ["m-follow"], FollowsTaskId = old.Id };
            store.Save(next);
            Assert.Equal(old.Id, store.Get(next.Id)!.FollowsTaskId);
        }
    }

    [Fact]
    public void Migrating_a_v13_file_to_v14_keeps_the_tasks_backs_up_and_stores_answered_id()
    {
        using var file = new TempDb();
        file.Run(string.Join('\n', MigrationSteps().Take(13)) + OldRow + "PRAGMA user_version = 13;");

        using (var store = TaskStore.Open(file.Path))
        {
            Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
            Assert.StartsWith($"schema v13 -> v{TaskStore.LatestVersion} in ", store.MigrationNote);
            Assert.True(File.Exists($"{file.Path}.v13.bak"));
            var old = store.Get(Guid.Parse(OldId));
            Assert.NotNull(old);
            Assert.Null(old!.AnsweredId);

            var answered = old with { Direction = TaskDirection.Waiting, AnsweredAt = Fx.Wed10am, AnsweredId = "in-14" };
            store.Save(answered);
            Assert.Equal("in-14", store.Get(old.Id)!.AnsweredId);
        }
    }

    [Fact]
    public void Migrating_a_v14_file_to_v15_keeps_the_tasks_backs_up_and_adds_sent_updates()
    {
        using var file = new TempDb();
        file.Run(string.Join('\n', MigrationSteps().Take(14)) + OldRow + "PRAGMA user_version = 14;");

        using (var store = TaskStore.Open(file.Path))
        {
            Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
            Assert.StartsWith($"schema v14 -> v{TaskStore.LatestVersion} in ", store.MigrationNote);
            Assert.True(File.Exists($"{file.Path}.v14.bak"));
            var old = store.Get(Guid.Parse(OldId));
            Assert.NotNull(old);

            Assert.False(store.HasSentUpdate("sent-15"));
            Assert.True(store.MarkSentUpdate("sent-15", old!.Id, Fx.Wed10am));
            Assert.True(store.HasSentUpdate("sent-15"));
            Assert.False(store.MarkSentUpdate("sent-15", old.Id, Fx.Wed10am.AddMinutes(5)));
        }
        Assert.Equal(1L, file.Scalar("SELECT COUNT(*) FROM sent_updates;"));
    }

    [Fact]
    public void Migrating_a_v15_file_to_v16_keeps_history_and_takes_replied_events()
    {
        using var file = new TempDb();
        file.Run(string.Join('\n', MigrationSteps().Take(15)) + OldRow + $"""
            INSERT INTO task_events (task_id, at, kind, cause, source_id, source_at, old, new, text) VALUES
              ('{OldId}', '2025-12-01T08:00:00.0000000+00:00', 'state', 'owner', 'm1', '2025-12-01T07:00:00.0000000+00:00', 'new', 'active', NULL),
              ('{OldId}', '2025-12-01T09:00:00.0000000+00:00', 'comment', 'owner', NULL, NULL, NULL, NULL, 'Deleted later');
            DELETE FROM task_events WHERE seq = 2;
            PRAGMA user_version = 15;
            """);

        using (var store = TaskStore.Open(file.Path))
        {
            Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
            Assert.StartsWith($"schema v15 -> v{TaskStore.LatestVersion} in ", store.MigrationNote);
            Assert.True(File.Exists($"{file.Path}.v15.bak"));
            var old = store.Get(Guid.Parse(OldId))!;
            var repliedAt = new DateTimeOffset(2025, 12, 1, 10, 30, 0, TimeSpan.Zero);
            var seq = store.Atomic(() => store.AppendEvent(new TaskEvent
            {
                TaskId = old.Id,
                At = repliedAt.AddMinutes(1),
                Kind = TaskEventKind.Replied,
                Cause = TaskEventCause.Mail,
                SourceId = "sent-16",
                SourceAt = repliedAt,
                Text = "Sam Rivers",
            }));
            Assert.True(seq > 2); // the deleted comment's seq stays unused
            var replied = Assert.Single(store.Events(old.Id), e => e.Kind == TaskEventKind.Replied);
            Assert.Equal((TaskEventCause.Mail, "sent-16", (DateTimeOffset?)repliedAt, "Sam Rivers"),
                (replied.Cause, replied.SourceId, replied.SourceAt, replied.Text));
        }

        Assert.Equal(1L, file.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'ix_task_events_task';"));
        Assert.Equal(0L, file.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'task_events_v16';"));
        Assert.Equal(0L, file.Scalar("SELECT COUNT(*) FROM sqlite_sequence WHERE name = 'task_events_v16';"));
    }

    [Fact]
    public void Owner_replies_deleted_before_a_time_go_and_later_ones_stay()
    {
        using var store = TaskStore.InMemory();
        var at = new DateTimeOffset(2025, 12, 1, 9, 0, 0, TimeSpan.Zero);
        foreach (var d in new[] { 0, 10, 20 })
            store.AddOwnerReply(new OwnerReply($"e{d}", "c1", at.AddDays(d), null, at));

        Assert.Equal(2, store.PurgeOwnerReplies(at.AddDays(15)));

        Assert.Equal(["e20"], store.OwnerRepliesIn("c1").Select(r => r.EntryId));
    }

    [Fact]
    public void File_backed_store_enables_wal_and_busy_timeout()
    {
        var path = Path.Combine(Path.GetTempPath(), $"taskapp-wal-{Guid.NewGuid():N}.db");
        try
        {
            using (var store = TaskStore.Open(path))
            {
                Assert.Equal("wal", store.JournalMode, ignoreCase: true);
                Assert.Equal(5000, store.BusyTimeoutMs);
            }

            // Reopening an already-WAL file keeps WAL and busy_timeout cleanly.
            using (var reopened = TaskStore.Open(path))
            {
                Assert.Equal("wal", reopened.JournalMode, ignoreCase: true);
                Assert.Equal(5000, reopened.BusyTimeoutMs);
            }
        }
        finally
        {
            foreach (var p in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + "*"))
                File.Delete(p);
        }
    }

    [Fact]
    public void In_memory_store_sets_busy_timeout_and_skips_wal()
    {
        using var store = TaskStore.InMemory();
        Assert.Equal(5000, store.BusyTimeoutMs);
        Assert.Equal("memory", store.JournalMode, ignoreCase: true);
    }

    [Fact]
    public async Task TryDispose_returns_false_within_timeout_when_lock_is_held_by_writer()
    {
        var store = TaskStore.InMemory();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        var writer = Task.Run(() => store.Atomic(() =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            return 0;
        }));

        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var disposed = store.TryDispose(TimeSpan.FromMilliseconds(100));
            sw.Stop();

            Assert.False(disposed);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5), $"TryDispose took {sw.Elapsed.TotalMilliseconds:F0} ms.");
        }
        finally
        {
            release.Set();
        }

        await writer.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(store.TryDispose(TimeSpan.FromSeconds(1)));
    }
}
