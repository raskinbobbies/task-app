using Microsoft.Data.Sqlite;
using TaskApp.Core;

namespace TaskApp.Pipeline;

/// <summary>Where the pipeline keeps its file: local, never in a synced folder (work mail must not reach OneDrive).</summary>
public static class PipelinePaths
{
    /// <summary>
    /// The queue to open: <c>pipeline.db</c> in the data folder. Early builds kept it in <c>%LOCALAPPDATA%\TaskApp</c>; it is moved over once. Call before
    /// anything opens it. With <c>TASK_DATA_DIR</c> set the old folder is left alone.
    /// </summary>
    public static string ResolveDatabasePath(Action<string> log) => ResolveDatabasePath(
        AppPaths.Current, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), log);

    public static string ResolveDatabasePath(DataFolder data, string localAppData, Action<string> log)
    {
        var path = Path.Combine(data.Path, "pipeline.db");
        return data.IsOverridden
            ? path
            : MoveDatabase(Path.Combine(localAppData, "TaskApp", "pipeline.db"), path, log);
    }

    /// <summary>
    /// Moves a SQLite database, unless <paramref name="newPath"/> already exists. The <c>-wal</c> is first folded
    /// into the database, so one rename moves everything. Returns the path to use: the old one if that failed.
    /// </summary>
    public static string MoveDatabase(string oldPath, string newPath, Action<string> log)
    {
        if (File.Exists(newPath) || !File.Exists(oldPath)) return newPath;
        try
        {
            Checkpoint(oldPath);
            Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);
            // Left over from some other database: SQLite must never apply them to this one.
            File.Delete(newPath + "-wal");
            File.Delete(newPath + "-shm");
            File.Move(oldPath, newPath);
            log($"mail queue moved to {newPath}");
            return newPath;
        }
        catch (Exception ex)
        {
            log($"mail queue not moved, still using {oldPath}: {ex.Message}");
            return oldPath;
        }
    }

    /// <summary>Writes everything in the <c>-wal</c> into the database file; throws if any of it is left.</summary>
    private static void Checkpoint(string path)
    {
        var connection = new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false,
        };
        using (var db = new SqliteConnection(connection.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            using var result = command.ExecuteReader();
            if (result.Read() && result.GetInt64(0) != 0) throw new IOException("The database is in use.");
        }
        var wal = new FileInfo(path + "-wal");
        if (wal.Exists && wal.Length > 0) throw new IOException("The write-ahead log could not be folded in.");
    }

    /// <summary>OneDrive roots the OneDrive client sets in the environment (personal and work).</summary>
    public static IReadOnlyList<string> SyncedRoots() =>
        new[] { "OneDrive", "OneDriveCommercial", "OneDriveConsumer" }
            .Select(Environment.GetEnvironmentVariable)
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r!)
            .ToList();

    public static bool IsUnderSyncedFolder(string path, IEnumerable<string> syncedRoots)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return syncedRoots.Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r))).Any(root =>
            full.Equals(root, comparison) ||
            full.StartsWith(root + Path.DirectorySeparatorChar, comparison) ||
            full.StartsWith(root + Path.AltDirectorySeparatorChar, comparison));
    }
}
