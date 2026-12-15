using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace TaskApp.App.Xaml.Tests;

/// <summary>
/// Placeholders come from the shared TextBox template (<c>ui:Placeholder.Text</c>), never from a TextBlock laid over a
/// box by hand: hand-placed ones drifted off the caret (owner report 2026-12-14). The rendered check, at 100/125/150 %,
/// is <c>TextBoxPlaceholderTests</c> in TaskApp.App.Tests (Windows).
/// </summary>
public class TextBoxPlaceholderXamlTests
{
    private const string X = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string Xx = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static string AppDir([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "TaskApp.App"));

    private static XElement TextBoxTemplate()
    {
        var doc = XDocument.Load(Path.Combine(AppDir(), "Styles", "Controls.xaml"));
        var style = doc.Root!.Elements(XName.Get("Style", X))
            .Single(s => s.Attribute("TargetType")?.Value == "TextBox" && s.Attribute(XName.Get("Key", Xx)) is null);
        return style.Descendants(XName.Get("ControlTemplate", X)).Single();
    }

    private static XElement Named(XElement root, string name) =>
        root.Descendants().Single(e => e.Attribute(XName.Get("Name", Xx))?.Value == name);

    [Fact]
    public void The_placeholder_and_the_text_take_their_inset_from_the_one_Padding()
    {
        var template = TextBoxTemplate();
        var host = Named(template, "PART_ContentHost");
        var hint = Named(template, "Placeholder");
        // TextBox hands its Padding to PART_ContentHost (a ScrollViewer, whose template applies it): a Margin here would
        // apply it twice. The placeholder takes the same Padding, plus the text view's own 2 px.
        Assert.Null(host.Attribute("Margin"));
        Assert.Equal("{TemplateBinding Padding}", hint.Attribute("Margin")?.Value);
        Assert.Equal("2,0", hint.Attribute("Padding")?.Value);
        Assert.Same(host.Parent, hint.Parent);
        // The host stays stretched (clicks below the text reach it); a centred box centres both.
        Assert.Null(host.Attribute("VerticalAlignment"));
        Assert.Equal("{TemplateBinding VerticalContentAlignment}", hint.Attribute("VerticalAlignment")?.Value);
        Assert.Contains(template.Descendants(XName.Get("Trigger", X)), t =>
            t.Attribute("Property")?.Value == "VerticalContentAlignment" && t.Attribute("Value")?.Value == "Center" &&
            t.Elements().Any(s => s.Attribute("TargetName")?.Value == "PART_ContentHost" && s.Attribute("Property")?.Value == "VerticalAlignment"
                && s.Attribute("Value")?.Value == "Center"));
        foreach (var font in new[] { "FontFamily", "FontSize", "FontWeight", "FontStyle", "FontStretch" })
            Assert.Equal($"{{TemplateBinding {font}}}", hint.Attribute(font)?.Value);
    }

    [Fact]
    public void No_view_lays_its_own_placeholder_over_a_text_box()
    {
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(AppDir(), "*.xaml", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;
            var doc = XDocument.Load(file);
            foreach (var panel in doc.Descendants(XName.Get("Grid", X)))
            {
                var children = panel.Elements().ToList();
                if (children.Any(c => c.Name == XName.Get("TextBox", X)) &&
                    children.Any(c => c.Name == XName.Get("TextBlock", X) && c.Attribute("IsHitTestVisible")?.Value == "False"))
                    offenders.Add(Path.GetRelativePath(AppDir(), file));
            }
        }
        Assert.Empty(offenders);
    }
}
