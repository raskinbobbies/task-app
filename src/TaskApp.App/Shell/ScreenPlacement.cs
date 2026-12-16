using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using TaskApp.App.Controls;
using TaskApp.Ui;

namespace TaskApp.App.Shell;

/// <summary>
/// Keeps a window on a monitor that exists. Windows that are hidden and shown again keep their old place, which may
/// be on a monitor that is gone (the laptop was undocked) or outside a smaller work area. Works in physical pixels on
/// the window handle, so mixed-scale monitors need no conversion. Does nothing for a window never shown (no handle
/// yet): <see cref="Window.WindowStartupLocation"/> places that one.
/// </summary>
internal static class ScreenPlacement
{
    /// <summary>Moves the window into the work area of the nearest monitor, shrinking it if it is larger.</summary>
    public static void KeepOnScreen(Window window) => Place(window, atCursor: false);

    /// <summary>Centres the window in the work area of the monitor the mouse pointer is on.</summary>
    public static void CenterAtCursor(Window window) => Place(window, atCursor: true);

    /// <summary>Each window <see cref="FitToWorkArea"/> has seen, with the fit it runs.</summary>
    private static readonly ConditionalWeakTable<Window, Action> Refits = new();

    private static readonly ConditionalWeakTable<Window, Fitters> Fitted = new();

    private sealed class Fitters(Window window)
    {
        public HeightFitter Height { get; } = new(window.Height);
        /// <summary>Null for a window whose width is fixed.</summary>
        public HeightFitter? Width { get; } = WindowFrame.GetCanMaximise(window) ? new(window.Width) : null;
        /// <summary>The owner let go after a drag: the rectangle it started from, and whether an edge was dragged.</summary>
        public Action<PixelRect, bool>? Dropped { get; set; }
    }

    /// <summary>The height the user dragged a <see cref="FitToWorkArea"/> window to, or null if they never did (a
    /// height the fit chose for a short work area is not theirs, and must not be remembered).</summary>
    public static double? UserHeight(Window window) => Fitted.TryGetValue(window, out var fitters) ? fitters.Height.UserHeight : null;

    /// <summary>Fits the window to the monitor it is on again (the tray brought it back after the monitors changed). A
    /// window that never called <see cref="FitToWorkArea"/> is only kept on screen. Not while minimised: the rectangle
    /// Windows reports then is not the window's normal place. A maximised one is maximised on the nearest monitor.</summary>
    public static void Refit(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (IsZoomed(hwnd) && !IsIconic(hwnd)) { KeepMaximised(hwnd); return; }
        if (window.WindowState != WindowState.Normal) return;
        if (Refits.TryGetValue(window, out var fit)) fit();
        else KeepOnScreen(window);
    }

