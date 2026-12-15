using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace TaskApp.App.Xaml.Tests;

/// <summary>The title bar of every app window, read as XML: Close is always there. The laptop that lost the title bar
/// off the top of its screen had no other way to close the window than Alt+F4.</summary>
public class WindowFrameTests
{
    private const string X = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XName Key = XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml");

    private static string AppDir([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "TaskApp.App"));

    private static XElement Style(string key) =>
        XDocument.Load(Path.Combine(AppDir(), "Styles", "Controls.xaml")).Descendants(XName.Get("Style", X))
            .Single(s => (string?)s.Attribute(Key) == key);

    /// <summary>The Window's own template: the one setter of every window style that draws a title bar.</summary>
    private static XElement Template(string windowStyle) =>
        Style(windowStyle).Elements(XName.Get("Setter", X)).Single(s => (string?)s.Attribute("Property") == "Template")
            .Descendants(XName.Get("ControlTemplate", X)).Single();

    private static IEnumerable<XElement> CloseButtons(XElement template) =>
        template.Descendants(XName.Get("Button", X)).Where(b => ((string?)b.Attribute("Command"))?.Contains("CloseWindowCommand") == true);

    [Fact]
    public void Window_Panel_draws_a_Close_button_that_nothing_hides()
    {
        var template = Template("Window.Panel");
        var close = Assert.Single(CloseButtons(template));
        Assert.Null(close.Attribute("Visibility"));
        Assert.Null(close.Attribute("IsEnabled"));
        // Neither it nor the panel that holds it is named, so no trigger can target it, and no ancestor is collapsed.
        Assert.All(close.AncestorsAndSelf().TakeWhile(e => e.Name.LocalName != "ControlTemplate"), e =>
        {
            Assert.Null(e.Attribute("Visibility"));
            Assert.Null(e.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml")));
        });
        Assert.All(template.Descendants(XName.Get("Setter", X)).Where(s => s.Attribute("TargetName") is not null),
            s => Assert.Contains((string?)s.Attribute("TargetName"), new[] { "MinimiseButton", "MaximiseButton" }));
    }

    [Fact]
    public void Only_the_main_window_can_be_maximised()
    {
        var able = Directory.EnumerateFiles(AppDir(), "*.xaml", SearchOption.AllDirectories)
            .Where(f => XDocument.Load(f).Root!.Attributes().Any(a => a.Name.LocalName == "WindowFrame.CanMaximise")).Select(Path.GetFileName);
        Assert.Equal("MainWindow.xaml", Assert.Single(able));
    }

    [Fact]
    public void Only_the_Minimise_button_is_hidden_by_NoResize()
    {
        var hidden = Template("Window.Panel").Descendants(XName.Get("Trigger", X))
            .Where(t => (string?)t.Attribute("Property") == "ResizeMode")
            .SelectMany(t => t.Elements(XName.Get("Setter", X))).ToList();
        Assert.Equal("MinimiseButton", Assert.Single(hidden).Attribute("TargetName")?.Value);
    }

    [Fact]
    public void A_window_without_a_taskbar_button_has_no_Minimise_button_either()
    {
        var hidden = Template("Window.Panel").Descendants(XName.Get("Trigger", X))
            .Where(t => (string?)t.Attribute("Property") == "ShowInTaskbar" && (string?)t.Attribute("Value") == "False")
            .SelectMany(t => t.Elements(XName.Get("Setter", X))).ToList();
        Assert.Equal("MinimiseButton", Assert.Single(hidden).Attribute("TargetName")?.Value);
    }

    [Fact]
    public void The_caption_button_styles_never_hide_or_blank_the_glyph()
    {
        foreach (var key in new[] { "Button.Caption", "Button.Caption.Close" })
        {
            var setters = Style(key).Elements(XName.Get("Setter", X)).ToDictionary(s => (string)s.Attribute("Property")!, s => (string?)s.Attribute("Value"));
            Assert.DoesNotContain("Visibility", setters.Keys);
            Assert.DoesNotContain("Opacity", setters.Keys);
            if (setters.TryGetValue("Foreground", out var foreground))
                Assert.DoesNotContain("Transparent", foreground ?? "");
        }
        Assert.Contains("Brush.Muted", (string)Style("Button.Caption").Elements(XName.Get("Setter", X)).Single(s => (string?)s.Attribute("Property") == "Foreground").Attribute("Value")!);
    }

    [Fact]
    public void Every_window_uses_a_style_that_has_a_title_bar_or_is_a_popup()
    {
        var windows = Directory.EnumerateFiles(AppDir(), "*.xaml", SearchOption.AllDirectories)
            .Select(XDocument.Load).Where(d => d.Root?.Name == XName.Get("Window", X)).ToList();
        Assert.True(windows.Count >= 5, "no windows found");
        Assert.All(windows, d => Assert.Contains((string?)d.Root!.Attribute("Style"),
            new[] { "{StaticResource Window.Panel}", "{StaticResource Window.Popup}" }));
    }

    [Fact]
    public void Every_Window_Panel_window_fits_itself_to_the_work_area_or_sizes_to_its_content()
    {
        var panels = Directory.EnumerateFiles(AppDir(), "*.xaml", SearchOption.AllDirectories)
            .Where(f => XDocument.Load(f).Root is { } root && root.Name == XName.Get("Window", X)
                && (string?)root.Attribute("Style") == "{StaticResource Window.Panel}").ToList();
        Assert.True(panels.Count >= 5, "no Window.Panel windows found");
        foreach (var xaml in panels)
        {
            if ((string?)XDocument.Load(xaml).Root!.Attribute("SizeToContent") is "Height" or "WidthAndHeight") continue;
            var code = File.ReadAllText(xaml + ".cs");
            Assert.True(code.Contains("ScreenPlacement.FitToWorkArea(this);"),
                $"{Path.GetFileName(xaml)} has a fixed height and never calls ScreenPlacement.FitToWorkArea: " +
                "on a short screen its title bar can start above the top");
        }
    }
}
