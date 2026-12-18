using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using TaskApp.Core;
using static TaskApp.App.Tests.FocusAfterActionsTests;

namespace TaskApp.App.Tests;

/// <summary>The quiet source pill ("Outlook", "Teams", ...) on Now and the task detail, in the real WPF views, on the hidden desktop.</summary>
public class SourcePillTests
{
    private static string PillText(Border pill) =>
        ((StackPanel)pill.Child).Children.OfType<TextBlock>().Single().Text;

    private static TaskItem AddFrom(Stage t, string summary, SourceKind kind)
    {
        var at = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(9), TimeSpan.Zero);
        var item = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = summary, Requester = "Sam Rivers", SourceKind = kind,
            SourceIds = [$"src-{summary}"], State = TaskState.Active, CreatedAt = at, AskedAt = at, LastTouchedAt = at,
        };
        t.Store.Save(item, TaskEventCause.Mail, at);
        return item;
    }

    [SkippableFact]
    public void Now_card_names_where_the_task_came_from() => Run(async t =>
    {
        AddFrom(t, "Review the fictional digest", SourceKind.TeamsDigest);
        await t.Open(Screen.Now);
        await t.Settle();
        var pill = t.Find<Border>("Now.SourcePill");
        Assert.True(pill.IsVisible);
        Assert.Equal("Teams", PillText(pill));
    });

    [SkippableFact]
    public void Task_detail_names_where_the_task_came_from() => Run(async t =>
    {
        t.Window.Width = 1280;
        AddFrom(t, "Send the fictional deck", SourceKind.Email);
        await t.Open(Screen.AllTasks);
        await t.Settle();
        var pill = t.Find<Border>("Detail.SourcePill");
        Assert.True(pill.IsVisible);
        Assert.Equal("Outlook", PillText(pill));
    });

    [SkippableFact]
    public void Long_titles_wrap_in_full_on_Detail_and_All_tasks() => Run(async t =>
    {
        t.Window.Width = 1280;
        var title = string.Join(" ", Enumerable.Repeat("Send the fictional quarterly numbers to the review group", 4));
        AddFrom(t, title, SourceKind.Email);
        await t.Open(Screen.AllTasks);
        await t.Settle();
        var summaries = t.Shown<TextBlock>().Where(x => x.Text == title).ToList();
        Assert.NotEmpty(summaries);
        Assert.All(summaries, x => Assert.Equal(TextTrimming.None, x.TextTrimming));
        Assert.All(summaries, x => Assert.Equal(TextWrapping.Wrap, x.TextWrapping));
        Assert.Contains(summaries, x => AutomationProperties.GetAutomationId(x) == "Detail.Summary");
    });
}