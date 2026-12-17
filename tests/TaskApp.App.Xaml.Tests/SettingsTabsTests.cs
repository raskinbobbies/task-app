using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace TaskApp.App.Xaml.Tests;

/// <summary>The Settings window's tabs, read as XML: every control keeps its automation id and sits on the tab the UI
/// tests select first, and each tab has an id and a name for UI Automation.</summary>
public class SettingsTabsTests
{
    private const string X = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XName AutomationId = XName.Get("AutomationProperties.AutomationId");
    private static readonly XName AutomationName = XName.Get("AutomationProperties.Name");

    private static string SettingsDir([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "TaskApp.App", "Settings"));

    private static XDocument Window() => XDocument.Load(Path.Combine(SettingsDir(), "SettingsWindow.xaml"));

    private static List<XElement> Tabs() => Window().Descendants(XName.Get("TabItem", X)).Where(e => e.Attribute("Header") is not null).ToList();

    private static string[] Ids(XElement root) =>
        root.DescendantsAndSelf().Select(e => e.Attribute(AutomationId)?.Value).OfType<string>().ToArray();

    [Fact]
    public void There_are_seven_tabs_in_the_order_of_the_SettingsTab_enum_each_with_an_id_and_a_name()
    {
        var tabs = Tabs();
        Assert.Equal(["General", "Categories", "Shortcuts", "You", "Mail", "Model & data", "Updates & Setup"],
            tabs.Select(t => t.Attribute("Header")!.Value));
        Assert.Equal(["Settings.Tab.General", "Settings.Tab.Categories", "Settings.Tab.Shortcuts", "Settings.Tab.You",
            "Settings.Tab.Mail", "Settings.Tab.ModelData", "Settings.Tab.UpdatesSetup"],
            tabs.Select(t => t.Attribute(AutomationId)?.Value));
        Assert.All(tabs, t => Assert.False(string.IsNullOrWhiteSpace(t.Attribute(AutomationName)?.Value)));
    }

    [Theory]
    [InlineData(0, new[] { "Settings.Theme.System", "Settings.Theme.Light", "Settings.Theme.Dark",
        "Settings.OfferTriage", "Settings.MorningCopilotCheckIn", "Settings.EndOfDayOn", "Settings.EndOfDay", "Settings.EndOfDay.Error", "Settings.Workday.{0}",
        "Settings.Workdays.Note", "Settings.SignIn", "Settings.AskAfterMeetings", "Settings.OpenFocusOnStart" })]
    [InlineData(1, new[] { "Settings.Categories.New", "Settings.Categories.Add", "Settings.Categories.Error", "Settings.Categories.Empty", "Settings.Categories.List" })]
    [InlineData(2, new[] { "Settings.Hotkey.{0}", "Settings.Hotkey.{0}.Reset", "Settings.Hotkey.{0}.Error" })]
    [InlineData(3, new[] { "Settings.OwnerName", "Settings.OwnerAliases", "Settings.OwnerAliases.Note", "Settings.OwnerAddresses", "Settings.OwnerAddresses.Error",
        "Settings.OwnerAddresses.Empty", "Settings.OwnerAddresses.UseOutlook", "Settings.Contacts", "Settings.Memory" })]
    [InlineData(4, new[] { "Settings.Pause.Status", "Settings.Pause.Resume", "Settings.ReadSubfolders", "Settings.ReadOlder.Days", "Settings.ReadOlder.ReadNow",
        "Settings.ReadOlder.Status", "Settings.OfferDoneOnReply", "Settings.TrackWaiting" })]
    [InlineData(5, new[] { "Settings.Export", "Settings.Model.Status", "Settings.Model.Path", "Settings.OpenModelFolder",
        "Settings.DataFolder", "Settings.OpenDataFolder", "Settings.OpenLog" })]
    [InlineData(6, new[] { "Settings.CheckForUpdates", "Settings.Updates.Version", "Settings.Updates.Status",
        "Settings.Updates.Check", "Settings.Updates.Install", "Settings.RunSetupGuide" })]
    public void Every_control_sits_on_the_tab_the_UI_tests_select(int tab, string[] expected)
    {
        var ids = Ids(Tabs()[tab]);
        // The shortcut ids are a StringFormat binding ("{Binding Slot, StringFormat={}Settings.Hotkey.{0}}"), one per slot.
        foreach (var id in expected)
            Assert.True(ids.Any(i => i == id || (id.Contains("{0}") && i.Contains(id + "}"))),
                $"{id} is not on tab {tab}");
    }

    [Fact]
    public void The_name_and_address_chip_boxes_have_an_id_and_a_name_and_the_labels_come_from_the_view_model()
    {
        var boxes = Window().Descendants(XName.Get("ChipBox", "clr-namespace:TaskApp.App.Controls")).ToList();
        Assert.Equal(["Settings.OwnerAliases", "Settings.OwnerAddresses"], boxes.Select(b => b.Attribute(AutomationId)?.Value));
        Assert.All(boxes, b => Assert.False(string.IsNullOrWhiteSpace(b.Attribute(AutomationName)?.Value)));
        Assert.Equal(["OtherNames", "OwnAddresses"], boxes.Select(b => b.Attribute("DataContext")!.Value.Split(' ')[1].TrimEnd('}')));
    }

    [Fact]
    public void No_automation_id_was_lost_or_doubled()
    {
        var all = Ids(Window().Root!);
        Assert.Equal(all.Length, all.Distinct().Count());
        Assert.Contains("SettingsWindow", all);
    }

