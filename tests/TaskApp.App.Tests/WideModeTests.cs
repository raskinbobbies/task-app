using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.App.Theme;
using TaskApp.Core;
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
    [Fact]
    public void A_task_page_opened_from_Now_is_680() => Run(async stage =>
    {
        await stage.OpenTask(Screen.Now);
        await stage.Resize(900);
        Assert.Equal(632, stage.Column.ActualWidth); // 900 - 220 sidebar - 48 padding
        await stage.Resize(1000);
        Assert.Equal(680, stage.Column.ActualWidth);
    });

    [Fact]
    public void Past_the_breakpoint_From_Copilot_is_centered_and_Now_moves_Quick_wins_to_the_top_bar() => Run(async stage =>
    {
        stage.Window.Height = 900; // room to spare under the card
        await stage.Resize(899);
        var (refresh, footer) = (stage.Origin(stage.Find("Header.Refresh")), stage.Origin(stage.Find("Now.Footer")));
        await stage.Resize(900);
        Assert.True(stage.Origin(stage.Find("Now.Footer")).Y < 100, "Header controls stay in the slim wide top bar");

        await stage.Window.SwitchTo(Screen.Copilot);
        await stage.Resize(900);
        // Copilot's content is a centered card (MaxWidth 560) in the wide workspace, not pinned 8 percent down.
        var copilot = (FrameworkElement)stage.Window.FindName("CopilotView");
        var card = (FrameworkElement)copilot.FindName("ContentGrid");
        var middle = card.TranslatePoint(new Point(card.ActualWidth / 2, card.ActualHeight / 2), copilot);
        Assert.True(card.ActualWidth <= 560.5, "Copilot content keeps its 560 px column");
        Assert.Equal(copilot.ActualWidth / 2, middle.X, 1.0);
        Assert.Equal(copilot.ActualHeight / 2, middle.Y, 1.0);

        await stage.Window.SwitchTo(Screen.Now);
        await stage.Resize(899);
        Assert.Equal((refresh, footer), (stage.Origin(stage.Find("Header.Refresh")), stage.Origin(stage.Find("Now.Footer"))));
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

    [Fact]
    public void The_theme_publishes_the_text_size_the_breakpoint_reads() => WpfHost.Run(() =>
    {
        var resources = WpfHost.AppResources();
        resources.Remove("TextScale");
        ThemeManager.Apply(resources);
        Assert.InRange((double)resources["TextScale"], 1.0, 2.25);
        return 0;
    });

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
        public FrameworkElement Label(string text) => Descendants(Column).OfType<TextBlock>().First(t => t.IsVisible && t.Text == text);

        public FrameworkElement Find(string id) => id == "Now.Footer"
            ? (FrameworkElement)((FrameworkElement)Window.FindName("NowView")).FindName("TriageButton")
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
}
