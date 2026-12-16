using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace TaskApp.App.Xaml.Tests;

/// <summary>Static XAML checks for the decluttered Ask Copilot screen and its ClipboardPaste icon.</summary>
public class CopilotViewXamlTests
{
    private const string P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private const string Ui = "clr-namespace:TaskApp.App.Controls";
    private static readonly XName Key = XName.Get("Key", X);
    private static readonly XName ButtonIconData = XName.Get("ButtonIcon.Data", Ui);

    private static string AppDir([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "TaskApp.App"));

    private static XDocument Load(string rel) => XDocument.Load(Path.Combine(AppDir(), rel));

    [Fact]
    public void ClipboardPaste_icon_is_defined_and_frozen()
    {
        var icons = Load("Assets/Icons/Icons.xaml");
        var paste = icons.Descendants(XName.Get("PathGeometry", P))
            .Single(g => (string?)g.Attribute(Key) == "Icon.ClipboardPaste");
        Assert.False(string.IsNullOrWhiteSpace((string?)paste.Attribute("Figures")));
        Assert.Equal("True", (string?)paste.Attributes().Single(a => a.Name.LocalName == "Freeze").Value);
    }

    [Fact]
    public void Ask_Copilot_has_unified_import_bar_icon_open_link_same_as_and_no_stop_button()
    {
        var doc = Load("Copilot/CopilotView.xaml");
        var buttons = doc.Descendants(XName.Get("Button", P)).ToList();
        var texts = doc.Descendants(XName.Get("TextBlock", P)).Select(t => (string?)t.Attribute("Text")).ToList();

        Assert.DoesNotContain("1. Copy prompt", texts);
        Assert.DoesNotContain("2. Paste answer", texts);
        Assert.DoesNotContain(buttons, b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.Card.DoneForNow");

        var copy = buttons.Single(b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.Copy");
        Assert.Equal("{StaticResource Button.Primary}", (string?)copy.Attribute("Style"));
        Assert.Equal("{StaticResource Icon.Copy}", (string?)copy.Attribute(ButtonIconData));

        var paste = buttons.Single(b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.Paste");
        Assert.Equal("{StaticResource Button.Secondary}", (string?)paste.Attribute("Style"));
        Assert.Equal("{StaticResource Icon.ClipboardPaste}", (string?)paste.Attribute(ButtonIconData));
        Assert.Equal("Paste answer (Ctrl+V)", (string?)paste.Attribute("ToolTip"));

        var open = buttons.Single(b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.Card.Open");
        Assert.Equal("{StaticResource Button.Icon}", (string?)open.Attribute("Style"));
        Assert.Equal("{StaticResource Icon.ExternalLink}", (string?)open.Attribute(ButtonIconData));
        Assert.Equal("{Binding OpenLabel}", (string?)open.Attribute("ToolTip"));
        Assert.Equal("{Binding OpenLabel}", (string?)open.Attribute("AutomationProperties.Name"));
        Assert.Equal("Right", (string?)open.Attribute("DockPanel.Dock"));

        var sameAs = buttons.Single(b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.Card.SameAs");
        Assert.Equal("{StaticResource Button.Link}", (string?)sameAs.Attribute("Style"));
        Assert.Equal("Left", (string?)sameAs.Attribute("HorizontalAlignment"));

        var pasteAnother = buttons.Single(b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.Card.PasteAnother");
        Assert.Equal("{StaticResource Button.Link}", (string?)pasteAnother.Attribute("Style"));
        Assert.Equal("Paste another", (string?)pasteAnother.Attribute("Content"));
        Assert.Equal("{StaticResource Icon.ClipboardPaste}", (string?)pasteAnother.Attribute(ButtonIconData));

        // Unconfirmed SharePoint host confirmation buttons remain intact.
        Assert.Contains(buttons, b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.Card.HostYes");
        Assert.Contains(buttons, b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.Card.HostNo");
    }
}
