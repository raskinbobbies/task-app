using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using TaskApp.App.Theme;
using TaskApp.Core;
using TaskApp.Ui.Now;
using static TaskApp.App.Tests.FocusAfterActionsTests;
using static TaskApp.App.Tests.WideAllTasksTests;
using static TaskApp.App.Tests.WideKeysTests;

namespace TaskApp.App.Tests;

/// <summary>"Asked again" floating, filter chip, and amber pills in the real WPF views, on the hidden desktop.</summary>
public class AskedAgainTests
{
    private static DateTimeOffset TodayAt9 => new(DateTime.UtcNow.Date.AddHours(9), TimeSpan.Zero);

    private static TaskItem AddChased(Stage t, string summary, string requester, TimeSpan ago, TaskState state = TaskState.Active)
    {
        var asked = TodayAt9.AddDays(-3);
        var chased = TodayAt9 - ago;
        var item = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = summary, Requester = requester, SourceKind = SourceKind.Email,
            SourceIds = [$"mail-{summary}"], State = state, CreatedAt = asked, AskedAt = asked,
            LastTouchedAt = asked, ChasedAt = chased,
        };
        t.Store.Save(item, TaskEventCause.Mail, chased);
        return item;
    }

    private static void RunChased(Func<Stage, TaskItem, TaskItem, TaskItem, Task> body, double width = 1280) => Run(async t =>
    {
        t.Window.Width = width;
        var older = AddChased(t, "Send budget draft", "Sam Rivers", TimeSpan.FromDays(2));
        var newer = AddChased(t, "Confirm vendor date", "Jo Park", TimeSpan.FromMinutes(30));
        var plain = t.Add("Book the room");
        await t.Open(Screen.AllTasks);
        await t.Settle();
        await body(t, newer, older, plain);
    });

    [SkippableFact]
    public void Chased_tasks_float_to_top_filter_chip_toggles_and_DetailView_shows_amber_pill() => RunChased(async (t, newer, older, plain) =>
    {
        t.AllTasks.Closed += async () => await t.Window.SwitchTo(Screen.Now);

        // Chased tasks float to the top (newest chase first), followed by plain tasks.
        Assert.Equal([newer.Id, older.Id, plain.Id], t.AllTasks.ListRows.Select(r => r.Id));
        var badges = t.Shown<Border>().Where(b => AutomationProperties.GetAutomationId(b) == "AllTasks.Row.AskedAgain").ToList();
        Assert.Equal(2, badges.Count);
        Assert.Contains(badges, b => AutomationProperties.GetName((TextBlock)b.Child) == "Asked again by Jo Park, today");

        // DetailView beside the list shows the single amber Asked again pill ("Asked again · today") for the selected chased task.
        Assert.Equal(newer.Id, t.Detail.TaskId);
        var detailBadge = t.Find<Border>("Detail.AskedAgain");
        Assert.True(detailBadge.IsVisible);
        var detailText = (TextBlock)detailBadge.Child;
        Assert.Equal("Asked again · today", detailText.Text);
        Assert.Equal("Asked again by Jo Park, today", AutomationProperties.GetName(detailText));

        // Selecting the plain task hides the DetailView pill.
        t.AllTasks.Selected = t.AllTasks.ListRows.Single(r => r.Id == plain.Id);
        t.AllTasks.ShowNow();
        await t.Settle();
        Assert.Equal(plain.Id, t.Detail.TaskId);
        Assert.DoesNotContain("Detail.AskedAgain", Ids(t));

        // Filter chip shows "Asked again (2)" and toggles filtering to only chased tasks.
        var chip = t.Find<ToggleButton>("AllTasks.AskedAgainFilter");
        Assert.True(chip.IsVisible);
        Assert.Equal("Asked again (2)", chip.Content);
        Assert.Equal("Asked again, 2 tasks", AutomationProperties.GetName(chip));

        chip.IsChecked = true;
        await t.Settle();
        Assert.Equal([newer.Id, older.Id], t.AllTasks.ListRows.Select(r => r.Id));
        Assert.Equal((newer.Id, newer.Id), (t.AllTasks.SelectedId, t.Detail.TaskId));
        Assert.True(t.Find<Border>("Detail.AskedAgain").IsVisible);

        // Clicking again clears the filter.
        chip.IsChecked = false;
        await t.Settle();
        Assert.Equal([newer.Id, older.Id, plain.Id], t.AllTasks.ListRows.Select(r => r.Id));

        // Esc goes back to Now.
        await t.Key(Key.Escape);
        Assert.Equal(Screen.Now, t.Window.Screen);
    });

    [SkippableFact]
    public void AllTasksView_hides_weight_radio_buttons_when_filtered_to_a_contact() => Run(async t =>
    {
        var sam = new Contact { Id = Guid.NewGuid(), DisplayName = "Sam Rivers", CreatedAt = TodayAt9, UpdatedAt = TodayAt9 };
        new ContactStore(t.Store).Add(sam);
        var task = t.Add("Send budget draft");
        t.Store.Save(task with { ContactId = sam.Id }, TaskEventCause.Owner, TodayAt9);

        await t.Open(Screen.AllTasks);
        await t.AllTasks.ChooseAsync(t.AllTasks.Contacts.Single(c => c.Id == sam.Id));
        await t.Settle();

        Assert.True(t.Find<Button>("AllTasks.Clear").IsVisible);
        Assert.DoesNotContain(t.Shown<RadioButton>(), r => AutomationProperties.GetAutomationId(r).StartsWith("AllTasks.Weight.", StringComparison.Ordinal));
    });

    [SkippableTheory]
    [InlineData(1280)]
    [InlineData(440)]
    public void Now_card_shows_badge_with_Narrator_name_and_keeps_narrow_buttons_unchanged(double width) => Run(async t =>
    {
        t.Window.Width = width;
        var plain = t.Add("Send budget draft");
        await t.Open(Screen.Now);
        await t.Settle();
        Assert.DoesNotContain("Now.AskedAgain", Ids(t));
        var before = new[] { "Now.Start", "Now.Done", "Now.More" }.Select(id => t.Find<Button>(id).RenderSize).ToArray();

        // Mark chased and refresh: badge appears, buttons keep exact same sizes.
        var chasedAt = TodayAt9.AddMinutes(5);
        t.Store.Save(t.Store.Get(plain.Id)! with { Requester = "Sam Rivers", ChasedAt = chasedAt }, TaskEventCause.Mail, chasedAt);
        await t.Now.RefreshAsync();
        await t.Settle();
        var badge = t.Find<Border>("Now.AskedAgain");
        Assert.True(badge.IsVisible);
        Assert.Equal("Asked again by Sam Rivers, today", AutomationProperties.GetName((TextBlock)badge.Child));
        Assert.Equal("Asked again · today", ((TextBlock)badge.Child).Text);
        var after = new[] { "Now.Start", "Now.Done", "Now.More" }.Select(id => t.Find<Button>(id).RenderSize).ToArray();
        Assert.Equal(before, after);
    });

    [SkippableTheory]
    [InlineData(1280)]
    [InlineData(440)]
    public void Triage_card_shows_badge_for_chased_item_and_keeps_narrow_buttons_unchanged(double width) => Run(async t =>
    {
        t.Window.Width = width;
        AddChased(t, "Chased triage item", "Jo Park", TimeSpan.FromMinutes(30), TaskState.New);
        t.Add("Plain triage item", keep: false);
        await t.Open(Screen.Triage);
        await t.Settle();

        var badge = t.Find<Border>("Triage.AskedAgain");
        Assert.True(badge.IsVisible);
        Assert.StartsWith("Asked again by Jo Park,", AutomationProperties.GetName((TextBlock)badge.Child));
        var chasedSizes = new[] { "Triage.Keep", "Triage.Snooze", "Triage.Dismiss", "Triage.Done" }
            .Select(id => t.Find<Button>(id).RenderSize).ToArray();

        await t.Press("Triage.Keep");
        await t.Settle();
        Assert.DoesNotContain("Triage.AskedAgain", Ids(t));
        var plainSizes = new[] { "Triage.Keep", "Triage.Snooze", "Triage.Dismiss", "Triage.Done" }
            .Select(id => t.Find<Button>(id).RenderSize).ToArray();
        Assert.Equal(chasedSizes, plainSizes);
    });

    [SkippableFact]
    public void Pill_badge_uses_nudge_tokens_and_outlines_in_high_contrast() => Run(async t =>
    {
        await t.Open(Screen.Now);
        var style = (Style)Application.Current.Resources["Pill.Badge"];
        Assert.Same(Application.Current.Resources["Pill"], style.BasedOn);
        var pill = style.BasedOn!;
        // High contrast trigger outlines the pill with Brush.Nudge (SystemColors.WindowTextColor) so colour is never alone.
        var hcTrigger = Assert.Single(pill.Triggers.OfType<DataTrigger>());
        Assert.Equal("True", hcTrigger.Value?.ToString());
        var setter = Assert.Single(hcTrigger.Setters.OfType<Setter>());
        Assert.Equal(Border.BorderBrushProperty, setter.Property);
        // Light and dark tokens both resolve Brush.Nudge and Brush.NudgeSoft.
        ThemeManager.ForceDark = false;
        ThemeManager.Apply(Application.Current.Resources);
        var lightNudge = ((SolidColorBrush)Application.Current.Resources["Brush.Nudge"]).Color;
        ThemeManager.ForceDark = true;
        ThemeManager.Apply(Application.Current.Resources);
        var darkNudge = ((SolidColorBrush)Application.Current.Resources["Brush.Nudge"]).Color;
        ThemeManager.ForceDark = null;
        ThemeManager.Apply(Application.Current.Resources);
        Assert.NotEqual(lightNudge, darkNudge);
    });

    [SkippableFact]
    public void Folded_earlier_entry_expands_read_only_and_opens_old_task_with_Back_returning() => Run(async t =>
    {
        var dec3 = new DateTimeOffset(DateTime.UtcNow.Year, 12, 3, 14, 0, 0, TimeSpan.Zero);
        var earlier = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Send Q1 draft", Requester = "Sam Rivers", SourceKind = SourceKind.Email,
            SourceIds = ["m-old"], ConversationId = "conv-earlier", State = TaskState.Done,
            CreatedAt = dec3.AddHours(-2), AskedAt = dec3.AddHours(-2), LastTouchedAt = dec3, ClosedAt = dec3,
        };
        t.Store.Save(earlier, TaskEventCause.Mail, dec3.AddHours(-2));
        t.Service.AddComment(earlier.Id, "Sent draft v1");

        var now = DateTimeOffset.UtcNow;
        var current = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Send Q2 draft", Requester = "Sam Rivers", SourceKind = SourceKind.Email,
            SourceIds = ["m-new"], ConversationId = "conv-earlier", State = TaskState.Active,
            CreatedAt = now, AskedAt = now, LastTouchedAt = now, FollowsTaskId = earlier.Id,
        };
        t.Store.Save(current, TaskEventCause.Mail, now);

        await t.Window.ShowDetail(current.Id);
        await t.Settle();

        var toggle = t.Find<ToggleButton>("Detail.Earlier.Toggle");
        Assert.True(toggle.IsVisible);
        Assert.Equal("Earlier: done 3 Dec", toggle.Content);
        Assert.DoesNotContain("Detail.Earlier.Body", Ids(t));

        // Current timeline appears above the folded earlier task block (newest first).
        var timeline = t.Find<ItemsControl>("Detail.Timeline");
        var earlierPanel = t.Find<StackPanel>("Detail.Earlier");
        var timelineParent = Assert.IsType<StackPanel>(VisualTreeHelper.GetParent(timeline));
        Assert.Same(timelineParent, VisualTreeHelper.GetParent(earlierPanel));
        Assert.True(timelineParent.Children.IndexOf(timeline) < timelineParent.Children.IndexOf(earlierPanel));

        // Expand: reveals "Open earlier task" and the old task's read-only events (no visible Delete button on its comment).
        toggle.IsChecked = true;
        await t.Settle();
        Assert.True(t.Find<Border>("Detail.Earlier.Body").IsVisible);
        Assert.True(t.Find<Button>("Detail.Earlier.Open").IsVisible);
        Assert.DoesNotContain(t.Shown<Button>(), b => AutomationProperties.GetAutomationId(b) == "Detail.DeleteComment");

        // Open earlier task, then Back returns to the new task.
        await t.Press("Detail.Earlier.Open");
        await t.Settle();
        Assert.Equal(earlier.Id, t.Detail.TaskId);
        Assert.True(t.Detail.CanGoBack);

        await t.Press("Detail.Back");
        await t.Settle();
        Assert.Equal(current.Id, t.Detail.TaskId);
        Assert.False(t.Detail.CanGoBack);
    });
}
