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
using TaskApp.Ui.Contacts;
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
    public void Sidebar_is_220_px_wide_and_shown() => Run(async t =>
    {
        var sidebar = (Border)t.Window.FindName("Sidebar");
        await t.Resize(900);
        Assert.Equal(Visibility.Visible, sidebar.Visibility);
        Assert.Equal(WideLayout.Sidebar, sidebar.ActualWidth, 0.5);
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

        // Six primary nav items (Ask Copilot directly below Now; no divider between Contacts and This week),
        // plus bottom utility stack (Add task and Settings only).
        Assert.DoesNotContain(Descendants(t.Window).OfType<Button>(), b => AutomationProperties.GetAutomationId(b) is "Nav.Triage" or "Nav.AskedAgain" or "Nav.Plan");
        Assert.Equal(["Nav.Now", "Nav.Copilot", "Nav.AllTasks", "Nav.Waiting", "Nav.Contacts", "Nav.Week", "Nav.AddTask", "Nav.Settings"],
            Descendants((DependencyObject)t.Window.FindName("Sidebar")).OfType<Button>()
                .Select(AutomationProperties.GetAutomationId).Where(id => id.StartsWith("Nav.")));
        var navStack = (StackPanel)t.Nav("Nav.Now").Parent;
        Assert.Same(navStack, t.Nav("Nav.Copilot").Parent);
        Assert.Equal(6, navStack.Children.OfType<Button>().Count());
        Assert.DoesNotContain(navStack.Children.OfType<Border>(), _ => true);
        var utilityStack = (StackPanel)t.Nav("Nav.AddTask").Parent;
        Assert.Equal(["Nav.AddTask", "Nav.Settings"],
            utilityStack.Children.OfType<Button>().Select(AutomationProperties.GetAutomationId));

        // While on Triage, Now stays Active; while on Ask Copilot, Nav.Copilot is Active.
        await t.Window.SwitchTo(Screen.Triage);
        await t.Settle();
        Assert.Equal(Screen.Triage, t.Window.Screen);
        Assert.Equal("Active", t.Nav("Nav.Now").Tag);
        Assert.Null(t.Nav("Nav.Copilot").Tag);

        await t.Click("Triage.Tab.Copilot");
        Assert.Equal(Screen.Copilot, t.Window.Screen);
        Assert.Equal("Active", t.Nav("Nav.Copilot").Tag);
        Assert.Null(t.Nav("Nav.Now").Tag);

        await t.Click("Triage.Tab.Email");
        Assert.Equal(Screen.Triage, t.Window.Screen);
        Assert.Equal("Active", t.Nav("Nav.Now").Tag);
        Assert.Null(t.Nav("Nav.Copilot").Tag);

        await t.Click("Nav.Copilot");
        Assert.Equal(Screen.Copilot, t.Window.Screen);
        Assert.Equal("Active", t.Nav("Nav.Copilot").Tag);
        Assert.Null(t.Nav("Nav.Now").Tag);

        await t.Click("Nav.Waiting");
        Assert.Equal(Screen.AllTasks, t.Window.Screen);
        Assert.Equal(AllTasksTab.Waiting, t.AllTasks.Tab);
        Assert.Equal("Active", t.Nav("Nav.Waiting").Tag);
        Assert.Null(t.Nav("Nav.AllTasks").Tag);

        await t.Click("Nav.Contacts");
        Assert.Equal(Screen.Contacts, t.Window.Screen);
        Assert.Equal("Active", t.Nav("Nav.Contacts").Tag);
        Assert.Null(t.Nav("Nav.Waiting").Tag);
        Assert.Equal(Visibility.Visible, t.Window.ContactsView.Visibility);

        await t.Click("Nav.AllTasks");
        Assert.Equal(Screen.AllTasks, t.Window.Screen);
        Assert.Equal(AllTasksTab.Tasks, t.AllTasks.Tab);
        Assert.Equal("Active", t.Nav("Nav.AllTasks").Tag);

        await t.Click("Nav.Week");
        Assert.Equal(Screen.Week, t.Window.Screen);
        Assert.Equal("Active", t.Nav("Nav.Week").Tag);

        // Today and End of day are on Now (wide): asking for either shows Now, and Now is the active item.
        foreach (var today in new[] { Screen.Plan, Screen.EndOfDay })
        {
            await t.Window.SwitchTo(today);
            await t.Settle();
            Assert.Equal(Screen.Now, t.Window.Screen);
            Assert.Equal("Active", t.Nav("Nav.Now").Tag);
        }

        await t.Click("Nav.Week");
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

        Assert.Equal(Visibility.Collapsed, t.Badge("Nav.Now.Badge").Visibility);
        Assert.Equal(Visibility.Collapsed, t.Badge("Nav.Waiting.Badge").Visibility);
        Assert.Equal("Now", AutomationProperties.GetName(t.Nav("Nav.Now")));
        Assert.Null(t.Nav("Nav.Now").ToolTip);

        var triage = t.AddTriage("Check invoice");
        t.AddTriage("Review memo");
        t.AddWaiting("Waiting on Sam");
        t.AddAskedAgain("Quarterly numbers");
        t.AddCopilotProposal("Follow up on design doc");
        await t.Now.RefreshAsync();
        await t.Settle();

        Assert.Equal(Visibility.Visible, t.Badge("Nav.Now.Badge").Visibility);
        Assert.Equal("2", ((TextBlock)t.Window.FindName("NavNowCount")).Text);
        Assert.Equal("Now, 2 to triage", AutomationProperties.GetName(t.Nav("Nav.Now")));
        Assert.Equal("Now, 2 to triage", t.Nav("Nav.Now").ToolTip);

        Assert.Equal(Visibility.Visible, t.Badge("Nav.Waiting.Badge").Visibility);
        Assert.Equal("1", ((TextBlock)t.Window.FindName("NavWaitingCount")).Text);
        Assert.Equal("Waiting on, 1 item", AutomationProperties.GetName(t.Nav("Nav.Waiting")));

        // Resolving a triage item lowers the Now badge live without stealing focus.
        t.Service.Keep(triage.Id);
        await t.Now.RefreshAsync();
        await t.Settle();
        Assert.Equal("1", ((TextBlock)t.Window.FindName("NavNowCount")).Text);
        Assert.Equal("Now, 1 to triage", AutomationProperties.GetName(t.Nav("Nav.Now")));
        Assert.Equal("Now, 1 to triage", t.Nav("Nav.Now").ToolTip);

        // Bottom actions raise the window's events and expose the shortcut tooltip.
        var (added, copilot, settings) = (0, 0, 0);
        t.Window.AddTaskRequested += () => added++;
        t.Window.CopilotRequested += () => copilot++;
        t.Window.SettingsRequested += () => settings++;
        Assert.Equal("Ctrl+Alt+Space", t.Nav("Nav.AddTask").ToolTip);
        t.Window.SetCaptureHint("Ctrl+Shift+K");
        Assert.Equal("Ctrl+Shift+K", t.Nav("Nav.AddTask").ToolTip);
        t.Window.SetCaptureHint("");
        Assert.Null(t.Nav("Nav.AddTask").ToolTip);
        await t.Click("Nav.AddTask");
        await t.Click("Nav.Copilot");
        await t.Click("Nav.Settings");
        Assert.Equal((1, 1, 1), (added, copilot, settings));
    });

    [Fact]
    public void Top_level_sidebar_screens_hide_Back_and_Now_subviews_keep_it() => Run(async t =>
    {
        await t.Resize(1280);
        foreach (var screen in new[] { Screen.AllTasks, Screen.Plan, Screen.Week, Screen.EndOfDay, Screen.Contacts })
        {
            await t.Window.SwitchTo(screen);
            await t.Settle();
            Assert.DoesNotContain(Descendants(t.Window).OfType<Button>(), b => b.IsVisible && b.Name == "BackButton");
            var focused = Keyboard.FocusedElement as UIElement;
            if (focused is not null) Assert.True(focused.IsVisible, $"Focus landed on hidden element on {screen}");
        }
        foreach (var screen in new[] { Screen.Triage, Screen.Copilot })
        {
            await t.Window.SwitchTo(screen);
            await t.Settle();
            Assert.Contains(Descendants(t.Window).OfType<Button>(), b => b.IsVisible && b.Name == "BackButton");
            Assert.Equal("Active", t.Nav(screen == Screen.Copilot ? "Nav.Copilot" : "Nav.Now").Tag);
        }
    });

    [Fact]
    public void Unified_white_workspace_and_gray_sidebar_with_no_top_border_line() => Run(async t =>
    {
        var task = t.AddActive("Check budget numbers");
        await t.Resize(1280);
        var sidebar = (Border)t.Window.FindName("Sidebar");
        var root = (Grid)t.Window.FindName("Root");
        var sheet = (Border)t.Window.FindName("Sheet");
        var bgBrush = (Brush)Application.Current.Resources["Brush.Bg"];
        var cardBrush = (Brush)Application.Current.Resources["Brush.Card"];

        Assert.Same(bgBrush, sidebar.Background);
        Assert.Equal(new Thickness(0, 0, 1, 0), sidebar.BorderThickness);
        Assert.Same(cardBrush, root.Background);

        foreach (var screen in new[] { Screen.Now, Screen.Copilot, Screen.Triage, Screen.Contacts, Screen.Week })
        {
            await t.Window.SwitchTo(screen);
            await t.Settle();
            Assert.Same(cardBrush, root.Background);
            Assert.Equal(Visibility.Visible, sheet.Visibility);
            Assert.Same(cardBrush, sheet.Background);
            Assert.Equal(new Thickness(0), sheet.BorderThickness);
            Assert.Equal(new CornerRadius(0), sheet.CornerRadius);
        }

        // Split All tasks keeps both panes on Brush.Card with only a 1 px vertical divider on Sheet's left edge.
        await t.Window.SwitchTo(Screen.AllTasks);
        await t.Settle();
        Assert.Same(cardBrush, root.Background);
        Assert.Equal(Visibility.Visible, sheet.Visibility);
        Assert.Equal(new Thickness(1, 0, 0, 0), sheet.BorderThickness);
        Assert.Equal(new CornerRadius(0), sheet.CornerRadius);

        // Standalone Detail opened from Now also uses the borderless Brush.Card workspace.
        await t.Window.SwitchTo(Screen.Now);
        await t.Window.ShowDetail(task.Id);
        await t.Settle();
        Assert.Equal(Screen.Detail, t.Window.Screen);
        Assert.Same(cardBrush, root.Background);
        Assert.Equal(new Thickness(0), sheet.BorderThickness);
        Assert.Equal(new CornerRadius(0), sheet.CornerRadius);
    });

    [Fact]
    public void Switching_between_Email_triage_and_Ask_Copilot_keeps_switcher_and_card_left_aligned() => Run(async t =>
    {
        t.AddTriage("Review draft");
        await t.Resize(1280);

        await t.Window.SwitchTo(Screen.Triage);
        await t.Settle();
        var triageSwitcher = (FrameworkElement)t.Window.TriageView.FindName("Switcher");
        var triageX = triageSwitcher.TransformToAncestor(t.Window).Transform(default).X;
        var triageBackX = t.Window.TriageView.BackButton.TransformToAncestor(t.Window).Transform(default).X;

        await t.Click("Triage.Tab.Copilot");
        var copilotSwitcher = (FrameworkElement)t.Window.CopilotView.FindName("Switcher");
        var copilotCardCol = (FrameworkElement)t.Window.CopilotView.FindName("CardColumn");
        var copilotX = copilotSwitcher.TransformToAncestor(t.Window).Transform(default).X;
        var copilotCardX = copilotCardCol.TransformToAncestor(t.Window).Transform(default).X;
        var copilotBackX = t.Window.CopilotView.BackButton.TransformToAncestor(t.Window).Transform(default).X;

        Assert.Equal(triageX, copilotX, 1.0);
        Assert.Equal(triageX, copilotCardX, 1.0);
        Assert.Equal(triageBackX, copilotBackX, 1.0);
        Assert.InRange(copilotCardCol.ActualWidth, 400, 562);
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
            Window.SetContacts(new ContactsPageViewModel(_core));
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

        public Button Nav(string id) => Descendants(Window).OfType<Button>().Single(b => b.IsVisible && AutomationProperties.GetAutomationId(b) == id);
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
