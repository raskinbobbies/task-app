using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.Ui.Plan;

namespace TaskApp.App.Plan;

/// <summary>Which of Today's sides one <see cref="PlanView"/> shows: both (its own screen, below the wide layout), or one side
/// hosted in wide Now (Today's plan at the right, Done today &amp; wrap-up under the task card).</summary>
public enum PlanPart { Full, Schedule, WrapUp }

/// <summary>Today: remaining schedule, won't-fit tasks, done today &amp; wrap-up, and a compact Copilot prompt toggle.
/// Logic lives in <see cref="PlanViewModel"/>; this maps keyboard shortcuts (Esc, C, U, Ctrl+Z), expires Undo on a
/// timer, arranges the narrow/wide columns, and announces load results to screen readers.</summary>
public partial class PlanView : UserControl
{
    private string? _lastSpoken;
    private bool _wide;

    public PlanView()
    {
        InitializeComponent();
        PreviewKeyDown += OnKey;
        var undoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        undoTimer.Tick += (_, _) => Vm?.WrapUp.ExpireUndo();
        IsVisibleChanged += (_, _) =>
        {
            Vm?.WrapUp.ExpireUndo();
            undoTimer.IsEnabled = IsVisible;
        };
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is PlanViewModel old)
            {
                old.PropertyChanged -= OnVmChanged;
                old.Lines.CollectionChanged -= OnRowsChanged;
                old.WontFit.CollectionChanged -= OnRowsChanged;
            }
            if (e.NewValue is PlanViewModel vm)
            {
                vm.PropertyChanged += OnVmChanged;
                vm.Lines.CollectionChanged += OnRowsChanged;
                vm.WontFit.CollectionChanged += OnRowsChanged;
            }
            ArrangeSides();
        };
    }

    private PlanViewModel? Vm => DataContext as PlanViewModel;

    private PlanPart _part;

    /// <summary>Hosted in wide Now, a view shows one side only, without its own header, Back button or scrolling, and
    /// without a default or Primary button (Enter and Primary belong to the task card). Two views share the one <see cref="PlanViewModel"/>.</summary>
    public PlanPart Part
    {
        get => _part;
        set
        {
            if (_part == value) return;
            _part = value;
            var hosted = value != PlanPart.Full;
            BackButton.Visibility = hosted ? Visibility.Collapsed : Visibility.Visible;
            PlanHeader.Visibility = value == PlanPart.WrapUp ? Visibility.Collapsed : Visibility.Visible;
            PlanStatusBand.Visibility = value == PlanPart.WrapUp ? Visibility.Collapsed : Visibility.Visible; // the band, not its bound children
            if (hosted)
            {
                // Two views share one view model on Now: what a part does not show is not in its tree at all, so no id, name or
                // button exists twice (screen readers, UI tests) and nothing hidden can take focus.
                Detach(BackButton);
                if (value == PlanPart.WrapUp) { Detach(PlanHeader); Detach(PlanStatusBand); Detach(DaySide); }
                else Detach(WrapUpSide);
                BindingOperations.ClearBinding(BackButton, Button.IsDefaultProperty);
                BindingOperations.ClearBinding(CarryButton, Button.IsDefaultProperty);
                BackButton.IsDefault = CarryButton.IsDefault = false;
                CarryButton.Style = (Style)FindResource("Button.Secondary"); // Start is the page's one Primary
                Scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
                AutomationProperties.SetAutomationId(Scroll, "Plan.Scroll." + value); // two views on Now: no duplicate id or name
                AutomationProperties.SetName(Scroll, "");
                // The page scrolls, not this view: pass the wheel on instead of swallowing it.
                Scroll.PreviewMouseWheel += (_, e) =>
                {
                    if (e.Handled) return;
                    e.Handled = true;
                    (Parent as UIElement)?.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent, Source = this });
                };
            }
            if (value == PlanPart.Schedule) PlanHeading.Text = "Today's plan";
            ArrangeSides();
        }
    }

    private static void Detach(FrameworkElement element) => (element.Parent as Panel)?.Children.Remove(element);

    // The task row that had focus when the rows were remade (a window coming forward, a change elsewhere): they are new buttons,
    // and focus would otherwise fall back to the card's Start.
    private (Guid Id, string Suffix)? _keepFocus;

    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_part == PlanPart.WrapUp || _keepFocus is not null) return;
        if (Keyboard.FocusedElement is not Button { DataContext: PlanRow { TaskId: { } id } row } button) return;
        _keepFocus = (id, FocusSuffix(button, row));
        Dispatcher.BeginInvoke(() =>
        {
            var keep = _keepFocus;
            _keepFocus = null;
            if (keep is { } k
                && !(Keyboard.FocusedElement is Button { DataContext: PlanRow { TaskId: var nowId }, IsVisible: true } nowBtn
                     && nowId == k.Id && IsAncestorOf(nowBtn))
                && Keyboard.FocusedElement is not (TextBoxBase or System.Windows.Controls.ContextMenu or MenuItem))
                RestoreTaskFocus(k.Id, k.Suffix);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Whether Esc closed a prep box or the prompt preview here (hosted: Esc otherwise hides the window).</summary>
    internal bool CloseOpenBoxes()
    {
        if (Vm is not { } vm) return false;
        if (vm.ClosePrep()) return true;
        if (!vm.IsPromptPreviewOpen) return false;
        vm.IsPromptPreviewOpen = false;
        return true;
    }

    /// <summary>The wide layout: schedule + won't-fit + Copilot bar on the left, Done today &amp; wrap up on the right.
    /// Narrow: stacked vertically, with Wrap up promoted above the schedule when the working day is over or opened from
    /// the end-of-day reminder. The same elements either way so focus and open panels survive breakpoint crossings.</summary>
    public bool Wide
    {
        get => _wide;
        set
        {
            if (_wide == value) return;
            _wide = value;
            ArrangeSides();
            if (Keyboard.FocusedElement is FrameworkElement focused && IsAncestorOf(focused))
                Dispatcher.BeginInvoke(focused.BringIntoView, DispatcherPriority.Loaded);
        }
    }

    private void ArrangeSides()
    {
        if (_part != PlanPart.Full)
        {
            (DayColumn.Width, GapColumn.Width, WrapUpColumn.Width) = (new GridLength(1, GridUnitType.Star), new GridLength(0), new GridLength(0));
            foreach (var side in new[] { DaySide, WrapUpSide })
            {
                Grid.SetRow(side, 0);
                Grid.SetColumn(side, 0);
            }
            AutomationProperties.SetName(DaySide, "Today's plan");
            AutomationProperties.SetName(WrapUpSide, "Done today and wrap up");
            DaySide.Visibility = _part == PlanPart.Schedule ? Visibility.Visible : Visibility.Collapsed;
            WrapUpSide.Visibility = _part == PlanPart.WrapUp ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        if (_wide)
        {
            (DayColumn.Width, GapColumn.Width, WrapUpColumn.Width) =
                (new GridLength(1.2, GridUnitType.Star), new GridLength(24), new GridLength(1, GridUnitType.Star));
            Grid.SetRow(DaySide, 0);
            Grid.SetColumn(DaySide, 0);
            Grid.SetRow(WrapUpSide, 0);
            Grid.SetColumn(WrapUpSide, 2);
        }
        else
        {
            (DayColumn.Width, GapColumn.Width, WrapUpColumn.Width) =
                (new GridLength(1, GridUnitType.Star), new GridLength(0), new GridLength(0));
            var wrapUpFirst = Vm?.WrapUpFirst == true;
            Grid.SetRow(DaySide, wrapUpFirst ? 1 : 0);
            Grid.SetColumn(DaySide, 0);
            Grid.SetRow(WrapUpSide, wrapUpFirst ? 0 : 1);
            Grid.SetColumn(WrapUpSide, 0);
        }
        AutomationProperties.SetName(DaySide, _wide ? "Remaining today" : "");
        AutomationProperties.SetName(WrapUpSide, _wide ? "Done today and wrap up" : "");
    }

    public void FocusMainAction() => Shell.DeferredFocus.InActiveWindow(this, MainAction);

    public IInputElement MainAction =>
        _part == PlanPart.WrapUp ? (Vm is { WrapUp.CanCarryOver: true } ? CarryButton : WrapUpHeading)
        : _part == PlanPart.Schedule ? PlanHeading
        : Vm is { WrapUpFirst: true, WrapUp.CanCarryOver: true } ? CarryButton
        : BackButton.Visibility == Visibility.Visible ? BackButton : PlanHeading;

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (!vm.ClosePrep())
            {
                if (vm.IsPromptPreviewOpen) vm.IsPromptPreviewOpen = false;
                else vm.CloseCommand.Execute(null);
            }
            e.Handled = true;
            return;
        }
        if (Keyboard.FocusedElement is TextBoxBase) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (Keyboard.Modifiers == ModifierKeys.Alt && key is Key.Up or Key.Down &&
            (Keyboard.FocusedElement as FrameworkElement)?.DataContext is PlanRow { IsTask: true, TaskId: { } taskId } row)
        {
            var canMove = key == Key.Up ? row.CanMoveUp : row.CanMoveDown;
            if (canMove)
            {
                var suffix = FocusSuffix(Keyboard.FocusedElement as FrameworkElement, row);
                (key == Key.Up ? vm.MoveTaskUpCommand : vm.MoveTaskDownCommand).Execute(row);
                RestoreTaskFocus(taskId, suffix);
            }
            e.Handled = true;
            return;
        }
        var undo = (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) ||
                   (e.Key == Key.U && Keyboard.Modifiers == ModifierKeys.None);
        if (undo) vm.WrapUp.UndoCommand.Execute(null);
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.None) vm.WrapUp.CarryOverCommand.Execute(null);
        else return;
        e.Handled = true;
    }

    private void OnReorderClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PlanRow { TaskId: { } taskId } row } button)
            RestoreTaskFocus(taskId, FocusSuffix(button, row));
    }

    private static string FocusSuffix(FrameworkElement? element, PlanRow row)
    {
        var id = element is null ? null : AutomationProperties.GetAutomationId(element);
        if (id == row.MoveUpId) return ".MoveUp";
        if (id == row.MoveDownId) return ".MoveDown";
        return ".Open";
    }

    private void RestoreTaskFocus(Guid taskId, string suffix)
    {
        Shell.DeferredFocus.InActiveWindow(this, () =>
        {
            var target = FindTaskButton(this, taskId, suffix) ?? FindTaskButton(this, taskId, ".Open");
            if (Shell.DeferredFocus.CanReturnTo(target, this)) Keyboard.Focus(target!);
        }, DispatcherPriority.Loaded);
    }

    private static Button? FindTaskButton(DependencyObject root, Guid taskId, string suffix)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button { DataContext: PlanRow row, IsVisible: true, IsEnabled: true } button &&
                row.TaskId == taskId &&
                AutomationProperties.GetAutomationId(button) == row.AutomationId + suffix)
                return button;
            if (FindTaskButton(child, taskId, suffix) is { } found) return found;
        }
        return null;
    }

    /// <summary>A prep box that closed with focus in it (Esc) gives it to its row's icon, which opens it again.</summary>
    private void OnPrepVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) return;
        Shell.DeferredFocus.RepairIfLost(this, () =>
        {
            var toggle = ((sender as FrameworkElement)?.Parent as FrameworkElement)?.FindName("PrepButton") as Button;
            return Shell.DeferredFocus.CanReturnTo(toggle, this) ? toggle : MainAction;
        });
    }

    /// <summary>When Carry over or Undo hides after acting, keep focus inside Today so U/C/Esc keep working.</summary>
    private void OnActionVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) return;
        Shell.DeferredFocus.RepairIfLost(this, () => MainAction);
    }

    /// <summary>When the prompt preview collapses (Esc), return focus to Preview prompt if still shown, else MainAction.</summary>
    private void OnPromptBoxVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) return;
        Shell.DeferredFocus.RepairIfLost(this, () =>
            Shell.DeferredFocus.CanReturnTo(PromptToggle, this) ? PromptToggle : MainAction);
    }

    /// <summary>LiveSetting alone never announces, so a plan that loaded or failed is raised from here.</summary>
    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlanViewModel.WrapUpFirst)) ArrangeSides();
        if (e.PropertyName != nameof(PlanViewModel.Spoken) || _part == PlanPart.WrapUp) return; // one view says it, not two
        var said = Vm?.Spoken;
        if (said is null) { _lastSpoken = null; return; }
        if (said == _lastSpoken || !IsVisible) return;
        _lastSpoken = said;
        Dispatcher.BeginInvoke(() => UIElementAutomationPeer.CreatePeerForElement(Scroll)?.RaiseNotificationEvent(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, said, "Plan"),
            DispatcherPriority.Background);
    }
}
