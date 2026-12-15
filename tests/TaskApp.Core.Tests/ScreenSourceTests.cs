using TaskApp.Core.ScreenCapture;

namespace TaskApp.Core.Tests;

/// <summary>Fictional window titles and layouts.</summary>
public class ScreenSourceTests
{
    private static WindowSnapshot W(string title, int x, int y, int w, int h, int pid = 1) => new(pid, title, new ScreenRect(x, y, w, h));

    [Fact]
    public void Picks_the_window_with_the_most_area_under_the_box()
    {
        WindowSnapshot[] windows = [W("Chat", 0, 0, 500, 800), W("Mail", 500, 0, 700, 800)];
        Assert.Equal("Mail", SourceWindowPicker.Pick(windows, new ScreenRect(400, 100, 500, 200))!.Title); // 400 px of Mail, 100 of Chat
        Assert.Equal("Chat", SourceWindowPicker.Pick(windows, new ScreenRect(100, 100, 300, 200))!.Title);
    }

    [Fact]
    public void A_window_hidden_behind_another_does_not_win()
    {
        // Mail is full screen but mostly covered by the chat on top; the box is mostly over the chat.
        WindowSnapshot[] windows = [W("Chat", 0, 0, 600, 600), W("Mail", 0, 0, 1920, 1080)];
        Assert.Equal("Chat", SourceWindowPicker.Pick(windows, new ScreenRect(0, 0, 700, 300))!.Title);
        // Only the uncovered strip counts for Mail.
        Assert.Equal("Mail", SourceWindowPicker.Pick(windows, new ScreenRect(500, 100, 900, 300))!.Title);
    }

    [Fact]
    public void Ties_go_to_the_window_on_top_and_an_empty_desktop_gives_nothing()
    {
        WindowSnapshot[] windows = [W("Top", 0, 0, 100, 100), W("Below", 100, 0, 100, 100)];
        Assert.Equal("Top", SourceWindowPicker.Pick(windows, new ScreenRect(0, 0, 200, 100))!.Title);
        Assert.Null(SourceWindowPicker.Pick(windows, new ScreenRect(500, 500, 50, 50)));
        Assert.Null(SourceWindowPicker.Pick([], new ScreenRect(0, 0, 50, 50)));
    }

    [Fact]
    public void Works_with_negative_coordinates_on_a_monitor_left_of_the_primary()
    {
        WindowSnapshot[] windows = [W("Left", -1920, 0, 1920, 1080), W("Main", 0, 0, 1920, 1080)];
        Assert.Equal("Left", SourceWindowPicker.Pick(windows, new ScreenRect(-1000, 100, 1200, 200))!.Title);
    }

    [Theory]
    [InlineData("OUTLOOK.EXE", null, "Outlook")]
    [InlineData("olk", null, "Outlook")]
    [InlineData("ms-teams.exe", null, "Teams")]
    [InlineData("Teams", null, "Teams")]
    [InlineData("chrome.exe", null, "Chrome")]
    [InlineData("msedge", null, "Edge")]
    [InlineData("Slack.exe", null, "Slack")]
    [InlineData("firefox.exe", null, "Firefox")]
    [InlineData("WINWORD.EXE", "Microsoft Office Word", "Word")]
    [InlineData("EXCEL.EXE", null, "Excel")]
    [InlineData("POWERPNT.EXE", null, "PowerPoint")]
    [InlineData("ONENOTE.EXE", null, "OneNote")]
    [InlineData("Code.exe", "Visual Studio Code", "VS Code")]
    [InlineData("explorer.exe", "Windows Explorer", "File Explorer")]
    [InlineData("notepad", "Notepad", "Notepad")]            // Not named by us: the file description.
    [InlineData("notepad", null, "")]                        // No description: never the raw exe name.
    [InlineData("ApplicationFrameHost.exe", "Application Frame Host", "")]
    [InlineData("tool.exe", "Line one\ntwo", "Line one two")]
    [InlineData("tool.exe", "[x]", "")]
    [InlineData("tool.exe", "A description that is far too long to show as an application name", "")]
    [InlineData("", null, "")]
    public void Friendly_names(string process, string? description, string expected) =>
        Assert.Equal(expected, ScreenSource.FriendlyName(process, description));

    [Theory]
    [InlineData("Project sync | Microsoft Teams", "teams", "Project sync")]
    [InlineData("Chat | Ana Lima | Microsoft Teams", "Teams", "Chat | Ana Lima")]
    [InlineData("(3) Project sync | Microsoft Teams", "Teams", "Project sync")]
    [InlineData("Budget sign-off - Outlook", "Outlook", "Budget sign-off")]
    [InlineData("Inbox - ana@example.test - Outlook", "Outlook", "Inbox - ana@example.test")]
    [InlineData("Rollout checklist - Google Chrome", "Chrome", "Rollout checklist")]
    [InlineData("Rollout checklist - Microsoft​ Edge", "Edge", "Rollout checklist")]
    [InlineData("Rollout - Mozilla Firefox", "Firefox", "Rollout")]
    [InlineData("Project sync - Acme - Slack", "Slack", "Project sync - Acme")]
    [InlineData("Microsoft Teams", "Teams", "")]
    [InlineData("Outlook", "Outlook", "")]
    [InlineData("Plan and 3 more pages - Work - Microsoft\u200B Edge", "Edge", "Plan")]
    [InlineData("Rollout checklist - Microsoft Edge", "Edge", "Rollout checklist")]
    [InlineData("Plan - Profile 1 - Microsoft\u200B Edge", "Edge", "Plan")]
    [InlineData("Rollout checklist - Google Chrome - Profile 2", "Chrome", "Rollout checklist")]
    [InlineData("  Notes \r\n [draft]  ", "notepad", "Notes draft")]
    [InlineData(null, "notepad", "")]
    public void Titles_lose_the_app_suffix(string? title, string app, string expected) =>
        Assert.Equal(expected, ScreenSource.TrimTitle(title, ScreenSource.FriendlyName(app)));

