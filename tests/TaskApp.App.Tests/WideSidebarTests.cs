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

        // Seven primary nav items grouped by plain 1 px dividers (act today / browse & review / reference & tools),
        // plus bottom utility stack (the hidden update pill, Add task and Settings).
        Assert.DoesNotContain(Descendants(t.Window).OfType<Button>(), b => AutomationProperties.GetAutomationId(b) is "Nav.AskedAgain" or "Nav.Plan");
        Assert.Equal(["Nav.Now", "Nav.Triage", "Nav.Waiting", "Nav.AllTasks", "Nav.Week", "Nav.Contacts", "Nav.Copilot", "Nav.UpdateBanner", "Nav.AddTask", "Nav.Settings"],
            Descendants((DependencyObject)t.Window.FindName("Sidebar")).OfType<Button>()
                .Select(AutomationProperties.GetAutomationId).Where(id => id.StartsWith("Nav.")));
        var navStack = (StackPanel)t.Nav("Nav.Now").Parent;
        Assert.Same(navStack, t.Nav("Nav.Triage").Parent);
        Assert.Same(navStack, t.Nav("Nav.Copilot").Parent);
        Assert.Equal(7, navStack.Children.OfType<Button>().Count());
        var dividers = navStack.Children.OfType<Border>().ToList();
        Assert.Equal(2, dividers.Count);
        Assert.All(dividers, d => Assert.Equal(1.0, d.Height));
        Assert.DoesNotContain(navStack.Children.OfType<TextBlock>(), _ => true);
        var utilityStack = (StackPanel)t.Nav("Nav.AddTask").Parent;
        Assert.Equal(["Nav.UpdateBanner", "Nav.AddTask", "Nav.Settings"],
            utilityStack.Children.OfType<Button>().Select(AutomationProperties.GetAutomationId));

        // Triage and Ask Copilot are independent top-level sidebar destinations.
        await t.Click("Nav.Triage");
        Assert.Equal(Screen.Triage, t.Window.Screen);
        Assert.Equal("Active", t.Nav("Nav.Triage").Tag);
        Assert.Null(t.Nav("Nav.Now").Tag);
        Assert.Null(t.Nav("Nav.Copilot").Tag);

        await t.Click("Nav.Copilot");
        Assert.Equal(Screen.Copilot, t.Window.Screen);
        Assert.Equal("Active", t.Nav("Nav.Copilot").Tag);
        Assert.Null(t.Nav("Nav.Triage").Tag);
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

        Assert.DoesNotContain(Descendants(t.Window).OfType<Border>(), b => AutomationProperties.GetAutomationId(b) == "Nav.Now.Badge");
        Assert.Equal(Visibility.Collapsed, t.Badge("Nav.Triage.Badge").Visibility);
        Assert.Equal(Visibility.Collapsed, t.Badge("Nav.Waiting.Badge").Visibility);
        Assert.Equal("Now", AutomationProperties.GetName(t.Nav("Nav.Now")));
        Assert.Equal("Triage", AutomationProperties.GetName(t.Nav("Nav.Triage")));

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

        // Resolving a triage item lowers the Triage badge live without stealing focus.
        t.Service.Keep(triage.Id);
        await t.Now.RefreshAsync();
        await t.Settle();
        Assert.Equal("1", ((TextBlock)t.Window.FindName("NavTriageCount")).Text);
        Assert.Equal("Triage, 1 item", AutomationProperties.GetName(t.Nav("Nav.Triage")));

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
    public void Update_available_shows_cobalt_badge_and_banner_and_banner_opens_Updates() => Run(async t =>
    {
        await t.Resize(1280);
        var badge = t.Badge("Nav.Settings.UpdateBadge");
        var banner = (Button)Descendants(t.Window).OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "Nav.UpdateBanner");
        Assert.Equal(Visibility.Collapsed, badge.Visibility);
        Assert.Equal(Visibility.Collapsed, banner.Visibility);

        t.Window.SetUpdateAvailable("v0.1.0-preview.26");
        await t.Settle();
        Assert.Equal(Visibility.Visible, badge.Visibility);
        Assert.Equal(Visibility.Visible, banner.Visibility);
        Assert.Same(Application.Current.Resources["Brush.AccentSoft"], badge.Background);
        Assert.Equal(new Thickness(1), badge.BorderThickness);
        Assert.Equal("v0.1.0-preview.26", ((TextBlock)t.Window.FindName("NavUpdateVersion")).Text);
        Assert.Equal("Update available: v0.1.0-preview.26", t.Nav("Nav.Settings").ToolTip);

        var (updates, settings) = (0, 0);
        t.Window.UpdatesRequested += () => updates++;
        t.Window.SettingsRequested += () => settings++;
        await t.Click("Nav.UpdateBanner");
        Assert.Equal((1, 0), (updates, settings));

        t.Window.SetUpdateAvailable(null);
        await t.Settle();
        Assert.Equal(Visibility.Collapsed, badge.Visibility);
        Assert.Equal(Visibility.Collapsed, banner.Visibility);
        Assert.Null(t.Nav("Nav.Settings").ToolTip);
    });

    [Fact]
    public void Top_level_sidebar_screens_hide_Back_and_never_focus_hidden_elements() => Run(async t =>
    {
        await t.Resize(1280);
        foreach (var screen in new[] { Screen.Triage, Screen.Copilot, Screen.AllTasks, Screen.Plan, Screen.Week, Screen.EndOfDay, Screen.Contacts })
        {
            await t.Window.SwitchTo(screen);
            await t.Settle();
            Assert.DoesNotContain(Descendants(t.Window).OfType<Button>(), b => b.IsVisible && b.Name == "BackButton");
            var focused = Keyboard.FocusedElement as UIElement;
            if (focused is not null) Assert.True(focused.IsVisible, $"Focus landed on hidden element on {screen}");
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
    public void Triage_empty_state_and_Ask_Copilot_ready_state_are_centered_with_aligned_widths() => Run(async t =>
    {
        t.AddActive("Review quarterly forecast");
        await t.Resize(1280);

        var root = (Grid)t.Window.FindName("Root");
        var rootLeft = root.TransformToAncestor(t.Window).Transform(default).X;
        var rootCenterX = rootLeft + root.ActualWidth / 2.0;

        await t.Click("Nav.Triage");
        Assert.Equal(Screen.Triage, t.Window.Screen);
        var emptyActions = (FrameworkElement)t.Window.TriageView.FindName("EmptyActions");
        var emptyStatus = (FrameworkElement)t.Window.TriageView.FindName("EmptyStatusBox");
        Assert.Equal(Visibility.Visible, ((FrameworkElement)t.Window.TriageView.FindName("EmptyState")).Visibility);
        Assert.Equal(440, emptyActions.ActualWidth, 0.5);
        Assert.Equal(440, emptyStatus.ActualWidth, 0.5);
        var actionsX = emptyActions.TransformToAncestor(t.Window).Transform(default).X;
        var statusX = emptyStatus.TransformToAncestor(t.Window).Transform(default).X;
        Assert.Equal(actionsX, statusX, 0.5);
        Assert.Equal(rootCenterX, actionsX + emptyActions.ActualWidth / 2.0, 2.0);

        await t.Click("Nav.Copilot");
        Assert.Equal(Screen.Copilot, t.Window.Screen);
        var importCard = (FrameworkElement)t.Window.CopilotView.FindName("ImportCard");
        var stepStrip = (FrameworkElement)t.Window.CopilotView.FindName("StepStrip");
        Assert.Equal(540, importCard.ActualWidth, 0.5);
        Assert.Equal(540, stepStrip.ActualWidth, 0.5);
        var cardX = importCard.TransformToAncestor(t.Window).Transform(default).X;
        var stripX = stepStrip.TransformToAncestor(t.Window).Transform(default).X;
        Assert.Equal(cardX, stripX, 0.5);
        Assert.Equal(rootCenterX, cardX + importCard.ActualWidth / 2.0, 2.0);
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
