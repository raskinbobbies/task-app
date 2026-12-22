using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using TaskApp.Ui;
using TaskApp.Ui.Now;
using TaskApp.Ui.Onboarding;
using TaskApp.Ui.Copilot;
using TaskApp.Ui.Contacts;
using TaskApp.Ui.Plan;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Week;

namespace TaskApp.App;

public enum Screen { Now, Triage, EndOfDay, AllTasks, Week, Plan, Detail, Copilot, Contacts }

/// <summary>Now, all tasks, triage or end of day, one at a time. Closing hides it; the app keeps running in the tray.</summary>
public partial class MainWindow : Window
{
    private readonly NowViewModel _now;
    private readonly TriageViewModel _triage;
    private readonly AllTasksViewModel _allTasks;
    private PlanViewModel? _plan;
    private CopilotImportViewModel? _copilot;
    private ContactsPageViewModel? _contactsPage;
    private TaskDetailViewModel? _detail;
    private Screen _detailFrom = Screen.Now;
    private int _navigations; // counts screen switches, so a slow ShowDetail can tell the user has moved on
    private readonly WeekViewModel _week;

    public MainWindow(NowViewModel now, TriageViewModel triage, EndOfDayViewModel endOfDay, AllTasksViewModel allTasks,
        WeekViewModel week, string captureHotkey, TaskApp.Ui.Sync.StatusViewModel status)
    {
        InitializeComponent();
        Shell.ScreenPlacement.FitToWorkArea(this); // 600 DIP centred on a short laptop screen puts the title bar off the top
        (_now, _triage) = (now, triage);
        NowView.DataContext = now;
        NowView.StatusLines.DataContext = status;
        TriageView.DataContext = triage;
        TriageView.StatusLines.DataContext = status;
        _ = endOfDay; // kept for constructor compatibility; End of day is unified into Today (PlanView)
        _allTasks = allTasks;
        AllTasksView.DataContext = allTasks;
        _week = week;
        WeekView.DataContext = week;
        now.TaskChanged += () => _ = RefreshTodayAsync(); // Done, Tomorrow, Not for me...: Today's plan and Done today beside the card follow
        NowView.AllTasksRequested += () => _ = SwitchTo(Screen.AllTasks);
        NowView.AddTaskRequested += () => AddTaskRequested?.Invoke();
        NowView.CopilotRequested += () => CopilotRequested?.Invoke();
        NowView.CopilotPasteRequested += () =>
        {
            if (CopilotPasteRequested is { } requested) requested();
            else _ = OpenCopilotAndPasteAsync();
        };
        NowView.SettingsRequested += () => SettingsRequested?.Invoke();
        triage.PropertyChanged += (_, e) =>
        {
            if (Screen == Screen.Triage && e.PropertyName is nameof(TriageViewModel.IsCenteredState)
                or nameof(TriageViewModel.ShowEmptyState) or nameof(TriageViewModel.IsFinished) or nameof(TriageViewModel.IsPaused) or "" or null)
                Arrange();
        };
        SetCaptureHint(captureHotkey);
        InitSidebar();
        // Waiting tasks (F7) join the Now card only for a window someone can see: a hidden or minimised refresh never calls Now().
        now.WindowVisible = IsSeen(IsVisible, WindowState);
        IsVisibleChanged += (_, _) => now.WindowVisible = IsSeen(IsVisible, WindowState);
        StateChanged += (_, _) => now.WindowVisible = IsSeen(IsVisible, WindowState);
        Deactivated += (_, _) => _leftOn = CardShown();
        Activated += (_, _) => _ = ComeBackAsync();
        Shell.HeldKeys.IgnoreRepeats(this);
        AddWideKeys();
        allTasks.ShowTask += id => { if (_side) _ = ShowBeside(id); };
        allTasks.OnTask = () => _side && _onTask;
        AllTasksView.TakesFocus = () => !_onTask;
        DetailView.TakesFocus = () => !_side || _onTask;
        AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnFocusMoved), handledEventsToo: true);
        SetResourceReference(TextScaleProperty, "TextScale");
        FrameGrid.SizeChanged += (_, _) =>
        {
            Layout.WindowWidth = ActualWidth;
            Arrange();
        };
        Root.SizeChanged += (_, _) => Arrange();
    }

    /// <summary>Wide mode's layout sizes (always wide).</summary>
    public WideLayout Layout { get; } = new();

    private static readonly DependencyProperty TextScaleProperty = DependencyProperty.Register("TextScale", typeof(double),
        typeof(MainWindow), new PropertyMetadata(1d, (d, e) => ((MainWindow)d).Layout.TextScale = (double)e.NewValue));

    private bool _side; // All tasks is wide: the list with the selected task beside it
    private bool _onTask; // of those two, the task had focus last

    /// <summary>A task's page is on screen, by itself or beside the list.</summary>
    public bool ShowsTask => _side || Screen == Screen.Detail;

    private void OnFocusMoved(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is not System.Windows.Media.Visual focused) return;
        if (AllTasksView.IsAncestorOf(focused)) _onTask = false;
        else if (DetailView.IsAncestorOf(focused))
        {
            _onTask = true;
            if (_side) _allTasks.ShowNow(); // what they do there is for the row selected, not the one before it
        }
    }

    private Task ShowBeside(Guid? id)
    {
        if (_detail is null) return Task.CompletedTask;
        if (id is { } task) return task == _detail.OpenId ? _detail.RefreshAsync() : _detail.OpenAsync(task);
        _detail.Clear();
        return Task.CompletedTask;
    }

    /// <summary>The column's width and where things start in it, for the screen shown.</summary>
    private void Arrange()
    {
        Sidebar.Visibility = Visibility.Visible;
        SidebarColumn.Width = new GridLength(WideLayout.Sidebar);
        var workspace = Math.Max(0, FrameGrid.ActualWidth - WideLayout.Sidebar);
        if (workspace <= 0) workspace = Root.ActualWidth;

        var wideNow = Screen == Screen.Now;
        var column = Screen switch
        {
            Screen.Now => WideLayout.NowCanvas,
            Screen.Copilot => WideLayout.Triage,
            Screen.Contacts => _contactsPage?.IsMap == true ? double.PositiveInfinity : WideLayout.TaskPage,
            Screen.Detail when _detailFrom is Screen.Now or Screen.Week or Screen.Plan or Screen.EndOfDay => WideLayout.TaskPage,
            Screen.Triage => WideLayout.Triage,
            Screen.Week => WideLayout.Week,
            Screen.Plan or Screen.EndOfDay => WideLayout.Plan,
            _ => WideLayout.Narrow,
        };
        if (_side || wideNow) column = double.PositiveInfinity;
        Column.MaxWidth = column;

        // Unified Brush.Card workspace surface on Root for every screen; Sheet adds only the 1 px vertical divider in split All tasks.
        var list = WideLayout.ListSide(workspace);
        var pad = Column.Margin;
        (AllTasksView.Side, DetailView.Side) = (_side, _side);
        Sheet.Visibility = Visibility.Visible;
        Sheet.Margin = _side ? new Thickness(list, 0, 0, 0) : default;
        Sheet.BorderThickness = _side ? new Thickness(1, 0, 0, 0) : default;
        Sheet.CornerRadius = default;
        AllTasksView.HorizontalAlignment = _side ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        AllTasksView.Width = _side ? list - pad.Left - pad.Right : double.NaN;
        DetailView.Margin = _side ? new Thickness(list - pad.Left + 1, -pad.Top, -pad.Right, -pad.Bottom) : default;

        NowView.Wide = true;
        TriageView.Wide = true;
        WeekView.Wide = true;

        // Wide Now fills the workspace canvas so its ScrollViewer and centered column own their padding.
        NowView.VerticalAlignment = VerticalAlignment.Stretch;
        NowView.Margin = wideNow ? new Thickness(-pad.Left, -pad.Top, -pad.Right, -pad.Bottom) : default;
        // Contacts and Week keep a clean top inset matching Now's 16 px breathing room (4 px Pad.Window.Top + 12 px).
        ContactsView.Margin = Screen == Screen.Contacts ? new Thickness(0, 12, 0, 0) : default;
        WeekView.Margin = Screen == Screen.Week ? new Thickness(0, 12, 0, 0) : default;

        // Top-level sidebar screens hide their redundant ← Back button in wide mode (Esc still returns to Now).
        // TaskDetailView is a subview, so it keeps ← Back visible when standalone.
        AllTasksView.BackButton.Visibility = Visibility.Collapsed;
        WeekView.BackButton.Visibility = Visibility.Collapsed;
        ContactsView.BackButton.Visibility = Visibility.Collapsed;
        TriageView.BackButton.Visibility = Visibility.Collapsed;
        CopilotView.BackButton.Visibility = Visibility.Collapsed;

        // Triage with items matches Contacts and Week's 16 px top breathing room (4 px Pad.Window.Top + 12 px);
        // centered Triage states (empty, finished, paused) and Ask Copilot fill the workspace so their layouts balance vertically.
        TriageView.VerticalAlignment = VerticalAlignment.Stretch;
        TriageView.Margin = _triage.IsCenteredState ? default : new Thickness(0, 12, 0, 0);
        CopilotView.VerticalAlignment = VerticalAlignment.Stretch;
        CopilotView.Margin = default;

        // Back stays at the workspace's top left while the column under it is centred.
        var left = Math.Max(0, Math.Floor((workspace - Column.Margin.Left - Column.Margin.Right - column) / 2));
        foreach (var back in new[]
        {
            DetailView.BackButton, AllTasksView.BackButton, TriageView.BackButton,
            WeekView.BackButton, CopilotView.BackButton, ContactsView.BackButton,
        })
            back.RenderTransform = new System.Windows.Media.TranslateTransform(-left, 0);

        if (IsOnboardingOpen) OnboardingView.RequestSpotlightRefresh();
    }

    /// <summary>The window came forward: reloads the screen and keeps the focus it had (Windows restores it). Moving it to the
    /// main action would let a held Enter after Outlook keep a triage card. Only a focus that is gone goes there, or one
    /// on a card that now shows another item. Checked again after the reload, which can change either.</summary>
    private async Task ComeBackAsync()
    {
        RestoreFocus();
        await (Screen switch
        {
            Screen.Now => Task.WhenAll(_now.RefreshAsync(), LoadTodayAsync()),
            Screen.AllTasks => Task.WhenAll(_allTasks.RefreshAsync(), _side && _detail is { } beside ? beside.RefreshAsync() : Task.CompletedTask),
            Screen.Detail => _detail?.RefreshAsync(),
            Screen.Week => _week.RefreshAsync(),
            Screen.Copilot => _copilot?.LoadAsync(),
            Screen.Contacts => _contactsPage?.RefreshAsync(),
            _ => null,
        } ?? Task.CompletedTask);
        RestoreFocus();
    }

    // What the card showed when the window lost the focus; null until then.
    private (Screen Screen, object? Item)? _leftOn;

    private (Screen, object?) CardShown() => (Screen, Screen switch
    {
        Screen.Now => _now.TopId,
        Screen.Triage => _triage.Current?.Id,
        Screen.Copilot => _copilot?.Current?.Key,
        _ => null,
    });

    private void RestoreFocus()
    {
        if (!IsActive) return; // left again during the reload: the next return compares with what they left then
        var shown = CardShown();
        var changed = _leftOn is { } left && !left.Equals(shown);
        _leftOn = shown;
        if (!changed) Shell.DeferredFocus.RepairIfLost(this, () => MainAction);
        // Done or Dismiss still has focus but would act on an item they haven't read. A box they type in acts on nothing,
        // and moving focus off an open menu (opened while the reload was slow) would close it by itself.
        else Shell.DeferredFocus.InActiveWindow(this, () =>
        {
            if (Keyboard.FocusedElement is not (System.Windows.Controls.Primitives.TextBoxBase or System.Windows.Controls.ContextMenu
                    or System.Windows.Controls.MenuItem) && MainAction is { } target) Keyboard.Focus(target);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>Opens the window at the size and place it had, and saves them when the owner changes them. Call once,
    /// before the window is shown.</summary>
    public void RememberPlace(WindowPlace? saved, Action<WindowPlace> save) => Shell.ScreenPlacement.Remember(this, saved, save);

    private bool _maximised; // what a minimised window goes back to

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Controls.MaximiseFrame.Attach(this);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        if (WindowState != WindowState.Minimized) _maximised = WindowState == WindowState.Maximized;
        base.OnStateChanged(e);
    }

    public bool AllowClose { get; set; }

    /// <summary>Someone can see the window: shown, and not minimised (a minimised window is still IsVisible).</summary>
    public static bool IsSeen(bool isVisible, WindowState state) => isVisible && state != WindowState.Minimized;

    /// <summary>Plan my day's view model; set once, before the window is shown.</summary>
    public void SetPlan(PlanViewModel plan)
    {
        _plan = plan;
        NowView.SetPlan(plan);
    }

    /// <summary>From Copilot's view model; set once, before the window is shown. Its Back returns to Now.</summary>
    public void SetCopilot(CopilotImportViewModel copilot)
    {
        _copilot = copilot;
        CopilotView.DataContext = copilot;
        copilot.Closed += () => _ = SwitchTo(Screen.Now);
    }

    /// <summary>Contacts sidebar page view model; set once, before the window is shown.</summary>
    public void SetContacts(ContactsPageViewModel contacts)
    {
        _contactsPage = contacts;
        ContactsView.DataContext = contacts;
        contacts.Closed += () => _ = SwitchTo(Screen.Now);
        contacts.ContactTasksRequested += choice => _ = OpenContactTasksAsync(choice);
        contacts.PropertyChanged += (_, e) =>
        {
            if (Screen == Screen.Contacts && e.PropertyName is nameof(ContactsPageViewModel.ViewMode) or nameof(ContactsPageViewModel.IsMap) or "")
                Arrange();
        };
    }

    private async Task OpenContactTasksAsync(ContactChoice choice)
    {
        var nav = _navigations;
        await _allTasks.OpenAsync();
        if (nav != _navigations) return;
        await _allTasks.ChooseAsync(choice);
        if (nav != _navigations) return;
        await SwitchTo(Screen.AllTasks, preloaded: true);
    }

    /// <summary>Reloads From Copilot when something changed elsewhere and the page is showing.</summary>
    public Task RefreshCopilotAsync() => _copilot?.LoadAsync() ?? Task.CompletedTask;

    /// <summary>The task page's view model; set once, before the window is shown. Its Back returns to where it was opened from.</summary>
    public void SetDetail(TaskDetailViewModel detail)
    {
        _detail = detail;
        DetailView.DataContext = detail;
        detail.Closed += () => _ = CloseDetail();
        detail.StartRequested += id => _ = StartTask(id);
        detail.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == string.Empty && _goingFrom is not null)
                Shell.DeferredFocus.InActiveWindow(this, ArriveAtTask, System.Windows.Threading.DispatcherPriority.Loaded);
        };
        ConnectTask(detail);
        detail.DoneInList = id => _side && _allTasks.DoneAsync(id) is { } done ? BackToList(done) : null;
    }

    /// <summary>Opens a task's page (from Now's card/menu or an All tasks row) and remembers where Back goes.</summary>
    public async Task ShowDetail(Guid id)
    {
        if (_detail is null) return;
        if (Screen != Screen.Detail) _detailFrom = Screen;
        var nav = _navigations;
        await _detail.OpenAsync(id);
        if (nav != _navigations) return; // they went somewhere else while it loaded: don't pull them back
        if (_side) // the window got wide while it loaded
        {
            _allTasks.SelectShown(id);
            await ShowBeside(id);
        }
        else await SwitchTo(Screen.Detail, preloaded: true);
    }

    private async Task StartTask(Guid id)
    {
        try
        {
            if (await _now.StartTaskAsync(id)) await SwitchTo(Screen.Now);
        }
        catch (Exception ex) { UiLog.Error("start task", ex); }
    }

    private async Task BackToList(Task done)
    {
        await done;
        if (_side && _onTask) AllTasksView.FocusList(); // the next task stands at the right now: no second Enter lands on its Done
    }

    private async Task CloseDetail()
    {
        var from = _detailFrom;
        // All tasks and Week keep their state (preloaded); their rows may have changed, so reload them.
        await SwitchTo(from, preloaded: true);
        if (from == Screen.AllTasks) await _allTasks.RefreshAsync();
        else if (from == Screen.Week) await _week.RefreshAsync();
    }

    private OnboardingViewModel? _onboarding;

    /// <summary>True while the first-run onboarding overlay is covering the workspace.</summary>
    public bool IsOnboardingOpen => OnboardingView.Visibility == Visibility.Visible;

    /// <summary>Shows the spotlight tour and setup onboarding overlay over the window and keeps keyboard focus inside it.</summary>
    public void ShowOnboarding(OnboardingViewModel vm)
    {
        if (_onboarding is not null) _onboarding.TourScreenRequested -= OnOnboardingTourScreenRequested;
        _onboarding = vm;
        _onboarding.TourScreenRequested += OnOnboardingTourScreenRequested;
        OnboardingView.SpotlightTargetResolver = ResolveSpotlightTarget;
        OnboardingView.DataContext = vm;
        OnboardingView.Visibility = Visibility.Visible;
        Sidebar.IsEnabled = false;
        Root.IsEnabled = false;
        OnOnboardingTourScreenRequested(vm.CurrentTourScreen);
        OnboardingView.RequestSpotlightRefresh();
        FocusMainAction();
    }

    /// <summary>Dismisses the onboarding overlay and restores the normal workspace.</summary>
    public void HideOnboarding()
    {
        if (_onboarding is not null)
        {
            _onboarding.TourScreenRequested -= OnOnboardingTourScreenRequested;
            _onboarding = null;
        }
        _navigations++;
        OnboardingView.SpotlightTargetResolver = null;
        OnboardingView.Visibility = Visibility.Collapsed;
        OnboardingView.DataContext = null;
        Sidebar.IsEnabled = true;
        Root.IsEnabled = true;
    }

    private void OnOnboardingTourScreenRequested(OnboardingTourScreen screen)
    {
        if (!IsOnboardingOpen) return;
        _ = SwitchOnboardingTourScreenAsync(screen);
    }

    private async Task SwitchOnboardingTourScreenAsync(OnboardingTourScreen screen)
    {
        _navigations++;
        try
        {
            switch (screen)
            {
                case OnboardingTourScreen.Waiting:
                    await OpenAllTasksTabAsync(AllTasksTab.Waiting);
                    break;
                case OnboardingTourScreen.AllTasks:
                    await OpenAllTasksTabAsync(AllTasksTab.Tasks);
                    break;
                default:
                    if (Screen != Screen.Now) await SwitchTo(Screen.Now);
                    break;
            }
        }
        catch (Exception ex) { UiLog.Error("onboarding tour screen", ex); }
        finally
        {
            if (IsOnboardingOpen) OnboardingView.RequestSpotlightRefresh();
        }
    }

    internal SpotlightRect? ResolveSpotlightTarget(OnboardingSpotlightTarget target)
    {
        var element = target switch
        {
            OnboardingSpotlightTarget.NavTriage =>
                VisibleNavTarget(NavTriage) ?? NowView.TriageSpotlightTarget ?? VisibleNavTarget(NavNow),
            OnboardingSpotlightTarget.HeroDecisions =>
                NowView.HeroActionsSpotlightTarget ?? VisibleNavTarget(NavNow),
            OnboardingSpotlightTarget.TodayPlan =>
                NowView.PlanSpotlightTarget ?? VisibleNavTarget(NavNow),
            OnboardingSpotlightTarget.AllTasks =>
                AllTasksView.FilterSpotlightTarget ?? VisibleNavTarget(NavAllTasks),
            OnboardingSpotlightTarget.NavCopilot =>
                VisibleNavTarget(NavCopilot) ?? VisibleNavTarget(NavNow),
            OnboardingSpotlightTarget.NavContacts =>
                VisibleNavTarget(NavContacts) ?? VisibleNavTarget(NavNow),
            OnboardingSpotlightTarget.NavAddTask =>
                VisibleNavTarget(NavAddTask) ?? VisibleNavTarget(NavNow),
            _ => null,
        };
        return GetBoundsInOverlay(element);
    }

    private static FrameworkElement? VisibleNavTarget(FrameworkElement? element) =>
        element is { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 } ? element : null;

    private SpotlightRect? GetBoundsInOverlay(FrameworkElement? element)
    {
        if (VisibleNavTarget(element) is null || VisibleNavTarget(OnboardingView) is null) return null;
        var source = PresentationSource.FromVisual(element!);
        if (source is null || !ReferenceEquals(source, PresentationSource.FromVisual(OnboardingView))) return null;
        try
        {
            var transform = element!.TransformToVisual(OnboardingView);
            var topLeft = transform.Transform(new Point(0, 0));
            var bottomRight = transform.Transform(new Point(element.ActualWidth, element.ActualHeight));
            return new SpotlightRect(
                Math.Min(topLeft.X, bottomRight.X),
                Math.Min(topLeft.Y, bottomRight.Y),
                Math.Abs(bottomRight.X - topLeft.X),
                Math.Abs(bottomRight.Y - topLeft.Y));
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>From the Now screen or the wide sidebar: "Add a task", and the header menu's screens and Settings.</summary>
    public event Action? AddTaskRequested;
    public event Action? PlanRequested { add => NowView.PlanRequested += value; remove => NowView.PlanRequested -= value; }
    public event Action? WeekRequested { add => NowView.WeekRequested += value; remove => NowView.WeekRequested -= value; }
    public event Action? CopilotRequested;
    public event Action? CopilotPasteRequested;
    public event Action? SettingsRequested;
    /// <summary>The sidebar "Update available" pill: open Settings on the Updates tab.</summary>
    public event Action? UpdatesRequested;

    public Screen Screen { get; private set; }

    public void ShowAndActivate()
    {
        if (!IsVisible)
        {
            // Hidden since the laptop was undocked: its old place may be on a monitor that is gone, or the work
            // area smaller than the window now.
            Shell.ScreenPlacement.Refit(this);
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = _maximised ? WindowState.Maximized : WindowState.Normal;
            Shell.ScreenPlacement.Refit(this); // the place it was restored to may be off-screen too
        }
        Activate();
    }

    /// <summary>Flashes the taskbar button until the window comes forward. Never activates it. Does nothing while
    /// the window is hidden (there's no button; the tray balloon covers that).</summary>
    public void FlashTaskbar()
    {
        if (!IsVisible || IsActive) return;
        var info = new FlashInfo
        {
            Size = (uint)Marshal.SizeOf<FlashInfo>(), Hwnd = new WindowInteropHelper(this).Handle,
            Flags = FlashTray | FlashUntilForeground,
        };
        FlashWindowEx(ref info);
    }

    /// <summary>Updates the Windows taskbar icon overlay with the current triage count, or clears it when 0.</summary>
    public void SetTriageBadge(int count)
    {
        var overlay = Shell.TriageBadge.CreateOverlay(count);
        if (overlay is null)
        {
            if (TaskbarItemInfo is not null) TaskbarItemInfo.Overlay = null;
            return;
        }
        TaskbarItemInfo ??= new System.Windows.Shell.TaskbarItemInfo();
        TaskbarItemInfo.Overlay = overlay;
    }

    /// <summary>Shows or clears the cobalt "Update" badge on Settings and the "Update available" sidebar pill.</summary>
    public void SetUpdateAvailable(string? version)
    {
        var hasUpdate = !string.IsNullOrWhiteSpace(version);
        NavSettingsUpdateBadge.Visibility = hasUpdate ? Visibility.Visible : Visibility.Collapsed;
        NavUpdateBanner.Visibility = hasUpdate ? Visibility.Visible : Visibility.Collapsed;
        NavUpdateVersion.Text = hasUpdate ? version!.Trim() : "";
        System.Windows.Automation.AutomationProperties.SetName(NavUpdateBanner, hasUpdate ? $"Update available: {version!.Trim()}" : "Update available");
        NavSettings.ToolTip = hasUpdate ? $"Update available: {version!.Trim()}" : null;
    }

    private const uint FlashTray = 0x2, FlashUntilForeground = 0xC;

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public IntPtr Hwnd;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")] private static extern bool FlashWindowEx(ref FlashInfo info);

    /// <summary>Switches screen without showing the window; loads what the screen needs.</summary>
    /// <param name="preloaded">All tasks was already set up by the caller (a filter, history on): don't reset it.</param>
    public async Task SwitchTo(Screen screen, bool preloaded = false)
    {
        var focusWrapUp = screen == Screen.EndOfDay;
        if (focusWrapUp) screen = Screen.Plan;
        if (screen == Screen.Plan) screen = Screen.Now; // Today lives on Now, beside the card
        if (screen == Screen.AllTasks && !(preloaded && Screen == Screen.Detail && _detailFrom == Screen.AllTasks)) AllTasksView.ForgetPlace(); // opened fresh, not Back
        if (screen == Screen.AllTasks && Screen != screen) _detail?.Clear(); // never the last task while the list loads
        if (Screen == Screen.Contacts && screen != Screen.Contacts) _contactsPage?.Leave(); // stops its address book pass
        if (Screen == Screen.Triage && screen != Screen.Triage) _triage.Leave(); // stops and drops its mail previews
        Screen = screen;
        _navigations++;
        _onTask = false;
        ShowViews();
        await (screen switch
        {
            Screen.Triage => _triage.StartAsync(),
            Screen.AllTasks => preloaded ? Task.CompletedTask : _allTasks.OpenAsync(),
            Screen.Week => preloaded ? Task.CompletedTask : _week.LoadAsync(),
            Screen.Copilot => _copilot?.OpenAsync() ?? Task.CompletedTask,
            Screen.Contacts => _contactsPage?.OpenAsync() ?? Task.CompletedTask,
            Screen.Detail => Task.CompletedTask, // ShowDetail has opened it
            _ => Task.WhenAll(_now.RefreshAsync(), LoadTodayAsync(focusWrapUp)),
        });
        if (_side && _allTasks.SelectedId != _detail?.OpenId) _ = ShowBeside(_allTasks.SelectedId); // set up before it showed
        if (focusWrapUp && Screen == Screen.Now) NowView.FocusWrapUp();
        else FocusMainAction();
    }

    /// <summary>Opens Ask Copilot and immediately pastes from the clipboard (used by Now's "Paste reply" banner).</summary>
    public async Task OpenCopilotAndPasteAsync()
    {
        await SwitchTo(Screen.Copilot);
        if (_copilot is { } copilot && Screen == Screen.Copilot)
        {
            await copilot.PasteFromClipboardAsync();
            FocusMainAction();
        }
    }

    /// <summary>Wide Now shows Today's plan and Done today beside the card: made when Now comes up (the first time, after one
    /// that failed, or for the end-of-day reminder), remade otherwise, so the page is never blanked while it reloads.</summary>
    private Task LoadTodayAsync(bool wrapUp = false) =>
        _plan is not { } plan ? Task.CompletedTask
        : wrapUp || !plan.HasPlan && !plan.HasStatus ? plan.LoadAsync(wrapUp) : plan.RefreshAsync();

    /// <summary>A task changed: remakes Today beside the card, only for a window someone sees on Now (no calendar read while hidden).</summary>
    public Task RefreshTodayAsync() =>
        _plan is { } plan && Screen == Screen.Now && IsSeen(IsVisible, WindowState) ? plan.RefreshAsync() : Task.CompletedTask;

    private void ShowViews()
    {
        _side = _detail is not null && Screen == Screen.AllTasks;
        NowView.Visibility = Screen == Screen.Now ? Visibility.Visible : Visibility.Collapsed;
        TriageView.Visibility = Screen == Screen.Triage ? Visibility.Visible : Visibility.Collapsed;
        AllTasksView.Visibility = Screen == Screen.AllTasks ? Visibility.Visible : Visibility.Collapsed;
        WeekView.Visibility = Screen == Screen.Week ? Visibility.Visible : Visibility.Collapsed;
        CopilotView.Visibility = Screen == Screen.Copilot ? Visibility.Visible : Visibility.Collapsed;
        ContactsView.Visibility = Screen == Screen.Contacts ? Visibility.Visible : Visibility.Collapsed;
        DetailView.Visibility = ShowsTask ? Visibility.Visible : Visibility.Collapsed;
        UpdateSidebarActive();
        Arrange();
    }

    private void FocusMainAction()
    {
        if (MainAction is { } target) Shell.DeferredFocus.InActiveWindow(this, target);
    }

    private IInputElement? MainAction => IsOnboardingOpen ? OnboardingView.MainAction : Screen switch
    {
        Screen.Triage => TriageView.MainAction,
        Screen.AllTasks => AllTasksView.MainAction,
        Screen.Week => WeekView.MainAction,
        Screen.Copilot => CopilotView.MainAction,
        Screen.Contacts => ContactsView.MainAction,
        Screen.Detail => DetailView.MainAction,
        _ => NowView.MainAction,
    };

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (AllowClose) return;
        e.Cancel = true;
        Hide();
        // A ritual left half-way is saved as it stands; the next open starts on Now.
        if (Screen != Screen.Now) _ = SwitchTo(Screen.Now);
    }
}
