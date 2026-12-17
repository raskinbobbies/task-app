using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Threading;
using TaskApp.App.Controls;
using TaskApp.Ui;
using TaskApp.Ui.Now;
using TaskApp.Ui.Plan;
using TaskApp.Ui.Sync;

namespace TaskApp.App.Now;

/// <summary>The Now card. Logic lives in <see cref="NowViewModel"/>; this holds keys, the More menu and the timer.</summary>
public partial class NowView : UserControl
{
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };

    // The open More menu or day picker, so Esc closes it before it hides the window.
    private ContextMenu? _menu;
    private Popup? _picker;

    // The More menu and Done split-button menu and the task they were opened for: they act on whatever the card shows when clicked.
    private ContextMenu? _moreMenu;
    private Guid? _moreFor;
    private ContextMenu? _doneMenu;
    private Guid? _doneFor;

    /// <summary>How long a card the owner hasn't seen is on screen (window active) before its keys act.</summary>
    internal static readonly TimeSpan DefaultSettleTime = TimeSpan.FromMilliseconds(600);

    /// <summary><see cref="DefaultSettleTime"/>; tests on a busy PC make it longer.</summary>
    internal static TimeSpan SettleTime { get; set; } = DefaultSettleTime;

    // A card swapped in (or a task arrived on the empty card) by a refresh nobody asked for, and since when it has been on
    // screen in the active window (null: not yet).
    private bool _unseen;
    private long? _onScreenSince;
    private Window? _window;
    // Now just came on screen (opened, or the window shown): the refresh that comes with it shows a card, it swaps nothing.
    private bool _freshShow;
    // Ends the wait for an unseen card, so Start becomes the default button again without a key press to notice it.
    private readonly DispatcherTimer _settle = new();

    public NowView()
    {
        InitializeComponent();
        _tick.Tick += (_, _) => Vm?.Tick();
        PreviewKeyDown += OnKey;
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is NowViewModel old) { old.PropertyChanged -= OnVmChanged; old.CardSwapped -= OnCardSwapped; old.CopilotRequested -= OnCopilotRequested; }
            if (e.NewValue is NowViewModel vm) { vm.PropertyChanged += OnVmChanged; vm.CardSwapped += OnCardSwapped; vm.CopilotRequested += OnCopilotRequested; }
        };
        DataContextChanged += (_, _) => { UpdateDefault(); UpdateContextPreview(); };
        // The timer can fire a few ms before the tick count says the time is up: it then keeps running.
        _settle.Tick += (_, _) => { if (Settled()) _settle.Stop(); UpdateDefault(); };
        IsVisibleChanged += (_, e) =>
        {
            _freshShow = e.NewValue is true;
            // Shown again (opened, or the window back from the tray): the owner sees whatever card it shows.
            if (_freshShow) { _unseen = false; _onScreenSince = null; _settle.Stop(); UpdateDefault(); }
        };
        // Disabling a focused Refresh button (running, or reading paused) drops focus to the window; repair it to the card after WPF clears it.
        RefreshButton.IsEnabledChanged += (_, e) =>
        {
            if (e.NewValue is false) Dispatcher.BeginInvoke(RepairFocus, DispatcherPriority.Background);
        };
        Loaded += (_, _) =>
        {
            if (Window.GetWindow(this) is not { } window || window == _window) return;
            if (_window is { } old) { old.Activated -= OnWindowActivated; old.Deactivated -= OnWindowDeactivated; }
            _window = window;
            window.Activated += OnWindowActivated;
            window.Deactivated += OnWindowDeactivated;
        };
    }

    private NowViewModel? Vm => DataContext as NowViewModel;

    private bool _wide;

    /// <summary>The wide layout (docs/ui/WIDE-MODE.md): one raised workspace canvas with a centered column of two sides
    /// under a top bar ("Now", Quick wins, Refresh, menu): the borderless hero task block (55 %) with Done today and the
    /// wrap-up under it, and Today's plan (45 %). The same elements either way, so focus on the card's buttons stays
    /// (MainWindow repairs focus after crossing).</summary>
    public bool Wide
    {
        get => _wide;
        set
        {
            if (_wide == value) return;
            _wide = value;
            var focused = Keyboard.FocusedElement as IInputElement;
            var keepFocus = focused is DependencyObject d && HeaderBar.IsAncestorOf(d);

            // Header bar: docked top in narrow mode; inside the centered canvas column in wide mode.
            Move(HeaderBar, value ? WideHeaderHost : NarrowHeaderHost);
            NarrowHeaderHost.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            WideHeaderHost.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            HeaderBar.Margin = value ? new Thickness(0, 0, 0, 12) : new Thickness(0, 0, 0, 8);
            FooterBar.Visibility = value ? Visibility.Collapsed : Visibility.Visible;

            StoreBanner.MaxWidth = value ? WideLayout.NowCanvas : double.PositiveInfinity;
            StoreBanner.Margin = value ? new Thickness(32, 16, 32, 0) : new Thickness(0, 0, 0, 12);
            PageScroll.Margin = value ? default : new Thickness(-24, 0, -24, 0);
            ContentColumn.MaxWidth = value ? WideLayout.NowCanvas : double.PositiveInfinity;
            ContentColumn.Margin = value ? new Thickness(32, 16, 32, 28) : new Thickness(24, 0, 24, 12);

            // In wide mode the workspace pane is already Brush.Card, so hero/empty/error blocks drop their outer card chrome.
            var shadow = value ? Visibility.Collapsed : Visibility.Visible;
            CardShadow.Visibility = LoadErrorShadow.Visibility = EmptyShadow.Visibility = shadow;
            foreach (var surface in new[] { Card, LoadErrorCard, EmptyCard })
            {
                if (value)
                {
                    surface.Background = System.Windows.Media.Brushes.Transparent;
                    surface.BorderThickness = default;
                    surface.Padding = default;
                }
                else
                {
                    surface.ClearValue(Border.BackgroundProperty);
                    surface.ClearValue(Border.BorderThicknessProperty);
                    surface.ClearValue(Border.PaddingProperty);
                }
            }
            Summary.Style = (Style)FindResource(value ? "Text.Hero" : "Text.Title");
            ThenHost.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            (LeftColumn.Width, GapColumn.Width, RightColumn.Width) = value
                ? (new GridLength(1.15, GridUnitType.Star), new GridLength(32), new GridLength(0.85, GridUnitType.Star))
                : (new GridLength(1, GridUnitType.Star), new GridLength(0), new GridLength(0));
            ShowPlan();
            UpdateContextPreview();
            if (keepFocus && focused is not null) Keyboard.Focus(focused);
        }
    }

    private static void Move(UIElement element, Panel target, int? index = null)
    {
        if (System.Windows.Media.VisualTreeHelper.GetParent(element) is Panel old)
        {
            if (ReferenceEquals(old, target)) return;
            old.Children.Remove(element);
        }
        if (index is { } at) target.Children.Insert(at, element);
        else target.Children.Add(element);
    }

    /// <summary>Quiet 1–2 line context preview under the hero metadata (wide mode only).</summary>
    private void UpdateContextPreview() =>
        ContextPreviewText.Visibility = _wide && Vm?.HasContextPreview == true ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Today's plan and Done today share one <see cref="PlanViewModel"/> (the two sides of one view model).</summary>
    public void SetPlan(PlanViewModel plan)
    {
        TodayPlan.DataContext = DoneToday.DataContext = plan;
        ShowPlan();
    }

    /// <summary>Wide, with a plan to show (a window without one has no Today beside the card).</summary>
    private void ShowPlan() =>
        DoneToday.Visibility = TodayPlan.Visibility = _wide && TodayPlan.DataContext is not null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Whether focus is in Today's plan or the wrap-up: the card's keys don't act there (the owner is looking at
    /// other tasks), and U, C and Esc belong to those views.</summary>
    internal bool PlanHasFocus => TodayPlan.IsKeyboardFocusWithin || DoneToday.IsKeyboardFocusWithin;

    /// <summary>The end-of-day reminder: focus goes to Carry over (or the wrap-up's heading).</summary>
    public void FocusWrapUp() => DoneToday.FocusMainAction();

    /// <summary>Live spotlight targets for the onboarding tour (null when collapsed or unmeasured).</summary>
    internal FrameworkElement? TriageSpotlightTarget => VisibleTarget(TriageBanner);
    internal FrameworkElement? HeroActionsSpotlightTarget =>
        VisibleTarget(HeroOwedActions) ?? VisibleTarget(HeroWaitingActions) ?? VisibleTarget(Card) ?? VisibleTarget(EmptyCard);
    internal FrameworkElement? RefreshSpotlightTarget => VisibleTarget(RefreshButton);
    internal FrameworkElement? PlanSpotlightTarget => VisibleTarget(TodayPlan);

    private static FrameworkElement? VisibleTarget(FrameworkElement? element) =>
        element is { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 } ? element : null;

    /// <summary>"Add a task" (the empty card, the header menu, the A key): the app opens quick capture.</summary>
    public event Action? AddTaskRequested;
    /// <summary>Header menu: Today, This week, From Copilot, and Settings.</summary>
    public event Action? PlanRequested;
    public event Action? WeekRequested;
    public event Action? CopilotRequested;
    public event Action? SettingsRequested;
    /// <summary>"All tasks" by "Then" (or L): the full list.</summary>
    public event Action? AllTasksRequested;

    private string _captureHotkey = "";

    /// <summary>The footer hint, e.g. "Ctrl+Alt+Space to capture".</summary>
    /// <summary>"" (quick capture off) clears the hint.</summary>
    public void SetCaptureHint(string hotkey)
    {
        _captureHotkey = hotkey;
        CaptureHint.Text = hotkey.Length == 0 ? "" : $"{hotkey} to capture";
    }

    /// <summary>Puts keyboard focus on the main action of whatever the card shows.</summary>
    public void FocusMainAction()
    {
        if (MainAction is { } target) Shell.DeferredFocus.InActiveWindow(this, target);
    }

    /// <summary>The main action of whatever the card shows; the card's heading while the card is one the owner hasn't
    /// had time to see, so Enter on coming back starts nothing and Narrator reads the new task.</summary>
    public IInputElement? MainAction => Vm is not { } vm ? null
        : vm.ShowCard && !Settled() ? Summary
        : vm.ShowLoadError ? RetryButton : vm.IsRunning ? RunningDone : vm.IsEnded ? KeepGoing
            : vm.ShowCard ? (vm.ReplyPanel is { IsOpen: true } ? ReplyCopy : vm.IsWaiting ? (vm.CanChase ? ChaseButton : StillWaitingButton) : StartButton) : vm.CanSortTriage ? SortButton : vm.IsEmpty ? AddTaskButton : TriageButton;

    /// <summary>A refresh is about to put a task the owner hasn't seen on the card (or on the empty card): focus leaves the
    /// card's buttons for its heading, so Enter or Space can't start or finish it and Narrator reads the new task. More and
    /// its day picker count as the card: they close with it. Its keys wait for <see cref="SettleTime"/> on screen
    /// (<see cref="Settled"/>). Coming back to the window goes to the main action, which is the heading until then. A Now
    /// that isn't shown, or the refresh that comes with showing it, swaps nothing: the owner sees that card as Now opens,
    /// as when the window opens.</summary>
    private void OnCardSwapped()
    {
        if (!IsVisible || _freshShow) return;
        var active = Window.GetWindow(this)?.IsActive == true;
        _unseen = true;
        _onScreenSince = null;
        _settle.Stop();
        if (active) StartSettling();
        UpdateDefault();
        var onCard = Card.IsKeyboardFocusWithin || _moreMenu is { IsOpen: true, IsKeyboardFocusWithin: true }
            || _doneMenu is { IsOpen: true, IsKeyboardFocusWithin: true }
            || _picker is { IsOpen: true, Child.IsKeyboardFocusWithin: true };
        // The heading stays while the card shows; if the card goes, RepairFocus moves on to the new main action. Focus on
        // the empty card's buttons is lost when they hide and is repaired to the heading the same way.
        // Focus already on the heading raises no focus event: say the new task, once the title shows it.
        // Not through Announce: a swap is read every time, and must not make it forget the Undo line it last read.
        if (onCard && active && Summary.IsKeyboardFocused) LiveRegion.Post(Summary);
        else if (onCard && active) Keyboard.Focus(Summary);
    }

    private void StartSettling()
    {
        _onScreenSince = Environment.TickCount64;
        _settle.Interval = SettleTime;
        _settle.Start();
    }

    /// <summary>Start is the default button (Enter from anywhere in the window) only while the view model says so and the
    /// card is not one the owner hasn't had time to see: Enter in the status lines' list must not start it either.</summary>
    private void UpdateDefault() => StartButton.IsDefault = Vm?.StartIsDefault == true && Settled();

    /// <summary>Whether a card the owner hasn't seen still holds its keys (tests wait for it).</summary>
    internal bool CardSettled => Settled();

    /// <summary>Whether the card's keys act: always, unless a card the owner hasn't seen has been on screen in the active
    /// window for less than <see cref="SettleTime"/>.</summary>
    private bool Settled()
    {
        if (!_unseen) return true;
        if (_onScreenSince is not { } since || Environment.TickCount64 - since < SettleTime.TotalMilliseconds) return false;
        _unseen = false;
        return true;
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (_unseen && _onScreenSince is null) StartSettling();
    }

    /// <summary>Left before it settled: the time on screen starts again on coming back.</summary>
    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (Settled()) return;
        _onScreenSince = null;
        _settle.Stop();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        var vm = Vm!;
        if (e.PropertyName is nameof(NowViewModel.StartIsDefault) or "") UpdateDefault();
        if (e.PropertyName is nameof(NowViewModel.HasContextPreview) or nameof(NowViewModel.ContextPreview) or "") UpdateContextPreview();
        if (e.PropertyName is nameof(NowViewModel.Focus) or nameof(NowViewModel.HasUndo) or "")
        {
            if (vm.IsRunning || vm.HasUndo) _tick.Start(); else _tick.Stop();
        }
        // LiveSetting alone never announces: tell screen readers when the error or the Undo line changes. A full
        // refresh ("") can be what shows Undo, so it counts too; Announce skips text it already said. The key comes
        // from the view model because the bound TextBlock may not have updated yet.
        if (e.PropertyName is nameof(NowViewModel.Status) or nameof(NowViewModel.HasUndo)
            or nameof(NowViewModel.UndoLabel) or "")
        {
            if (!vm.HasStatus && !vm.HasUndo) _lastAnnounced = null;
            if (vm.HasStatus) Announce(StatusText, vm.Status!);
            else if (vm.HasUndo) Announce(UndoText, vm.UndoLabel);
        }
        if (e.PropertyName == nameof(NowViewModel.Focus)) FocusMainAction();
        // A refresh can hide what had focus (the card became the empty state or "Try again"): move it to the new main
        // action, but only inside the active window, so nothing ever takes focus by itself.
        else if (e.PropertyName == "")
        {
            if (vm.TopId != _moreFor || !vm.ShowCard || vm.IsRunning || vm.IsWaiting) CloseMore();
            if (vm.TopId != _doneFor || !vm.ShowCard || vm.IsWaiting) CloseDoneMenu();
            RepairFocus();
            _freshShow = false;
        }
    }

    private void CloseDoneMenu()
    {
        if (_doneMenu is { IsOpen: true } menu) menu.IsOpen = false;
    }

    /// <summary>The card changed or went away under the More menu or its day picker: a choice made now would act on a task
    /// the owner doesn't see. The header menu's items don't depend on the card, so it stays.</summary>
    private void CloseMore()
    {
        if (_moreMenu is { IsOpen: true } menu) menu.IsOpen = false;
        if (_picker is not { IsOpen: true } picker) return;
        // A menu gives focus back as it closes; a popup drops it on the window, where the letter keys don't reach this view.
        if (picker.Child.IsKeyboardFocusWithin) FocusMainAction();
        picker.IsOpen = false;
    }

    /// <summary>Moves focus to the main action once layout has run, if what had it is gone. Focus on the window itself (the card
    /// came after the window was shown, as a waiting one does) is no focus at all: letter keys only reach this view from inside it.</summary>
    private void RepairFocus() => Shell.DeferredFocus.RepairIfLost(this, () => MainAction);

    /// <summary>Focus goes back to Start, so Enter on coming back from Outlook starts the timer instead of opening the mail again.</summary>
    private void OnOpenInOutlookClick(object sender, RoutedEventArgs e) => FocusMainAction();

    /// <summary>The button is disabled while the mail opens, which takes focus off it (and out of the card, so the letter keys
    /// stop): once it is enabled again, focus goes back to the card's main action.</summary>
    private void OnChaseClick(object sender, RoutedEventArgs e)
    {
        void Back(object? s, DependencyPropertyChangedEventArgs args)
        {
            if (args.NewValue is not true) return;
            ChaseButton.IsEnabledChanged -= Back;
            // Leave a text box alone: the owner may have started typing while the mail opened.
            if (Keyboard.FocusedElement is not TextBoxBase) FocusMainAction();
        }
        ChaseButton.IsEnabledChanged += Back;
        // The command starts after this Click handler and disables the button right away. Once that has run, a button
        // still enabled never disables (or is not a command click): drop the handler, so none is left behind.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (ChaseButton.IsEnabled) ChaseButton.IsEnabledChanged -= Back;
        });
    }

    /// <summary>The panel just opened: the note box takes focus, so typing and Esc work at once, and the page scrolls until
    /// "Copy for Copilot" is in view (audit F10). When it closes (Close, Esc) with
    /// focus inside it, focus goes back to the card's main action, so the letter keys work again (audit F12).</summary>
    private void OnReplyPanelVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true) RepairFocus();
        // Only in the active window: focusing in another one would activate it (quick capture would lose focus and hide).
        else Shell.DeferredFocus.InActiveWindow(this, () =>
        {
            if (!ReplyPanelRoot.IsVisible) return;
            ReplyNote.Focus();
            // After the note's own scroll into view, so this one wins; 8 px more for the focus ring.
            ReplyCopy.BringIntoView(new Rect(0, 0, ReplyCopy.ActualWidth, ReplyCopy.ActualHeight + 8));
        });
    }

    private void OnDoneForNowVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true) RepairFocus();
        else Shell.DeferredFocus.InActiveWindow(this, DoneForNowStrip.FocusNote);
    }

    private void OnNoteToggle(object sender, RoutedEventArgs e)
    {
        if (DataContext is NowViewModel vm) vm.NoteShown = !vm.NoteShown;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        // A card the owner hasn't seen yet: Enter or Space from the card would start or finish it, with or without
        // Shift or Ctrl. Start isn't the default button meanwhile (UpdateDefault); this covers the card's own buttons.
        if (e.Key is Key.Enter or Key.Space && Card.IsKeyboardFocusWithin && !Settled()
            && Keyboard.FocusedElement is not (TextBoxBase or PasswordBox))
        {
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        // F5: Refresh, from anywhere in Now. Focus stays where it is.
        if (e.Key == Key.F5)
        {
            if (RefreshButton.Command is { } check && check.CanExecute(null)) check.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (_menu?.IsOpen == true) _menu.IsOpen = false;
            else if (_picker?.IsOpen == true) _picker.IsOpen = false;
            else if (vm.DoneForNow.IsOpen) vm.DoneForNow.Close();
            else if (vm.ReplyPanel is { IsOpen: true } panel && ReplyPanelRoot.IsKeyboardFocusWithin) panel.Close();
            else if (PlanHasFocus && (TodayPlan.CloseOpenBoxes() || DoneToday.CloseOpenBoxes())) { }
            else Window.GetWindow(this)?.Close(); // hides; the app stays in the tray
            e.Handled = true;
            return;
        }
        if (e.Key is < Key.A or > Key.Z) return;
        // Suppress card-level single-letter shortcuts while the Reply panel or Done for now strip is open or focused.
        if (ReplyPanelRoot.IsKeyboardFocusWithin || DoneForNowStrip.IsKeyboardFocusWithin
            || vm.ReplyPanel?.IsOpen == true || vm.DoneForNow.IsOpen) return;
        // A = "Add a task" while the empty card shows it (not while typing, e.g. in a status line's box).
        if (e.Key == Key.A && vm.IsEmpty && Window.GetWindow(this)?.IsActive == true
            && Keyboard.FocusedElement is not (TextBoxBase or PasswordBox))
        {
            AddTaskRequested?.Invoke();
            e.Handled = true;
            return;
        }
        var key = vm.MapKey((char)('A' + (e.Key - Key.A)), Window.GetWindow(this)?.IsActive == true,
            Keyboard.FocusedElement is TextBoxBase or PasswordBox);
        // Keys that act on the card wait until the owner has had a moment to see it; the key is used up, not passed on.
        // Nor while Today's plan or the wrap-up has focus: they act on the card, and the owner is looking at another task.
        // There U (undo the carry-over) and C (carry over) are the plan's own, so they pass on to it.
        if (PlanHasFocus && key is NowKey.Undo or NowKey.Chase) return;
        if (key is NowKey.Start or NowKey.Done or NowKey.More or NowKey.NotForMe or NowKey.Chase or NowKey.StillWaiting
            && (!Settled() || PlanHasFocus))
        {
            e.Handled = true;
            return;
        }
        switch (key)
        {
            case NowKey.Start: (vm.IsEnded ? vm.KeepGoingCommand : vm.StartFocusCommand).Execute(null); break;
            case NowKey.Done: vm.DoneCommand.Execute(null); break;
            case NowKey.More: OpenMoreMenu(e.OriginalSource as FrameworkElement ?? this, fromKeyboard: true); break;
            case NowKey.NotForMe: (vm.IsWaiting ? vm.DropCommand : vm.DismissCommand).Execute(null); break;
            case NowKey.Chase: vm.ChaseCommand.Execute(null); break;
            case NowKey.StillWaiting: vm.StillWaitingCommand.Execute(null); break;
            case NowKey.QuickWins: vm.EnergyLow = !vm.EnergyLow; break;
            case NowKey.Triage: vm.OpenTriageCommand.Execute(null); break;
            case NowKey.Undo: vm.UndoCommand.Execute(null); break;
            case NowKey.Retry: vm.RetryCommand.Execute(null); break;
            case NowKey.Note: vm.NoteShown = !vm.NoteShown; break;
            case NowKey.AllTasks: AllTasksRequested?.Invoke(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void OnAddTaskClick(object sender, RoutedEventArgs e) => AddTaskRequested?.Invoke();

    private void OnAllTasksClick(object sender, RoutedEventArgs e) => AllTasksRequested?.Invoke();

    private void OnCopilotRequested() => CopilotRequested?.Invoke();

    /// <summary>The header menu: Add a task, Today, From Copilot, This week, All tasks, Pause reading mail, Settings.</summary>
    private void OnMenuClick(object sender, RoutedEventArgs e)
    {
        var fromKeyboard = Keyboard.IsKeyDown(Key.Enter) || Keyboard.IsKeyDown(Key.Space);
        // Under the button with right edges aligned: the button is at the window's right edge, and a menu placed
        // by its left edge would hang outside the window. The popup is the card plus 8 px of shadow room each side.
        var menu = new ContextMenu
        {
            PlacementTarget = MenuButton, Placement = PlacementMode.Custom,
            CustomPopupPlacementCallback = (popup, target, _) =>
                [new CustomPopupPlacement(new Point(target.Width - popup.Width + 8, target.Height + 2), PopupPrimaryAxis.Vertical)],
        };
        void Add(string id, string header, Action? run, string gesture = "")
        {
            var item = new MenuItem { Header = header, InputGestureText = gesture };
            AutomationProperties.SetAutomationId(item, "HeaderMenu." + id);
            item.Click += (_, _) => run?.Invoke();
            menu.Items.Add(item);
        }
        if (!_wide)
        {
            Add("AddTask", "Add a task", AddTaskRequested, _captureHotkey);
            Add("Plan", "Today", PlanRequested);
            Add("Copilot", (DataContext as NowViewModel)?.CopilotMenuText ?? "Ask Copilot…", CopilotRequested);
            Add("Week", "This week", WeekRequested);
            // All tasks is more than "Waiting on" (every open task, history search, the contact filter) and "Then" reaches it only
            // with an owed task behind the card, so with waiting tasks alone (none due, or one on the card) the menu is the way in.
            Add("AllTasks", "All tasks", AllTasksRequested);
            menu.Items.Add(new Separator());
        }
        // Pause reading mail is always here, not only while Task is reading: pausing before the next burst is the use.
        if ((StatusLines.DataContext as StatusViewModel)?.Reading is { } reading)
        {
            if (reading.IsPaused)
                Add("ResumeReading", reading.ResumeMenuText, reading.Resume);
            else
            {
                var heading = new Separator { Tag = "Pause reading mail", Style = (Style)FindResource("Menu.Heading") };
                AutomationProperties.SetName(heading, "Pause reading mail");
                menu.Items.Add(heading);
                foreach (var choice in reading.PauseChoices)
                    Add(choice.AutomationId.Replace("Status.", ""), choice.Text, () => choice.Command.Execute(null));
            }
            if (!_wide) menu.Items.Add(new Separator());
        }
        if (!_wide) Add("Settings", "Settings", SettingsRequested);
        if (menu.Items.Count == 0) return;
        if (_menu is { IsOpen: true } prev) prev.IsOpen = false;
        if (fromKeyboard) menu.Opened += (_, _) => menu.Items.OfType<MenuItem>().FirstOrDefault()?.Focus();
        menu.Closed += (_, _) => { if (ReferenceEquals(_menu, menu)) _menu = null; };
        Shell.HeldKeys.IgnoreRepeats(menu); // the Enter that opened it, still held, must not choose the first item
        _menu = menu;
        menu.IsOpen = true;
    }

    private void OnDoneMoreClick(object sender, RoutedEventArgs e) =>
        OpenDoneMenu((FrameworkElement)sender, "Now.DoneForNow", "Now.Tomorrow");

    private void OnRunningDoneMoreClick(object sender, RoutedEventArgs e) =>
        OpenDoneMenu((FrameworkElement)sender, "Now.RunningDoneForNow", null);

    private void OnEndedDoneMoreClick(object sender, RoutedEventArgs e) =>
        OpenDoneMenu((FrameworkElement)sender, "Now.EndedDoneForNow", "Now.EndedTomorrow");

    private void OpenDoneMenu(FrameworkElement anchor, string doneForNowId, string? tomorrowId)
    {
        if (Vm is not { } vm) return;
        var fromKeyboard = Keyboard.IsKeyDown(Key.Enter) || Keyboard.IsKeyDown(Key.Space);
        var target = System.Windows.Media.VisualTreeHelper.GetParent(anchor) as FrameworkElement ?? anchor;
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom };
        var pause = new MenuItem { Header = "Pause & pick up later…", Command = vm.DoneForNow.ToggleCommand };
        AutomationProperties.SetAutomationId(pause, doneForNowId);
        menu.Items.Add(pause);
        if (tomorrowId is not null)
        {
            var tomorrow = new MenuItem { Header = "Tomorrow", Command = vm.SnoozeTomorrowCommand };
            AutomationProperties.SetAutomationId(tomorrow, tomorrowId);
            menu.Items.Add(tomorrow);
        }
        if (_menu is { IsOpen: true } prev) prev.IsOpen = false;
        if (fromKeyboard) menu.Opened += (_, _) => (menu.Items[0] as MenuItem)?.Focus();
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_menu, menu)) _menu = null;
            if (ReferenceEquals(_doneMenu, menu)) { _doneMenu = null; _doneFor = null; }
        };
        Shell.HeldKeys.IgnoreRepeats(menu);
        _menu = _doneMenu = menu;
        _doneFor = vm.TopId;
        menu.IsOpen = true;
    }

    private void OnMoreClick(object sender, RoutedEventArgs e) =>
        OpenMoreMenu((FrameworkElement)sender, fromKeyboard: Keyboard.IsKeyDown(Key.Enter) || Keyboard.IsKeyDown(Key.Space));

    /// <summary>The More menu: the snooze choices, "Pick a day…", the effort, "Set status", then "Add update…" and "Draft a reply…". From the keyboard the first item
    /// takes focus, so arrows, Enter and Esc work straight away.</summary>
    private void OpenMoreMenu(FrameworkElement anchor, bool fromKeyboard)
    {
        if (Vm is not { } vm) return;
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        foreach (var choice in vm.SnoozeChoices())
        {
            var item = new MenuItem { Header = choice.Label };
            item.Click += (_, _) => vm.SnoozeCommand.Execute(choice);
            menu.Items.Add(item);
        }
        var pick = new MenuItem { Header = "Pick a day…" };
        pick.Click += (_, _) => _picker = OpenDayPicker(anchor, vm);
        menu.Items.Add(pick);
        menu.Items.Add(new Separator());
        var heading = new Separator { Tag = "Effort", Style = (Style)FindResource("Menu.Heading") };
        AutomationProperties.SetName(heading, "Effort");
        menu.Items.Add(heading);
        foreach (var effort in vm.EffortChoices())
        {
            // Checkable so screen readers hear which one is set; the menu is rebuilt on every open.
            var item = new MenuItem { Header = effort.Label, IsCheckable = true, IsChecked = effort.IsCurrent };
            AutomationProperties.SetAutomationId(item, "MoreMenu.Effort." + effort.Label);
            AutomationProperties.SetName(item, effort.Label + " effort");
            item.Click += (_, _) => vm.SetEffortCommand.Execute(effort);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var statusHeading = new Separator { Tag = "Set status", Style = (Style)FindResource("Menu.Heading") };
        AutomationProperties.SetName(statusHeading, "Set status");
        menu.Items.Add(statusHeading);
        foreach (var status in vm.StatusChoices())
        {
            // Checkable like Effort; choosing "No status" clears it.
            var item = new MenuItem { Header = status.Label, IsCheckable = true, IsChecked = status.IsCurrent };
            AutomationProperties.SetAutomationId(item, "MoreMenu." + status.AutomationId);
            AutomationProperties.SetName(item, status.Label + " status");
            item.Click += (_, _) => vm.SetStatusCommand.Execute(status);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator()); // neither of the two below is a status
        var update = new MenuItem { Header = "Add update…", Command = vm.OpenDetailCommand };
        AutomationProperties.SetAutomationId(update, "MoreMenu.AddUpdate");
        menu.Items.Add(update);
        if (vm.CanDraftReply) // mail tasks in English only; the panel fills a prompt to copy into Copilot
        {
            var reply = new MenuItem { Header = "Draft a reply…", Command = vm.OpenReplyPanelCommand };
            AutomationProperties.SetAutomationId(reply, "MoreMenu.DraftReply");
            menu.Items.Add(reply);
        }
        if (_menu is { IsOpen: true } prev) prev.IsOpen = false;
        if (fromKeyboard) menu.Opened += (_, _) => (menu.Items[0] as MenuItem)?.Focus();
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_menu, menu)) _menu = null;
            if (ReferenceEquals(_moreMenu, menu)) { _moreMenu = null; _moreFor = null; }
        };
        Shell.HeldKeys.IgnoreRepeats(menu); // a held Enter would snooze the task with the first item
        _menu = _moreMenu = menu;
        _moreFor = vm.TopId;
        menu.IsOpen = true;
    }

    private string? _lastAnnounced;

    private void Announce(TextBlock text, string key)
    {
        if (key == _lastAnnounced) return;
        _lastAnnounced = key;
        LiveRegion.Post(text);
    }

    private Popup OpenDayPicker(FrameworkElement anchor, NowViewModel vm)
    {
        var first = vm.FirstPickableDay.ToDateTime(TimeOnly.MinValue);
        var calendar = new Calendar { DisplayDateStart = first, SelectedDate = first, DisplayDate = first };
        System.Windows.Automation.AutomationProperties.SetName(calendar, "Snooze until the morning of");
        var popup = new Popup
        {
            PlacementTarget = anchor, Placement = PlacementMode.Bottom, StaysOpen = false, Child = calendar,
            AllowsTransparency = true,
        };
        void Choose()
        {
            if (calendar.SelectedDate is not { } d) return;
            popup.IsOpen = false;
            _ = vm.SnoozeToDay(DateOnly.FromDateTime(d));
        }
        calendar.PreviewMouseUp += (_, _) => { if (Mouse.Captured is CalendarItem) Mouse.Capture(null); };
        // A click on a day picks it; arrow keys only move, Enter picks. Read from the day button, not from
        // SelectedDatesChanged: the first day starts selected, so clicking it changes nothing.
        calendar.PreviewMouseLeftButtonUp += (_, e) =>
        {
            for (var at = e.OriginalSource as DependencyObject; at is System.Windows.Media.Visual and not Calendar;
                 at = System.Windows.Media.VisualTreeHelper.GetParent(at))
            {
                if (at is not CalendarDayButton { IsBlackedOut: false, DataContext: DateTime day }) continue;
                calendar.SelectedDate = day;
                Choose();
                return;
            }
        };
        Shell.HeldKeys.IgnoreRepeats(calendar); // the Enter on "Pick a day…", still held, must not pick the first day
        // Preview: a day button takes Enter itself, so KeyDown never reaches the calendar. Enter on the month arrows and
        // the header is left to them.
        calendar.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            if (e.OriginalSource is CalendarDayButton { IsBlackedOut: false, DataContext: DateTime day }) calendar.SelectedDate = day;
            // On the calendar itself only the day on screen: not from the month or year view, or from a month paged away from.
            else if (e.OriginalSource != calendar || calendar.DisplayMode != CalendarMode.Month || calendar.SelectedDate is not { } at
                     || (at.Year, at.Month) != (calendar.DisplayDate.Year, calendar.DisplayDate.Month)) return;
            Choose();
            e.Handled = true;
        };
        calendar.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { popup.IsOpen = false; e.Handled = true; }
        };
        // Unlike a menu, a popup drops focus on the window as it closes (Esc, a click on the page), where the letter keys
        // don't reach this view. A click into another control or app keeps what it focused.
        if (_picker is { IsOpen: true } prevPicker) prevPicker.IsOpen = false;
        popup.Closed += (_, _) => RepairFocus();
        popup.IsOpen = true;
        // Only while this opening is still up in the window the owner is in: a picker already closed, or one in a window
        // left behind, takes no focus.
        calendar.Dispatcher.BeginInvoke(() =>
        {
            if (popup.IsOpen && Window.GetWindow(this)?.IsActive == true) calendar.Focus();
        }, DispatcherPriority.Input);
        return popup;
    }
}
