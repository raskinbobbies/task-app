using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace TaskApp.App.Shell;

/// <summary>
/// One press, one action. WPF clicks a focused or default button again on every repeat of a held Enter, and focus moves to
/// the next card's button after each one: holding Enter would keep or dismiss a row of proposals, or go Back from a page and
/// start the timer on Now. Letting go and pressing again still works.
/// </summary>
internal static class HeldKeys
{
    /// <summary>Drops the repeats of Enter and Space that could press something under <paramref name="root"/>. Typing in a box
    /// is left alone.</summary>
    public static void IgnoreRepeats(UIElement root) => root.PreviewKeyDown += (_, e) =>
    {
        if (e.IsRepeat && Presses(e.Key, Keyboard.Modifiers, Keyboard.FocusedElement)) e.Handled = true;
    };

    /// <summary>Whether the key would press a button or menu item with focus on <paramref name="focused"/>. Enter reaches the
    /// default button from anywhere but a box that takes it as a new line.</summary>
    public static bool Presses(Key key, ModifierKeys modifiers, IInputElement? focused) => key switch
    {
        Key.Enter => !(focused is TextBox { AcceptsReturn: true, IsReadOnly: false } && modifiers is ModifierKeys.None or ModifierKeys.Shift),
        Key.Space => focused is ButtonBase or MenuItem,
        _ => false,
    };
}
