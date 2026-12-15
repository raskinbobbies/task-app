using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.Core;
using TaskApp.Ui.Memory;

namespace TaskApp.App.Memory;

/// <summary>"What Task knows about your work". The view model does the work; this keeps the keyboard in place.</summary>
public partial class MemoryWindow : Window
{
    private readonly MemoryViewModel _vm;

    public MemoryWindow(MemoryViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        Shell.ScreenPlacement.FitToWorkArea(this);
        Loaded += async (_, _) =>
        {
            await vm.LoadAsync();
            // Start on the first note's menu button, or on the note box when there are none: the window itself has no
            // ring and nothing to read, and the first Esc would close it.
            FocusRow(vm.Groups.SelectMany(g => g.Rows).Select(r => r.Id).FirstOrDefault());
        };
    }

    /// <summary>Re-reads, for an open window asked for again.</summary>
    public Task ReloadAsync() => _vm.LoadAsync();

    private static MemoryRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as MemoryRow;

    private void OnRowMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || RowOf(button) is not { } row) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        void Add(string header, Action run)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
        Add(row.ShowWhy ? "Hide why" : "Why", () => _vm.ToggleWhy(row));
        if (row.CanEdit)
            Add("Edit", () =>
            {
                _vm.StartEdit(row);
                FocusEdit(row.Id);
            });
        Add(row.Pinned ? "Unpin" : "Pin", async () =>
        {
            await _vm.TogglePinAsync(row);
            FocusRow(row.Id);
        });
        Add("Delete", async () =>
        {
            var ids = _vm.Groups.SelectMany(g => g.Rows).Select(r => r.Id).ToList();
            var at = ids.IndexOf(row.Id);
            await _vm.DeleteAsync(row);
            // The next row down, else the one above.
            var next = ids.Skip(at + 1).Concat(ids.Take(Math.Max(0, at)).Reverse()).FirstOrDefault();
            FocusRow(next);
        });
        if (Keyboard.IsKeyDown(Key.Enter) || Keyboard.IsKeyDown(Key.Space))
            menu.Opened += (_, _) => (menu.Items[0] as MenuItem)?.Focus();
        Shell.HeldKeys.IgnoreRepeats(menu);
        menu.IsOpen = true;
    }

    private void FocusEdit(Guid id) => LaterFocus(() => Find<TextBox>(Notes, b => Equals(b.Tag, id))?.Focus());

    private void FocusRow(Guid id) => LaterFocus(() =>
    {
        if (Find<Button>(Notes, b => Equals(b.Tag, id)) is { } button) button.Focus();
        else AddBox.Focus();
    });

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await SaveAsync(row);
    }

    private async Task SaveAsync(MemoryRow row)
    {
        await _vm.SaveEditAsync(row);
        var now = _vm.Groups.SelectMany(g => g.Rows).FirstOrDefault(r => r.Id == row.Id);
        // A refused edit stays open: back to its box.
        if (now is { IsEditing: true }) FocusEdit(row.Id);
        else FocusRow(row.Id);
    }

    private void OnCancelEdit(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        _vm.CancelEdit(row);
        FocusRow(row.Id);
    }

    private async void OnEditKey(object sender, KeyEventArgs e)
    {
        if (RowOf(sender) is not { } row || e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled = true;
        if (e.Key == Key.Enter) await SaveAsync(row);
        else OnCancelEdit(sender, e);
    }

    private void OnKind(object sender, RoutedEventArgs e)
    {
        // The first chip is checked while the XAML loads, before there is a view model.
        if (_vm is not null && sender is FrameworkElement { Tag: MemoryKind kind }) _vm.AddKind = kind;
    }

    private void OnPickContact(object sender, RoutedEventArgs e)
    {
        if (_vm.Contacts.Count == 0) return;
        var menu = new ContextMenu { PlacementTarget = ContactButton, Placement = PlacementMode.Bottom, MaxHeight = 360 };
        foreach (var contact in _vm.Contacts)
        {
            // A TextBlock, so an underscore in a name isn't taken as an access key.
            var item = new MenuItem
            {
                Header = new TextBlock { Text = contact.Name }, IsCheckable = true,
                IsChecked = contact == _vm.AddContact,
            };
            AutomationProperties.SetName(item, contact.Name);
            item.Click += (_, _) => _vm.AddContact = contact;
            menu.Items.Add(item);
        }
        if (Keyboard.IsKeyDown(Key.Enter) || Keyboard.IsKeyDown(Key.Space))
            menu.Opened += (_, _) => (menu.Items[0] as MenuItem)?.Focus();
        Shell.HeldKeys.IgnoreRepeats(menu);
        menu.IsOpen = true;
    }

    private async void OnAdd(object sender, RoutedEventArgs e) => await AddAsync();

    private async Task AddAsync()
    {
        await _vm.AddAsync();
        // The button disables once the box clears, so the keyboard goes back to the box.
        AddBox.Focus();
    }

    private async void OnAddKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await AddAsync();
    }

    private void OnAskReset(object sender, RoutedEventArgs e)
    {
        _vm.ConfirmingReset = true;
        LaterFocus(() =>
        {
            KeepButton.Focus();
            ResetPanel.BringIntoView();
        });
    }

    private void OnCancelReset(object sender, RoutedEventArgs e)
    {
        _vm.ConfirmingReset = false;
        ResetButton.Focus();
    }

    private async void OnReset(object sender, RoutedEventArgs e)
    {
        await _vm.ResetAsync();
        ResetButton.Focus();
    }

    private async void OnTryAgain(object sender, RoutedEventArgs e) => await _vm.LoadAsync();

    /// <summary>Esc backs out of the Reset question, else closes (an edit box handles its own Esc).</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape) return;
        e.Handled = true;
        if (_vm.ConfirmingReset) OnCancelReset(this, e);
        else Close();
    }

    /// <summary>LiveSetting alone isn't announced by Narrator; raise LiveRegionChanged when a line changes.</summary>
    private void OnAnnounce(object? sender, DataTransferEventArgs e)
    {
        if (sender is not TextBlock { Text.Length: > 0 } text) return;
        Later(() => UIElementAutomationPeer.CreatePeerForElement(text)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged));
    }

    /// <summary>Runs once the layout has caught up with the change.</summary>
    private void Later(Action action) => Dispatcher.BeginInvoke(action, DispatcherPriority.Background);

    /// <summary>Like <see cref="Later"/>, for a focus move: skipped unless this window is still the active one.</summary>
    private void LaterFocus(Action moveFocus) =>
        Shell.DeferredFocus.InActiveWindow(this, moveFocus, DispatcherPriority.Background);

    private static T? Find<T>(DependencyObject root, Func<T, bool> match) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found && match(found)) return found;
            if (Find(child, match) is { } deeper) return deeper;
        }
        return null;
    }
}
