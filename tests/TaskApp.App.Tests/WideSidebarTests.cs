using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.Core;
using TaskApp.Core.Copilot;
using TaskApp.Ui;
using TaskApp.Ui.Copilot;
using TaskApp.Ui.Meetings;
using TaskApp.Ui.Now;
using TaskApp.Ui.Plan;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Sync;
using TaskApp.Ui.Week;

namespace TaskApp.App.Tests;

/// <summary>Wide-mode left navigation rail (docs/ui/WIDE-MODE.md, 2026-12-15) in the real main window, off screen.</summary>
public class WideSidebarTests
{
    [Fact]
    public void Sidebar_is_hidden_below_900_and_220_px_wide_from_900() => Run(async t =>
    {
        var sidebar = (Border)t.Window.FindName("Sidebar");
        await t.Resize(899);
        Assert.Equal(Visibility.Collapsed, sidebar.Visibility);

        await t.Resize(900);
        Assert.Equal(Visibility.Visible, sidebar.Visibility);
        Assert.Equal(WideLayout.Sidebar, sidebar.ActualWidth, 0.5);

        await t.Resize(899);
        Assert.Equal(Visibility.Collapsed, sidebar.Visibility);
    });

    [Fact]
    public void Clicking_nav_items_switches_screens_tabs_and_active_indicator() => Run(async t =>
    {
        t.AddTriage("Review draft");
        t.AddWaiting("Waiting on Sam");
        t.AddAskedAgain("Budget sign-off");
        await t.Now.RefreshAsync();
        await t.Resize(1280);

        Assert.Equal("Active", t.Nav("Nav.Now").Tag);

        await t.Click("Nav.Triage");
        Assert.Equal(Screen.Triage, t.Window.Screen);
        Assert.Equal("Active", t.Nav("Nav.Triage").Tag);
        Assert.Null(t.Nav("Nav.Now").Tag);

        await t.Click("Nav.Waiting");
        Assert.Equal(Screen.AllTasks, t.Window.Screen);
        Assert.Equal(AllTasksTab.Waiting, t.AllTasks.Tab);
        Assert.Equal("Active", t.Nav("Nav.Waiting").Tag);
        Assert.Null(t.Nav("Nav.AllTasks").Tag);

        await t.Click("Nav.AskedAgain");
        Assert.Equal(Screen.AllTasks, t.Window.Screen);
        Assert.Equal(AllTasksTab.AskedAgain, t.AllTasks.Tab);
        Assert.Equal("Active", t.Nav("Nav.AskedAgain").Tag);
        Assert.Null(t.Nav("Nav.Waiting").Tag);

        await t.Click("Nav.AllTasks");
        Assert.Equal(Screen.AllTasks, t.Window.Screen);
        Assert.Equal(AllTasksTab.Tasks, t.AllTasks.Tab);
        Assert.Equal("Active", t.Nav("Nav.AllTasks").Tag);

        await t.Click("Nav.Week");
        Assert.Equal(Screen.Week, t.Window.Screen);
        Assert.Equal("Active", t.Nav("Nav.Week").Tag);

        await t.Click("Nav.Plan");
        Assert.Equal(Screen.Plan, t.Window.Screen);
        Assert.Equal("Active", t.Nav("Nav.Plan").Tag);
        Assert.Equal("Today", AutomationProperties.GetName(t.Nav("Nav.Plan")));

        await t.Window.SwitchTo(Screen.EndOfDay);
        await t.Settle();
        Assert.Equal(Screen.Plan, t.Window.Screen);
        Assert.Equal("Active", t.Nav("Nav.Plan").Tag);

        await t.Click("Nav.Copilot");
        Assert.Equal(Screen.Copilot, t.Window.Screen);
        Assert.Equal("Active", t.Nav("Nav.Copilot").Tag);
        Assert.Null(t.Nav("Nav.Plan").Tag);

        await t.Click("Nav.Now");
        Assert.Equal(Screen.Now, t.Window.Screen);
        Assert.Equal("Active", t.Nav("Nav.Now").Tag);
    });

