using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using TaskApp.Core.ScreenCapture;

namespace TaskApp.App.ScreenCapture;

/// <summary>
/// Which app a capture was taken from. <see cref="Take"/> runs before the region overlay goes up (the overlay covers
/// every window); <see cref="Resolve"/> then picks the window under the selection. Nothing is stored, and only the
/// process name is ever logged: window titles can hold work data.
/// </summary>
internal static class OpenWindows
{
    private const int DwmaCloaked = 14, DwmaExtendedFrameBounds = 9;
    private const int GaRoot = 2;
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExAppWindow = 0x40000, WsExNoActivate = 0x08000000;

    // Desktop and taskbar: they cover what is behind them but are never "the app" a box was drawn on.
    private static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal)
        { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };

    /// <summary>The visible top-level windows, top of the z-order first, in physical pixels. Skips minimised and cloaked
    /// windows (other virtual desktop, suspended app) and click-through overlays (GPU overlays, share borders). Task's
    /// own windows, tool windows, the desktop and the taskbar stay in as covers, so a box drawn on one of them names
    /// nothing instead of the window behind it. Process names are read now, not after the selection. Empty if anything fails.</summary>
    public static IReadOnlyList<WindowSnapshot> Take()
    {
        var list = new List<WindowSnapshot>();
        var processes = new Dictionary<int, (string Name, string Description)>();
        try
        {
            EnumWindows((hwnd, _) =>
            {
                try
                {
                    if (Snapshot(hwnd, processes) is { } w) list.Add(w);
                }
                catch (Exception ex)
                {
                    AppLog.Error("screen capture window", ex);
                }
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            AppLog.Error("screen capture windows", ex);
        }
        return list;
    }

    /// <summary>The app under the selection, or null when no window is there or it isn't an app (Task itself, the taskbar).</summary>
    public static ScreenSource? Resolve(IReadOnlyList<WindowSnapshot> windows, PixelRect region)
    {
        try
        {
            if (SourceWindowPicker.Pick(windows, new ScreenRect(region.X, region.Y, region.Width, region.Height)) is not { } window)
                return null;
            AppLog.Write($"screen capture app: {(window.ProcessName.Length > 0 ? window.ProcessName : "(unknown)")}"); // Never the title.
            return ScreenSource.From(window.ProcessName, window.AppDescription, window.Title);
        }
        catch (Exception ex)
        {
            AppLog.Error("screen capture app", ex);
            return null;
        }
    }

    private static WindowSnapshot? Snapshot(IntPtr hwnd, Dictionary<int, (string Name, string Description)> processes)
    {
        if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || GetAncestor(hwnd, GaRoot) != hwnd) return null;
        if (DwmGetWindowAttribute(hwnd, DwmaCloaked, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return null;
        var style = GetWindowLong(hwnd, GwlExStyle);
        if ((style & WsExTransparent) != 0) return null; // Click-through overlay.
        if ((style & WsExNoActivate) != 0 && (style & WsExAppWindow) == 0) return null; // A floating helper, not an app window.
        if (GetWindowThreadProcessId(hwnd, out var threadPid) == 0) return null;

        // Extended frame bounds exclude the invisible resize border Windows 10/11 adds around a window.
        var bounds = DwmGetWindowAttribute(hwnd, DwmaExtendedFrameBounds, out RECT frame, Marshal.SizeOf<RECT>()) == 0
            ? frame
            : GetWindowRect(hwnd, out frame) ? frame : default;
        if (bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top) return null;
        var rect = new ScreenRect(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);

        var className = new StringBuilder(64);
        GetClassName(hwnd, className, className.Capacity);
        var cls = className.ToString();
        var pid = (int)threadPid;
        if (pid == Environment.ProcessId || (style & WsExToolWindow) != 0 || ShellClasses.Contains(cls))
            return new WindowSnapshot(pid, string.Empty, rect, Cover: true);

        // A UWP window sits in an ApplicationFrameHost frame; the app is the process of the CoreWindow inside it.
        if (cls == "ApplicationFrameWindow" && CoreWindowProcess(hwnd) is { } appPid) pid = appPid;
        var (name, description) = Describe(pid, processes);

        var title = new StringBuilder(512);
        GetWindowText(hwnd, title, title.Capacity);
        return new WindowSnapshot(pid, title.ToString(), rect, name, description);
    }

    private static int? CoreWindowProcess(IntPtr frame)
    {
        int? found = null;
        EnumChildWindows(frame, (child, _) =>
        {
            var name = new StringBuilder(64);
            GetClassName(child, name, name.Capacity);
            if (name.ToString() != "Windows.UI.Core.CoreWindow") return true;
            GetWindowThreadProcessId(child, out var pid);
            found = (int)pid;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>The process name and, for apps we don't name ourselves, the file description ("Notepad"). Both empty when
    /// the process can't be read (it exited, or is elevated and has no readable file info).</summary>
    private static (string Name, string Description) Describe(int pid, Dictionary<int, (string Name, string Description)> cache)
    {
        if (cache.TryGetValue(pid, out var known)) return known;
        var result = (Name: string.Empty, Description: string.Empty);
        try
        {
            using var process = Process.GetProcessById(pid);
            result.Name = process.ProcessName;
            if (ScreenSource.KnownApp(result.Name) is null && !ScreenSource.IsFrameHost(result.Name))
            {
                try { result.Description = process.MainModule?.FileVersionInfo.FileDescription ?? string.Empty; }
                catch (Exception) { /* Elevated or protected process: the title stands alone. */ }
            }
        }
        catch (Exception) { /* Gone already. */ }
        return cache[pid] = result;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, int flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);
}
