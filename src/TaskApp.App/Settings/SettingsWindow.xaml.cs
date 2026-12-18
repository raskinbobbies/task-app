using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using System.Windows.Input;
using TaskApp.App.Controls;
using TaskApp.Ui.Settings;

namespace TaskApp.App.Settings;

/// <summary>The Settings window. The view model does the work; this turns key presses into shortcut text.</summary>
public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _vm;

    /// <summary>The height the owner last dragged the window to, so it opens that tall again (until Task quits).
    /// Only a dragged height: one FitToWorkArea shrank to a short screen would stay small on a tall one.
    /// FitToWorkArea still caps it to the screen.</summary>
    private static double? _lastHeight;

    /// <param name="loadProblem">Why settings.json doesn't load, if it doesn't; Task won't save over it until it
    /// does.</param>
    public SettingsWindow(SettingsViewModel vm, string? loadProblem)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        vm.SetLoadProblem(loadProblem);
        if (_lastHeight is { } height) Height = Math.Max(MinHeight, height);
        Shell.ScreenPlacement.FitToWorkArea(this);
        Loaded += async (_, _) =>
        {
            // The problem line was set before the window showed, so a screen reader hasn't heard it: say it now.
            if (ProblemText.Text.Length > 0) LiveRegion.Post(ProblemText);
            // The selected tab, so Ctrl+Tab and the arrows work at once (the focus ring shows only after a key press).
            Keyboard.Focus(Tabs.ItemContainerGenerator.ContainerFromIndex(Tabs.SelectedIndex) as IInputElement ?? this);
            await vm.LoadAsync();
        };
    }

    /// <summary>The "What Task knows" button.</summary>
    public event Action? MemoryRequested;

    public event Action? ContactsRequested;

    /// <summary>The "Replay onboarding &amp; tour" button on Updates &amp; Setup.</summary>
    public event Action? OnboardingRequested;

    private void OnContacts(object sender, RoutedEventArgs e) => ContactsRequested?.Invoke();

    private void OnOnboarding(object sender, RoutedEventArgs e) => OnboardingRequested?.Invoke();

    /// <summary>Opens the You tab and puts the cursor on the name. Posted, so a window just opened has loaded and the
    /// tab's page has been built.</summary>
    public void ShowYou() => ShowYou(() => OwnerNameBox);

    /// <summary>The same, with the cursor in the address box ("Set up" on Now).</summary>
    public void ShowAddresses() => ShowYou(() => AddressesBox.InputBox);

    private void ShowYou(Func<TextBox> target)
    {
        _vm.SelectedTab = SettingsTab.You;
        Shell.DeferredFocus.InActiveWindow(this, () =>
        {
            var box = target();
            box.BringIntoView();
            Keyboard.Focus(box);
        }, DispatcherPriority.Background);
    }

    /// <summary>Opens on the Updates tab (the sidebar's "Update available" pill).</summary>
    public void ShowUpdates() => _vm.SelectedTab = SettingsTab.UpdatesAndSetup;

    /// <summary>Opens Categories and focuses the New category box ("Manage categories…").</summary>
    public void ShowCategories()
    {
        _vm.SelectedTab = SettingsTab.Categories;
        Shell.DeferredFocus.InActiveWindow(this, () => { NewCategoryBox.BringIntoView(); Keyboard.Focus(NewCategoryBox); }, DispatcherPriority.Background);
    }

    /// <summary>Up/Down (and Left/Right, Home and End) move along the left nav rail and wrap; with Ctrl, Alt or Shift
    /// held they are left alone. Ctrl+Tab and Ctrl+Shift+Tab are the TabControl's own (it also moves focus to the tab
    /// it selects).</summary>
    private void OnTabsKey(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is not TabItem || e.Handled || Keyboard.Modifiers != ModifierKeys.None) return;
        var count = Tabs.Items.Count;
        var to = e.Key switch
        {
            Key.Up or Key.Left => (Tabs.SelectedIndex + count - 1) % count,
            Key.Down or Key.Right => (Tabs.SelectedIndex + 1) % count,
            Key.Home => 0,
            Key.End => count - 1,
            _ => -1,
        };
        if (to < 0) return;
        e.Handled = true;
        Tabs.SelectedIndex = to;
        (Tabs.ItemContainerGenerator.ContainerFromIndex(to) as TabItem)?.Focus();
    }

    /// <summary>A new tab's page starts at the top, not wherever the last one was scrolled to.</summary>
    private void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        // Selection changes of controls inside a tab bubble up here too.
        if (e.OriginalSource == Tabs) (Tabs.Template.FindName("PART_Page", Tabs) as ScrollViewer)?.ScrollToTop();
    }

    /// <summary>False when there is no task store to show notes from.</summary>
    public bool CanShowMemory { set => MemoryButton.IsEnabled = value; }

    private void OnMemory(object sender, RoutedEventArgs e) => MemoryRequested?.Invoke();

    /// <summary>The wheel over a box inside the page that has nothing more to scroll that way (the subfolder list, a
    /// path) scrolls the page, instead of the inner ScrollViewer taking it and the page standing still.</summary>
    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (Tabs.Template.FindName("PART_Page", Tabs) is not ScrollViewer page
            || !PassesWheelToPage(e.OriginalSource as DependencyObject, page, e.Delta)) return;
        e.Handled = true;
        page.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent, Source = page });
    }

    /// <summary>True when the wheel at <paramref name="source"/> should scroll <paramref name="page"/>: the source is
    /// inside the page, under at least one inner ScrollViewer, and none of those can scroll that way. False for the page
    /// itself, for a box that can still scroll, and for anything outside the page, such as an open drop-down's list
    /// (a popup: its tree ends without reaching the page).</summary>
    public static bool PassesWheelToPage(DependencyObject? source, ScrollViewer page, int delta)
    {
        var nested = false;
        for (var d = source; d is not null;
             d = d is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
        {
            if (d == page) return nested;
            if (d is not ScrollViewer inner) continue;
            if (delta < 0 ? inner.VerticalOffset < inner.ScrollableHeight : inner.VerticalOffset > 0) return false;
            nested = true;
        }
        return false;
    }

    /// <summary>The "Export tasks…" button.</summary>
    public event Action? ExportRequested;

    /// <summary>False when there is no task store to export from.</summary>
    public bool CanExport { set => ExportButton.IsEnabled = value; }

    private void OnExport(object sender, RoutedEventArgs e) => ExportRequested?.Invoke();

    private static HotkeyField? FieldOf(object sender) => (sender as FrameworkElement)?.DataContext as HotkeyField;

    private void OnRecord(object sender, RoutedEventArgs e)
    {
        if (FieldOf(sender) is not { } field) return;
        if (field.IsRecording) field.CancelRecording();
        else field.StartRecording();
    }

    private void OnRecordKey(object sender, KeyEventArgs e)
    {
        if (FieldOf(sender) is not { IsRecording: true } field) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        var win = Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin);
        // Tab and Shift+Tab still move on, so the field never traps the keyboard.
        if (key == Key.Tab && (mods == ModifierKeys.None || mods == ModifierKeys.Shift) && !win)
        {
            field.CancelRecording();
            return;
        }
        e.Handled = field.OnKeyDown(mods.HasFlag(ModifierKeys.Control), mods.HasFlag(ModifierKeys.Alt),
            mods.HasFlag(ModifierKeys.Shift), win, key.ToString());
    }

    /// <summary>LiveSetting alone isn't announced by Narrator; raise LiveRegionChanged when an error line changes.</summary>
    private void OnAnnounce(object? sender, DataTransferEventArgs e)
    {
        if (sender is not TextBlock { Text.Length: > 0 } text) return;
        LiveRegion.Post(text);
    }

    /// <summary>Read older mail: the start and the end are announced, not each page's count.</summary>
    private void OnAnnounceReadOlder(object? sender, DataTransferEventArgs e)
    {
        if (_vm.ReadOlder.Announce) OnAnnounce(sender, e);
    }

    private static string? BoundProperty(TextBox box) =>
        box.IsReadOnly ? null : box.GetBindingExpression(TextBox.TextProperty)?.ParentBinding.Path.Path;

    /// <summary>Enter commits the text box (they otherwise commit on leaving).</summary>
    private void OnTextKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        e.Handled = true;
    }

    private void OnTextFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox box && BoundProperty(box) is { } property) _vm.SetEditing(property, true);
    }

    /// <summary>Posted, so it runs after the box has committed on leaving. Switching to another app keeps logical
    /// focus, so the box wouldn't commit: commit it here, so a reload meanwhile can't overwrite the text.</summary>
    private void OnTextBlur(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox box && BoundProperty(box) is { } property)
        {
            if (e.NewFocus is null) box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            Dispatcher.BeginInvoke(() => _vm.SetEditing(property, false), DispatcherPriority.Input);
        }
    }

    /// <summary>Esc closes the window, unless a shortcut field is recording (there Esc cancels the recording) or a
    /// box holds text that isn't saved yet: the first Esc puts the saved text back, the next one closes.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape || _vm.Hotkeys.Any(h => h.IsRecording)) return;
        e.Handled = true;
        if (Keyboard.FocusedElement is TextBox box && RestoreSavedText(box)) return;
        Close();
    }

    /// <summary>Undoes what was typed in a name, address, or role box. False when the box holds nothing unsaved.</summary>
    private bool RestoreSavedText(TextBox box)
    {
        if (box.DataContext is ChipList list) return list.RestoreDraft();
        if (box == OwnerNameBox && _vm.RestoreOwnerName(box.Text) is { } saved)
        {
            box.Text = saved;
            box.CaretIndex = saved.Length;
            return true;
        }
        if (box == MyRoleBox && _vm.RestoreMyRole(box.Text) is { } savedRole)
        {
            box.Text = savedRole;
            box.CaretIndex = savedRole.Length;
            return true;
        }
        return false;
    }

    private void OnRecordLostFocus(object sender, KeyboardFocusChangedEventArgs e) => FieldOf(sender)?.CancelRecording();

    private void OnNewCategoryKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !_vm.AddCategoryCommand.CanExecute(null)) return;
        _vm.AddCategoryCommand.Execute(null);
        e.Handled = true;
    }

    private void OnUsuallyMineKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (_vm.AddUsuallyMineCommand.CanExecute(null)) _vm.AddUsuallyMineCommand.Execute(null);
        e.Handled = true;
    }

    private void OnUsuallyNotMineKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (_vm.AddUsuallyNotMineCommand.CanExecute(null)) _vm.AddUsuallyNotMineCommand.Execute(null);
        e.Handled = true;
    }

    private void OnRenameCategoryKey(object sender, KeyEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CategoryRow row) return;
        if (e.Key == Key.Enter) { _vm.SaveRenameCategoryCommand.Execute(row); e.Handled = true; }
        else if (e.Key == Key.Escape) { _vm.CancelRenameCategoryCommand.Execute(row); e.Handled = true; }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // A text box commits on losing focus; commit the one being typed in, then save straight away.
        (Keyboard.FocusedElement as TextBox)?.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        // An address that isn't one would be dropped without a word: keep the window open once, with it back in its box.
        if (_vm.HoldCloseForAddress(quitting: Application.Current is App { IsQuitting: true }))
        {
            e.Cancel = true;
            Shell.DeferredFocus.InActiveWindow(this, () =>
            {
                AddressesBox.BringIntoView();
                AddressesBox.InputBox.Focus();
                AddressesBox.InputBox.CaretIndex = AddressesBox.InputBox.Text.Length;
            }, DispatcherPriority.Background);
            return;
        }
        _vm.Flush();
        if (Shell.ScreenPlacement.UserHeight(this) is { } dragged) _lastHeight = dragged;
        base.OnClosing(e);
    }
}
