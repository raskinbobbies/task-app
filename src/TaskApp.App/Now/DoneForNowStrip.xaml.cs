using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TaskApp.Ui.Now;

namespace TaskApp.App.Now;

/// <summary>Inline "Done for now" strip on Now and the task page; DataContext is a <see cref="DoneForNowViewModel"/>.</summary>
public partial class DoneForNowStrip : UserControl
{
    public DoneForNowStrip() => InitializeComponent();

    public void FocusNote()
    {
        if (!IsVisible) return;
        NoteBox.Focus();
        ConfirmButton.BringIntoView(new Rect(0, 0, ConfirmButton.ActualWidth, ConfirmButton.ActualHeight + 8));
    }

    private void OnNoteKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        if (DataContext is DoneForNowViewModel vm && vm.ConfirmCommand.CanExecute(null))
        {
            vm.ConfirmCommand.Execute(null);
            e.Handled = true;
        }
    }
}
