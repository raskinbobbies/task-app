using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TaskApp.Ui.Copilot;

namespace TaskApp.App.Copilot;

/// <summary>"From Copilot". Logic lives in <see cref="CopilotImportViewModel"/>; this maps Esc and keeps focus on the
/// page's main action: Copy before a paste, Keep on a card, Back otherwise.</summary>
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
    }

    private UIElement? _focused;
    private bool _onUnreadable; // read when it gets focus: a row that is gone has no DataContext

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CopilotImportViewModel.ShowImport) or nameof(CopilotImportViewModel.ShowCard)
            or nameof(CopilotImportViewModel.UnreadableTitle)) RepairFocus();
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

    public void FocusMainAction() => Shell.DeferredFocus.InActiveWindow(this, MainAction);

    public IInputElement MainAction =>
        Vm is { ShowImport: true } ? CopyButton
        : Vm is { ShowCard: true } ? KeepButton
        : BackButton.Visibility == Visibility.Visible ? BackButton : CopilotHeading;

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
        // An open Since list takes Esc to close itself (focus is then on an item in its popup, not on the box); the page stays.
        if (e.Key == Key.Escape && SinceBox.IsDropDownOpen) return;
        // Esc in a box that holds the prompt is still "back": nothing here is a draft to lose.
        if (e.Key != Key.Escape || Keyboard.Modifiers != ModifierKeys.None) return;
        vm.CloseCommand.Execute(null);
        e.Handled = true;
    }
}
