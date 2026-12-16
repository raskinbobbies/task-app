using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace TaskApp.App.Xaml.Tests;

/// <summary>Verifies converted utility icon buttons across views keep their AutomationId, ToolTip,
/// AutomationProperties.Name, and Lucide stroke geometry while decision verbs stay text.</summary>
public class UtilityIconButtonsTests
{
    private const string P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private const string Po = "http://schemas.microsoft.com/winfx/2006/xaml/presentation/options";
    private const string Ui = "clr-namespace:TaskApp.App.Controls";

    private static readonly XName Key = XName.Get("Key", X);
    private static readonly XName Freeze = XName.Get("Freeze", Po);
    private static readonly XName AutomationId = XName.Get("AutomationProperties.AutomationId");
    private static readonly XName AutomationName = XName.Get("AutomationProperties.Name");
    private static readonly XName ButtonIconData = XName.Get("ButtonIcon.Data", Ui);

    private static string AppDir([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "TaskApp.App"));

    private static XDocument Load(string rel) => XDocument.Load(Path.Combine(AppDir(), rel));

    private static XElement FindById(XDocument doc, string id) =>
        doc.Descendants().Single(e => (string?)e.Attribute(AutomationId) == id);

    private static bool UsesIconStyle(XElement button)
    {
        if ((string?)button.Attribute("Style") == "{StaticResource Button.Icon}") return true;
        return button.Descendants(XName.Get("Style", P))
            .Any(s => (string?)s.Attribute("BasedOn") == "{StaticResource Button.Icon}");
    }

    [Theory]
    [InlineData("Icon.MessagesSquare")]
    [InlineData("Icon.Sparkles")]
    [InlineData("Icon.Eye")]
    [InlineData("Icon.RotateCcw")]
    [InlineData("Icon.ClipboardPaste")]
    public void Utility_icons_exist_and_are_frozen_in_Icons_xaml(string iconKey)
    {
        var doc = Load("Assets/Icons/Icons.xaml");
        var geometry = doc.Descendants(XName.Get("PathGeometry", P))
            .Single(g => (string?)g.Attribute(Key) == iconKey);
        Assert.False(string.IsNullOrWhiteSpace((string?)geometry.Attribute("Figures")));
        Assert.Equal("True", (string?)geometry.Attribute(Freeze));
    }

    [Theory]
    [InlineData("Now/NowView.xaml", "Now.OpenInOutlook", "Icon.ExternalLink")]
    [InlineData("Now/NowView.xaml", "Now.OpenLatest", "Icon.MessagesSquare")]
    [InlineData("Now/NowView.xaml", "Now.Details", "Icon.Info")]
    [InlineData("Now/NowView.xaml", "Now.AskCopilot", "Icon.Sparkles")]
    [InlineData("Now/NowView.xaml", "Now.Waiting.OpenLatest", "Icon.MessagesSquare")]
    [InlineData("Now/NowView.xaml", "Now.Reply.Close", "Icon.Close")]
    [InlineData("Now/TaskDetailView.xaml", "Detail.Waiting.OpenLatest", "Icon.MessagesSquare")]
    [InlineData("Now/TaskDetailView.xaml", "Detail.OpenTaskMail", "Icon.ExternalLink")]
    [InlineData("Now/TaskDetailView.xaml", "Detail.OpenLatest", "Icon.MessagesSquare")]
    [InlineData("Rituals/TriageView.xaml", "Triage.OpenInOutlook", "Icon.ExternalLink")]
    [InlineData("Rituals/TriageView.xaml", "Triage.OpenLatest", "Icon.MessagesSquare")]
    [InlineData("Now/AllTasksView.xaml", "AllTasks.Details", "Icon.Info")]
    [InlineData("Now/AllTasksView.xaml", "AllTasks.OpenInOutlook", "Icon.ExternalLink")]
    [InlineData("Now/AllTasksView.xaml", "AllTasks.Waiting.Chase", "Icon.ExternalLink")]
    [InlineData("Now/AllTasksView.xaml", "AllTasks.Waiting.OpenLatest", "Icon.MessagesSquare")]
    [InlineData("Contacts/ContactsWindow.xaml", "Contacts.Waiting.Chase", "Icon.ExternalLink")]
    [InlineData("Contacts/ContactsWindow.xaml", "Contacts.Waiting.OpenLatest", "Icon.MessagesSquare")]
    [InlineData("Plan/PlanView.xaml", "Plan.Copilot.PreviewToggle", "Icon.Eye")]
    [InlineData("Settings/SettingsWindow.xaml", "{Binding Slot, StringFormat={}Settings.Hotkey.{0}.Reset}", "Icon.RotateCcw")]
    [InlineData("Settings/SettingsWindow.xaml", "{Binding AutomationId}", "Icon.Close")]
    public void Utility_icon_buttons_use_Button_Icon_with_tooltip_and_screen_reader_name(string file, string id, string iconKey)
    {
        var button = FindById(Load(file), id);
        Assert.True(UsesIconStyle(button), $"{file} {id} should use Button.Icon");
        Assert.Equal($"{{StaticResource {iconKey}}}", (string?)button.Attribute(ButtonIconData));
        Assert.Null(button.Attribute("Content"));
        Assert.False(string.IsNullOrWhiteSpace((string?)button.Attribute("ToolTip")), $"{file} {id} missing ToolTip");
        Assert.False(string.IsNullOrWhiteSpace((string?)button.Attribute(AutomationName)), $"{file} {id} missing AutomationProperties.Name");
    }

    [Fact]
    public void Compact_text_buttons_and_history_row_keep_icons_names_and_row_affordance()
    {
        var detail = Load("Now/TaskDetailView.xaml");
        var ask = FindById(detail, "Detail.Ask");
        Assert.Equal("Ask Copilot", (string?)ask.Attribute("Content"));
        Assert.Equal("{StaticResource Icon.Sparkles}", (string?)ask.Attribute(ButtonIconData));
        Assert.False(string.IsNullOrWhiteSpace((string?)ask.Attribute("ToolTip")));
        Assert.False(string.IsNullOrWhiteSpace((string?)ask.Attribute(AutomationName)));

        var copy = FindById(detail, "Detail.Ask.Copy");
        Assert.Equal("Copy", (string?)copy.Attribute("Content"));
        Assert.Equal("{StaticResource Icon.Copy}", (string?)copy.Attribute(ButtonIconData));
        Assert.Equal("Copy for Copilot", (string?)copy.Attribute(AutomationName));

        var paste = FindById(detail, "Detail.Ask.Paste");
        Assert.Equal("Paste", (string?)paste.Attribute("Content"));
        Assert.Equal("{StaticResource Icon.ClipboardPaste}", (string?)paste.Attribute(ButtonIconData));
        Assert.Equal("Paste from Copilot", (string?)paste.Attribute(AutomationName));

        var planCopy = FindById(Load("Plan/PlanView.xaml"), "Plan.Copilot.Copy");
        Assert.Equal("Copy day plan", (string?)planCopy.Attribute("Content"));
        Assert.Equal("{StaticResource Icon.Copy}", (string?)planCopy.Attribute(ButtonIconData));
        Assert.Equal("Copy day plan for Copilot", (string?)planCopy.Attribute(AutomationName));

        var historyRow = FindById(Load("Now/AllTasksView.xaml"), "AllTasks.History.Details");
        Assert.Equal("{StaticResource Button.Row}", (string?)historyRow.Attribute("Style"));
        Assert.Null(historyRow.Attribute("Content"));
        Assert.Equal("{Binding DetailsName}", (string?)historyRow.Attribute(AutomationName));
    }
}
