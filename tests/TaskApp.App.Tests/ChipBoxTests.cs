using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TaskApp.App.Controls;
using TaskApp.Ui.Settings;

namespace TaskApp.App.Tests;

/// <summary>The chip box's events, raised by hand: no window, no focus and no clipboard.</summary>
public class ChipBoxTests
{
    [Fact]
    public void Its_own_menu_does_not_turn_the_typed_text_into_a_chip_but_leaving_does() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var list = new ChipList();
        var box = new ChipBox { DataContext = list };
        var item = new MenuItem();
        var menu = new ContextMenu { Items = { item }, PlacementTarget = box.InputBox };
        list.Draft = "jane_d";

        LoseFocusTo(box, menu);
        LoseFocusTo(box, item);
        Assert.Equal("jane_d", list.Draft);
        Assert.Empty(list.Chips);

        menu.PlacementTarget = new TextBox(); // the shared menu, opened on another box
        LoseFocusTo(box, menu);
        Assert.Equal(["jane_d"], list.Values);

        list.Draft = "sam";
        LoseFocusTo(box, null); // another app
        Assert.Equal(["jane_d", "sam"], list.Values);
        return true;
    });

    [Fact]
    public void A_paste_of_several_lines_reaches_the_box_as_one_line() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var box = new ChipBox { DataContext = new ChipList() };
        var paste = new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText, "a@example.com\r\nb@example.com"), false, DataFormats.UnicodeText);

        box.InputBox.RaiseEvent(paste);

        Assert.False(paste.CommandCancelled);
        Assert.Equal("a@example.com,b@example.com", paste.DataObject.GetData(DataFormats.UnicodeText));
        return true;
    });

    private static void LoseFocusTo(ChipBox box, IInputElement? next) =>
        box.InputBox.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, box.InputBox, next) { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
}
