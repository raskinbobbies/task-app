using System.Reflection;
using System.Text;
using Microsoft.Data.Sqlite;
using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>Deleted task text leaves no trace in the file: <c>secure_delete</c> on every open, and a one-time
/// <c>VACUUM</c> of files written before it was.</summary>
public sealed class TaskStoreSecureDeleteTests : IDisposable
{
    private const string Secret = "Zephyrine quarterly lantern audit 7Q4X";

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"taskapp-test-{Guid.NewGuid():N}.db");

    private static string[] Steps => (string[])typeof(TaskStore)
        .GetField("Migrations", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    private static readonly DateTimeOffset At = new(2025, 12, 2, 9, 0, 0, TimeSpan.Zero);

    private static TaskItem NewTask(int n) => new()
    {
        Id = Guid.NewGuid(), Summary = $"Book the room {n}", SourceKind = SourceKind.Email, SourceIds = [$"m-{n}"],
        CreatedAt = At, AskedAt = At, Effort = Effort.Quick, State = TaskState.Active, LastTouchedAt = At,
    };

    private static TaskEvent Comment(Guid task, string text) =>
        new() { TaskId = task, At = At, Kind = TaskEventKind.Comment, Cause = TaskEventCause.Owner, Text = text };

    private bool FileHas(string text)
    {
        var bytes = File.ReadAllBytes(_path);
        var needle = Encoding.UTF8.GetBytes(text);
        return bytes.AsSpan().IndexOf(needle) >= 0;
    }

    /// <summary>A file at the latest schema as a build before this fix left it: no secure_delete, never wiped.</summary>
    private void WriteOldFile(Action<SqliteConnection> fill)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ToString());
        db.Open();
        void Run(string sql)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
        Run("PRAGMA secure_delete = OFF;");
        Run(string.Join("\n", Steps) + $"\nPRAGMA user_version = {TaskStore.LatestVersion};\n");
        fill(db);
    }

    private static void Exec(SqliteConnection db, string sql, params (string, object)[] args)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void A_deleted_comment_is_gone_from_the_file()
    {
        Guid id;
        long seq;
        using (var store = TaskStore.Open(_path))
        {
            var task = NewTask(1);
            id = task.Id;
            store.Save(task);
            seq = store.Atomic(() => store.AppendEvent(Comment(id, Secret)));
        }
        Assert.True(FileHas(Secret)); // the test can see it while it's there

        using (var store = TaskStore.Open(_path))
            Assert.True(store.DeleteComment(id, seq));

        Assert.False(FileHas(Secret));
        Assert.False(File.Exists(_path + "-journal"));
    }

    [Fact]
    public void An_old_file_is_wiped_once_and_keeps_its_data()
    {
        var keep = NewTask(2);
        WriteOldFile(db =>
        {
            Exec(db, "INSERT INTO tasks (id, summary, source_kind, created_at, asked_at, effort, state, last_touched_at, newest_source_at) " +
                     "VALUES ($id, 'Order the chairs', 0, $at, $at, 0, 1, $at, $at);", ("$id", keep.Id.ToString()), ("$at", TaskStore.Write(At)));
            Exec(db, "INSERT INTO task_events (task_id, at, kind, cause, text) VALUES ($id, $at, 'comment', 'owner', $text);",
                ("$id", keep.Id.ToString()), ("$at", TaskStore.Write(At)), ("$text", Secret));
            Exec(db, "DELETE FROM task_events WHERE text = $text;", ("$text", Secret));
        });
        Assert.True(FileHas(Secret)); // the old build left it in the free space

        using (var store = TaskStore.Open(_path))
        {
            Assert.StartsWith("free space wiped in ", store.MigrationNote);
            Assert.Equal("Order the chairs", store.Get(keep.Id)?.Summary);
        }
        Assert.False(FileHas(Secret));

        var wiped = File.ReadAllBytes(_path);
        using (var store = TaskStore.Open(_path))
            Assert.Null(store.MigrationNote); // once only
        Assert.Equal(wiped, File.ReadAllBytes(_path));
    }

    [Fact]
    public void A_new_file_is_marked_wiped_without_a_vacuum()
    {
        using (var store = TaskStore.Open(_path))
            Assert.Equal($"created at schema v{TaskStore.LatestVersion}", store.MigrationNote);
        using var db = new SqliteConnection($"Data Source={_path};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM meta WHERE key = '{TaskStore.WipedKey}';";
        Assert.Equal(1L, cmd.ExecuteScalar());
    }

    /// <summary>A big file (5,000 tasks, 3 comments each, a third of the comments deleted) is wiped on open: none of the
    /// deleted text is left, and the rest is. How long it takes isn't asserted: it depends on the PC and what else it
    /// is doing.</summary>
    [Fact]
    public void Wiping_a_big_old_file_leaves_no_deleted_text()
    {
        WriteOldFile(db =>
        {
            using var tx = db.BeginTransaction();
            for (var i = 0; i < 5000; i++)
            {
                var id = Guid.NewGuid().ToString();
                using (var t = db.CreateCommand())
                {
                    t.Transaction = tx;
                    t.CommandText = "INSERT INTO tasks (id, summary, source_kind, created_at, asked_at, effort, state, last_touched_at, notes, newest_source_at) " +
                                    "VALUES ($id, $s, 0, $at, $at, 0, 1, $at, $n, $at);";
                    t.Parameters.AddWithValue("$id", id);
                    t.Parameters.AddWithValue("$s", $"Send the venue list for the spring offsite, item {i}");
                    t.Parameters.AddWithValue("$n", new string('n', 200) + i);
                    t.Parameters.AddWithValue("$at", TaskStore.Write(At));
                    t.ExecuteNonQuery();
                }
                for (var c = 0; c < 3; c++)
                {
                    using var e = db.CreateCommand();
                    e.Transaction = tx;
                    e.CommandText = "INSERT INTO task_events (task_id, at, kind, cause, text) VALUES ($id, $at, 'comment', 'owner', $text);";
                    e.Parameters.AddWithValue("$id", id);
                    e.Parameters.AddWithValue("$at", TaskStore.Write(At));
                    e.Parameters.AddWithValue("$text", $"{(c == 2 ? Secret : "Asked the caterer about numbers again")}, try {c} of task {i}. " + new string('c', 150));
                    e.ExecuteNonQuery();
                }
            }
            tx.Commit();
            Exec(db, "DELETE FROM task_events WHERE seq % 3 = 0;"); // every third try: the marked ones
        });
        Assert.True(FileHas(Secret));
        var size = new FileInfo(_path).Length;

        using (var store = TaskStore.Open(_path))
        {
            Assert.StartsWith("free space wiped in ", store.MigrationNote);
            Assert.Equal(5000, store.Atomic(() => store.Exec("UPDATE tasks SET notes = notes;")));
        }

        Assert.False(FileHas(Secret));
        Assert.True(FileHas("Asked the caterer about numbers again"));
        Assert.True(new FileInfo(_path).Length < size);
    }

    [Fact]
    public void Without_room_the_wipe_waits_quietly_and_runs_once_there_is_room()
    {
        WriteOldFile(db => Exec(db, "CREATE TABLE scratch (t TEXT); INSERT INTO scratch VALUES ($t); DELETE FROM scratch;", ("$t", Secret)));
        var before = File.ReadAllBytes(_path);
        var size = before.Length;

        using (var store = TaskStore.Open(_path, _ => 2 * size - 1))
            Assert.Null(store.MigrationNote);
        Assert.True(FileHas(Secret));
        Assert.Equal(size, new FileInfo(_path).Length);

        // Once WAL is enabled, another open without room leaves the file byte-identical.
        var afterWal = File.ReadAllBytes(_path);
        using (var store = TaskStore.Open(_path, _ => 2 * size - 1))
            Assert.Null(store.MigrationNote);
        Assert.Equal(afterWal, File.ReadAllBytes(_path));

        using (var store = TaskStore.Open(_path, _ => 2 * size))
            Assert.StartsWith("free space wiped in ", store.MigrationNote);
        Assert.False(FileHas(Secret));
    }

    private string BackupPath(int version) => $"{_path}.v{version}.bak";

    private static void Age(string path, TimeSpan by) => File.SetLastWriteTimeUtc(path, DateTime.UtcNow - by);

    private static readonly TimeSpan Old = TimeSpan.FromDays(8);

    private void WriteV6()
    {
        using var db = new SqliteConnection($"Data Source={_path};Pooling=False");
        db.Open();
        Exec(db, string.Join("\n", Steps.Take(6)) + "\nPRAGMA user_version = 6;");
    }

    private string[] DatedBackups() =>
        Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + ".v6.??????????????.bak");

    /// <summary>A v6 file opened once: upgraded, with its copy beside it.</summary>
    private void Upgrade()
    {
        WriteV6();
        using var store = TaskStore.Open(_path);
        Assert.Contains("backup ok", store.MigrationNote);
    }

    [Fact]
    public void Old_backups_are_removed_after_a_week_on_a_start_after_the_upgrade()
    {
        File.WriteAllText(BackupPath(3), Secret); // from an earlier upgrade
        Age(BackupPath(3), Old);
        Upgrade();
        File.WriteAllText(BackupPath(5) + ".tmp", Secret); // a copy cut short
        File.WriteAllText(BackupPath(TaskStore.LatestVersion), "not older");
        File.WriteAllText(_path + ".vmine.bak", "the owner's own");
        Assert.True(File.Exists(BackupPath(3))); // the upgrade's start deletes nothing
        Assert.True(File.Exists(BackupPath(6)));
        foreach (var path in new[] { BackupPath(5) + ".tmp", BackupPath(6), BackupPath(TaskStore.LatestVersion), _path + ".vmine.bak" })
            Age(path, Old);

        using (var store = TaskStore.Open(_path))
        {
            Assert.StartsWith("removed old backups: ", store.MigrationNote);
            Assert.DoesNotContain(Secret, store.MigrationNote);
        }

        Assert.False(File.Exists(BackupPath(3)));
        Assert.False(File.Exists(BackupPath(5) + ".tmp"));
        Assert.False(File.Exists(BackupPath(6)));
        Assert.True(File.Exists(BackupPath(TaskStore.LatestVersion)));
        Assert.True(File.Exists(_path + ".vmine.bak"));
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(8, false)]
    public void A_later_start_removes_the_backup_only_once_it_is_a_week_old(int days, bool kept)
    {
        Upgrade();
        Age(BackupPath(6), TimeSpan.FromDays(days));

        TaskStore.Open(_path).Dispose();

        Assert.Equal(kept, File.Exists(BackupPath(6)));
    }

    /// <summary>The creation time is UTC: read as local time it would be hours off, either way.</summary>
    [Theory]
    [InlineData(10, false)]
    [InlineData(-10, true)]
    public void A_backup_made_minutes_after_the_database_is_its_own_and_one_made_before_is_not(int minutes, bool kept)
    {
        TaskStore.Open(_path).Dispose();
        var born = DateTimeOffset.UtcNow - TimeSpan.FromDays(10);
        using (var db = new SqliteConnection($"Data Source={_path};Pooling=False"))
        {
            db.Open();
            Exec(db, "UPDATE meta SET value = $at WHERE key = $key;", ("$at", TaskStore.Write(born)), ("$key", TaskStore.CreatedKey));
        }
        File.WriteAllText(BackupPath(6), Secret);
        File.SetLastWriteTimeUtc(BackupPath(6), born.UtcDateTime.AddMinutes(minutes));

        TaskStore.Open(_path).Dispose();

        Assert.Equal(kept, File.Exists(BackupPath(6)));
    }

    [Fact]
    public void An_upgrade_beside_an_older_backup_of_the_same_version_writes_its_own_under_a_dated_name()
    {
        File.WriteAllText(BackupPath(6), "another database's");
        Age(BackupPath(6), TimeSpan.FromDays(10));
        WriteV6();

        using (var store = TaskStore.Open(_path))
            Assert.Contains("; backup ok: ", store.MigrationNote);

        Assert.Equal("another database's", File.ReadAllText(BackupPath(6)));
        var dated = Assert.Single(DatedBackups());
        Assert.True(new FileInfo(dated).Length > 1000);

        Age(dated, Old);
        TaskStore.Open(_path).Dispose();
        Assert.False(File.Exists(dated));
    }

    [Fact]
    public void A_backup_made_since_the_file_last_changed_is_not_copied_again()
    {
        WriteV6();
        Age(_path, TimeSpan.FromHours(1));
        File.WriteAllText(BackupPath(6), "from the upgrade that failed");

        using (var store = TaskStore.Open(_path))
            Assert.DoesNotContain("backup", store.MigrationNote);

        Assert.Empty(DatedBackups());
    }

    /// <summary>A copied or restored task.db keeps its old file time, so a newer copy beside it may be of another
    /// file.</summary>
    [Fact]
    public void A_copied_in_database_gets_its_own_copy_though_an_older_backup_is_newer_than_it()
    {
        WriteV6();
        Age(_path, TimeSpan.FromDays(10));
        File.WriteAllText(BackupPath(6), "the replaced database's");
        Age(BackupPath(6), TimeSpan.FromHours(25));

        using (var store = TaskStore.Open(_path))
            Assert.Contains("; backup ok: ", store.MigrationNote);

        Assert.Single(DatedBackups());
        Assert.Equal("the replaced database's", File.ReadAllText(BackupPath(6)));
    }

    [Fact]
    public void Old_backups_stay_when_the_database_is_newer_than_this_app()
    {
        Upgrade();
        Age(BackupPath(6), Old);
        using (var db = new SqliteConnection($"Data Source={_path};Pooling=False"))
        {
            db.Open();
            Exec(db, $"PRAGMA user_version = {TaskStore.LatestVersion + 1};");
        }

        Assert.Throws<InvalidOperationException>(() => TaskStore.Open(_path));

        Assert.True(File.Exists(BackupPath(6)));
    }

    [Fact]
    public void Old_backups_stay_when_the_database_is_damaged()
    {
        Upgrade();
        long page, root;
        using (var db = new SqliteConnection($"Data Source={_path};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA page_size;";
            page = (long)cmd.ExecuteScalar()!;
            cmd.CommandText = "SELECT rootpage FROM sqlite_master WHERE name = 'task_events';";
            root = (long)cmd.ExecuteScalar()!;
        }
        Age(BackupPath(6), Old);
        using (var file = File.OpenWrite(_path)) // opening doesn't read this page; SQLite's check does
        {
            file.Position = (root - 1) * page;
            file.Write(Enumerable.Repeat((byte)0xA5, (int)page).ToArray());
        }

        using (var store = TaskStore.Open(_path))
            Assert.StartsWith("old backups kept: ", store.MigrationNote);

        Assert.True(File.Exists(BackupPath(6)));
    }

    [Fact]
    public void A_new_database_keeps_the_backups_of_the_one_it_replaced()
    {
        File.WriteAllText(BackupPath(6), Secret);
        Age(BackupPath(6), TimeSpan.FromDays(10));

        TaskStore.Open(_path).Dispose(); // task.db was lost or moved aside: this makes a new one
        using (var store = TaskStore.Open(_path))
            Assert.Null(store.MigrationNote);

        Assert.True(File.Exists(BackupPath(6)));
    }

    public void Dispose()
    {
        foreach (var p in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) File.Delete(p);
    }
}
