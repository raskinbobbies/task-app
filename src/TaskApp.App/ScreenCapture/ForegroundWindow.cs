using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using TaskApp.Ui;

namespace TaskApp.App.ScreenCapture;

/// <summary>Reads the foreground window (process name and title only) so the clipboard hotkey can guess the source.
/// Call it before Task's own window takes focus. Anything unreadable is <see cref="CaptureOrigin.Other"/>. The title is
/// matched in <see cref="ForegroundOrigin"/> and never logged.</summary>
internal static class ForegroundWindow
{
    public static CaptureOrigin DetectOrigin()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero || GetWindowThreadProcessId(hwnd, out var pid) == 0) return CaptureOrigin.Other;
            var title = new StringBuilder(256);
            GetWindowText(hwnd, title, title.Capacity);
            string name;
            using (var process = Process.GetProcessById((int)pid)) name = process.ProcessName;
            return ForegroundOrigin.Classify(name, title.ToString(), pid == Environment.ProcessId);
        }
        catch (Exception ex)
        {
            AppLog.Error("foreground origin", ex);
            return CaptureOrigin.Other;
        }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
}