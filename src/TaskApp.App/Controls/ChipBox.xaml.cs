using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using TaskApp.Ui.Settings;

namespace TaskApp.App.Controls;

/// <summary>The view of a <see cref="ChipList"/> (the DataContext): chips and a text box in one field. The logic is in the list.</summary>
public partial class ChipBox : UserControl
{
    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.Register(
        nameof(Placeholder), typeof(string), typeof(ChipBox), new PropertyMetadata("", (d, e) => Controls.Placeholder.SetText(((ChipBox)d).Input, (string)e.NewValue)));

    public ChipBox()
    {
        InitializeComponent();
        // A chip's button took the focus and is about to vanish (or hand its text to the box): the box gets it.
        AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler((_, e) =>
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is not Chip) return;
            Dispatcher.BeginInvoke(() =>
            {
                Input.Focus();
                Input.CaretIndex = Input.Text.Length;
            }, System.Windows.Threading.DispatcherPriority.Input);
        }));
        Loaded += (_, _) =>
        {
            // The control carries the id and the name of the field; the box inside is "<id>.Input", named the same.
            if (AutomationProperties.GetAutomationId(this) is { Length: > 0 } id)
                AutomationProperties.SetAutomationId(Input, id + ".Input");
            AutomationProperties.SetName(Input, AutomationProperties.GetName(this));
            AutomationProperties.SetName(Chips, AutomationProperties.GetName(this) + ", entries"); // a named list
        };
    }

    /// <summary>Faint text in the empty box ("e.g. Lex").</summary>
    public string Placeholder { get => (string)GetValue(PlaceholderProperty); set => SetValue(PlaceholderProperty, value); }

    /// <summary>The box, for focusing it.</summary>
    public TextBox InputBox => Input;

    /// <summary>LiveSetting alone isn't announced by Narrator: raise LiveRegionChanged when the line changes.</summary>
    private void OnSaid(object? sender, DataTransferEventArgs e)
    {
        if (Said.Text.Length == 0) return;
        Dispatcher.BeginInvoke(() =>
            System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(Said)?
                .RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    private ChipList? List => DataContext as ChipList;

    /// <summary>A click on the field around the chips (not on a chip) puts the caret at the end of the box.</summary>
    private void OnFieldClick(object sender, MouseButtonEventArgs e)
    {
        if (Input.IsKeyboardFocused || !Input.IsEnabled) return;
        Input.Focus();
        Input.CaretIndex = Input.Text.Length;
        e.Handled = true;
    }

    private void OnInputKey(object sender, KeyEventArgs e)
    {
        if (List is not { } list) return;
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            list.CommitDraft();
            e.Handled = true;
        }
        else if (e.Key == Key.Back && Keyboard.Modifiers == ModifierKeys.None && Input.Text.Length == 0 && list.RemoveLast())
        {
            Input.CaretIndex = Input.Text.Length;
            e.Handled = true;
        }
    }

    /// <summary>Leaving the box (to another control or another app) keeps what was typed, as a chip. Its own right-click
    /// menu is not leaving: the menu gives the focus back when it closes.</summary>
    private void OnInputLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!IsOwnMenu(e.NewFocus)) List?.CommitDraft();
    }

    /// <summary>The menu (or an item in it) that is open on the box. All text boxes share one menu, so its target counts.</summary>
    private bool IsOwnMenu(IInputElement? focus)
    {
        var at = focus as DependencyObject;
        while (at is not null and not System.Windows.Controls.ContextMenu) at = LogicalTreeHelper.GetParent(at);
        return at is System.Windows.Controls.ContextMenu menu && menu.PlacementTarget == Input;
    }

    /// <summary>A one-line box keeps only the first line of a paste, so line breaks become commas before it sees them.</summary>
    private void OnInputPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText, autoConvert: true) is string text && ChipList.OneLine(text) is var line && line != text)
            e.DataObject = new DataObject(DataFormats.UnicodeText, line);
    }
}