    [Fact]
    public void Badges_and_accessible_names_update_live_and_bottom_actions_fire() => Run(async t =>
    {
        await t.Resize(1280);
        await t.Now.RefreshAsync();
        await t.Settle();

        Assert.Equal(Visibility.Collapsed, t.Badge("Nav.Triage.Badge").Visibility);
        Assert.Equal(Visibility.Collapsed, t.Badge("Nav.Waiting.Badge").Visibility);
        Assert.Equal(Visibility.Collapsed, t.Badge("Nav.AskedAgain.Badge").Visibility);
        Assert.Equal(Visibility.Collapsed, t.Badge("Nav.Copilot.Badge").Visibility);
        Assert.Equal("Triage", AutomationProperties.GetName(t.Nav("Nav.Triage")));
        Assert.Equal("From Copilot", AutomationProperties.GetName(t.Nav("Nav.Copilot")));

        var triage = t.AddTriage("Check invoice");
        t.AddTriage("Review memo");
        t.AddWaiting("Waiting on Sam");
        t.AddAskedAgain("Quarterly numbers");
        t.AddCopilotProposal("Follow up on design doc");
        await t.Now.RefreshAsync();
        await t.Settle();

        Assert.Equal(Visibility.Visible, t.Badge("Nav.Triage.Badge").Visibility);
        Assert.Equal("2", ((TextBlock)t.Window.FindName("NavTriageCount")).Text);
        Assert.Equal("Triage, 2 items", AutomationProperties.GetName(t.Nav("Nav.Triage")));

        Assert.Equal(Visibility.Visible, t.Badge("Nav.Waiting.Badge").Visibility);
        Assert.Equal("1", ((TextBlock)t.Window.FindName("NavWaitingCount")).Text);
        Assert.Equal("Waiting on, 1 item", AutomationProperties.GetName(t.Nav("Nav.Waiting")));

        Assert.Equal(Visibility.Visible, t.Badge("Nav.AskedAgain.Badge").Visibility);
        Assert.Equal("1", ((TextBlock)t.Window.FindName("NavAskedAgainCount")).Text);
        Assert.Equal("Asked again, 1 item", AutomationProperties.GetName(t.Nav("Nav.AskedAgain")));

        Assert.Equal(Visibility.Visible, t.Badge("Nav.Copilot.Badge").Visibility);
        Assert.Equal("1", ((TextBlock)t.Window.FindName("NavCopilotCount")).Text);
        Assert.Equal("From Copilot, 1 item", AutomationProperties.GetName(t.Nav("Nav.Copilot")));

        // Resolving a triage item lowers the badge live without stealing focus.
        t.Service.Keep(triage.Id);
        await t.Now.RefreshAsync();
        await t.Settle();
        Assert.Equal("1", ((TextBlock)t.Window.FindName("NavTriageCount")).Text);
        Assert.Equal("Triage, 1 item", AutomationProperties.GetName(t.Nav("Nav.Triage")));

        // Bottom actions raise the window's events and expose the shortcut tooltip.
        var (added, settings) = (0, 0);
        t.Window.AddTaskRequested += () => added++;
        t.Window.SettingsRequested += () => settings++;
        Assert.Equal("Ctrl+Alt+Space", t.Nav("Nav.AddTask").ToolTip);
        t.Window.SetCaptureHint("Ctrl+Shift+K");
        Assert.Equal("Ctrl+Shift+K", t.Nav("Nav.AddTask").ToolTip);
        t.Window.SetCaptureHint("");
        Assert.Null(t.Nav("Nav.AddTask").ToolTip);
        await t.Click("Nav.AddTask");
        await t.Click("Nav.Settings");
        Assert.Equal((1, 1), (added, settings));
    });

    [Fact]
    public void Narrowing_while_focused_on_a_sidebar_button_moves_focus_to_the_active_view() => Run(async t =>
    {
        t.AddActive("Send weekly status");
        await t.Now.RefreshAsync();
        await t.Resize(1280);

        var nav = t.Nav("Nav.Week");
        Assert.Same(nav, Keyboard.Focus(nav));
        Assert.Same(nav, Keyboard.FocusedElement);

        await t.Resize(899);
        Assert.Equal(Visibility.Collapsed, ((Border)t.Window.FindName("Sidebar")).Visibility);
        var focused = Keyboard.FocusedElement as FrameworkElement;
        Assert.NotNull(focused);
        Assert.True(focused!.IsVisible);
        Assert.True(t.Window.NowView.IsAncestorOf(focused), $"Expected focus inside NowView, got {focused.GetType().Name} {focused.Name}");
    });

    [Fact]
    public void Top_level_sidebar_screens_hide_Back_in_wide_mode_and_keep_it_in_narrow_mode() => Run(async t =>
    {
        await t.Resize(1280);
        foreach (var screen in new[] { Screen.AllTasks, Screen.Triage, Screen.Plan, Screen.Week, Screen.EndOfDay, Screen.Copilot })
        {
            await t.Window.SwitchTo(screen);
            await t.Settle();
            Assert.DoesNotContain(Descendants(t.Window).OfType<Button>(), b => b.IsVisible && b.Name == "BackButton");
            var focused = Keyboard.FocusedElement as UIElement;
            if (focused is not null) Assert.True(focused.IsVisible, $"Focus landed on hidden element on {screen}");
        }

        await t.Resize(899);
        foreach (var screen in new[] { Screen.AllTasks, Screen.Triage, Screen.Plan, Screen.Week, Screen.EndOfDay, Screen.Copilot })
        {
            await t.Window.SwitchTo(screen);
            await t.Settle();
            Assert.Contains(Descendants(t.Window).OfType<Button>(), b => b.IsVisible && b.Name == "BackButton");
        }
    });

