namespace TaskApp.Core;

/// <summary>A data folder, whether <c>TASK_DATA_DIR</c> chose it, and why that value was ignored, if it was.</summary>
public sealed record DataFolder(string Path, bool IsOverridden, string? Problem = null);

/// <summary>The one place that decides where Task keeps its files.</summary>
public static class AppPaths
{
    /// <summary>Set (and non-empty) to run against another folder, so tests never touch real tasks.</summary>
    public const string DataDirVariable = "TASK_DATA_DIR";

    /// <summary>Decided once per process.</summary>
    public static DataFolder Current { get; } = Resolve(
        Environment.GetEnvironmentVariable(DataDirVariable),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    /// <summary><c>TASK_DATA_DIR</c>, else <c>%LOCALAPPDATA%\Task</c>.</summary>
    public static string DataDir => Current.Path;

    /// <summary>A relative override is made absolute at once, so a later change of working directory can't
    /// move the data. Never throws: a value that isn't a path gives the default folder and a problem to log.</summary>
    public static DataFolder Resolve(string? overrideDir, string localAppData)
    {
        var standard = Path.Combine(localAppData, "Task");
        if (string.IsNullOrWhiteSpace(overrideDir)) return new(standard, false);
        try
        {
            if (overrideDir.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                throw new ArgumentException("It has characters a path can't have.");
            return new(Path.GetFullPath(overrideDir), true);
        }
        catch (Exception ex)
        {
            return new(standard, false, $"{DataDirVariable} ignored, not a folder path: {ex.Message}");
        }
    }
}
