using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.Ui.Copilot;

namespace TaskApp.App.Copilot;

/// <summary>"Ask Copilot". Logic lives in <see cref="CopilotImportViewModel"/>; this maps Esc, opens the themed
/// calendar picker for "Since", and keeps focus on the page's main action: Copy before a paste, Keep on a card, Back otherwise.</summary>
public partial class CopilotView : UserControl
{
    public CopilotView()
    {
        InitializeComponent();
        PreviewKeyDown += OnKey;
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is CopilotImportViewModel old)
            {
                old.PropertyChanged -= OnVmChanged;
                old.PasteCommand.CanExecuteChanged -= OnBusyChanged;
            }
            if (e.NewValue is CopilotImportViewModel vm)
            {
                vm.PropertyChanged += OnVmChanged;
                vm.PasteCommand.CanExecuteChanged += OnBusyChanged;
            }
        };
        GotKeyboardFocus += (_, e) =>
        {
            _focused = e.NewFocus as UIElement;
            _onUnreadable = e.NewFocus is FrameworkElement { DataContext: UnreadableRow };
        };
        IsVisibleChanged += (_, _) => { if (!IsVisible && _sincePicker is not null) _sincePicker.IsOpen = false; };
        Unloaded += (_, _) => { if (_sincePicker is not null) _sincePicker.IsOpen = false; };
    }

    private UIElement? _focused;
    private bool _onUnreadable; // read when it gets focus: a row that is gone has no DataContext
    private Popup? _sincePicker;

    internal Popup? SincePickerPopup => _sincePicker;

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CopilotImportViewModel.ShowImport) or nameof(CopilotImportViewModel.ShowCard)
            or nameof(CopilotImportViewModel.Current) or nameof(CopilotImportViewModel.UnreadableTitle)) RepairFocus();
    }

    /// <summary>Every action disables the buttons while it runs, which takes focus off the one pressed, even if it stays.</summary>
    private void OnBusyChanged(object? sender, EventArgs e) => RepairFocus();

    /// <summary>Paste, the last Keep, "Add as task" and "Ignore" hide or disable the button that had focus, and Esc and Ctrl+V
    /// work only from inside the page. Focus goes back to that button if it still shows (after a paste that found nothing,
    /// Enter must not copy the prompt over the answer), else to the remaining lines or the main action.</summary>
    private void RepairFocus() => Shell.DeferredFocus.RepairIfLost(this, () =>
    {
        if (Vm is not { } vm || !vm.PasteCommand.CanExecute(null)) return null; // still busy: runs again when it ends
        if (Shell.DeferredFocus.CanReturnTo(_focused, this)) return _focused;
        return vm.ShowUnreadable && _onUnreadable ? UnreadableToggle : MainAction;
    });

    private CopilotImportViewModel? Vm => DataContext as CopilotImportViewModel;

    public void FocusMainAction()
    {
        if (MainAction is { } target) Shell.DeferredFocus.InActiveWindow(this, target);
    }

    public IInputElement? MainAction =>
        Vm is { ShowImport: true, HasCopied: true } ? PasteButton
        : Vm is { ShowImport: true } ? CopyButton
        : Vm is { ShowCard: true, Current.IsClosedMatch: true } ? SkipButton
        : Vm is { ShowCard: true } ? KeepButton
        : BackButton.IsVisible ? BackButton
        : null;

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        // Ctrl+V is Paste from Copilot while the prompt and the buttons show (the owner's key press, so reading the clipboard is theirs).
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (!vm.ShowImport || !vm.PasteCommand.CanExecute(null)) return;
            vm.PasteCommand.Execute(null);
            e.Handled = true;
            return;
        }
        // An open Since calendar popup takes Esc to close itself; the page stays.
        if (e.Key == Key.Escape && _sincePicker is { IsOpen: true })
        {
            _sincePicker.IsOpen = false;
            e.Handled = true;
            return;
        }
        // D marks the current Copilot card as already done while a review card is showing.
        if (e.Key == Key.D && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (e.IsRepeat) return;
            if (!vm.ShowCard || !vm.DoneCommand.CanExecute(null)) return;
            vm.DoneCommand.Execute(null);
            e.Handled = true;
            return;
        }
        // Esc in a box that holds the prompt is still "back": nothing here is a draft to lose.
        if (e.Key != Key.Escape || Keyboard.Modifiers != ModifierKeys.None) return;
        vm.CloseCommand.Execute(null);
        e.Handled = true;
    }

    private void OnPickSince(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (_sincePicker is { IsOpen: true })
        {
            _sincePicker.IsOpen = false;
            return;
        }
        _sincePicker = OpenSincePicker(SinceButton, vm);
    }

    private Popup OpenSincePicker(FrameworkElement anchor, CopilotImportViewModel vm)
    {
        var earliest = vm.EarliestSince.ToDateTime(TimeOnly.MinValue);
        var latest = vm.LatestSince.ToDateTime(TimeOnly.MinValue);
        var current = vm.Since.ToDateTime(TimeOnly.MinValue);
        var calendar = new Calendar
        {
            DisplayDateStart = earliest,
            DisplayDateEnd = latest,
            SelectedDate = current,
            DisplayDate = current,
        };
        AutomationProperties.SetAutomationId(calendar, "Copilot.Since.Calendar");
        AutomationProperties.SetName(calendar, "Pick the first day Copilot looks at");
        var popup = new Popup
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom,
            StaysOpen = false,
            Child = calendar,
            AllowsTransparency = true,
        };
        void Choose()
        {
            if (calendar.SelectedDate is not { } d) return;
            popup.IsOpen = false;
            vm.Since = DateOnly.FromDateTime(d);
        }
        calendar.PreviewMouseUp += (_, _) => { if (Mouse.Captured is CalendarItem) Mouse.Capture(null); };
        calendar.PreviewMouseLeftButtonUp += (_, e) =>
        {
            for (var at = e.OriginalSource as DependencyObject; at is Visual and not Calendar;
                 at = VisualTreeHelper.GetParent(at))
            {
                if (at is not CalendarDayButton { IsBlackedOut: false, DataContext: DateTime day }) continue;
                calendar.SelectedDate = day;
                Choose();
                return;
            }
        };
        Shell.HeldKeys.IgnoreRepeats(calendar);
        calendar.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            if (e.OriginalSource is CalendarDayButton { IsBlackedOut: false, DataContext: DateTime day }) calendar.SelectedDate = day;
            else if (e.OriginalSource != calendar || calendar.DisplayMode != CalendarMode.Month || calendar.SelectedDate is not { } at
                     || (at.Year, at.Month) != (calendar.DisplayDate.Year, calendar.DisplayDate.Month)) return;
            Choose();
            e.Handled = true;
        };
        calendar.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { popup.IsOpen = false; e.Handled = true; }
        };
        popup.Closed += (_, _) => RepairFocus();
        popup.IsOpen = true;
        calendar.Dispatcher.BeginInvoke(() =>
        {
            if (popup.IsOpen && Window.GetWindow(this)?.IsActive == true) calendar.Focus();
        }, DispatcherPriority.Input);
        return popup;
    }
}