    private sealed class Stage : IDisposable
    {
        private readonly TaskStore _store = TaskStore.InMemory();
        private readonly CoreGateway _core;
        public TaskService Service { get; }
        public NowViewModel Now { get; }
        public AllTasksViewModel AllTasks { get; }
        public MainWindow Window { get; }

        public Stage()
        {
            Service = new TaskService(_store, new CoreOptions { TrackWaiting = true }, TimeProvider.System);
            _core = new CoreGateway(Service);
            Now = new NowViewModel(_core, TimeProvider.System);
            var triage = new TriageViewModel(_core, TimeProvider.System);
            var eod = new EndOfDayViewModel(_core, TimeProvider.System);
            AllTasks = new AllTasksViewModel(_core, () => Now.EnergyLow, TimeProvider.System, TimeSpan.Zero);
            var week = new WeekViewModel(_core, TimeProvider.System);
            var detail = new TaskDetailViewModel(_core, TimeProvider.System);
            var plan = new PlanViewModel(_core, _ => Task.FromResult<IReadOnlyList<CalendarMeeting>>([]), () => new TimeOnly(17, 0), TimeProvider.System);
            Window = new MainWindow(Now, triage, eod, AllTasks, week, "Ctrl+Alt+Space", ViewLoadTests.Status())
            {
                AllowClose = true,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
                Width = 440,
                Height = 700,
                ShowInTaskbar = false,
            };
            Window.SetDetail(detail);
            Window.SetPlan(plan);
            Window.SetCopilot(new CopilotImportViewModel(_core, new NoCopilot(), TimeProvider.System));
        }

        public void AddCopilotProposal(string what)
        {
            var item = new CopilotItem(null, null, "Sam Rivers", null, false, CopilotSource.Teams, DateOnly.FromDateTime(DateTime.UtcNow), what, null);
            Service.ProposeFromCopilot(new CopilotAnswer(CopilotStatus.Read, [item], [], 1, 1, false), DateTimeOffset.UtcNow);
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

        public TaskItem AddActive(string summary)
        {
            var now = DateTimeOffset.UtcNow;
            var item = new TaskItem { Id = Guid.NewGuid(), Summary = summary, SourceKind = SourceKind.Email, State = TaskState.Active, CreatedAt = now, AskedAt = now, LastTouchedAt = now };
            _store.Save(item, TaskEventCause.Owner, now);
            return item;
        }

        public TaskItem AddTriage(string summary)
        {
            var now = DateTimeOffset.UtcNow;
            var item = new TaskItem { Id = Guid.NewGuid(), Summary = summary, SourceKind = SourceKind.Email, SourceIds = ["m-" + Guid.NewGuid().ToString("N")[..6]], State = TaskState.New, CreatedAt = now, AskedAt = now, LastTouchedAt = now };
            _store.Save(item, TaskEventCause.Mail, now);
            return item;
        }

        public TaskItem AddWaiting(string summary)
        {
            var item = AddActive(summary);
            Service.SetProgress(item.Id, TaskProgress.Waiting);
            return item;
        }

        public TaskItem AddAskedAgain(string summary)
        {
            var asked = DateTimeOffset.UtcNow.AddDays(-2);
            var chased = DateTimeOffset.UtcNow.AddHours(-1);
            var item = new TaskItem
            {
                Id = Guid.NewGuid(), Summary = summary, Requester = "Sam Rivers", SourceKind = SourceKind.Email,
                SourceIds = ["m-" + Guid.NewGuid().ToString("N")[..6]], State = TaskState.Active,
                CreatedAt = asked, AskedAt = asked, LastTouchedAt = asked, ChasedAt = chased,
            };
            _store.Save(item, TaskEventCause.Mail, chased);
            return item;
        }

        public Button Nav(string id) => Descendants(Window).OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == id);
        public Border Badge(string id) => Descendants(Window).OfType<Border>().Single(b => AutomationProperties.GetAutomationId(b) == id);

        public async Task Click(string id)
        {
            Nav(id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Settle();
        }

        public async Task Resize(double width)
        {
            Window.Width = width;
            await Settle();
        }

        public async Task Settle()
        {
            for (var i = 0; i < 4; i++)
            {
                await Task.Delay(40);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            }
        }

        public void Dispose()
        {
            Window.Close();
            _store.Dispose();
        }
    }

    private static void Run(Func<Stage, Task> test) => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var frame = new DispatcherFrame();
        Exception? failed = null;
        Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
        {
            using var stage = new Stage();
            try
            {
                stage.Window.Show();
                await stage.Settle();
                await test(stage);
            }
            catch (Exception e) { failed = e; }
            finally { frame.Continue = false; }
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
