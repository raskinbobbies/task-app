using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace TaskApp.App.Controls;

/// <summary>
/// Tells screen readers that a live region changed: <c>AutomationProperties.LiveSetting</c> alone never announces, WPF
/// raises nothing when bound text changes. Code calls <see cref="Raise"/> or <see cref="Post"/>; XAML sets
/// <c>Said</c> (what the line says), <c>When</c> (false while the line is not on screen), or both, and the region is
/// announced when what it says changes. What it already said when it was set up is not announced, nothing is announced
/// while it is on a hidden screen or tab or in a window in the tray, and a change of a percentage alone (a download) is not a change.
/// </summary>
public static partial class LiveRegion
{
    /// <summary>Not set. Unlike null, so that a binding that first gives null still counts as the starting text.</summary>
    private static readonly object Unset = new();

    public static readonly DependencyProperty SaidProperty = DependencyProperty.RegisterAttached(
        "Said", typeof(object), typeof(LiveRegion), new PropertyMetadata(Unset, OnChanged));

    public static readonly DependencyProperty WhenProperty = DependencyProperty.RegisterAttached(
        "When", typeof(object), typeof(LiveRegion), new PropertyMetadata(Unset, OnChanged));

    private static readonly DependencyProperty StateProperty =
        DependencyProperty.RegisterAttached("State", typeof(State), typeof(LiveRegion));

    public static object GetSaid(DependencyObject element) => element.GetValue(SaidProperty);
    public static void SetSaid(DependencyObject element, object value) => element.SetValue(SaidProperty, value);
    public static object GetWhen(DependencyObject element) => element.GetValue(WhenProperty);
    public static void SetWhen(DependencyObject element, object value) => element.SetValue(WhenProperty, value);

    /// <summary>For tests: every announcement, after it was raised.</summary>
    internal static event Action<UIElement>? Raised;

    /// <summary>Announces the region now; its text must already be in place.</summary>
    public static void Raise(UIElement element)
    {
        UIElementAutomationPeer.CreatePeerForElement(element)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        Raised?.Invoke(element);
    }

    /// <summary>Announces the region once bindings and layout have run.</summary>
    public static void Post(UIElement element) => element.Dispatcher.BeginInvoke(() => Raise(element), DispatcherPriority.Background);

    private sealed class State
    {
        public bool Queued, Started;
        public string? Last;
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element) return;
        if (element.GetValue(StateProperty) is not State state) element.SetValue(StateProperty, state = new State());
        // Emptied and filled again before the look (a retry that fails the same way) is still a change.
        if (Words(element) is null) state.Last = null;
        if (state.Queued) return; // one look after everything that changes together
        state.Queued = true;
        element.Dispatcher.BeginInvoke(() => Look(element, state), DispatcherPriority.Background);
    }

    private static void Look(UIElement element, State state)
    {
        state.Queued = false;
        var now = Words(element);
        var changed = state.Started && now != state.Last;
        state.Started = true;
        state.Last = now;
        if (changed && now is not null && OnScreen(element)) Raise(element);
    }

    private static string? Words(UIElement element)
    {
        if (GetWhen(element) is false) return null;
        var said = GetSaid(element);
        var text = said == Unset ? (element as TextBlock)?.Text : said as string;
        return string.IsNullOrEmpty(text) ? null : Percent().Replace(text, "%");
    }

    /// <summary>Nothing from here up is collapsed or an unselected tab, and the window isn't in the tray or
    /// minimised. A window that was never shown (no handle yet: tests) counts as on screen.</summary>
    private static bool OnScreen(DependencyObject? d)
    {
        for (; d is not null; d = LogicalTreeHelper.GetParent(d) ?? (d is Visual ? VisualTreeHelper.GetParent(d) : null))
        {
            if (d is Window window)
                return new WindowInteropHelper(window).Handle == IntPtr.Zero || MainWindow.IsSeen(window.IsVisible, window.WindowState);
            if (d is UIElement { Visibility: not Visibility.Visible } or TabItem { IsSelected: false }) return false;
        }
        return true;
    }

    [GeneratedRegex(@"\d+%")]
    private static partial Regex Percent();
}
