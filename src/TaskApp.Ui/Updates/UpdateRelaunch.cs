using System.IO;
using TaskApp.Core;

namespace TaskApp.Ui.Updates;

/// <summary>
/// One-shot marker written before an in-app update so the relaunched Task always opens its window visibly,
/// even if the installer or Windows Restart Manager replays <c>--background</c>.
/// </summary>
public static class UpdateRelaunch
{
    public const string MarkerFileName = "show-after-update.flag";

    public static string MarkerPath(string? dataDir = null) =>
        Path.Combine(dataDir ?? AppPaths.DataDir, MarkerFileName);

    /// <summary>Writes the one-shot marker file. Best-effort: returns false if it could not be written.</summary>
    public static bool WriteMarker(string? dataDir = null)
    {
        try
        {
            var path = MarkerPath(dataDir);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, "1");
            return true;
        }
        catch (Exception ex)
        {
            UiLog.Error("updates: write relaunch marker", ex);
            return false;
        }
    }

    /// <summary>Deletes the marker file if present (e.g. if launching the installer failed).</summary>
    public static void ClearMarker(string? dataDir = null)
    {
        try
        {
            var path = MarkerPath(dataDir);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            UiLog.Error("updates: clear relaunch marker", ex);
        }
    }

    /// <summary>
    /// Consumes (deletes) the one-shot marker if present and returns whether the app should start in the tray.
    /// When the marker exists, it is deleted and this returns <c>false</c> regardless of <paramref name="backgroundArg"/>.
    /// </summary>
    public static bool ShouldStartInTray(bool backgroundArg, string? dataDir = null)
    {
        var path = MarkerPath(dataDir);
        if (!File.Exists(path)) return backgroundArg;
        try { File.Delete(path); }
        catch (Exception ex) { UiLog.Error("updates: delete relaunch marker", ex); }
        return false;
    }
}
