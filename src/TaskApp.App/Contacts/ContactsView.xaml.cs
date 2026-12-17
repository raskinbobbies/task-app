using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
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
    private ContextMenu? _menu;
    private bool _wasAdding;

    public ContactsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += (_, _) => { if (!IsVisible && _menu is { IsOpen: true }) _menu.IsOpen = false; };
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

    private void OnSortClick(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        OpenMenu(SortButton, vm.SetSortModeCommand, vm.SortMode, "Contacts.Sort",
            (ContactSortMode.Priority, "Priority"), (ContactSortMode.MostTasks, "Most tasks"), (ContactSortMode.Name, "Name"));
    }

    private void OnGroupClick(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        OpenMenu(GroupButton, vm.SetGroupModeCommand, vm.GroupMode, "Contacts.Group",
            (ContactGroupMode.None, "None"), (ContactGroupMode.TeamOrOrg, "Team / Org"), (ContactGroupMode.Topic, "Topic"));
    }

    private void OpenMenu<T>(Button target, ICommand command, T current, string idPrefix, params (T Mode, string Label)[] options)
        where T : struct, Enum
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom };
        foreach (var (mode, label) in options)
        {
            var item = new MenuItem
            {
                Header = label,
                IsCheckable = true,
                IsChecked = EqualityComparer<T>.Default.Equals(current, mode),
            };
            AutomationProperties.SetAutomationId(item, $"{idPrefix}.{mode}");
            item.Click += (_, _) => command.Execute(mode);
            menu.Items.Add(item);
        }
        if (_menu is { IsOpen: true } prev) prev.IsOpen = false;
        if (InputManager.Current.MostRecentInputDevice is KeyboardDevice)
            menu.Opened += (_, _) =>
                (menu.Items.OfType<MenuItem>().FirstOrDefault(i => i.IsChecked) ?? menu.Items.OfType<MenuItem>().FirstOrDefault())?.Focus();
        menu.Closed += (_, _) => { if (ReferenceEquals(_menu, menu)) _menu = null; };
        Shell.HeldKeys.IgnoreRepeats(menu);
        _menu = menu;
        menu.IsOpen = true;
    }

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
        if (_menu?.IsOpen == true)
            _menu.IsOpen = false;
        else if (vm.IsAdding)
            vm.CancelAddCommand.Execute(null);
        else if (Keyboard.FocusedElement == SearchBox && SearchBox.Text.Length > 0)
            vm.SearchText = string.Empty;
        else
            vm.CloseCommand.Execute(null);
        e.Handled = true;
    }
}
