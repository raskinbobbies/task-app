using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace TaskApp.App.Shell;

/// <summary>
/// Moves keyboard focus once queued input has run, but only while the view's window is still the active one.
/// <see cref="Keyboard.Focus"/> on an element of an inactive window calls Win32 SetFocus, which activates that window:
/// a focus move queued by the main window's Activated handler, run after a shortcut had opened quick capture, took the
/// activation back and quick capture hid itself (its click-away rule).
/// </summary>
internal static class DeferredFocus
{
    public static void InActiveWindow(DependencyObject view, IInputElement target) =>
        InActiveWindow(view, () => Keyboard.Focus(target));

    /// <summary>Runs <paramref name="moveFocus"/> later, on the same terms: for a target only known then. A later
    /// <paramref name="priority"/> (Background) waits for layout, when the target is a control the change just
    /// created.</summary>
    public static void InActiveWindow(DependencyObject view, Action moveFocus,
        DispatcherPriority priority = DispatcherPriority.Input) =>
        view.Dispatcher.BeginInvoke(() =>
        {
            if (Window.GetWindow(view)?.IsActive == true) moveFocus();
        }, priority);

    /// <summary>Once layout has run, focuses <paramref name="target"/> if <paramref name="view"/> shows and keyboard focus is
    /// gone (<see cref="IsLost"/>): the button that had it hid, or the window came back with nothing focused. A focus that is
    /// still somewhere useful is left alone. The check and the move are one step: a move queued after the check could take
    /// focus from a box clicked in between. A null target moves nothing.</summary>
    public static void RepairIfLost(UIElement view, Func<IInputElement?> target) =>
        InActiveWindow(view, () =>
        {
            if (view.IsVisible && IsLost(Keyboard.FocusedElement) && target() is { } to) Keyboard.Focus(to);
        }, DispatcherPriority.Loaded);

    /// <summary>Whether focus can go back to <paramref name="element"/> in <paramref name="view"/>: a button that was only
    /// disabled while its command ran.</summary>
    public static bool CanReturnTo(UIElement? element, UIElement view) =>
        element is { IsVisible: true, IsEnabled: true } && view.IsAncestorOf(element);

    /// <summary>No useful keyboard focus: none, a window itself, or an element no longer shown. Letter keys and Esc reach a
    /// screen only from inside it. A content element (a Hyperlink) has no visibility of its own and counts as kept.</summary>
    public static bool IsLost(IInputElement? focused) => focused switch
    {
        null or Window => true,
        UIElement element => !element.IsVisible,
        _ => false,
    };
}
