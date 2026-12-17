using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using TaskApp.Ui.Sync;

namespace TaskApp.App.Status;

/// <summary>The status lines above the Now card. DataContext: <see cref="TaskApp.Ui.Sync.StatusViewModel"/>.</summary>
public partial class StatusView : UserControl
{
    public StatusView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is StatusViewModel old) old.PropertyChanged -= OnVmChanged;
            if (e.NewValue is StatusViewModel vm) vm.PropertyChanged += OnVmChanged;
        };
        GotKeyboardFocus += (_, e) => _focused = e.NewFocus as UIElement;
        IsKeyboardFocusWithinChanged += (_, e) => { if (!(bool)e.NewValue) OnFocusLeft(); };
    }

    private UIElement? _focused;

    /// <summary>
    /// The focused button went away (Pause when loading starts, "Show less" when the list stops overflowing, a line
    /// that cleared): move focus to the first button left here, else on to the next control (the Now card).
    /// Tabbing or clicking away leaves the old button visible, so that is left alone.
    /// </summary>
    private void OnFocusLeft()
    {
        var gone = _focused;
        _focused = null;
        if (!IsVisible) return; // the whole view went away (another page): nothing here to move focus to
        if (gone is null || (gone.IsVisible && IsAncestorOf(gone))) return;
        if (Keyboard.FocusedElement is UIElement now && now != Window.GetWindow(this) && now.IsVisible) return;
        Shell.DeferredFocus.InActiveWindow(this, FocusNext);
    }

    private void FocusNext()
    {
        if (FirstButton(this) is { } next) next.Focus();
        else MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
    }

    /// <summary>
    /// A ScrollViewer marks every wheel event handled, even with nothing to scroll. Pass it to the page unless the
    /// capped list can still scroll that way.
    /// </summary>
    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        var up = e.Delta > 0;
        var canScroll = DataContext is StatusViewModel { Scrolls: true } && Scroller.ScrollableHeight > 0
            && (up ? Scroller.VerticalOffset > 0 : Scroller.VerticalOffset < Scroller.ScrollableHeight);
        if (canScroll || Parent is not UIElement parent) return;
        e.Handled = true;
        parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent, Source = this });
    }

    /// <summary>"Pause": a menu under the button with the pause lengths (the app's own menu style). From the keyboard the
    /// first one takes focus, as in Now's menus.</summary>
    private void OnChoices(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: StatusLine { Choices: { } choices } } button) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var choice in choices)
        {
            var item = new MenuItem { Header = choice.Text, Command = choice.Command };
            AutomationProperties.SetAutomationId(item, choice.AutomationId);
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) return;
        // Not Keyboard.IsKeyDown: Space clicks on key-up.
        if (InputManager.Current.MostRecentInputDevice is KeyboardDevice) menu.Opened += (_, _) => (menu.Items[0] as MenuItem)?.Focus();
        // Choosing a length can take the Pause button away while the menu holds focus, so there is nothing to give it back to.
        menu.Closed += (_, _) => Shell.DeferredFocus.RepairIfLost(this, () => { FocusNext(); return null; });
        Shell.HeldKeys.IgnoreRepeats(menu); // the Enter that opened it, still held, must not choose the first length
        menu.IsOpen = true;
    }

    private static Button? FirstButton(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Button { IsVisible: true, IsEnabled: true, Focusable: true } b) return b;
            if (FirstButton(child) is { } found) return found;
        }
        return null;
    }

    private void OnVmChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(StatusViewModel.Announcement)) return;
        // After the binding has updated the text. Cleared (its line went away), maybe after an announcement in the same
        // dispatch: nothing to read.
        Dispatcher.BeginInvoke(() =>
        {
            if (string.IsNullOrEmpty(Announcer.Text)) return;
            (UIElementAutomationPeer.FromElement(Announcer) ?? UIElementAutomationPeer.CreatePeerForElement(Announcer))
                ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        });
    }

    public static IValueConverter NotNull { get; } = new Check(v => v is not null);
    public static IValueConverter TrueVisible { get; } = new Check(v => v is true ? Visibility.Visible : Visibility.Collapsed);
    public static IValueConverter NotNullVisible { get; } = new Check(v => v is not null ? Visibility.Visible : Visibility.Collapsed);

    private sealed class Check(Func<object?, object> convert) : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => convert(value);
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
