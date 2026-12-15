using TaskApp.Core;
using TaskApp.Ui;

namespace TaskApp.App;

/// <summary>Local-only diagnostic log in logs\app.log under <see cref="AppPaths.DataDir"/>. Never write capture text here.</summary>
public static class AppLog
{
    public static string Path => AppLogFile.DefaultPath;

    /// <summary>Set when the data folder is in a synced folder: nothing may be written there.</summary>
    public static bool Off { get => AppLogFile.Off; set => AppLogFile.Off = value; }

    public static void Write(string message) => AppLogFile.Append(Path, message);

    public static void Error(string context, Exception ex) => Write($"ERROR {context}: {ex}");
}
