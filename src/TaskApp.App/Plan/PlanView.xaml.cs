using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.Ui.Plan;

namespace TaskApp.App.Plan;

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
            if (e.OldValue is PlanViewModel old) old.PropertyChanged -= OnVmChanged;
            if (e.NewValue is PlanViewModel vm) vm.PropertyChanged += OnVmChanged;
            ArrangeSides();
        };
    }

    private PlanViewModel? Vm => DataContext as PlanViewModel;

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
        Vm is { WrapUpFirst: true, WrapUp.CanCarryOver: true } ? CarryButton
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
        if (e.PropertyName != nameof(PlanViewModel.Spoken)) return;
        var said = Vm?.Spoken;
        if (said is null) { _lastSpoken = null; return; }
        if (said == _lastSpoken || !IsVisible) return;
        _lastSpoken = said;
        Dispatcher.BeginInvoke(() => UIElementAutomationPeer.CreatePeerForElement(Scroll)?.RaiseNotificationEvent(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, said, "Plan"),
            DispatcherPriority.Background);
    }
}
