using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.App.Theme;
using TaskApp.Core;
using TaskApp.App.Shell;
using TaskApp.Ui;
using TaskApp.Ui.Copilot;
using TaskApp.Ui.Meetings;
using TaskApp.Ui.Now;
using TaskApp.Ui.Plan;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Week;

namespace TaskApp.App.Tests;

/// <summary>The real main window on both sides of the wide breakpoint. Shown off screen and never activated for real.</summary>
public class WideModeTests
{
    public static TheoryData<Screen, double> Columns => new()
    {
        // Now fills the raised workspace canvas (WideNowTests); Week and Today (Plan/EndOfDay): WideWeekTests, WidePlanTests.
        { Screen.Copilot, 560 },
    };

    [Theory(Skip = NarrowGone.Reason)]
    [MemberData(nameof(Columns))]
    public void Each_screens_column_is_todays_below_900_and_its_own_from_900(Screen screen, double wide) => Run(async stage =>
    {
        await stage.Window.SwitchTo(screen);
        await stage.Resize(899);
        Assert.Equal(392, stage.Column.ActualWidth);
        await stage.Resize(900);
        Assert.Equal(Math.Min(wide, stage.Window.ActualWidth - WideLayout.Sidebar - 48), stage.Column.ActualWidth, 1); // less sidebar and window padding
        await stage.Resize(899);
        Assert.Equal(392, stage.Column.ActualWidth);

        await stage.Resize(1000); // switching screens in a window already wide
        await stage.Window.SwitchTo(screen is Screen.Now or Screen.EndOfDay or Screen.Copilot ? Screen.Week : Screen.Now);
        await stage.Resize(1001); // arranged for the other screen
        await stage.Window.SwitchTo(screen);
        await stage.Settle();
        Assert.Equal(Math.Min(wide, stage.Window.ActualWidth - WideLayout.Sidebar - 48), stage.Column.ActualWidth, 1);
    });

    [Fact]
    public void A_task_page_opened_from_Now_is_680() => Run(async stage =>
    {
        await stage.OpenTask(Screen.Now);
        await stage.Resize(900);
        Assert.Equal(632, stage.Column.ActualWidth); // 900 - 220 sidebar - 48 padding
        await stage.Resize(1000);
        Assert.Equal(680, stage.Column.ActualWidth);
    });

    [Theory(Skip = NarrowGone.Reason)]
    [InlineData(Screen.Triage)]
    [InlineData(Screen.EndOfDay)]
    [InlineData(Screen.AllTasks)]
    [InlineData(Screen.Week)]
    [InlineData(Screen.Plan)]
    [InlineData(Screen.Copilot)]
    [InlineData(Screen.Detail)]
    public void Back_stays_at_the_windows_top_left_past_the_breakpoint_and_can_be_hit(Screen screen) => Run(async stage =>
    {
        if (screen == Screen.Detail) await stage.OpenTask(Screen.Now);
        else await stage.Window.SwitchTo(screen);
        await stage.Resize(440);
        var home = stage.Origin(stage.Back);
        await stage.Resize(899);
        Assert.Equal(new Point(home.X + (899 - 440) / 2.0, home.Y), stage.Origin(stage.Back), Near);
        foreach (var height in new[] { 600, 420 })
        {
            stage.Window.Height = height;
            await stage.Resize(1000);
            if (screen == Screen.Detail)
            {
                var at = stage.Origin(stage.Back);
                Assert.Equal(new Point(home.X + WideLayout.Sidebar, home.Y), at, Near);
                var hit = stage.Window.InputHitTest(new Point(at.X + 4, at.Y + stage.Back.ActualHeight / 2)) as DependencyObject;
                while (hit is not null && hit != stage.Back) hit = VisualTreeHelper.GetParent(hit);
                Assert.Same(stage.Back, hit); // nothing cuts it off outside the column
            }
            else
            {
                // Top-level sidebar screens hide their redundant ← Back button in wide mode.
                Assert.DoesNotContain(stage.ShownButtons(), b => b.Name == "BackButton");
            }
        }
        await stage.Resize(440);
        Assert.NotNull(stage.Back); // Back returns in narrow mode
    });

