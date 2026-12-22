using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace TaskApp.App.Xaml.Tests;

/// <summary>Static XAML checks for button clickability surfaces and clickable task-row affordances.</summary>
public class ClickabilityXamlTests
{
    private const string P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XName Key = XName.Get("Key", X);
    private static readonly XName Name = XName.Get("Name", X);

    private static string AppDir([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "TaskApp.App"));

    private static XDocument Load(string rel) => XDocument.Load(Path.Combine(AppDir(), rel));
    private static XElement Style(XDocument doc, string key) => doc.Descendants(XName.Get("Style", P)).Single(s => (string?)s.Attribute(Key) == key);
    private static Dictionary<string, string?> Setters(XElement style) =>
        style.Elements(XName.Get("Setter", P)).ToDictionary(s => (string)s.Attribute("Property")!, s => (string?)s.Attribute("Value"));

    [Fact]
    public void Checked_mail_uses_explicit_accessible_actions_in_a_shared_bottom_panel()
    {
        var doc = Load("Rituals/TriageView.xaml");
        var row = doc.Descendants().Single(e => (string?)e.Attribute("DataType") == "{x:Type rituals:TriageViewModel+CheckedRow}");
        var buttons = row.Descendants(XName.Get("Button", P)).ToArray();
        Assert.Equal(new[]
        {
            "{Binding ReadAutomationName}",
            "{Binding Subject, StringFormat='Open in Outlook - {0}'}",
            "{Binding Subject, StringFormat='Add as task - {0}'}"
        },
            buttons.Select(b => (string?)b.Attribute("AutomationProperties.Name")));
        Assert.Equal("ReadChecked", (string?)buttons[0].Attribute("Click"));
        Assert.Equal("PromoteChecked", (string?)buttons[2].Attribute("Click"));
        Assert.All(buttons, b =>
        {
            Assert.Null(b.Attribute("Visibility"));
            Assert.Null(b.Attribute("IsTabStop"));
        });
        Assert.Equal("{StaticResource Button.Icon}", (string?)buttons[1].Attribute("Style"));
        Assert.Equal("{StaticResource Icon.ExternalLink}", (string?)buttons[1].Attribute(XName.Get("ButtonIcon.Data", "clr-namespace:TaskApp.App.Controls")));
        Assert.Equal("OpenChecked", (string?)buttons[1].Attribute("Click"));
        Assert.DoesNotContain(row.Descendants().Attributes(), a => a.Name.LocalName.StartsWith("Mouse"));
        var scroll = doc.Descendants().Single(e => (string?)e.Attribute(Name) == "CheckedScroll");
        Assert.Contains(scroll.Ancestors(), e => (string?)e.Attribute("DockPanel.Dock") == "Bottom");
        Assert.DoesNotContain(scroll.Ancestors(), e => (string?)e.Attribute(Name) is "Pair" or "EmptyState");
        var bar = doc.Descendants().Single(e => (string?)e.Attribute(Name) == "CheckedBar");
        Assert.Equal("Bottom", (string?)bar.Attribute("DockPanel.Dock"));
        Assert.DoesNotContain(bar.Ancestors(), e => e.Name.LocalName == "ScrollViewer" || (string?)e.Attribute(Name) == "CheckedPanel");
        Assert.Contains(bar.Descendants(), e => (string?)e.Attribute(Name) == "CheckedUndo");
        // No group's "Mark read" on the right, where the rows' Read is.
        foreach (var header in new[] { "DayHeaderItem", "FilteredHeaderItem" })
        {
            var template = doc.Descendants().Single(e => (string?)e.Attribute("DataType") == $"{{x:Type rituals:TriageViewModel+{header}}}");
            Assert.DoesNotContain(template.Descendants(), e => (string?)e.Attribute("DockPanel.Dock") == "Right");
            Assert.Equal("{Binding MarkReadAutomationName}",
                (string?)template.Descendants(XName.Get("Button", P)).Single().Attribute("AutomationProperties.Name"));
        }
    }

    [Theory]
    [InlineData("Button.Ghost")]
    [InlineData("Button.Ghost.Small")]
    public void Ghost_buttons_have_resting_surface_hairline_border_and_hover_stroke(string key)
    {
        var style = Style(Load("Styles/Controls.xaml"), key);
        var setters = Setters(style);
        Assert.Equal("{DynamicResource Brush.ButtonBg}", setters["Background"]);
        Assert.Equal("{DynamicResource Brush.ButtonBorder}", setters["BorderBrush"]);
        Assert.Equal("{DynamicResource Brush.Ink}", setters["Foreground"]);
        Assert.Contains(style.Descendants(XName.Get("Setter", P)),
            s => (string?)s.Attribute("Property") == "BorderBrush" && (string?)s.Attribute("Value") == "{DynamicResource Brush.Stroke}");
    }

