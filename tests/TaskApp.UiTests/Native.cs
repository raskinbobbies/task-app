using System.Runtime.InteropServices;
using System.Text;

namespace TaskApp.UiTests;

/// <summary>The Win32 calls UI Automation has no answer for.</summary>
internal static class Native
{
    private const int WmNull = 0x0000, WmClose = 0x0010, WmContextMenu = 0x007B, TrayCallback = 0x8000 + 1;
    private const int TrayIconId = 1, DwmCloaked = 14;

    /// <summary>Top-level windows of a process.</summary>
    public static List<IntPtr> Windows(int processId)
    {
        var found = new List<IntPtr>();
        EnumWindows((hwnd, lParam) =>
        {
            _ = GetWindowThreadProcessId(hwnd, out var owner);
            if (owner == processId) found.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>Windows a person could see: visible, not cloaked and with an area.</summary>
    public static List<IntPtr> VisibleWindows(int processId) => Windows(processId).Where(IsOnScreen).ToList();

    public static bool IsOnScreen(IntPtr hwnd) =>
        IsWindowVisible(hwnd)
        && !(DwmGetWindowAttribute(hwnd, DwmCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
        && GetWindowRect(hwnd, out var r) && r.Right > r.Left && r.Bottom > r.Top;

    public static string Title(IntPtr hwnd)
    {
        var text = new StringBuilder(256);
        _ = GetWindowText(hwnd, text, text.Capacity);
        return text.ToString();
    }

    public static bool IsForeground(IntPtr hwnd) => GetForegroundWindow() == hwnd;

    /// <summary>The process that owns the foreground window; 0 when there is none (a window is changing).</summary>
    public static int ForegroundProcessId()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return 0;
        _ = GetWindowThreadProcessId(hwnd, out var owner);
        return owner;
    }

    public static string ProcessName(int processId)
    {
        if (processId == 0) return "no window";
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return $"process {processId}"; }
    }

    public static void Close(IntPtr hwnd) => PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);

    /// <summary>True once the window's thread is handling messages.</summary>
    public static bool Responds(IntPtr hwnd) =>
        SendMessageTimeout(hwnd, WmNull, IntPtr.Zero, IntPtr.Zero, 0, 1000, out _) != IntPtr.Zero;

    /// <summary>What Windows sends the tray window on a right-click of the icon (version 4: the anchor in wParam,
    /// the event and icon id in lParam). Task then opens its real tray menu.</summary>
    public static void OpenTrayMenu(IntPtr trayWindow, int x, int y) =>
        PostMessage(trayWindow, TrayCallback, (IntPtr)((y << 16) | (x & 0xFFFF)), (IntPtr)((TrayIconId << 16) | WmContextMenu));

    /// <summary>Lets the next launched process take the foreground, as one started from Explorer can.</summary>
    public static void AllowAnyForeground() => AllowSetForegroundWindow(-1);

    /// <summary>Holds a global hotkey, as another app would, until disposed. The same thread must dispose it.</summary>
    public static IDisposable HoldHotkey(uint modifiers, uint key)
    {
        const int id = 0x7E57;
        Assert.True(RegisterHotKey(IntPtr.Zero, id, modifiers, key), "the test could not take its own hotkey: something else holds it");
        return new Hold(id);
    }

    /// <summary>True while another process holds this hotkey (our own attempt to take it is refused).</summary>
    public static bool IsHotkeyHeldByAnother(uint modifiers, uint key)
    {
        if (!RegisterHotKey(IntPtr.Zero, 0x7E58, modifiers, key)) return true;
        UnregisterHotKey(IntPtr.Zero, 0x7E58);
        return false;
    }

    private sealed class Hold(int id) : IDisposable
    {
        public void Dispose() => UnregisterHotKey(IntPtr.Zero, id);
    }

    /// <summary>Presses the keys in order and releases them in reverse, by virtual-key code with no scan codes, as a
    /// keyboard shortcut needs (RegisterHotKey matches on the virtual keys). The modifiers go down first and the key
    /// 30 ms later, as a hand does, so the system has seen them when the key arrives.</summary>
    public static void Chord(params ushort[] keys)
    {
        var modifiers = keys[..^1].Select(k => Key(k, 0)).ToArray();
        var rest = new[] { Key(keys[^1], 0) }.Concat(keys.Reverse().Select(k => Key(k, 0x0002))).ToArray();
        Send(modifiers);
        if (modifiers.Length > 0) Thread.Sleep(30);
        Send(rest);
    }

    private static void Send(Input[] inputs)
    {
        if (inputs.Length == 0) return;
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        Assert.True(sent == inputs.Length, $"SendInput sent {sent} of {inputs.Length} (struct {Marshal.SizeOf<Input>()} bytes, error {Marshal.GetLastWin32Error()})");
    }

    private static Input Key(ushort virtualKey, uint flags) => new() { Type = 1, Keyboard = new KeyInput { VirtualKey = virtualKey, Flags = flags } };

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyInput { public ushort VirtualKey, ScanCode; public uint Flags, Time; public IntPtr Extra; }

    // INPUT is 40 bytes on 64-bit Windows (the union is as big as MOUSEINPUT); SendInput refuses any other size.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public KeyInput Keyboard;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);

    public static void BeDpiAware() => SetProcessDpiAwarenessContext(-4);

    /// <summary>Pixels: left, top, right, bottom.</summary>
    public readonly record struct Box(int Left, int Top, int Right, int Bottom)
    {
        public int Width => Right - Left;
        public int Height => Bottom - Top;
        public bool Inside(Box outer, int slack = 0) =>
            Left >= outer.Left - slack && Top >= outer.Top - slack && Right <= outer.Right + slack && Bottom <= outer.Bottom + slack;
    }

    /// <summary>The window's rectangle in pixels (this process is per-monitor DPI aware, so these match the app's).</summary>
    public static Box WindowBox(IntPtr hwnd) { GetWindowRect(hwnd, out var r); return new(r.Left, r.Top, r.Right, r.Bottom); }

    /// <summary>The part of the window a person sees: without the invisible resize border Windows 10/11 add.</summary>
    public static Box VisibleBox(IntPtr hwnd) =>
        DwmGetRect(hwnd, 9, out Rect r, Marshal.SizeOf<Rect>()) == 0 ? new(r.Left, r.Top, r.Right, r.Bottom) : WindowBox(hwnd);

    /// <summary>The work area (screen minus taskbar) of the monitor the window is mostly on, in pixels.</summary>
    public static Box WorkAreaOf(IntPtr hwnd)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref info);
        return new(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom);
    }

    /// <summary>Puts the window's top-left corner at this pixel, size unchanged (as a drag would, or a monitor that went away).</summary>
    public static void MoveTo(IntPtr hwnd, int x, int y) => SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010);

    /// <summary>The window's scale in percent (100, 125, 150, 200 ...).</summary>
    public static int ScalePercent(IntPtr hwnd) => (int)Math.Round(GetDpiForWindow(hwnd) * 100.0 / 96);

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Monitor, Work; public int Flags; }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int DwmGetRect(IntPtr hwnd, int attribute, out Rect value, int size);

    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int processId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam,
        int flags, int timeoutMs, out IntPtr result);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
}
