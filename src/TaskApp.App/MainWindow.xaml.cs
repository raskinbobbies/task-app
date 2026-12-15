using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using TaskApp.Ui;
using TaskApp.Ui.Now;
using TaskApp.Ui.Copilot;
using TaskApp.Ui.Plan;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Week;

namespace TaskApp.App;

public enum Screen { Now, Triage, EndOfDay, AllTasks, Week, Plan, Detail, Copilot }

/// <summary>Now, all tasks, triage or end of day, one at a time. Closing hides it; the app keeps running in the tray.</summary>
public partial class MainWindow : Window
{
    private readonly NowViewModel _now;
    private readonly TriageViewModel _triage;
    private readonly EndOfDayViewModel _endOfDay;
    private readonly AllTasksViewModel _allTasks;
    private PlanViewModel? _plan;
    private CopilotImportViewModel? _copilot;
    private TaskDetailViewModel? _detail;
    private Screen _detailFrom = Screen.Now;
    private int _navigations; // counts screen switches, so a slow ShowDetail can tell the user has moved on
    private readonly WeekViewModel _week;

    public MainWindow(NowViewModel now, TriageViewModel triage, EndOfDayViewModel endOfDay, AllTasksViewModel allTasks,
        WeekViewModel week, string captureHotkey, TaskApp.Ui.Sync.StatusViewModel status)
    {
        InitializeComponent();
        Shell.ScreenPlacement.FitToWorkArea(this); // 600 DIP centred on a short laptop screen puts the title bar off the top
        (_now, _triage, _endOfDay) = (now, triage, endOfDay);
        NowView.DataContext = now;
        NowView.StatusLines.DataContext = status;
        TriageView.DataContext = triage;
        EndOfDayView.DataContext = endOfDay;
        _allTasks = allTasks;
        AllTasksView.DataContext = allTasks;
        _week = week;
        WeekView.DataContext = week;
        NowView.AllTasksRequested += () => _ = SwitchTo(Screen.AllTasks);
        NowView.AddTaskRequested += () => AddTaskRequested?.Invoke();
        NowView.SettingsRequested += () => SettingsRequested?.Invoke();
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
        Layout.PropertyChanged += (_, _) => Cross();
        allTasks.ShowTask += id => { if (_side) _ = ShowBeside(id); };
        allTasks.OnTask = () => _side && _onTask;
        AllTasksView.TakesFocus = () => !_onTask;
        DetailView.TakesFocus = () => !_side || _onTask;
        AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnFocusMoved), handledEventsToo: true);
        SetResourceReference(TextScaleProperty, "TextScale");
        FrameGrid.SizeChanged += (_, _) =>
        {
            if (!_moving) Layout.WindowWidth = ActualWidth;
            Arrange();
        };
        Root.SizeChanged += (_, _) => Arrange();
    }

    /// <summary>Whether the window is past the wide breakpoint.</summary>
    public WideLayout Layout { get; } = new();

    private static readonly DependencyProperty TextScaleProperty = DependencyProperty.Register("TextScale", typeof(double),
        typeof(MainWindow), new PropertyMetadata(1d, (d, e) => ((MainWindow)d).Layout.TextScale = (double)e.NewValue));

    private bool _moving; // being dragged by its title bar: the layout switches when the drag ends

    private IntPtr OnMoveOrSize(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case 0x0231: _moving = true; break; // WM_ENTERSIZEMOVE
            case 0x0214: _moving = false; break; // WM_SIZING: an edge drag switches as it goes
            case 0x0232: // WM_EXITSIZEMOVE
                _moving = false;
                Layout.WindowWidth = ActualWidth;
                break;
        }
        return IntPtr.Zero;
    }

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

    /// <summary>The window crossed the breakpoint. A task opened from All tasks moves beside the list; back below it, the side the
    /// owner was on stays. Both layouts share the views, so text, focus and the Copilot panel are kept.</summary>
    private void Cross()
    {
        if (_detail is not null && Layout.IsWide && Screen == Screen.Detail && _detailFrom == Screen.AllTasks)
        {
            _allTasks.SelectShown(_detail.OpenId);
            AllTasksView.KeepPlace();
            Screen = Screen.AllTasks;
            ShowViews();
            _ = _allTasks.RefreshAsync(); // not kept up while the page covered it
        }
        else if (_detail is not null && Layout.IsWide && Screen == Screen.AllTasks)
        {
            _detail.Clear(); // what an earlier visit left on it
            if (AllTasksView.RowToSelect() is { } row) _allTasks.SelectShown(row);
            AllTasksView.KeepPlace();
            ShowViews();
            _ = ShowBeside(_allTasks.SelectedId);
        }
        else if (_side)
        {
            _allTasks.ShowNow();
            AllTasksView.KeepPlace();
            if (_detail?.OpenId is not null && (_onTask || _detail.HasComment)) (Screen, _detailFrom) = (Screen.Detail, Screen.AllTasks);
            else AllTasksView.ReturnTo(AllTasksView.FocusedRow ?? _allTasks.SelectedId, AllTasksView.ListHasFocus);
            ShowViews();
        }
        else Arrange();
        Shell.DeferredFocus.RepairIfLost(this, () => MainAction);
    }

    /// <summary>The column's width and where things start in it, for the screen shown. Changes sizes only, so crossing the
    /// breakpoint keeps the view, its focus, scroll position and text.</summary>
    private void Arrange()
    {
        var wide = Layout.IsWide;
        Sidebar.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        SidebarColumn.Width = wide ? new GridLength(WideLayout.Sidebar) : new GridLength(0);
        var workspace = wide ? Math.Max(0, FrameGrid.ActualWidth - WideLayout.Sidebar) : FrameGrid.ActualWidth;
        if (workspace <= 0) workspace = Root.ActualWidth;

        var wideNow = wide && Screen == Screen.Now;
        var column = !wide ? WideLayout.Narrow : Screen switch
        {
            Screen.Now => WideLayout.NowCanvas,
            Screen.EndOfDay or Screen.Copilot => WideLayout.Column,
            Screen.Detail when _detailFrom == Screen.Now => WideLayout.TaskPage,
            Screen.Triage => WideLayout.Triage,
            Screen.Week => WideLayout.Week,
            Screen.Plan => WideLayout.Plan,
            _ => WideLayout.Narrow,
        };
        if (_side || wideNow) column = double.PositiveInfinity;
        Column.MaxWidth = column;

        // Raised Brush.Card workspace surface: full pane for wide Now, right sheet for wide All tasks.
        var list = WideLayout.ListSide(workspace);
        var pad = Column.Margin;
        (AllTasksView.Side, DetailView.Side) = (_side, _side);
        Sheet.Visibility = _side || wideNow ? Visibility.Visible : Visibility.Collapsed;
        Sheet.Margin = _side ? new Thickness(list, 0, 0, 0) : default;
        Sheet.BorderThickness = _side ? new Thickness(1, 1, 0, 0) : default;
        Sheet.CornerRadius = _side ? new CornerRadius(12, 0, 0, 0) : default;
        AllTasksView.HorizontalAlignment = _side ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        AllTasksView.Width = _side ? list - pad.Left - pad.Right : double.NaN;
        DetailView.Margin = _side ? new Thickness(list - pad.Left + 1, 1 - pad.Top, -pad.Right, -pad.Bottom) : default;

        NowView.Wide = wide;
        TriageView.Wide = wide;
        WeekView.Wide = wide;
        PlanView.Wide = wide;

        // Wide Now fills the raised workspace canvas so its ScrollViewer and centered 680 px column own their padding.
        NowView.VerticalAlignment = VerticalAlignment.Stretch;
        NowView.Margin = wideNow ? new Thickness(-pad.Left, -pad.Top, -pad.Right, -pad.Bottom) : default;

        // Top-level sidebar screens hide their redundant ← Back button in wide mode (Esc still returns to Now).
        // TaskDetailView keeps its own BackButton visibility (always shown when opened from Now, or when CanGoBack).
        var backVisibility = wide ? Visibility.Collapsed : Visibility.Visible;
        AllTasksView.BackButton.Visibility = backVisibility;
        TriageView.BackButton.Visibility = backVisibility;
        EndOfDayView.BackButton.Visibility = backVisibility;
        PlanView.BackButton.Visibility = backVisibility;
        WeekView.BackButton.Visibility = backVisibility;
        CopilotView.BackButton.Visibility = backVisibility;

        // Triage and From Copilot start 8 % down; End of day and From Copilot end with their content.
        var top = Math.Round(ActualHeight * 0.08);
        CopilotView.VerticalAlignment = EndOfDayView.VerticalAlignment = wide ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        TriageView.Margin = CopilotView.Margin = wide ? new Thickness(0, top, 0, 0) : default;

        // Back stays at the workspace's top left while the column under it is centred.
        var left = wide ? Math.Max(0, Math.Floor((workspace - Column.Margin.Left - Column.Margin.Right - column) / 2)) : 0;
        foreach (var back in new[]
        {
            DetailView.BackButton, AllTasksView.BackButton, TriageView.BackButton, EndOfDayView.BackButton,
            PlanView.BackButton, WeekView.BackButton, CopilotView.BackButton,
        })
            back.RenderTransform = new System.Windows.Media.TranslateTransform(-left, 0);
    }

    /// <summary>The window came forward: reloads the screen and keeps the focus it had (Windows restores it). Moving it to the
    /// main action would let a held Enter after Outlook keep a triage card. Only a focus that is gone goes there, or one
    /// on a card that now shows another item. Checked again after the reload, which can change either.</summary>
    private async Task ComeBackAsync()
    {
        RestoreFocus();
        await (Screen switch
        {
            Screen.Now => _now.RefreshAsync(),
            Screen.AllTasks => Task.WhenAll(_allTasks.RefreshAsync(), _side && _detail is { } beside ? beside.RefreshAsync() : Task.CompletedTask),
            Screen.Plan => _plan?.RefreshAsync(),
            Screen.Detail => _detail?.RefreshAsync(),
            Screen.Week => _week.RefreshAsync(),
            Screen.Copilot => _copilot?.LoadAsync(),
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
        // After base, whose SourceInitialized adds ScreenPlacement's hook: the newest runs first, and that one takes WM_SIZING.
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(OnMoveOrSize);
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
        PlanView.DataContext = plan;
    }

    /// <summary>From Copilot's view model; set once, before the window is shown. Its Back returns to Now.</summary>
    public void SetCopilot(CopilotImportViewModel copilot)
    {
        _copilot = copilot;
        CopilotView.DataContext = copilot;
        copilot.Closed += () => _ = SwitchTo(Screen.Now);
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

    /// <summary>Opens a task's page (from Now's menu or an All tasks row) and remembers where Back goes.</summary>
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
        // All tasks keeps its filter and search (preloaded); its rows may have changed, so reload them.
        await SwitchTo(from, preloaded: true);
        if (from == Screen.AllTasks) await _allTasks.RefreshAsync();
    }

    /// <summary>From the Now screen or the wide sidebar: "Add a task", and the header menu's End of day and Settings.</summary>
    public event Action? AddTaskRequested;
    public event Action? EndOfDayRequested { add => NowView.EndOfDayRequested += value; remove => NowView.EndOfDayRequested -= value; }
    public event Action? PlanRequested { add => NowView.PlanRequested += value; remove => NowView.PlanRequested -= value; }
    public event Action? WeekRequested { add => NowView.WeekRequested += value; remove => NowView.WeekRequested -= value; }
    public event Action? CopilotRequested { add => NowView.CopilotRequested += value; remove => NowView.CopilotRequested -= value; }
    public event Action? SettingsRequested;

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
        if (screen == Screen.AllTasks && !(preloaded && Screen == Screen.Detail && _detailFrom == Screen.AllTasks)) AllTasksView.ForgetPlace(); // opened fresh, not Back
        if (screen == Screen.AllTasks && Screen != screen && Layout.IsWide) _detail?.Clear(); // never the last task while the list loads
        Screen = screen;
        _navigations++;
        _onTask = false;
        ShowViews();
        await (screen switch
        {
            Screen.Triage => _triage.StartAsync(),
            Screen.EndOfDay => _endOfDay.LoadAsync(),
            Screen.AllTasks => preloaded ? Task.CompletedTask : _allTasks.OpenAsync(),
            Screen.Week => _week.LoadAsync(),
            Screen.Plan => _plan?.LoadAsync() ?? Task.CompletedTask,
            Screen.Copilot => _copilot?.OpenAsync() ?? Task.CompletedTask,
            Screen.Detail => Task.CompletedTask, // ShowDetail has opened it
            _ => _now.RefreshAsync(),
        });
        if (_side && _allTasks.SelectedId != _detail?.OpenId) _ = ShowBeside(_allTasks.SelectedId); // set up before it showed
        FocusMainAction();
    }

    private void ShowViews()
    {
        _side = _detail is not null && Layout.IsWide && Screen == Screen.AllTasks;
        NowView.Visibility = Screen == Screen.Now ? Visibility.Visible : Visibility.Collapsed;
        TriageView.Visibility = Screen == Screen.Triage ? Visibility.Visible : Visibility.Collapsed;
        EndOfDayView.Visibility = Screen == Screen.EndOfDay ? Visibility.Visible : Visibility.Collapsed;
        AllTasksView.Visibility = Screen == Screen.AllTasks ? Visibility.Visible : Visibility.Collapsed;
        PlanView.Visibility = Screen == Screen.Plan ? Visibility.Visible : Visibility.Collapsed;
        WeekView.Visibility = Screen == Screen.Week ? Visibility.Visible : Visibility.Collapsed;
        CopilotView.Visibility = Screen == Screen.Copilot ? Visibility.Visible : Visibility.Collapsed;
        DetailView.Visibility = ShowsTask ? Visibility.Visible : Visibility.Collapsed;
        UpdateSidebarActive();
        Arrange();
    }

    private void FocusMainAction()
    {
        if (MainAction is { } target) Shell.DeferredFocus.InActiveWindow(this, target);
    }

    private IInputElement? MainAction => Screen switch
    {
        Screen.Triage => TriageView.MainAction,
        Screen.EndOfDay => EndOfDayView.MainAction,
        Screen.AllTasks => AllTasksView.MainAction,
        Screen.Plan => PlanView.MainAction,
        Screen.Week => WeekView.MainAction,
        Screen.Copilot => CopilotView.MainAction,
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
