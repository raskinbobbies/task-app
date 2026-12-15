using Microsoft.Win32;
using TaskApp.Ui.Settings;

namespace TaskApp.App.Shell;

/// <summary>The current user's Run key (the same one the installer writes), plus the Startup tab's on/off marks for
/// it. Throws when policy blocks the registry; the Settings switch catches that. The key paths can be pointed
/// elsewhere so tests never touch the real ones.</summary>
internal sealed class RunKeyAutostart(string runKey = RunKeyAutostart.DefaultRunKey, string approvedKey = RunKeyAutostart.DefaultApprovedKey)
    : IAutostartRegistry
{
    public const string DefaultRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>Task Manager's Startup tab and Settings > Startup apps keep one binary value per Run value here.
    /// A first byte with its low bit set (0x03) means turned off; 0x02 or 0x06 means on.</summary>
    public const string DefaultApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    /// <summary>A value of another type (a hand-made DWORD, say) reads as "not set", and Write replaces it.</summary>
    public string? Read(string valueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(runKey);
        return key?.GetValue(valueName) as string;
    }

    public void Write(string valueName, string command)
    {
        using var key = Registry.CurrentUser.CreateSubKey(runKey);
        key.SetValue(valueName, command, RegistryValueKind.String);
    }

    public void Delete(string valueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(runKey, writable: true);
        key?.DeleteValue(valueName, throwOnMissingValue: false);
    }

    public bool IsDisabledInStartupApps(string valueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(approvedKey);
        return key?.GetValue(valueName) is byte[] { Length: > 0 } mark && (mark[0] & 1) == 1;
    }

    public void EnableInStartupApps(string valueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(approvedKey, writable: true);
        key?.DeleteValue(valueName, throwOnMissingValue: false);
    }
}