    [Fact]
    public void Derived_link_and_caption_styles_keep_expected_hierarchy_and_surfaces()
    {
        var doc = Load("Styles/Controls.xaml");
        Assert.Equal("{StaticResource Button.Subtle}", (string?)Style(doc, "Button.Quiet").Attribute("BasedOn"));
        Assert.Equal("{StaticResource Button.Subtle}", (string?)Style(doc, "Button.Icon").Attribute("BasedOn"));
        Assert.Equal("{StaticResource Button.Icon}", (string?)Style(doc, "Button.Icon.Danger").Attribute("BasedOn"));
        Assert.Equal("{StaticResource Button.Subtle}", (string?)Style(doc, "Button.Subtle.Danger").Attribute("BasedOn"));

        var back = Style(doc, "Button.Back");
        var backSetters = Setters(back);
        Assert.Equal("{StaticResource Button.Secondary}", (string?)back.Attribute("BasedOn"));
        Assert.Equal("{DynamicResource Brush.Muted}", backSetters["Foreground"]);
        Assert.Equal("Transparent", backSetters["Background"]);
        Assert.Equal("Transparent", backSetters["BorderBrush"]);
        Assert.Equal("0,0,0,10", backSetters["Margin"]);
        Assert.Contains(back.Descendants(XName.Get("Setter", P)),
            s => (string?)s.Attribute("Property") == "Background" && (string?)s.Attribute("Value") == "{DynamicResource Brush.ControlFill}");
        Assert.Contains(back.Descendants(XName.Get("Setter", P)),
            s => (string?)s.Attribute("Property") == "Foreground" && (string?)s.Attribute("Value") == "{DynamicResource Brush.Ink}");

        var link = Style(doc, "Button.Link");
        var linkSetters = Setters(link);
        Assert.Equal("{StaticResource Button.Secondary}", (string?)link.Attribute("BasedOn"));
        Assert.Equal("{DynamicResource Brush.Accent}", linkSetters["Foreground"]);
        Assert.Equal("Transparent", linkSetters["Background"]);
        Assert.Equal("Transparent", linkSetters["BorderBrush"]);
        Assert.Contains(link.Descendants(XName.Get("Setter", P)),
            s => (string?)s.Attribute("Property") == "Background" && (string?)s.Attribute("Value") == "{DynamicResource Brush.AccentSoft}");

        foreach (var key in new[] { "Button.Caption", "Button.Caption.Close" })
        {
            var setters = Setters(Style(doc, key));
            Assert.DoesNotContain("Background", setters.Keys);
            Assert.DoesNotContain("BorderBrush", setters.Keys);
        }
    }

    [Fact]
    public void Clickable_task_rows_have_hand_cursor_hover_surface_and_clean_drag_reorder_on_Today()
    {
        var plan = Load("Plan/PlanView.xaml");
        Assert.Equal("{StaticResource Button.Row}", (string?)Style(plan, "TaskRowButton").Attribute("BasedOn"));
        Assert.Equal("{StaticResource Button.Row}", (string?)Style(plan, "DoneRowButton").Attribute("BasedOn"));
        var row = plan.Descendants(XName.Get("DataTemplate", P)).Single(t => (string?)t.Attribute(Key) == "Row");
        var doneRow = plan.Descendants(XName.Get("DataTemplate", P)).Single(t => (string?)t.Attribute(Key) == "DoneRow");
        Assert.DoesNotContain(row.Descendants(), e => (string?)e.Attribute(Name) == "TaskChevron" || (string?)e.Attribute("Data") == "{StaticResource Icon.ChevronRight}");
        Assert.DoesNotContain(doneRow.Descendants(), e => (string?)e.Attribute(Name) == "DoneChevron" || (string?)e.Attribute("Data") == "{StaticResource Icon.ChevronRight}");
        Assert.DoesNotContain(row.Descendants(XName.Get("Button", P)),
            b => ((string?)b.Attribute("Command"))?.Contains("MoveTask") == true);

        foreach (var lineName in new[] { "DropLineTop", "DropLineBottom" })
        {
            var line = row.Descendants(XName.Get("Border", P)).Single(b => (string?)b.Attribute(Name) == lineName);
            Assert.Equal("2", (string?)line.Attribute("Height"));
            Assert.Equal("{DynamicResource Brush.Accent}", (string?)line.Attribute("Background"));
            Assert.Equal("Collapsed", (string?)line.Attribute("Visibility"));
        }
        foreach (var listName in new[] { "ScheduleLines", "WontFitLines" })
        {
            var list = plan.Descendants(XName.Get("ItemsControl", P)).Single(c => (string?)c.Attribute(Name) == listName);
            Assert.Equal("True", (string?)list.Attribute("AllowDrop"));
        }

        var wideRow = Style(Load("Now/AllTasksView.xaml"), "WideRow");
        Assert.Equal("Hand", Setters(wideRow)["Cursor"]);
        Assert.Contains(wideRow.Descendants(XName.Get("Setter", P)),
            s => (string?)s.Attribute("TargetName") == "Chrome" && (string?)s.Attribute("Property") == "Background" && (string?)s.Attribute("Value") == "{DynamicResource Brush.ControlFill}");

        var weekButtons = Load("Week/WeekView.xaml").Descendants(XName.Get("Button", P))
            .Where(b => ((string?)b.Attribute("Command"))?.Contains("OpenTaskCommand") == true).ToList();
        Assert.Equal(2, weekButtons.Count);
        Assert.All(weekButtons, b => Assert.Equal("{StaticResource Button.Row}", (string?)b.Attribute("Style")));
    }
}
