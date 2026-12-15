using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using TaskApp.App.Controls;
using TaskApp.App.Shell;
using TaskApp.Ui;

namespace TaskApp.App.Tests;

/// <summary>
/// The frame of a window that can be maximised. The owner uses this PC: no test maximises for real, which would take the
/// foreground. The windows are off screen and not activated, or never shown; messages go straight to them.
/// </summary>
public class MainWindowFrameTests
{
    private const int HtMaxButton = 9;

    /// <summary>A window with the main window's frame. Not the main window: that one moves itself onto a monitor.</summary>
    private static void WithFrame(Action<Window, IntPtr> test) => WpfHost.Run(() =>
    {
        var window = new Window
        {
            Style = (Style)WpfHost.AppResources()["Window.Panel"], Width = 440, Height = 600, Left = -32000, Top = -32000,
            ShowActivated = false, ShowInTaskbar = false,
        };
        WindowFrame.SetCanMaximise(window, true);
        System.Windows.Shell.WindowChrome.SetWindowChrome(window, new() { CaptionHeight = 34, ResizeBorderThickness = new(6), GlassFrameThickness = new(0) });
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        MaximiseFrame.Attach(window);
        try
        {
            window.Show();
            window.UpdateLayout();
            test(window, hwnd);
        }
        finally { window.Close(); }
        return 0;
    });

    private static IntPtr At(Visual visual, double x, double y)
    {
        var at = visual.PointToScreen(new Point(x, y));
        return (IntPtr)(((int)at.Y << 16) | ((int)at.X & 0xFFFF));
    }

