using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using TaskApp.Ui.Now;

namespace TaskApp.App.Now;

/// <summary>The full list. Logic lives in <see cref="AllTasksViewModel"/>; this holds keys, the menu and focus.</summary>
public partial class AllTasksView : UserControl
{
    private ContextMenu? _menu;
    private bool _wasFiltered;
    private string? _lastAnnounced;
    private bool _moreFocused;

    public AllTasksView()
    {
        InitializeComponent();
        PreviewKeyDown += OnKey;
        // "Show more" only matters while it is what has focus: any other focus (the search box) ends it.
        GotKeyboardFocus += (_, e) =>
        {
            if (e.NewFocus is not Button { Name: "ShowMoreButton" }) _moreFocused = false;
        };
        // "/" by what it types, so it works on layouts where it needs Shift. In the search box it is just a character.
        PreviewTextInput += (_, e) =>
        {
            if (e.Text != "/" || Keyboard.FocusedElement is TextBoxBase) return;
            FocusSearch();
            e.Handled = true;
        };
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is AllTasksViewModel old)
            {
                old.PropertyChanged -= OnVmChanged;
                old.TabChanging -= OnTabChanging;
            }
            if (e.NewValue is AllTasksViewModel vm)
            {
                vm.PropertyChanged += OnVmChanged;
                vm.TabChanging += OnTabChanging;
            }
            UpdateHeading();
        };
    }

    /// <summary>Focus leaves the button, so Enter on coming back from Outlook doesn't open the mail again.</summary>
    private void OnOpenInOutlookClick(object sender, RoutedEventArgs e) => FocusList();

    /// <summary>A row's Done or a waiting row's button: the row (and the button) may be gone after the refresh, so focus goes to the list.</summary>
    private void OnWaitingActionClick(object sender, RoutedEventArgs e) => FocusList();

    /// <summary>The "Done · Undo" line hides once Undo has run: focus goes to the list, as after Done.</summary>
    private void OnUndoClick(object sender, RoutedEventArgs e) => FocusList();

    /// <summary>Wide: the one list with a selected row, instead of the rows with their buttons. The left sidebar already switches
    /// between All tasks, Waiting on and Asked again, so the horizontal tab strip hides and the heading names the active section.</summary>
    public bool Side
    {
        get => WideList.Visibility == Visibility.Visible;
        set
        {
            WideList.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            ListScroll.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            Tabs.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            UpdateHeading();
            // Tab: what is above the list, the list, the switch. A panel's TabIndex counts only when it is a Tab group.
            foreach (var panel in new Panel[] { Top, Bottom })
                KeyboardNavigation.SetTabNavigation(panel, value ? KeyboardNavigationMode.Local : KeyboardNavigationMode.Continue);
        }
    }

    private void UpdateHeading() => HeadingText.Text = Side && Vm is { } vm ? vm.SectionTitle : "All tasks";

    /// <summary>Whether a focus that got lost was this side's, not the task's beside it.</summary>
    public Func<bool> TakesFocus { get; set; } = () => true;

    /// <summary>The list itself, or in wide its selected row. When the task at the right has left the list that is the first row,
    /// which <paramref name="select"/> also selects; without it the task stays.</summary>
    public void FocusList(bool select = true)
    {
        if (select && Side && Vm is { Selected: null, ListRows: [var first, ..] } vm) vm.Selected = first;
        Shell.DeferredFocus.InActiveWindow(this, () => Keyboard.Focus(Side ? StopRow() ?? Filter : ListScroll));
    }

    /// <summary>The list box's own arrow and Page keys pass over rows that aren't Tab stops, which is every row but the selected one.</summary>
    private void OnListKey(object sender, KeyEventArgs e)
    {
        var focused = Keyboard.FocusedElement as ListBoxItem;
        if (Vm is not { } vm || Keyboard.Modifiers != ModifierKeys.None || (vm.Selected ?? focused?.DataContext) is not ListRow from) return;
        if (e.Key == Key.Enter && focused?.DataContext is ListRow entered)
        {
            vm.Selected = entered;
            TaskRequested?.Invoke();
            e.Handled = true;
            return;
        }
        var at = vm.ListRows.IndexOf(from);
        var page = Math.Max(1, (int)(WideList.ActualHeight / Math.Max(1, StopRow()?.ActualHeight ?? 1)) - 1);
        int? to = e.Key switch
        {
            Key.Up => at - 1, Key.Down => at + 1, Key.PageUp => at - page, Key.PageDown => at + page,
            Key.Home => 0, Key.End => vm.ListRows.Count - 1, _ => null,
        };
        if (to is not { } row) return;
        vm.Selected = vm.ListRows[Math.Clamp(row, 0, vm.ListRows.Count - 1)];
        Keyboard.Focus(SelectedRow());
        e.Handled = true;
    }

    /// <summary>Ctrl+click takes the selection off a row; the task at the right is still that row's, so it goes back on.</summary>
    private void OnListSelection(object sender, SelectionChangedEventArgs e)
    {
        // By index: the binding puts SelectedItem back itself, but in the middle of the change, and no row gets it.
        if (WideList.SelectedIndex < 0 && Vm?.Selected is { } row)
            Dispatcher.BeginInvoke(() =>
            {
                if (ReferenceEquals(Vm?.Selected, row)) WideList.SetCurrentValue(ListBox.SelectedIndexProperty, Vm.ListRows.IndexOf(row));
            });
    }

    private ListBoxItem? SelectedRow()
    {
        if (!Side || Vm?.Selected is not { } selected) return null;
        WideList.UpdateLayout();
        return WideList.ItemContainerGenerator.ContainerFromItem(selected) as ListBoxItem;
    }

    /// <summary>Selecting from here (an Undo, the row after Done) leaves focus on the row it was on, or nowhere when that one
    /// left: it goes to the selected row, so Up and Down start there.</summary>
    private void FollowSelection() => Shell.DeferredFocus.InActiveWindow(this, () =>
    {
        if (!Side || !IsVisible) return;
        var focused = Keyboard.FocusedElement;
        if (Shell.DeferredFocus.IsLost(focused) ? TakesFocus()
            : focused is ListBoxItem { IsSelected: false } || ReferenceEquals(focused, WideList)) // the list itself, when its row left
            Keyboard.Focus(StopRow() ?? Filter);
    }, DispatcherPriority.Loaded);

    private AllTasksViewModel? Vm => DataContext as AllTasksViewModel;

    public void FocusMainAction()
    {
        if (MainAction is { } target) Shell.DeferredFocus.InActiveWindow(this, target);
    }

    public IInputElement? MainAction => Vm is null ? null : SelectedRow() ?? Filter;

    /// <summary>Live search &amp; filter bar target for the onboarding spotlight tour.</summary>
    internal FrameworkElement? FilterSpotlightTarget =>
        SearchFilterBar is { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 } ? SearchFilterBar : null;

    private IInputElement Filter => Vm?.IsFiltered == true ? ContactChip : FilterButton;

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        var vm = Vm!;
        UpdateHeading();
        // Choosing and clearing swap the button for the chip: keep focus on whichever now shows.
        if (vm.IsFiltered != _wasFiltered)
        {
            _wasFiltered = vm.IsFiltered;
            if (IsVisible) Shell.DeferredFocus.InActiveWindow(this, Filter);
        }
        // LiveSetting alone never announces.
        // The "Show more" button went away with the last page: keep keyboard focus on the list.
        if (_moreFocused && !vm.HasMoreHistory)
        {
            _moreFocused = false;
            FocusList();
        }
        if (Side) FollowSelection();
        var said = vm.Status ?? vm.ResultSpoken;
        if (said == _lastAnnounced) return;
        _lastAnnounced = said;
        if (said is null) return;
        var from = vm.HasStatus ? StatusText : Side ? WideList : (UIElement)ListScroll;
        Dispatcher.BeginInvoke(() => UIElementAutomationPeer.CreatePeerForElement(from)?.RaiseNotificationEvent(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, said, "AllTasks"),
            DispatcherPriority.Background);
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        // Ctrl+Tab and Ctrl+Shift+Tab: cycle all three tabs from wherever focus is here (the strip's own handling would only work on the strip).
        if (e.Key == Key.Tab && e.KeyboardDevice.Modifiers is ModifierKeys.Control or (ModifierKeys.Control | ModifierKeys.Shift))
        {
            var leave = ListHasFocus || Bottom.IsKeyboardFocusWithin;
            vm.SwitchTab(reverse: (e.KeyboardDevice.Modifiers & ModifierKeys.Shift) != 0);
            if (leave) FocusList(); // the row that had focus, or the history switch below Tasks, is not on the other tab
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            FocusSearch();
            e.Handled = true;
            return;
        }
        if (Keyboard.FocusedElement == SearchBox)
        {
            // Typing: only Esc is ours. It empties the box; with the box already empty it goes on to the usual Esc below.
            if (e.Key != Key.Escape) return;
            if (Keyboard.Modifiers == ModifierKeys.None && vm.EscapeInSearch(SearchBox.Text)) e.Handled = true;
            if (e.Handled) return;
        }
        if (Keyboard.FocusedElement is TextBoxBase && Keyboard.FocusedElement != SearchBox) return;
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Escape)
        {
            if (_menu?.IsOpen == true) _menu.IsOpen = false;
            else vm.CloseCommand.Execute(null);
        }
        else if (e.Key == Key.E) OpenContacts();
        else return;
        e.Handled = true;
    }

    /// <summary>Left and Right (and Home and End) move along the strip and wrap; with Ctrl, Alt or Shift held they are left alone.</summary>
    private void OnTabsKey(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is not TabItem || e.Handled || e.KeyboardDevice.Modifiers != ModifierKeys.None) return;
        var count = Tabs.Items.Count;
        var to = e.Key switch
        {
            Key.Left => (Tabs.SelectedIndex + count - 1) % count,
            Key.Right => (Tabs.SelectedIndex + 1) % count,
            Key.Home => 0,
            Key.End => count - 1,
            _ => -1,
        };
        if (to < 0) return;
        e.Handled = true;
        Tabs.SelectedIndex = to;
        (Tabs.ItemContainerGenerator.ContainerFromIndex(to) as TabItem)?.Focus();
    }

    /// <summary>Ctrl+F or "/": into the box with its text selected, ready to type over.</summary>
    public void FocusSearch()
    {
        Keyboard.Focus(SearchBox);
        SearchBox.SelectAll();
    }

    private void OnSearchClear(object sender, RoutedEventArgs e) => FocusSearch(); // the button is about to hide

    private void OnShowMoreClick(object sender, RoutedEventArgs e) => _moreFocused = true;

    private void OnFilterClick(object sender, RoutedEventArgs e) =>
        // Not Keyboard.IsKeyDown: Space clicks on key-up.
        OpenMenu(FilterButton, fromKeyboard: InputManager.Current.MostRecentInputDevice is KeyboardDevice);

    /// <summary>Contacts with active or waiting tasks, each with its count where a menu shows its key.</summary>
    private void OpenMenu(FrameworkElement anchor, bool fromKeyboard)
    {
        if (Vm is not { } vm) return;
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom, MaxHeight = 360 };
        foreach (var contact in vm.Contacts)
        {
            // A TextBlock header, so an underscore in an address isn't read as an access key.
            var item = new MenuItem
            {
                Header = new TextBlock { Text = contact.Name, MaxWidth = 280, TextTrimming = TextTrimming.CharacterEllipsis },
                InputGestureText = contact.CountText,
                ToolTip = contact.FullName,
                // Ticks the contact shown now; the menu is rebuilt on every open.
                IsCheckable = true,
                IsChecked = contact.Id == vm.ContactId,
            };
            AutomationProperties.SetAutomationId(item, "AllTasks.Contact." + contact.Id.ToString("N"));
            Typography.SetNumeralAlignment(item, FontNumeralAlignment.Tabular);
            AutomationProperties.SetName(item, contact.SpokenName);
            item.Click += (_, _) =>
            {
                // Opened from the task (E): they are choosing in the list now, so a task that isn't this contact's goes.
                if (Side && !IsKeyboardFocusWithin) Keyboard.Focus(Filter);
                _ = vm.ChooseAsync(contact);
            };
            menu.Items.Add(item);
        }
        if (vm.Contacts.Count == 0) menu.Items.Add(new MenuItem { Header = "No one to filter by", IsEnabled = false });
        menu.Items.Add(new Separator());
        var manage = new MenuItem { Header = "All contacts…", Command = vm.ContactsCommand };
        AutomationProperties.SetAutomationId(manage, "AllTasks.Contacts");
        menu.Items.Add(manage);
        if (_menu is { IsOpen: true } prev) prev.IsOpen = false;
        // From the keyboard, start on the ticked contact, else the first.
        if (fromKeyboard)
            menu.Opened += (_, _) =>
                (menu.Items.OfType<MenuItem>().FirstOrDefault(i => i.IsChecked) ?? menu.Items[0] as MenuItem)?.Focus();
        menu.Closed += (_, _) => { if (ReferenceEquals(_menu, menu)) _menu = null; };
        Shell.HeldKeys.IgnoreRepeats(menu); // the Enter that opened it, still held, must not choose the focused contact
        _menu = menu;
        menu.IsOpen = true;
    }

    private void OnCategoryFilterClick(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var menu = new ContextMenu { PlacementTarget = CategoryFilterButton, Placement = PlacementMode.Bottom, MaxHeight = 360 };
        var allItem = new MenuItem { Header = "All categories", IsCheckable = true, IsChecked = !vm.IsCategoryFiltered };
        allItem.Click += (_, _) => _ = vm.ChooseCategoryAsync(null);
        menu.Items.Add(allItem);
        foreach (var cat in vm.Categories)
        {
            var item = new MenuItem
            {
                Header = new TextBlock { Text = cat.Name, MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis },
                IsCheckable = true,
                IsChecked = cat.Id == vm.CategoryId,
            };
            AutomationProperties.SetAutomationId(item, "AllTasks.Category." + cat.Id.ToString("N"));
            item.Click += (_, _) => _ = vm.ChooseCategoryAsync(cat.Id);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var addItem = new MenuItem { Header = "+ New category" };
        AutomationProperties.SetAutomationId(addItem, "AllTasks.Category.New");
        addItem.Click += (_, _) => { vm.IsAddingCategory = true; Shell.DeferredFocus.InActiveWindow(this, NewCategoryBox); };
        menu.Items.Add(addItem);
        var manage = new MenuItem { Header = "Manage categories…", Command = vm.ManageCategoriesCommand };
        AutomationProperties.SetAutomationId(manage, "AllTasks.Category.Manage");
        menu.Items.Add(manage);
        if (_menu is { IsOpen: true } prev) prev.IsOpen = false;
        if (InputManager.Current.MostRecentInputDevice is KeyboardDevice)
            menu.Opened += (_, _) =>
                (menu.Items.OfType<MenuItem>().FirstOrDefault(i => i.IsChecked) ?? menu.Items.OfType<MenuItem>().FirstOrDefault())?.Focus();
        menu.Closed += (_, _) => { if (ReferenceEquals(_menu, menu)) _menu = null; };
        Shell.HeldKeys.IgnoreRepeats(menu);
        _menu = menu;
        menu.IsOpen = true;
    }

    private void OnNewCategoryKey(object sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (e.Key == Key.Enter && vm.AddCategoryCommand.CanExecute(null)) { vm.AddCategoryCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.Escape)
        {
            vm.IsAddingCategory = false;
            Shell.DeferredFocus.InActiveWindow(this, CategoryFilterButton);
            e.Handled = true;
        }
    }
}
