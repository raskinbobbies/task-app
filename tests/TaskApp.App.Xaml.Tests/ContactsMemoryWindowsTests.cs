using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace TaskApp.App.Xaml.Tests;

/// <summary>The Contacts and Memory windows, read as XML (audit 2026-12-14, F20 and F30): they resize from the bottom
/// edge like Settings, and Contacts' way back is the shared Back at the top left.</summary>
public class ContactsMemoryWindowsTests
{
    private const string X = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    private static string AppDir([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "TaskApp.App"));

    private static XElement Load(string file) => XDocument.Load(Path.Combine(AppDir(), file)).Root!;

    [Theory]
    [InlineData("Contacts/ContactsWindow.xaml")]
    [InlineData("Memory/MemoryWindow.xaml")]
    public void The_window_resizes_from_the_bottom_edge_with_a_minimum_height(string file)
    {
        var window = Load(file);
        Assert.Null(window.Attribute("ResizeMode")); // NoResize would turn the Window.Panel bottom grip off
        Assert.Equal("480", (string?)window.Attribute("MinHeight"));
        Assert.Equal("480", (string?)window.Attribute("MinWidth"));
        Assert.Equal("480", (string?)window.Attribute("MaxWidth")); // the width stays fixed
    }

    [Fact]
    public void Contacts_Back_is_the_shared_Back_style_first_in_the_page_and_keeps_its_automation_id()
    {
        var window = Load("Contacts/ContactsWindow.xaml");
        var back = window.Descendants(XName.Get("Button", X))
            .Single(b => (string?)b.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml")) == "BackButton");
        Assert.Equal("{StaticResource Button.Back}", (string?)back.Attribute("Style"));
        Assert.Equal("Contacts.Back", (string?)back.Attribute(XName.Get("AutomationProperties.AutomationId")));
        // The first child of the page's DockPanel: drawn at the top left and first in Tab order.
        var page = back.Parent!;
        Assert.Equal("DockPanel", page.Name.LocalName);
        Assert.Same(back, page.Elements().First(e => e.Name.LocalName != "Window.Resources"));
        Assert.Null(back.Attribute(XName.Get("Content")));  // the style says "Back"
        Assert.DoesNotContain(window.Descendants().Attributes("Content"), a => a.Value == "All contacts");
    }

    [Fact]
    public void The_contacts_viewport_is_wider_than_the_page_so_a_row_focus_ring_is_not_clipped()
    {
        // The row buttons pull out 8 px with a negative margin; the ring sits 4 px beyond that.
        var scroll = Load("Contacts/ContactsWindow.xaml").Descendants(XName.Get("ScrollViewer", X)).First();
        Assert.Equal("-12,0", (string?)scroll.Attribute("Margin"));
        Assert.Equal("12,0", (string?)scroll.Elements(XName.Get("Grid", X)).Single().Attribute("Margin"));
    }
}
