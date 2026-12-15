using Microsoft.Data.Sqlite;
using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only: elsewhere an open file can still be renamed.";
    }
}

public sealed class DatabaseMoveTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("taskapp-move-");
    private readonly List<string> _log = [];
    private string Old => Path.Combine(_root.FullName, "TaskApp", "pipeline.db");
    private string New => Path.Combine(_root.FullName, "Task", "pipeline.db");

    public void Dispose() => _root.Delete(recursive: true);

    private static SqliteConnection Connect(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private static void Run(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static List<string> Rows(string path)
    {
        using var db = Connect(path);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT v FROM queue ORDER BY v;";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(reader.GetString(0));
        return rows;
    }

    private static void Copy(string from, string to)
    {
        using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var target = File.Create(to);
        source.CopyTo(target);
    }

    /// <summary>The queue as a killed process leaves it: rows still in the <c>-wal</c>, not in the main file.</summary>
    private void WriteQueueLeftInTheWal()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Old)!);
        var live = Path.Combine(_root.FullName, "live.db");
        using var db = Connect(live);
        Run(db, "PRAGMA journal_mode = WAL; PRAGMA wal_autocheckpoint = 0;");
        Run(db, "CREATE TABLE queue (v TEXT); INSERT INTO queue VALUES ('one'), ('two'), ('three');");
        Copy(live, Old);
        Copy(live + "-wal", Old + "-wal");
        Assert.True(new FileInfo(Old + "-wal").Length > 0);
    }

    [Fact]
    public void Moving_keeps_every_row_still_in_the_wal()
    {
        WriteQueueLeftInTheWal();

        Assert.Equal(New, PipelinePaths.MoveDatabase(Old, New, _log.Add));

        Assert.False(File.Exists(Old));
        Assert.False(File.Exists(Old + "-wal"));
        Assert.Equal(["one", "three", "two"], Rows(New));
    }

    [Fact]
    public void A_stray_wal_at_the_new_path_is_deleted_not_applied()
    {
        WriteQueueLeftInTheWal();
        Directory.CreateDirectory(Path.GetDirectoryName(New)!);
        File.WriteAllText(New + "-wal", "stray");
        File.WriteAllText(New + "-shm", "stray");

        Assert.Equal(New, PipelinePaths.MoveDatabase(Old, New, _log.Add));

        Assert.False(File.Exists(New + "-wal"));
        Assert.False(File.Exists(New + "-shm"));
        Assert.Equal(["one", "three", "two"], Rows(New));
    }

    [Fact]
    public void Nothing_to_move_gives_the_new_path()
    {
        Assert.Equal(New, PipelinePaths.MoveDatabase(Old, New, _log.Add));
        Assert.False(File.Exists(New));
        Assert.Empty(_log);
    }

    [Fact]
    public void An_existing_new_database_is_never_overwritten()
    {
        WriteQueueLeftInTheWal();
        Directory.CreateDirectory(Path.GetDirectoryName(New)!);
        File.WriteAllText(New, "new");

        Assert.Equal(New, PipelinePaths.MoveDatabase(Old, New, _log.Add));

        Assert.Equal("new", File.ReadAllText(New));
        Assert.Equal(["one", "three", "two"], Rows(Old));
    }

    [Fact]
    public void A_failed_rename_keeps_the_old_path_with_its_rows()
    {
        WriteQueueLeftInTheWal();
        Directory.CreateDirectory(New); // a folder where the database should go

        Assert.Equal(Old, PipelinePaths.MoveDatabase(Old, New, _log.Add));

        Assert.Equal(["one", "three", "two"], Rows(Old));
        Assert.Single(_log);
    }

    [Fact]
    public void A_file_that_is_not_a_database_stays_where_it_is()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Old)!);
        File.WriteAllText(Old, new string('x', 4096));

        Assert.Equal(Old, PipelinePaths.MoveDatabase(Old, New, _log.Add));

        Assert.True(File.Exists(Old));
        Assert.False(File.Exists(New));
    }

    [WindowsFact]
    public void A_database_held_open_by_another_program_keeps_the_old_path()
    {
        WriteQueueLeftInTheWal();
        using (new FileStream(Old, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Assert.Equal(Old, PipelinePaths.MoveDatabase(Old, New, _log.Add));

        Assert.False(File.Exists(New));
        Assert.Equal(["one", "three", "two"], Rows(Old));
    }

    [Fact]
    public void An_overridden_data_folder_leaves_the_old_queue_alone()
    {
        WriteQueueLeftInTheWal();
        var data = new DataFolder(Path.GetDirectoryName(New)!, IsOverridden: true);

        Assert.Equal(New, PipelinePaths.ResolveDatabasePath(data, _root.FullName, _log.Add));

        Assert.True(File.Exists(Old));
        Assert.False(File.Exists(New));
    }

    [Fact]
    public void The_default_data_folder_takes_the_old_queue()
    {
        WriteQueueLeftInTheWal();
        var data = new DataFolder(Path.GetDirectoryName(New)!, IsOverridden: false);

        Assert.Equal(New, PipelinePaths.ResolveDatabasePath(data, _root.FullName, _log.Add));

        Assert.Equal(["one", "three", "two"], Rows(New));
    }
}
