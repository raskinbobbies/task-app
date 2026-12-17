using System.Diagnostics;
using System.IO;
using TaskApp.App.Shell;
using TaskApp.Ui.Updates;

namespace TaskApp.App.Updates;

/// <summary>Launches a verified Inno Setup installer silently and initiates clean app shutdown.</summary>
public static class InstallerLauncher
{
    public const string ShowAfterUpdateParameter = "/SHOWAFTERUPDATE=1";
    public const string SilentArguments = "/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS " + ShowAfterUpdateParameter;

    public static bool LaunchAndShutdown(string installerPath, Action initiateShutdown)
    {
        if (string.IsNullOrWhiteSpace(installerPath) || !File.Exists(installerPath)) return false;
        var wroteMarker = UpdateRelaunch.WriteMarker();
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = SilentArguments,
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(installerPath) ?? Path.GetTempPath(),
            });
            if (proc is null)
            {
                if (wroteMarker) UpdateRelaunch.ClearMarker();
                return false;
            }
            AppLog.Write($"updates: launched '{Path.GetFileName(installerPath)}' (pid {proc.Id}); shutting down");
            initiateShutdown();
            return true;
        }
        catch (Exception ex)
        {
            if (wroteMarker) UpdateRelaunch.ClearMarker();
            AppLog.Error("updates: launch installer", ex);
            return false;
        }
    }
}