    [Fact]
    public void Past_the_breakpoint_From_Copilot_starts_8_percent_down_and_Now_moves_Quick_wins_to_the_top_bar() => Run(async stage =>
    {
        stage.Window.Height = 900; // room to spare under the card
        await stage.Resize(899);
        var (now, footer) = (stage.Origin(stage.Label("Now")), stage.Origin(stage.Find("Now.Footer")));
        await stage.Resize(900);
        Assert.True(stage.Origin(stage.Find("Now.Footer")).Y < 100, "Quick wins moved into the wide top bar");

        await stage.Window.SwitchTo(Screen.Copilot);
        await stage.Resize(900);
        var eight = Math.Round(stage.Window.ActualHeight * 0.08);
        var copilot = (FrameworkElement)stage.Window.FindName("CopilotView");
        Assert.InRange(stage.Origin(copilot).Y - stage.Origin(stage.Column).Y, eight - 1, eight + 1);

        await stage.Window.SwitchTo(Screen.Now);
        await stage.Resize(899);
        Assert.Equal((now, footer), (stage.Origin(stage.Label("Now")), stage.Origin(stage.Find("Now.Footer"))));
    });

    [Fact]
    public void Wide_Now_keeps_its_centered_canvas_at_a_larger_text_size() => Run(async stage =>
    {
        var resources = Application.Current.Resources;
        stage.Window.Height = 900;
        await stage.Resize(1800); // still wide at twice the text size
        using var size = new TextSize(resources, 2);
        await stage.Settle();
        Assert.True(stage.Window.Layout.IsWide);
        var content = (FrameworkElement)((FrameworkElement)stage.Window.FindName("NowView")).FindName("ContentColumn");
        Assert.Equal(WideLayout.NowCanvas, content.ActualWidth, 0.5);
    });

    [Fact]
    public void Crossing_the_breakpoint_keeps_the_view_focus_typed_text_and_scroll() => Run(async stage =>
    {
        await stage.OpenTask(Screen.Now);
        await stage.Resize(440);
        var box = (TextBox)stage.Find("Detail.Comment");
        Assert.Same(box, Keyboard.Focus(box));
        box.Text = "Half a sentence";
        box.CaretIndex = 4;
        var scroll = (ScrollViewer)((FrameworkElement)stage.Window.FindName("DetailView")).FindName("PageScroll");
        scroll.ScrollToVerticalOffset(30);
        await stage.Settle();
        var context = box.DataContext;
        foreach (var width in new[] { 1000, 440 })
        {
            await stage.Resize(width);
            Assert.Same(box, stage.Find("Detail.Comment"));
            Assert.Same(box, Keyboard.FocusedElement);
            Assert.Same(context, box.DataContext);
            Assert.Equal(("Half a sentence", 4), (box.Text, box.CaretIndex));
            Assert.Equal(30, scroll.VerticalOffset);
        }
    });

    [Fact(Skip = NarrowGone.Reason)]
    public void A_new_Windows_text_size_moves_the_breakpoint_while_running() => Run(async stage =>
    {
        var resources = Application.Current.Resources;
        var was = resources["TextScale"];
        try
        {
            await stage.Resize(1000);
            Assert.True(stage.Window.Layout.IsWide);
            resources["TextScale"] = 1.5;
            await stage.Settle();
            Assert.False(stage.Window.Layout.IsWide);
            Assert.Equal(392, stage.Column.ActualWidth);
            resources["TextScale"] = 1.0;
            await stage.Settle();
            Assert.Equal(stage.Window.ActualWidth - WideLayout.Sidebar - 48, stage.Column.ActualWidth, 1); // Now's card and Up next, less sidebar and window padding
        }
        finally { resources["TextScale"] = was ?? 1.0; }
    });

    [Fact]
    public void The_theme_publishes_the_text_size_the_breakpoint_reads() => WpfHost.Run(() =>
    {
        var resources = WpfHost.AppResources();
        resources.Remove("TextScale");
        ThemeManager.Apply(resources);
        Assert.InRange((double)resources["TextScale"], 1.0, 2.25);
        return 0;
    });

    [Fact(Skip = NarrowGone.Reason)]
    public void Dragged_by_its_title_it_switches_when_let_go_and_dragged_by_an_edge_at_once() => Run(async stage =>
    {
        var hwnd = new WindowInteropHelper(stage.Window).Handle;
        await stage.Resize(440);
        SendMessage(hwnd, 0x0231, 0, 0); // WM_ENTERSIZEMOVE
        await stage.Resize(1000);
        Assert.False(stage.Window.Layout.IsWide);
        SendMessage(hwnd, 0x0232, 0, 0); // WM_EXITSIZEMOVE
        await stage.Settle();
        Assert.True(stage.Window.Layout.IsWide);

        var rect = Marshal.AllocHGlobal(16);
        try
        {
            Marshal.StructureToPtr(new PixelRect(0, 0, 400, 400), rect, false);
            SendMessage(hwnd, 0x0231, 0, 0);
            SendMessage(hwnd, 0x0214, 2, rect); // WM_SIZING, right edge
            await stage.Resize(440);
            Assert.False(stage.Window.Layout.IsWide);
            SendMessage(hwnd, 0x0232, 0, 0);
        }
        finally { Marshal.FreeHGlobal(rect); }
    });

