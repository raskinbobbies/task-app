using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using TaskApp.Ui.Contacts;

namespace TaskApp.App.Contacts;

/// <summary>The Contacts sidebar page. Logic lives in <see cref="ContactsPageViewModel"/>.</summary>
public partial class ContactsView : UserControl
{
    public ContactsView()
    {
        InitializeComponent();
        PreviewKeyDown += OnKey;
        PreviewTextInput += (_, e) =>
        {
            if (e.Text != "/" || Keyboard.FocusedElement is TextBoxBase) return;
            FocusSearch();
            e.Handled = true;
        };
    }

    private ContactsPageViewModel? Vm => DataContext as ContactsPageViewModel;

    public IInputElement MainAction => SearchBox;

    private void FocusSearch()
    {
        Keyboard.Focus(SearchBox);
        SearchBox.SelectAll();
    }

    private void OnSearchClear(object sender, RoutedEventArgs e) => FocusSearch();

    private void OnPriorityClick(object sender, RoutedEventArgs e) =>
        Vm?.SetPriorityCommand.Execute(((FrameworkElement)sender).DataContext);

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            FocusSearch();
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None || e.Key != Key.Escape) return;
        if (Keyboard.FocusedElement == SearchBox && SearchBox.Text.Length > 0)
            vm.SearchText = string.Empty;
        else
            vm.CloseCommand.Execute(null);
        e.Handled = true;
    }
}
