using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using TaskApp.Ui.Contacts;

namespace TaskApp.App.Contacts;

/// <summary>The Contacts sidebar page. Logic lives in <see cref="ContactsPageViewModel"/>.</summary>
public partial class ContactsView : UserControl
{
    private ContactsPageViewModel? _bound;
    private bool _wasAdding;

    public ContactsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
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

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_bound is not null) _bound.PropertyChanged -= OnVmPropertyChanged;
        _bound = Vm;
        _wasAdding = _bound?.IsAdding == true;
        if (_bound is not null) _bound.PropertyChanged += OnVmPropertyChanged;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Vm is not { } vm || e.PropertyName is not (nameof(ContactsPageViewModel.IsAdding) or "") || vm.IsAdding == _wasAdding) return;
        _wasAdding = vm.IsAdding;
        if (vm.IsAdding)
            Shell.DeferredFocus.InActiveWindow(this, () => { if (NewNameBox.IsVisible) { Keyboard.Focus(NewNameBox); NewNameBox.SelectAll(); } }, DispatcherPriority.Loaded);
        else
            Shell.DeferredFocus.RepairIfLost(this, () => AddContactButton);
    }

    private void FocusSearch()
    {
        Keyboard.Focus(SearchBox);
        SearchBox.SelectAll();
    }

    private void OnSearchClear(object sender, RoutedEventArgs e) => FocusSearch();

    private void OnPriorityClick(object sender, RoutedEventArgs e) =>
        Vm?.SetPriorityCommand.Execute(((FrameworkElement)sender).DataContext);

    private void OnNewPriorityClick(object sender, RoutedEventArgs e) =>
        Vm?.SelectNewPriorityCommand.Execute(((FrameworkElement)sender).DataContext);

    private void OnAddInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        if (Vm?.SaveNewContactCommand.CanExecute(null) == true)
            Vm.SaveNewContactCommand.Execute(null);
        e.Handled = true;
    }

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
        if (vm.IsAdding)
            vm.CancelAddCommand.Execute(null);
        else if (Keyboard.FocusedElement == SearchBox && SearchBox.Text.Length > 0)
            vm.SearchText = string.Empty;
        else
            vm.CloseCommand.Execute(null);
        e.Handled = true;
    }
}