    private static readonly IEqualityComparer<Point> Near =
        EqualityComparer<Point>.Create((a, b) => Math.Abs(a.X - b.X) <= 1 && Math.Abs(a.Y - b.Y) <= 1, _ => 0);

    private sealed class Stage
    {
        private readonly TaskService _service = new(TaskStore.InMemory(), new CoreOptions(), TimeProvider.System);

        public Stage()
        {
            var core = new CoreGateway(_service);
            var mail = new SourceMessage("m-1", SourceKind.Email, "Sam Rivers", "sam.rivers@example.test", ["me@example.test"], [],
                "Budget numbers", "Could you do this?", DateTimeOffset.UtcNow.AddHours(-1), null);
            var id = _service.Ingest(mail, new ExtractedAsk("m-1", true, "Send the budget numbers", "Sam Rivers", null, Effort.Medium, 0.9)).Task!.Id;
            _service.Keep(id);
            for (var i = 0; i < 12; i++) _service.AddComment(id, $"Fictional update {i}");
            TaskId = id;
            Window = new MainWindow(new NowViewModel(core, TimeProvider.System), new TriageViewModel(core), new EndOfDayViewModel(core),
                new AllTasksViewModel(core), new WeekViewModel(core, TimeProvider.System, TimeSpan.Zero), "Ctrl+Alt+Space", ViewLoadTests.Status())
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000,
                ShowActivated = false, ShowInTaskbar = false, AllowClose = true,
            };
            Window.SetPlan(new PlanViewModel(core, _ => Task.FromResult<IReadOnlyList<CalendarMeeting>>([]),
                () => new TimeOnly(17, 0), TimeProvider.System, copyToClipboard: _ => true));
            Window.SetCopilot(new CopilotImportViewModel(core, new NoCopilot(), TimeProvider.System));
            Window.SetDetail(new TaskDetailViewModel(core, TimeProvider.System));
        }

        public Guid TaskId { get; }
        public MainWindow Window { get; }
        public Grid Column => (Grid)Window.FindName("Column");

        public async Task OpenTask(Screen from)
        {
            await Window.SwitchTo(from);
            await Window.ShowDetail(TaskId);
            await Settle();
        }

        public async Task Resize(double width)
        {
            Window.Width = width;
            await Settle();
        }

        private IEnumerable<FrameworkElement> Shown() => Descendants(Window).OfType<FrameworkElement>().Where(e => e.IsVisible);
        public IEnumerable<Button> ShownButtons() => Shown().OfType<Button>();
        public Button Back => Shown().OfType<Button>().Single(b => b.Name == "BackButton");
        public FrameworkElement Label(string text) => Descendants(Column).OfType<TextBlock>().First(t => t.IsVisible && t.Text == text);

        public FrameworkElement Find(string id) => id == "Now.Footer"
            ? (FrameworkElement)((FrameworkElement)Window.FindName("NowView")).FindName("QuickWinsToggle")
            : Shown().First(e => AutomationProperties.GetAutomationId(e) == id);

        public Point Origin(FrameworkElement element) => element.TransformToAncestor(Window).Transform(default);

        public async Task Settle()
        {
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(40);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            }
        }
    }

    private sealed class NoCopilot : ICopilotHost
    {
        public string? ReadClipboardText() => null;
        public bool CopyToClipboard(string text) => true;
        public bool OpenInBrowser(Uri uri) => true;
        public IReadOnlyList<string> TenantHosts => [];
        public void ConfirmTenantHost(string host) { }
        public DateOnly? LastImportOn => null;
        public void RecordImport(DateOnly day) { }
    }

    private static void Run(Func<Stage, Task> test) => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var frame = new DispatcherFrame();
        Exception? failed = null;
        Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
        {
            Stage? stage = null;
            try
            {
                stage = new Stage();
                stage.Window.Show();
                await stage.Settle();
                await test(stage);
            }
            catch (Exception e) { failed = e; }
            finally
            {
                stage?.Window.Close();
                frame.Continue = false;
            }
        });
        Dispatcher.PushFrame(frame);
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        return 0;
    });

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var inner in Descendants(child)) yield return inner;
        }
    }

    [DllImport("user32.dll")] private static extern nint SendMessage(nint hWnd, uint msg, nint wParam, nint lParam);
}
