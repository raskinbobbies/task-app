namespace TaskApp.Ui.Tests;

/// <summary>Fictional window titles.</summary>
public class ForegroundOriginTests
{
    [Theory]
    [InlineData("ms-teams", "Chat | Contoso", CaptureOrigin.Teams)]
    [InlineData("Teams", "Microsoft Teams", CaptureOrigin.Teams)]
    [InlineData("msedge", "Project chat | Microsoft Teams", CaptureOrigin.Teams)]
    [InlineData("chrome", "Standup | Teams", CaptureOrigin.Teams)]
    [InlineData("OUTLOOK.EXE", "Inbox - Outlook", CaptureOrigin.Email)]
    [InlineData("olk", "Mail - Sam", CaptureOrigin.Email)]
    [InlineData("hxmail", "Inbox", CaptureOrigin.Email)]
    [InlineData("msedge", "Inbox (3) - Outlook", CaptureOrigin.Email)]
    [InlineData("chrome", "Inbox - sam@example.test - Gmail", CaptureOrigin.Email)]
    [InlineData("firefox", "Mail - Sam - Work", CaptureOrigin.Email)]
    [InlineData("notepad", "notes.txt", CaptureOrigin.Other)]
    [InlineData("chrome", "Recipes", CaptureOrigin.Other)]
    [InlineData("notepad", "Outlook plan.txt", CaptureOrigin.Other)] // a title only counts in a browser
    [InlineData("", "", CaptureOrigin.Other)]
    [InlineData(null, null, CaptureOrigin.Other)]
    public void Maps_the_foreground_app_to_a_source(string? process, string? title, CaptureOrigin expected) =>
        Assert.Equal(expected, ForegroundOrigin.Classify(process, title));

    [Fact]
    public void Task_itself_is_other() =>
        Assert.Equal(CaptureOrigin.Other, ForegroundOrigin.Classify("ms-teams", "Teams", isTaskItself: true));
}