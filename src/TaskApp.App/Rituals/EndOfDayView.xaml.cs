using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using TaskApp.Ui.Rituals;

namespace TaskApp.App.Rituals;

/// <summary>End of day. Logic lives in <see cref="EndOfDayViewModel"/>; this maps keys and keeps focus on the main button.</summary>
public partial class EndOfDayView : UserControl
{
    public EndOfDayView()
    {
        InitializeComponent();
        PreviewKeyDown += OnKey;
        // The Undo link goes away when its window runs out or the day changes, without waiting for a click.
        var undoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        undoTimer.Tick += (_, _) => Vm?.ExpireUndo();
        IsVisibleChanged += (_, _) =>
        {
            Vm?.ExpireUndo();
            undoTimer.IsEnabled = IsVisible;
        };
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is EndOfDayViewModel old) old.PropertyChanged -= OnVmChanged;
            if (e.NewValue is EndOfDayViewModel vm) vm.PropertyChanged += OnVmChanged;
        };
    }

    private EndOfDayViewModel? Vm => DataContext as EndOfDayViewModel;

    public void FocusMainAction()
    {
        if (MainAction is { } target) Shell.DeferredFocus.InActiveWindow(this, target);
    }

    public IInputElement? MainAction => Vm is not { } vm ? null
        : vm.CanCarryOver ? CarryButton
        : BackButton.Visibility == Visibility.Visible ? BackButton : EndOfDayHeading;

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EndOfDayViewModel.CanCarryOver) && IsVisible) FocusMainAction();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        var undo = (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) ||
                   (e.Key == Key.U && Keyboard.Modifiers == ModifierKeys.None);
        if (undo) vm.UndoCommand.Execute(null);
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.None) vm.CarryOverCommand.Execute(null);
        else if (e.Key == Key.Escape) vm.CloseCommand.Execute(null);
        else return;
        e.Handled = true;
    }
}