    internal static List<(PixelRect Screen, PixelRect Work)> Monitors()
    {
        var all = new List<(PixelRect, PixelRect)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr _, ref PixelRect _, IntPtr _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            Assert.True(GetMonitorInfo(monitor, ref info));
            all.Add((info.Screen, info.Work));
            return true;
        }, IntPtr.Zero);
        return all;
    }

    /// <summary>Marks a window maximised for IsZoomed without Windows showing, moving or activating it.</summary>
    internal static void MarkMaximised(IntPtr hwnd, bool maximised = true) =>
        SetWindowLong(hwnd, -16, GetWindowLong(hwnd, -16) & ~0x01000000 /* WS_MAXIMIZE */ | (maximised ? 0x01000000 : 0));

    [Fact]
    public void Every_edge_resizes_and_the_title_bar_moves_it() => WithFrame((window, hwnd) =>
    {
        int Hit(double x, double y) => (int)SendMessage(hwnd, 0x0084 /* WM_NCHITTEST */, 0, At(window, x, y));
        Assert.Equal((10, 11, 12, 15), (Hit(2, 300), Hit(437, 300), Hit(200, 2), Hit(200, 597))); // left, right, top, bottom
        Assert.Equal((2, 1), (Hit(200, 38), Hit(200, 43))); // the title bar's last pixels, and the content under it
    });

    [Fact]
    public void The_maximise_button_is_Windows_maximise_button_and_still_hovers_presses_and_clicks() => WithFrame((window, hwnd) =>
    {
        var clicks = 0;
        CommandManager.AddPreviewExecutedHandler(window, (_, e) => { if (e.Command == SystemCommands.MaximizeWindowCommand) clicks++; e.Handled = true; });
        var button = (Button)window.Template.FindName("MaximiseButton", window);
        Assert.True(button.IsVisible);
        var at = At(button, button.ActualWidth / 2, button.ActualHeight / 2);
        Assert.Equal(HtMaxButton, (int)SendMessage(hwnd, 0x0084, 0, at));

        SendMessage(hwnd, 0x00A1, HtMaxButton, at); // WM_NCLBUTTONDOWN
        Assert.True(WindowFrame.GetIsFrameHover(button) && WindowFrame.GetIsFramePressed(button));
        SendMessage(hwnd, 0x02A2, 0, 0); // WM_NCMOUSELEAVE, then a release over it: not a click
        Assert.False(WindowFrame.GetIsFrameHover(button) || WindowFrame.GetIsFramePressed(button));
        SendMessage(hwnd, 0x00A2, HtMaxButton, at); // WM_NCLBUTTONUP
        Assert.Equal(0, clicks);

        SendMessage(hwnd, 0x00A1, HtMaxButton, at);
        SendMessage(hwnd, 0x00A2, HtMaxButton, at);
        Assert.Equal(1, clicks);
    });

    [Theory]
    [InlineData(0x0006)] // WM_ACTIVATE, inactive
    [InlineData(0x001F)] // WM_CANCELMODE
    public void A_press_without_a_move_first_is_dropped_when_the_window_loses_the_mouse(int lost) => WithFrame((window, hwnd) =>
    {
        var clicks = 0;
        CommandManager.AddPreviewExecutedHandler(window, (_, e) => { if (e.Command == SystemCommands.MaximizeWindowCommand) clicks++; e.Handled = true; });
        var button = (Button)window.Template.FindName("MaximiseButton", window);
        var at = At(button, button.ActualWidth / 2, button.ActualHeight / 2);

        SendMessage(hwnd, 0x00A1, HtMaxButton, at); // WM_NCLBUTTONDOWN
        Assert.True(WindowFrame.GetIsFrameHover(button) && WindowFrame.GetIsFramePressed(button));
        // The press asked to hear when the mouse leaves. It isn't over this window, so Windows answers at once.
        Assert.True(PeekMessage(out _, hwnd, 0x02A2, 0x02A2, 1 /* PM_REMOVE */));

        SendMessage(hwnd, lost, 0, 0);
        Assert.False(WindowFrame.GetIsFrameHover(button) || WindowFrame.GetIsFramePressed(button));
        SendMessage(hwnd, 0x00A2, HtMaxButton, at); // WM_NCLBUTTONUP
        Assert.Equal(0, clicks);
        Assert.False(WindowFrame.GetIsFrameHover(button) || WindowFrame.GetIsFramePressed(button));
    });

    [Fact]
    public void Maximised_its_content_is_cut_back_to_the_work_area_on_every_monitor() => WithFrame((_, hwnd) =>
    {
        MarkMaximised(hwnd);
        var memory = Marshal.AllocHGlobal(16);
        foreach (var (screen, work) in Monitors())
        {
            // What Windows proposes: larger than the monitor by the sizing frame.
            Marshal.StructureToPtr(new PixelRect(screen.Left - 9, screen.Top - 9, screen.Right + 9, screen.Bottom + 9), memory, false);
            SendMessage(hwnd, 0x0083 /* WM_NCCALCSIZE */, 0, memory);
            var client = Marshal.PtrToStructure<PixelRect>(memory);
            // The work area, less at most the 2 px sliver of a taskbar that hides.
            Assert.True(WorkAreaFit.IsInside(client, work, 0) && WorkAreaFit.IsInside(work, client, 2), $"{client} for a work area of {work}");
        }
        Marshal.FreeHGlobal(memory);
    });

    [Fact]
    public void Maximised_Close_works_to_the_corner_and_the_bar_drags_to_its_last_pixel() => WithFrame((window, hwnd) =>
    {
        // Hidden for a window with no taskbar button, which the main window has and this one must not show.
        ((Button)window.Template.FindName("MinimiseButton", window)).Visibility = Visibility.Visible;
        window.UpdateLayout();
        // As a maximised window: the client area starts 8 px inside the window's corner. Only shifted, so no size is reported.
        HwndSource.FromHwnd(hwnd)!.AddHook((IntPtr _, int msg, IntPtr _, IntPtr lParam, ref bool handled) =>
        {
            if (msg != 0x0083 /* WM_NCCALCSIZE */) return IntPtr.Zero;
            var rect = Marshal.PtrToStructure<PixelRect>(lParam);
            Marshal.StructureToPtr(new PixelRect(rect.Left + 8, rect.Top + 8, rect.Right + 8, rect.Bottom + 8), lParam, false);
            handled = true;
            return IntPtr.Zero;
        });
        MarkMaximised(hwnd);
        SetWindowPos(hwnd, 0, 0, 0, 0, 0, 0x0037); // FRAMECHANGED, NOACTIVATE, NOZORDER, NOMOVE, NOSIZE
        GetWindowRect(hwnd, out var outer);
        var corner = window.PointToScreen(new Point(0, 0));
        Assert.Equal((outer.Left + 8.0, outer.Top + 8.0), (corner.X, corner.Y));

        // Pixels from the top right of the content, as Close and Minimise sit there.
        var dpi = VisualTreeHelper.GetDpi(window).DpiScaleX;
        var right = (int)window.PointToScreen(new Point(window.ActualWidth, 0)).X;
        int Hit(int fromRight, int y) => (int)SendMessage(hwnd, 0x0084, 0, (IntPtr)((((int)corner.Y + y) << 16) | ((right - fromRight) & 0xFFFF)));
        var (button, bar) = ((int)(46 * dpi), (int)(40 * dpi));
        Assert.Equal((1, 1, 1), (Hit(1, 0), Hit(1, bar - 1), Hit(button / 2, bar - 1))); // Close: the corner pixel, and its bottom row
        Assert.Equal((1, 1), (Hit(button * 5 / 2, 0), Hit(button * 5 / 2, bar - 1))); // Minimise
        Assert.Equal(HtMaxButton, Hit(button * 3 / 2, bar - 1));
        Assert.Equal((2, 2, 1), (Hit(button * 4, 0), Hit(button * 4, bar - 1), Hit(button * 4, bar + 1))); // the bar, and the content under it
    });

    [Fact]
    public void Back_from_a_larger_size_the_normal_size_is_kept() => WpfHost.Run(() =>
    {
        // Never shown. Windows reports the move before the size, so for a moment the new place comes with the old, large size.
        var window = new Window { Width = 500, Height = 400, ShowActivated = false, ShowInTaskbar = false };
        WindowFrame.SetCanMaximise(window, true);
        ScreenPlacement.FitToWorkArea(window);
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        try
        {
            GetWindowRect(hwnd, out var normal);
            var work = Monitors().Select(m => m.Work).First(w => WorkAreaFit.IsInside(normal, w, 0));
            SetWindowPos(hwnd, 0, 0, 0, work.Width + 8, work.Height + 8, 0x0016); // NOACTIVATE, NOZORDER, NOMOVE
            Assert.True(window.Width > 500 && window.Height > 400);
            SetWindowPos(hwnd, 0, normal.Left + 10, normal.Top + 10, normal.Width, normal.Height, 0x0014);
            GetWindowRect(hwnd, out var back);
            Assert.Equal((normal.Width, normal.Height), (back.Width, back.Height));
            Assert.Equal((500, 400), (Math.Round(window.Width), Math.Round(window.Height)));
        }
        finally { window.Close(); }
        return 0;
    });

    private delegate bool MonitorProc(IntPtr monitor, IntPtr dc, ref PixelRect rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public PixelRect Screen, Work;
        public int Flags;
    }

    [DllImport("user32.dll")] internal static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll", EntryPoint = "PeekMessageW")] private static extern bool PeekMessage(out MSG message, IntPtr hwnd, uint first, uint last, uint remove);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out PixelRect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorProc each, IntPtr data);
}
