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
        var toggles = doc.Descendants(XName.Get("ToggleButton", P)).ToList();
        var texts = doc.Descendants(XName.Get("TextBlock", P)).ToList();

        Assert.DoesNotContain(texts, t => (string?)t.Attribute("AutomationProperties.AutomationId") == "Copilot.ClipboardNote");
        Assert.DoesNotContain(buttons, b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.Card.DoneForNow");
        Assert.DoesNotContain(doc.Descendants(), e => e.Name.LocalName == "TriageSwitcher");

        var readyTitle = texts.Single(t => (string?)t.Attribute("AutomationProperties.AutomationId") == "Copilot.Ready.Title");
        Assert.Equal("Pull asks from Teams & meetings", (string?)readyTitle.Attribute("Text"));
        var readySubtitle = texts.Single(t => (string?)t.Attribute("AutomationProperties.AutomationId") == "Copilot.Ready.Subtitle");
        Assert.Equal("Copy today's prompt into M365 Copilot, then paste its answer back here.", (string?)readySubtitle.Attribute("Text"));
        Assert.Contains(texts, t => (string?)t.Attribute("AutomationProperties.AutomationId") == "Copilot.LastImport");

        var borders = doc.Descendants(XName.Get("Border", P)).ToList();
        var importCard = borders.Single(b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.ImportCard");
        var stepStrip = borders.Single(b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.Steps");
        Assert.Equal("540", (string?)importCard.Attribute("Width"));
        Assert.Equal("540", (string?)stepStrip.Attribute("Width"));

        var copy = buttons.Single(b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.Copy");
        Assert.Equal("{StaticResource CopyActionButton}", (string?)copy.Attribute("Style"));
        Assert.Equal("{Binding CopyButtonLabel}", (string?)copy.Attribute("Content"));
        Assert.Equal("{StaticResource Icon.Copy}", (string?)copy.Attribute(ButtonIconData));

        var paste = buttons.Single(b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.Paste");
        Assert.Equal("{StaticResource PasteActionButton}", (string?)paste.Attribute("Style"));
        Assert.Equal("Paste reply", (string?)paste.Attribute("Content"));
        Assert.Equal("{StaticResource Icon.ClipboardPaste}", (string?)paste.Attribute(ButtonIconData));
        Assert.Equal("Paste reply (Ctrl+V)", (string?)paste.Attribute("ToolTip"));

        var promptToggle = toggles.Single(t => (string?)t.Attribute("AutomationProperties.AutomationId") == "Copilot.TogglePrompt");
        Assert.Equal("{StaticResource Button.Link}", (string?)promptToggle.Attribute("Style"));
        Assert.Equal("{Binding ShowPromptText, Mode=TwoWay}", (string?)promptToggle.Attribute("IsChecked"));
        Assert.Equal("{Binding PromptToggleLabel}", (string?)promptToggle.Attribute("Content"));

        var promptBox = doc.Descendants(XName.Get("TextBox", P))
            .Single(t => (string?)t.Attribute("AutomationProperties.AutomationId") == "Copilot.Prompt");
        Assert.Equal("{Binding ShowPromptText, Converter={StaticResource Show}}", (string?)promptBox.Attribute("Visibility"));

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

    [Fact]
    public void Ask_Copilot_triage_copy_matches_email_triage_language()
    {
        var doc = Load("Copilot/CopilotView.xaml");
        var buttons = doc.Descendants(XName.Get("Button", P)).ToList();

        var dismiss = buttons.Single(b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.Card.Dismiss");
        Assert.Equal("Not for me", (string?)dismiss.Attribute("Content"));
        Assert.Equal("Not for me", (string?)dismiss.Attribute("ToolTip"));

        var done = buttons.Single(b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.Done");
        Assert.Equal("{StaticResource Button.Ghost}", (string?)done.Attribute("Style"));
        Assert.Equal("Done", (string?)done.Attribute("Content"));
        Assert.Equal("Already done (D)", (string?)done.Attribute("ToolTip"));
        Assert.Equal("Already done", (string?)done.Attribute("AutomationProperties.Name"));

        var skip = buttons.Single(b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.Card.Skip");
        Assert.Equal("Skip", (string?)skip.Attribute("Content"));
        Assert.Equal("Already handled — skip and don't show again", (string?)skip.Attribute("ToolTip"));

        var keepAnyway = buttons.Single(b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.Card.AddAnyway");
        Assert.Equal("Keep anyway", (string?)keepAnyway.Attribute("Content"));
        Assert.Equal("Keep it as a new task anyway", (string?)keepAnyway.Attribute("ToolTip"));

        var skipRest = buttons.Single(b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.DismissRest");
        Assert.Equal("Skip the rest", (string?)skipRest.Attribute("Content"));
        Assert.Equal("Skip every task still waiting", (string?)skipRest.Attribute("ToolTip"));

        var back = buttons.Single(b => (string?)b.Attribute("AutomationProperties.AutomationId") == "Copilot.BackToProposals");
        Assert.Equal("Back to tasks", (string?)back.Attribute("Content"));

        var card = doc.Descendants(XName.Get("Border", P)).Single(b => (string?)b.Attribute("DataContext") == "{Binding Current}");
        Assert.Equal("Copilot task", (string?)card.Attribute("AutomationProperties.Name"));

        var allDone = doc.Descendants(XName.Get("TextBlock", P))
            .Single(t => (string?)t.Attribute("AutomationProperties.AutomationId") == "Copilot.AllDone");
        Assert.Equal("All sorted.", (string?)allDone.Attribute("Text"));

        foreach (var attr in doc.Descendants().SelectMany(e => e.Attributes())
            .Where(a => a.Name.LocalName is "Content" or "Text" or "ToolTip" or "Name"))
        {
            Assert.DoesNotContain("proposal", attr.Value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("propose", attr.Value, StringComparison.OrdinalIgnoreCase);
        }
    }
}