    [Fact]
    public void The_selected_tab_is_bound_to_the_view_model_and_the_tab_strip_has_its_own_template()
    {
        var doc = Window();
        var strip = doc.Descendants(XName.Get("TabControl", X)).Single(e => e.Attribute("SelectedIndex") is not null);
        Assert.Contains("SelectedTabIndex", strip.Attribute("SelectedIndex")!.Value);
        Assert.Contains("TwoWay", strip.Attribute("SelectedIndex")!.Value);
        var styles = doc.Descendants(XName.Get("Style", X)).Where(s => s.Attribute("TargetType")?.Value is "TabControl" or "TabItem");
        Assert.Equal(2, styles.Count());
        Assert.All(styles, s => Assert.Contains(s.Descendants(XName.Get("Setter", X)), x => x.Attribute("Property")?.Value == "Template"));
    }

    [Fact]
    public void The_rail_is_one_Tab_stop_and_arrows_cycle()
    {
        var panel = Window().Descendants(XName.Get("StackPanel", X)).Single(e => e.Attribute("IsItemsHost") is not null);
        Assert.Equal("Once", panel.Attribute("KeyboardNavigation.TabNavigation")?.Value);
        Assert.Equal("Cycle", panel.Attribute("KeyboardNavigation.DirectionalNavigation")?.Value);
        var item = Window().Descendants(XName.Get("Style", X)).Single(s => s.Attribute("TargetType")?.Value == "TabItem");
        Assert.Contains(item.Elements(XName.Get("Setter", X)), x => x.Attribute("Property")?.Value == "IsTabStop" && x.Attribute("Value")?.Value == "False");
    }

    [Fact]
    public void The_problem_dot_is_not_shown_on_the_selected_tab()
    {
        var trigger = Window().Descendants(XName.Get("MultiDataTrigger", X))
            .Single(t => t.Descendants(XName.Get("Setter", X)).Any(x => x.Attribute("TargetName")?.Value == "Problem"));
        var conditions = trigger.Descendants(XName.Get("Condition", X)).ToList();
        Assert.Contains(conditions, c => c.Attribute("Binding")!.Value.Contains("Tag") && c.Attribute("Value")?.Value == "True");
        Assert.Contains(conditions, c => c.Attribute("Binding")!.Value.Contains("IsSelected") && c.Attribute("Value")?.Value == "False");
    }

    [Fact]
    public void A_tab_page_does_not_repeat_the_tab_name_as_a_heading_and_the_page_scroller_has_its_part_name()
    {
        foreach (var tab in Tabs())
            Assert.DoesNotContain(tab.Descendants(XName.Get("TextBlock", X)), t => t.Attribute("Text")?.Value == tab.Attribute("Header")!.Value);
        Assert.Contains(Window().Descendants(XName.Get("ScrollViewer", X)), e => e.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value == "PART_Page");
    }

    [Fact]
    public void Headings_are_marked_for_screen_readers_and_the_footer_and_save_error_action_exist()
    {
        var doc = Window();
        var heading = doc.Descendants(XName.Get("Style", X)).Single(s => s.Attribute(XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value == "Settings.Heading");
        Assert.Contains(heading.Elements(XName.Get("Setter", X)), x => x.Attribute("Property")?.Value == "AutomationProperties.HeadingLevel" && x.Attribute("Value")?.Value == "Level2");
        var ids = Ids(doc.Root!);
        Assert.Contains("Settings.AutoSaveNote", ids);
        Assert.Contains("Settings.SaveError.OpenDataFolder", ids);
        // The footer hides itself while the file didn't load or a save failed, and the help text isn't said twice.
        var note = doc.Descendants(XName.Get("Style", X)).Single(s => s.Attribute(XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value == "Settings.AutoSaveNote");
        Assert.Contains("ShowAutoSaveNote", note.Descendants(XName.Get("DataTrigger", X)).Single().Attribute("Binding")!.Value);
        Assert.DoesNotContain(doc.Descendants(), e => e.Attribute(XName.Get("AutomationProperties.AutomationId"))?.Value is "Settings.OfferTriage" or "Settings.AskAfterMeetings"
            && e.Attribute(XName.Get("AutomationProperties.HelpText")) is not null);
    }

    [Fact]
    public void The_window_resizes_and_fits_the_work_area()
    {
        var root = Window().Root!;
        Assert.Equal("CanResize", root.Attribute("ResizeMode")?.Value);
        Assert.Equal("720", root.Attribute("Width")?.Value);
        Assert.Equal("560", root.Attribute("Height")?.Value);
        Assert.Equal("600", root.Attribute("MinWidth")?.Value);
        Assert.Equal("440", root.Attribute("MinHeight")?.Value);
        Assert.Null(root.Attribute("MaxWidth"));
        Assert.Contains("ScreenPlacement.FitToWorkArea(this);", File.ReadAllText(Path.Combine(SettingsDir(), "SettingsWindow.xaml.cs")));
    }

    [Fact]
    public void ShowYou_selects_the_You_tab_before_it_moves_the_focus()
    {
        var code = File.ReadAllText(Path.Combine(SettingsDir(), "SettingsWindow.xaml.cs"));
        var show = code[code.IndexOf("public void ShowYou()", StringComparison.Ordinal)..];
        var select = show.IndexOf("SelectedTab = SettingsTab.You", StringComparison.Ordinal);
        var focus = show.IndexOf("DeferredFocus.InActiveWindow", StringComparison.Ordinal);
        Assert.True(select >= 0 && focus > select, "ShowYou selects the You tab, then focuses the name box through DeferredFocus");
    }
}
