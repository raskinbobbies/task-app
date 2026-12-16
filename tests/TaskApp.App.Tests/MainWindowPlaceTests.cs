using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using TaskApp.App.Shell;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Now;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Week;

namespace TaskApp.App.Tests;

/// <summary>Where the real main window opens and what it saves. It gets its handle but is never shown (the owner uses this
/// PC), and has no start-up and no settings file.</summary>
public class MainWindowPlaceTests
{
    private static readonly List<WindowPlace> Saved = [];

    private static void With(WindowPlace? saved, Action<MainWindow, IntPtr> test) => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        Saved.Clear();
        var core = new CoreGateway(new TaskService(TaskStore.InMemory(), new CoreOptions(), TimeProvider.System));
        var window = new MainWindow(new NowViewModel(core, TimeProvider.System), new TriageViewModel(core), new EndOfDayViewModel(core),
            new AllTasksViewModel(core), new WeekViewModel(core, TimeProvider.System, TimeSpan.Zero), "Ctrl+Alt+Space", ViewLoadTests.Status())
        { AllowClose = true, ShowInTaskbar = false, ShowActivated = false };
        window.RememberPlace(saved, Saved.Add);
        try
        {
            test(window, new WindowInteropHelper(window).EnsureHandle());
            Assert.False(window.IsVisible);
        }
        finally { window.Close(); }
        return 0;
    });

    private static void Pump()
    {
        for (var i = 0; i < 5; i++) Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
    }

    private static PixelRect RectOf(IntPtr hwnd) => GetWindowRect(hwnd, out var rect) ? rect : default;

    private static bool OnAMonitor(PixelRect window) => MainWindowFrameTests.Monitors().Any(m => WorkAreaFit.IsInside(window, m.Work, 0));

    [Fact]
    public void A_first_start_is_1160_by_720_wide_and_saves_nothing() => With(null, (window, _) =>
    {
        Assert.Equal((1160d, 720d, WindowState.Normal), (window.Width, window.Height, window.WindowState));
        Assert.True(window.Layout.IsWide);
        Assert.Empty(Saved);
    });

    [Fact]
    public void A_size_saved_by_the_old_narrow_window_opens_wide_and_saves_nothing() =>
        With(new WindowPlace(440, 600, 40, 40, false), (window, _) =>
        {
            Assert.InRange(window.Width, 900 - 0.5, 1160);
            Assert.InRange(window.Height, 600, 720);
            Assert.Empty(Saved);
        });

    [Fact]
    public void It_opens_at_the_saved_size_and_place_on_every_monitor_and_maximised_if_it_was()
    {
        foreach (var (_, screen) in MainWindowFrameTests.Monitors())
            With(new WindowPlace(960, 620, screen.Left + 60, screen.Top + 60, true), (window, hwnd) =>
            {
                Assert.Equal((960d, 620d), (window.Width, window.Height));
                Assert.Equal((screen.Left + 60, screen.Top + 60), (RectOf(hwnd).Left, RectOf(hwnd).Top));
                Assert.Equal(WindowState.Maximized, window.WindowState);
                Assert.Empty(Saved);
            });
    }

    [Fact]
    public void A_saved_place_on_a_monitor_that_is_gone_opens_whole_on_one_that_is_there() =>
        With(new WindowPlace(9000, 9000, -60_000, 50_000, false), (_, hwnd) =>
        {
            Assert.True(OnAMonitor(RectOf(hwnd)), $"{RectOf(hwnd)}");
            Assert.Empty(Saved); // Task's own shrinking
        });

    [Fact]
    public void Hidden_and_maximised_on_a_monitor_that_went_it_is_put_on_one_that_is_there() => With(null, (window, hwnd) =>
    {
        MainWindowFrameTests.MarkMaximised(hwnd);
        SetWindowPos(hwnd, IntPtr.Zero, -20_000, -20_000, 0, 0, 0x15 /* no size, no z-order, no activate */);
        ScreenPlacement.Refit(window); // what opening from the tray does first
        var bounds = ScreenPlacement.MaximisedBounds(RectOf(hwnd))!.Value;
        Assert.True(OnAMonitor(bounds));
        Assert.Equal(bounds, WorkAreaFit.Place(bounds, RectOf(hwnd))); // it covers all of the work area
    });

    [Fact]
    public void A_finished_edge_drag_is_saved_and_stops_at_the_work_area() => With(new WindowPlace(960, 620, 40, 40, false), (_, hwnd) =>
    {
        var start = RectOf(hwnd);
        MainWindowFrameTests.SendMessage(hwnd, 0x0231, 0, 0); // WM_ENTERSIZEMOVE
        var memory = Marshal.AllocHGlobal(16);
        Marshal.StructureToPtr(start with { Right = start.Left + 30_000 }, memory, false);
        MainWindowFrameTests.SendMessage(hwnd, 0x0214, 2, memory); // WM_SIZING, right edge
        var capped = Marshal.PtrToStructure<PixelRect>(memory);
        Marshal.FreeHGlobal(memory);
        Assert.Contains(MainWindowFrameTests.Monitors(), m => capped.Width <= m.Work.Width && capped.Left == start.Left);

        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, start.Width + 100, start.Height, 0x16 /* no move, no z-order, no activate */);
        Pump();
        Assert.Empty(Saved); // not while dragging
        MainWindowFrameTests.SendMessage(hwnd, 0x0232, 0, 0); // WM_EXITSIZEMOVE
        Pump();
        var saved = Assert.Single(Saved);
        Assert.True(saved.Width > 960);
        Assert.Equal((620d, start.Left, start.Top), (saved.Height, saved.Left, saved.Top));
    });

    [Fact]
    public void Maximise_and_restore_are_saved_with_the_normal_size() => With(new WindowPlace(960, 620, 40, 40, false), (window, hwnd) =>
    {
        // What Windows reports, sent to the hidden window: nothing is maximised on screen.
        GetClientRect(hwnd, out var client);
        var size = (IntPtr)((client.Height << 16) | client.Width);
        MainWindowFrameTests.MarkMaximised(hwnd);
        MainWindowFrameTests.SendMessage(hwnd, 0x0005 /* WM_SIZE */, 2 /* maximised */, size);
        Assert.Equal(WindowState.Maximized, window.WindowState);
        var saved = Assert.Single(Saved);
        Assert.Equal((960d, 620d, true), (saved.Width, saved.Height, saved.Maximized));

        MainWindowFrameTests.MarkMaximised(hwnd, false);
        MainWindowFrameTests.SendMessage(hwnd, 0x0005, 0 /* restored */, size);
        Assert.Equal(WindowState.Normal, window.WindowState);
        Assert.Equal(saved with { Maximized = false }, Saved[^1]);
        Assert.Equal(2, Saved.Count);
    });

    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out PixelRect rect);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out PixelRect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
}