    [Fact]
    public void Long_titles_are_cut_and_never_split_a_surrogate_pair()
    {
        var title = ScreenSource.TrimTitle(new string('a', 90) + " - Outlook", "Outlook");
        Assert.Equal(60, title.Length);
        Assert.EndsWith("…", title);

        // The 59th char is the first half of an emoji: the cut moves back instead of leaving half of it.
        var emoji = ScreenSource.TrimTitle(new string('a', 58) + "😀 tail", "");
        Assert.Equal(new string('a', 58) + "…", emoji);
        Assert.All(emoji, c => Assert.False(char.IsSurrogate(c)));
    }

    [Fact]
    public void Caption_and_context_line()
    {
        var source = ScreenSource.From("ms-teams.exe", null, "Project sync | Microsoft Teams")!;
        Assert.Equal(new ScreenSource("Teams", "Project sync"), source);
        Assert.Equal("From Teams · Project sync", source.Caption());
        Assert.Equal("From Ana Lima in Teams · Project sync", source.Caption("Ana Lima"));
        Assert.Equal("[Screen: Teams · Project sync]", source.ContextLine);

        var bare = ScreenSource.From("Teams.exe", null, "Microsoft Teams")!;
        Assert.Equal("From Teams", bare.Caption());
        Assert.Equal("[Screen: Teams]", bare.ContextLine);
        Assert.Null(ScreenSource.From(null, null, null));
    }

    [Fact]
    public void Caption_drops_a_sender_the_title_already_names_and_works_without_an_app()
    {
        var chat = ScreenSource.From("ms-teams", null, "Chat | Priya Nandakumar | Microsoft Teams")!;
        Assert.Equal("From Teams · Chat | Priya Nandakumar", chat.Caption("priya nandakumar"));

        var titleOnly = ScreenSource.From("ApplicationFrameHost", "Application Frame Host", "Sticky Notes")!;
        Assert.Equal(new ScreenSource("", "Sticky Notes"), titleOnly);
        Assert.Equal("From Sticky Notes", titleOnly.Caption());
        Assert.Equal("From Ana Lima · Sticky Notes", titleOnly.Caption("Ana Lima"));
        Assert.Equal("[Screen: Sticky Notes]", titleOnly.ContextLine);

        var notepad = ScreenSource.From("notepad", "Notepad", "Untitled - Notepad")!;
        Assert.Equal("Notepad", notepad.App);
    }

    [Fact]
    public void A_cover_window_that_wins_gives_no_source()
    {
        // Task's own confirm window is over a maximised Outlook; a box mostly on it names nothing.
        WindowSnapshot[] windows = [new(9, "", new ScreenRect(100, 100, 600, 400), Cover: true), W("Mail", 0, 0, 1920, 1080)];
        Assert.Null(SourceWindowPicker.Pick(windows, new ScreenRect(150, 150, 400, 300)));
        // Mostly on the mail, with a corner on the cover: the mail still wins.
        Assert.Equal("Mail", SourceWindowPicker.Pick(windows, new ScreenRect(650, 450, 600, 400))!.Title);
    }

    [Fact]
    public void A_context_line_never_starts_a_summary()
    {
        Assert.Equal("Send the numbers", ScreenSource.StripContextLine("[Screen: Teams · Project sync] Send the numbers"));
        Assert.Equal("Send the numbers", ScreenSource.StripContextLine("[Screen: Teams]\n[Screen: Edge · x]\nSend the numbers"));
        Assert.Equal("", ScreenSource.StripContextLine("[Screen: Teams · Project sync]"));
        Assert.Equal("Fix [Screen: x] later", ScreenSource.StripContextLine("Fix [Screen: x] later"));

        var echoed = new SourceMessage("screen-1", SourceKind.ScreenCapture, "", null, [], [], "[Screen: Teams · Project sync] Send the numbers",
            "[Screen: Teams · Project sync]\nSend the numbers", Fx.Wed10am, null);
        Assert.Equal("Send the numbers", ScreenCaptureTaskSink.ToAsk(echoed).Summary);
        var onlyContext = echoed with { Subject = "[Screen: Teams]" };
        Assert.Equal("Send the numbers", ScreenCaptureTaskSink.ToAsk(onlyContext).Summary);
    }

    [Fact]
    public void Message_gets_the_context_line_but_the_subject_stays_the_owners_text()
    {
        var draft = ScreenText.Clean("Priya Nandakumar  10:42 AM\nCould you send the rollout checklist by Friday?")!;
        var source = ScreenSource.From("ms-teams", null, "Project sync | Microsoft Teams");

        var m = ScreenCaptureMessageFactory.Create(draft, draft.Body, Fx.Wed10am, source)!;
        Assert.StartsWith("[Screen: Teams · Project sync]\n", m.Body);
        Assert.EndsWith(draft.Body, m.Body);
        Assert.Equal("Could you send the rollout checklist by Friday?", m.Subject);
        Assert.Equal(m.Subject, ScreenCaptureTaskSink.ToAsk(m).Summary);

        var plain = ScreenCaptureMessageFactory.Create(draft, draft.Body, Fx.Wed10am)!;
        Assert.Equal(draft.Body, plain.Body);
        Assert.Equal(plain.Subject, m.Subject);
    }
}