    /// <summary>
    /// Call once, before the window shows. The window never ends up taller than the work area of its monitor (680 is
    /// taller than the work area at 175% on the laptop panel, and CenterScreen centres the full height, which puts the
    /// title bar, and the close button in it, above the top), nor lower than its minimum when the work area is
    /// smaller than that, and its title bar always sits inside the work area. Fits again when the window lands on
    /// another monitor, the scale changes, or the monitors or taskbar change (also while hidden in the tray).
    /// </summary>
    public static void FitToWorkArea(Window window)
    {
        double minHeight = window.MinHeight, minWidth = window.MinWidth, maxWidth = window.MaxWidth, maxHeight = window.MaxHeight;
        var sizesToContent = double.IsNaN(window.Height);
        var fitters = new Fitters(window);
        Fitted.AddOrUpdate(window, fitters);
        var (height, width) = (fitters.Height, fitters.Width);
        PixelRect? dragFrom = null;
        // Between WM_ENTERSIZEMOVE and WM_EXITSIZEMOVE the user is moving or resizing the window: a title-bar drag
        // (also a drag to snap, which sends no WM_SIZING), an edge drag, or Alt+Space, S / M. Only WM_SIZING is a
        // resize: a move comes through the same loop.
        bool inSizeMove = false, resizing = false, fitting = false, refitAfterMove = false;

        // Going back from maximised or snapped, Windows reports the move before the size: Width and Height are still the big
        // ones then, and fitting those would replace the normal size.
        bool KnowsItsSize() => window.WindowState == WindowState.Normal
            && RectOf(new WindowInteropHelper(window).Handle) is { } now && WorkAreaOf(window) is { } area
            && Math.Abs(now.Width * 96.0 / area.Dpi - window.Width) < 1 && Math.Abs(now.Height * 96.0 / area.Dpi - window.Height) < 1;

        // mayGrow: a window moved by hand only shrinks (growing it mid-drag undoes what the user is doing).
        void FitSize(bool mayGrow)
        {
            if (WorkAreaOf(window) is not { } area) return;
            var (work, dpi) = area;
            // Maximised or snapped, the size is Windows' to choose; the normal one is fitted when the window is back to it.
            if (width is not null && (IsMaximisedOrSnapped(window) || !KnowsItsSize())) return;
            // Our own size changes are not the user's. The flag covers the SizeChanged raised while we set the
            // height; one that WPF raised in a later layout pass would miss it, and could only count as the user's
            // while an edge drag is going on (resizing), when MaxHeight already stops the drag at the work area.
            fitting = true;
            try
            {
                // The minimum first: Windows will not size a window below it, so a minimum taller than the work area
                // would keep the window too big.
                window.MinHeight = WorkAreaFit.FitMinimum(minHeight, work.Height, dpi);
                window.MinWidth = WorkAreaFit.FitMinimum(minWidth, work.Width, dpi);
                // Not for a window that maximises: a maximum would also cut the maximised size. WM_SIZING stops its drags.
                if (width is null) window.MaxWidth = Math.Max(window.MinWidth, Math.Min(maxWidth, WorkAreaFit.ToDip(work.Width, dpi)));
                else if (width.Fit(window.Width, WorkAreaFit.ToDip(work.Width, dpi), mayGrow) is var wide && Math.Abs(wide - window.Width) > 0.5)
                {
                    // Growing must not push Close off the monitor. Moved first: growing first could put most of the window on the next one.
                    var hwnd = new WindowInteropHelper(window).Handle;
                    if (wide > window.Width && RectOf(hwnd) is { } now
                        && WorkAreaFit.LeftToWiden(now, (int)Math.Ceiling(wide * dpi / 96), work) is var left && left != now.Left)
                        SetWindowPos(hwnd, IntPtr.Zero, left, now.Top, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
                    window.Width = wide;
                }
                var available = WorkAreaFit.ToDip(work.Height, dpi);
                // The maximum too, so Windows itself stops an edge drag at the work area (no snapping back afterwards).
                var fitted = sizesToContent ? 0 : height.Fit(window.Height, available, mayGrow);
                if (width is null) window.MaxHeight = Math.Max(window.MinHeight, Math.Min(maxHeight, available));
                if (!sizesToContent && Math.Abs(fitted - window.Height) > 0.5) window.Height = fitted;
            }
            finally { fitting = false; }
        }

        void Fit()
        {
            FitSize(mayGrow: true);
            // Windows chose a snapped window's place, which may reach past the work area by the sizing frame: moving it would
            // undo the snap. Further out, its monitor is gone.
            if (width is not null && IsMaximisedOrSnapped(window) && new WindowInteropHelper(window).Handle is var hwnd
                && RectOf(hwnd) is { } now && WorkAreaOf(window) is { } area && WorkAreaFit.IsInside(now, area.Work, FrameOf(hwnd))) return;
            KeepOnScreen(window);
        }

        // Fits again once the user lets go of the window, so it doesn't grow or jump under the cursor.
        void RefitSoon()
        {
            if (inSizeMove) { refitAfterMove = true; return; }
            window.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { if (window.IsLoaded) Refit(window); });
        }

        Refits.AddOrUpdate(window, Fit);
        window.SourceInitialized += (_, _) =>
        {
            Fit();
            if (HwndSource.FromHwnd(new WindowInteropHelper(window).Handle) is { } source)
                source.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                {
                    switch (msg)
                    {
                        case WmEnterSizeMove: inSizeMove = true; resizing = false; dragFrom = RectOf(hwnd); break;
                        case WmSizing:
                            resizing = true;
                            if (width is null || WorkAreaOf(window) is not { } area) break;
                            var edge = wParam.ToInt64(); // 1 left, 2 right, 3 top (4 left, 5 right), 6 bottom (7 left, 8 right)
                            Marshal.StructureToPtr(WorkAreaFit.CapSizing(Marshal.PtrToStructure<PixelRect>(lParam), area.Work,
                                left: edge is 1 or 4 or 7, top: edge is 3 or 4 or 5), lParam, false);
                            handled = true;
                            return 1;
                        case WmExitSizeMove:
                            var wasResizing = resizing;
                            (inSizeMove, resizing) = (false, false);
                            if (refitAfterMove) { refitAfterMove = false; RefitSoon(); }
                            // Dropped on a taller monitor at the same scale (no DpiChanged): grow back. Not
                            // KeepOnScreen, which would undo a place the user chose half off the screen.
                            else if (!wasResizing) FitSize(mayGrow: true);
                            // After that fit, and after a drag to the screen edge has snapped or maximised the window.
                            if (dragFrom is { } from && fitters.Dropped is { } dropped)
                                window.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => dropped(from, wasResizing));
                            break;
                        case WmDisplayChange: RefitSoon(); break;
                        case WmSettingChange when wParam.ToInt64() == SpiSetWorkArea: RefitSoon(); break;
                    }
                    return IntPtr.Zero;
                });
        };
        window.SizeChanged += (_, e) =>
        {
            if (resizing && !fitting && e.HeightChanged) height.UserResized(e.NewSize.Height); // a height dragged to is the user's
            if (resizing && !fitting && e.WidthChanged) width?.UserResized(e.NewSize.Width);
        };
        window.StateChanged += (_, _) =>
        {
            if (window.WindowState == WindowState.Normal) RefitSoon(); // restored from the taskbar
        };
        window.DpiChanged += (_, _) =>
        {
            // Mid-drag only shrink; Windows then applies its own suggested rectangle for the new scale, which can
            // undo the height set here and leave the window taller than the work area or partly off it, so fit
            // again once that has landed (or the drag has ended) and keep it on screen.
            FitSize(mayGrow: !inSizeMove);
            RefitSoon();
        };
        window.LocationChanged += (_, _) => { if (!fitting) FitSize(mayGrow: false); };
    }

    /// <summary>
    /// Opens a <see cref="FitToWorkArea"/> window that can be maximised at the size and place it had, and calls
    /// <paramref name="save"/> when the owner changes them: a finished drag, maximise, restore. Call once, before it shows.
    /// </summary>
    public static void Remember(Window window, WindowPlace? saved, Action<WindowPlace> save)
    {
        if (!Fitted.TryGetValue(window, out var fitters) || fitters.Width is not { } width)
            throw new InvalidOperationException("Not a window that can be maximised, or FitToWorkArea was not called.");
        WindowPlaceKeeper? keeper = null;
        saved = saved?.WidenedFromNarrow(); // a size from the old narrow window opens wide; the work-area fit still clamps it
        if (saved is not null)
        {
            window.Width = Math.Max(saved.Width, window.MinWidth);
            window.Height = Math.Max(saved.Height, window.MinHeight);
            width.Restore(window.Width);
            fitters.Height.Restore(window.Height);
        }
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (saved is not null)
            {
                // Twice: on a monitor at another scale Windows applies its own rectangle after the first move.
                for (var i = 0; i < 2; i++)
                {
                    var near = new PixelRect(saved.Left, saved.Top, saved.Left + (int)saved.Width, saved.Top + (int)saved.Height);
                    var monitor = MonitorFromRect(ref near, MonitorDefaultToNearest);
                    if (InfoOf(monitor) is not { } info) break;
                    var at = saved.On(info.rcWork, GetDpiForMonitor(monitor, MdtEffectiveDpi, out var dpi, out _) == 0 ? (int)dpi : 96);
                    SetWindowPos(hwnd, IntPtr.Zero, at.Left, at.Top, 0, 0, SwpNoZOrder | SwpNoActivate | SwpNoSize);
                }
                Refit(window);
            }
            // A first start: where Windows put it. Not saved until the owner changes something.
            var start = RectOf(hwnd) ?? default;
            keeper = new WindowPlaceKeeper(saved ?? new WindowPlace(window.Width, window.Height, start.Left, start.Top, false));
            if (saved is { Maximized: true }) window.WindowState = WindowState.Maximized;
        };
        fitters.Dropped = (from, resized) =>
        {
            if (keeper is null || window.WindowState != WindowState.Normal || IsMaximisedOrSnapped(window)) return; // the normal place stays
            if (RectOf(new WindowInteropHelper(window).Handle) is { } to && WorkAreaOf(window) is { } area && keeper.Dragged(from, to, area.Dpi, resized))
                save(keeper.Place);
        };
        window.StateChanged += (_, _) =>
        {
            if (keeper is null || window.WindowState == WindowState.Minimized || WorkAreaOf(window) is not { } area) return;
            if (keeper.Maximised(window.WindowState == WindowState.Maximized, area.Work, area.Dpi)) save(keeper.Place);
        };
    }

    private static bool IsMaximisedOrSnapped(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        try { return IsZoomed(hwnd) || IsWindowArranged(hwnd); }
        catch (EntryPointNotFoundException) { return false; } // Windows 10 before 1903: it isn't maximised, and can't say more
    }

    /// <summary>The part of a maximised window at <paramref name="window"/> that is on its monitor and clear of the taskbar.</summary>
    internal static PixelRect? MaximisedBounds(PixelRect window)
    {
        if (InfoOf(MonitorFromRect(ref window, MonitorDefaultToNearest)) is not { } info) return null;
        bool Hides(uint edge)
        {
            var bar = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>(), uEdge = edge, rc = info.rcMonitor };
            return SHAppBarMessage(AbmGetAutoHideBarEx, ref bar) != IntPtr.Zero;
        }
        return WorkAreaFit.Maximised(info.rcWork, hidesLeft: Hides(0), hidesTop: Hides(1), hidesRight: Hides(2), hidesBottom: Hides(3));
    }

    /// <summary>Windows moves a maximised window itself when its monitor goes or the taskbar changes, but not one hidden in
    /// the tray. The rectangle is the one Windows uses: the work area plus the sizing frame, which is cut off again.</summary>
    private static void KeepMaximised(IntPtr hwnd)
    {
        for (var i = 0; i < 2; i++) // twice: a monitor at another scale has another frame
        {
            if (RectOf(hwnd) is not { } now || InfoOf(MonitorFromRect(ref now, MonitorDefaultToNearest)) is not { } info) return;
            var (work, frame) = (info.rcWork, FrameOf(hwnd));
            var wanted = new PixelRect(work.Left - frame, work.Top - frame, work.Right + frame, work.Bottom + frame);
            if (now == wanted) return;
            // FrameChanged: at the same size Windows wouldn't ask for the client area again, and the taskbar may hide here.
            SetWindowPos(hwnd, IntPtr.Zero, wanted.Left, wanted.Top, wanted.Width, wanted.Height, SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }
    }

    /// <summary>The sizing frame of a window, in pixels.</summary>
    private static int FrameOf(IntPtr hwnd)
    {
        var dpi = GetDpiForWindow(hwnd);
        return GetSystemMetricsForDpi(SmCxSizeFrame, dpi) + GetSystemMetricsForDpi(SmCxPaddedBorder, dpi);
    }

    private static PixelRect? RectOf(IntPtr hwnd) => GetWindowRect(hwnd, out var rect) ? rect : null;

    private static MONITORINFO? InfoOf(IntPtr monitor)
    {
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        return GetMonitorInfo(monitor, ref info) ? info : null;
    }

    /// <summary>The work area of the monitor the window is mostly on (pixels) and the window's scale; null before the
    /// window has a handle.</summary>
    private static (PixelRect Work, int Dpi)? WorkAreaOf(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return null;
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(MonitorFromWindow(hwnd, MonitorDefaultToNearest), ref info)) return null;
        var dpi = (int)GetDpiForWindow(hwnd);
        return (new PixelRect(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom), dpi == 0 ? 96 : dpi);
    }

    private static void Place(Window window, bool atCursor)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        // Moving to a monitor with another scale makes WPF resize the window (WM_DPICHANGED), so the size the
        // first pass used is stale: place again with the new size.
        if (PlaceOnce(hwnd, atCursor)) PlaceOnce(hwnd, atCursor);
    }

    /// <summary>True when the window's size changed by more than this pass asked for (a rescale).</summary>
    private static bool PlaceOnce(IntPtr hwnd, bool atCursor)
    {
        if (!GetWindowRect(hwnd, out var at)) return false;
        var monitor = atCursor && GetCursorPos(out var cursor)
            ? MonitorFromPoint(cursor, MonitorDefaultToNearest)
            : MonitorFromRect(ref at, MonitorDefaultToNearest);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info)) return false;

        var window = new PixelRect(at.Left, at.Top, at.Right, at.Bottom);
        var placed = WorkAreaFit.Place(window,
            new PixelRect(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom), atCursor);
        if (placed == window) return false;
        SetWindowPos(hwnd, IntPtr.Zero, placed.Left, placed.Top, placed.Width, placed.Height, SwpNoZOrder | SwpNoActivate);
        return GetWindowRect(hwnd, out var now) && (now.Right - now.Left != placed.Width || now.Bottom - now.Top != placed.Height);
    }

    /// <summary>
    /// Puts the window in the corner of the tray monitor's work area nearest the notification area (bottom-right with
    /// the taskbar at the bottom). Reads the taskbar's monitor, not the primary one, and that monitor's own scale, so
    /// it lands fully on screen after a dock or undock that changed the scale, and with the taskbar at the top or left.
    /// Moves it, and caps its MaxWidth / MaxHeight to that work area so a window sizing to its content can't run past
    /// it (larger text at 150 %). Works on a hidden window that has a handle, so it can be placed before it shows.
    /// </summary>
    public static void PlaceNearTray(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        // A move onto a monitor at another scale makes Windows apply its own rectangle for the new scale: place again.
        if (PlaceNearTrayOnce(window, hwnd)) PlaceNearTrayOnce(window, hwnd);
    }

    /// <summary>True when the window did not end up where this pass put it (a rescale moved or resized it).</summary>
    private static bool PlaceNearTrayOnce(Window window, IntPtr hwnd)
    {
        var tray = TrayRect();
        IntPtr monitor;
        if (tray is { } t)
        {
            var rect = t;
            monitor = MonitorFromRect(ref rect, MonitorDefaultToNearest);
        }
        else monitor = MonitorFromPoint(default, MonitorDefaultToPrimary); // no taskbar (Explorer restarting)
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info) || !GetWindowRect(hwnd, out var at)) return false;
        var dpi = GetDpiForMonitor(monitor, MdtEffectiveDpi, out var dpiX, out _) == 0 ? (int)dpiX : 96;

        var work = new PixelRect(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom);
        // The window's own maximum (from XAML) first, then never more than this work area.
        var own = MaxSizes.GetValue(window, w => new StrongBox<(double, double)>((w.MaxWidth, w.MaxHeight))).Value;
        var (maxWidth, maxHeight) = TrayCornerPlacement.MaxSize(work, dpi);
        window.MaxWidth = Math.Min(own.Item1, maxWidth);
        window.MaxHeight = Math.Min(own.Item2, maxHeight);
        var placed = TrayCornerPlacement.Place(window.ActualWidth, window.ActualHeight, dpi, work, tray);
        if (at.Left == placed.Left && at.Top == placed.Top) return false;
        SetWindowPos(hwnd, IntPtr.Zero, placed.Left, placed.Top, 0, 0, SwpNoZOrder | SwpNoActivate | SwpNoSize);
        return GetWindowRect(hwnd, out var now) && (now.Left != placed.Left || now.Top != placed.Top
            || now.Right - now.Left != at.Right - at.Left || now.Bottom - now.Top != at.Bottom - at.Top);
    }

    /// <summary>Each <see cref="PlaceNearTray"/> window's MaxWidth / MaxHeight from before the first cap.</summary>
    private static readonly ConditionalWeakTable<Window, StrongBox<(double, double)>> MaxSizes = new();

    /// <summary>The taskbar's notification area, or the whole taskbar when that has none; null with no taskbar.</summary>
    private static PixelRect? TrayRect()
    {
        var taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero) return null;
        var notify = FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        if (notify != IntPtr.Zero && GetWindowRect(notify, out var n) && n.Right > n.Left && n.Bottom > n.Top)
            return new PixelRect(n.Left, n.Top, n.Right, n.Bottom);
        return GetWindowRect(taskbar, out var b) ? new PixelRect(b.Left, b.Top, b.Right, b.Bottom) : null;
    }

    private const int WmDisplayChange = 0x007E, WmSettingChange = 0x001A, SpiSetWorkArea = 0x002F;
    private const int WmEnterSizeMove = 0x0231, WmExitSizeMove = 0x0232, WmSizing = 0x0214;
    private const int MonitorDefaultToNearest = 2, MonitorDefaultToPrimary = 1, MdtEffectiveDpi = 0;
    private const int SmCxSizeFrame = 32, SmCxPaddedBorder = 92, AbmGetAutoHideBarEx = 0xB;
    private const uint SwpNoSize = 0x0001, SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010, SwpFrameChanged = 0x0020;

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public PixelRect rc;
        public IntPtr lParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public PixelRect rcMonitor;
        public PixelRect rcWork;
        public int dwFlags;
    }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out PixelRect rect);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowArranged(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("shell32.dll")] private static extern IntPtr SHAppBarMessage(int message, ref APPBARDATA data);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT point, int flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref PixelRect rect, int flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string className, string? windowName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? windowName);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
}
