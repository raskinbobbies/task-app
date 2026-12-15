using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TaskApp.App.Theme;
using TaskApp.Core;
using TaskApp.Ui.Now;
using static TaskApp.App.Tests.FocusAfterActionsTests;
using static TaskApp.App.Tests.WideAllTasksTests;
using static TaskApp.App.Tests.WideKeysTests;

namespace TaskApp.App.Tests;

/// <summary>"Asked again" tab and amber badge in the real WPF views (wide and narrow), on the hidden desktop.</summary>
public class AskedAgainTests
{
    private const string TasksTab = "AllTasks.Tab.Tasks", WaitingTab = "AllTasks.Tab.Waiting", AskedAgainTab = "AllTasks.Tab.AskedAgain";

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

    private static AutomationPeer TabPeer(Stage t, string id)
    {
        var item = t.Find<TabItem>(id);
        return UIElementAutomationPeer.CreatePeerForElement(t.Find<TabControl>("AllTasks.Tabs")).GetChildren()
            .Single(p => p is ItemAutomationPeer { Item: var owner } && ReferenceEquals(owner, item));
    }

    private static void RunChased(Func<Stage, TaskItem, TaskItem, Task> body, double width = 1280) => Run(async t =>
    {
        t.Window.Width = width;
        var older = AddChased(t, "Send budget draft", "Sam Rivers", TimeSpan.FromDays(2));
        var newer = AddChased(t, "Confirm vendor date", "Jo Park", TimeSpan.FromMinutes(30));
        t.Add("Book the room");
        await t.Open(Screen.AllTasks);
        await t.Settle();
        await body(t, newer, older);
    });

    [SkippableTheory]
    [InlineData(1280)]
    [InlineData(800)]
    public void Asked_again_tab_cycles_with_Ctrl_Tab_shows_badge_and_Narrator_names_and_Esc_goes_to_Now(double width) => RunChased(async (t, newer, older) =>
    {
        t.AllTasks.Closed += async () => await t.Window.SwitchTo(Screen.Now);
        if (width < 900)
        {
            Assert.Equal("Asked again (2)", t.Find<TabItem>(AskedAgainTab).Header);
            Assert.Equal("Asked again, 2 tasks", TabPeer(t, AskedAgainTab).GetName());
        }
        else
        {
            Assert.Equal("Asked again (2)", t.AllTasks.AskedAgainTabLabel);
            Assert.Equal("Asked again, 2 tasks", t.AllTasks.AskedAgainTabName);
        }

        // Tasks tab has 2 chased rows (with badges) and 1 plain row (no badge).
        var badges = t.Shown<Border>().Where(b => AutomationProperties.GetAutomationId(b) == "AllTasks.Row.AskedAgain").ToList();
        Assert.Equal(2, badges.Count);
        Assert.Contains(badges, b => AutomationProperties.GetName((TextBlock)b.Child) == "Asked again by Jo Park, today");

        // Ctrl+Tab cycles Tasks -> Waiting -> AskedAgain -> Tasks; Ctrl+Shift+Tab cycles back.
        await t.Focus("AllTasks.Search");
        Assert.True(Press(Key.Tab, ModifierKeys.Control));
        Assert.Equal(AllTasksTab.Waiting, t.AllTasks.Tab);
        Assert.True(Press(Key.Tab, ModifierKeys.Control));
        Assert.Equal(AllTasksTab.AskedAgain, t.AllTasks.Tab);
        await t.Settle();

        Assert.Equal([newer.Id, older.Id], t.AllTasks.ListRows.Select(r => r.Id));
        if (width > 900)
        {
            Assert.Equal("Asked again", t.Find<TextBlock>("AllTasks.Heading").Text);
            Assert.Equal((newer.Id, newer.Id), (t.AllTasks.SelectedId, t.Detail.TaskId));
            Assert.StartsWith("Asked again by Jo Park, today.", AutomationProperties.GetName(Row(t, 0)));
        }
        else
        {
            Assert.Equal(2, Ids(t).Count(i => i == "AllTasks.Details"));
        }

        Assert.True(Press(Key.Tab, ModifierKeys.Control | ModifierKeys.Shift));
        Assert.Equal(AllTasksTab.Waiting, t.AllTasks.Tab);
        Assert.True(Press(Key.Tab, ModifierKeys.Control | ModifierKeys.Shift));
        Assert.Equal(AllTasksTab.Tasks, t.AllTasks.Tab);

        // Esc goes back to Now, not to another tab.
        await WideTabsTests.Pick(t, AskedAgainTab);
        await t.Key(Key.Escape);
        Assert.Equal(Screen.Now, t.Window.Screen);
    }, width);

    [SkippableTheory]
    [InlineData(1280)]
    [InlineData(800)]
    public void JumpToAskedAgain_selects_the_chased_row_and_Done_Undo_works(double width) => RunChased(async (t, newer, older) =>
    {
        await t.Open(Screen.Now);
        await t.AllTasks.OpenAsync();
        t.AllTasks.JumpToAskedAgain(older.Id);
        await t.Window.SwitchTo(Screen.AllTasks, preloaded: true);
        await t.Settle();
        Assert.Equal((AllTasksTab.AskedAgain, older.Id), (t.AllTasks.Tab, t.AllTasks.SelectedId));
        if (width > 900) Assert.Equal(older.Id, t.Detail.TaskId);

        if (width <= 900)
        {
            await t.PressFirst(id => id == "AllTasks.Done");
            Assert.Equal("Asked again (1)", t.Find<TabItem>(AskedAgainTab).Header);
            await t.Press("AllTasks.Undo");
            Assert.Equal("Asked again (2)", t.Find<TabItem>(AskedAgainTab).Header);
        }
    }, width);

    [SkippableFact]
    public void Crossing_the_breakpoint_on_Asked_again_keeps_focus_and_selection_on_the_chased_row() => RunChased(async (t, newer, older) =>
    {
        await WideTabsTests.Pick(t, AskedAgainTab);
        t.AllTasks.Selected = t.AllTasks.ListRows.Single(r => r.Id == older.Id);
        t.AllTasks.ShowNow();
        await t.Settle();
        Keyboard.Focus(Row(t, 1));
        await t.Settle();

        // Wide -> narrow: ReturnButton finds older's Details button in AskedAgainList (not the collapsed RowList).
        t.Window.Width = 800;
        await t.Settle();
        Assert.Equal(AllTasksTab.AskedAgain, t.AllTasks.Tab);
        Assert.Equal("AllTasks.Details", t.FocusedId);
        Assert.Equal(older.Id, ((TaskRow)((FrameworkElement)Keyboard.FocusedElement).DataContext).Id);

        // Narrow -> wide: keeps selection on the focused chased row.
        t.Window.Width = 1280;
        await t.Settle();
        Assert.Equal((AllTasksTab.AskedAgain, older.Id, older.Id), (t.AllTasks.Tab, t.AllTasks.SelectedId, t.Detail.TaskId));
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
        Assert.Equal("Sam Rivers · today", t.Find<TextBlock>("Now.AskedAgainDetail").Text);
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
        var chasedSizes = new[] { "Triage.Keep", "Triage.Snooze", "Triage.NotForMe", "Triage.Done" }
            .Select(id => t.Find<Button>(id).RenderSize).ToArray();

        await t.Press("Triage.Keep");
        await t.Settle();
        Assert.DoesNotContain("Triage.AskedAgain", Ids(t));
        var plainSizes = new[] { "Triage.Keep", "Triage.Snooze", "Triage.NotForMe", "Triage.Done" }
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

        var toggle = t.Find<System.Windows.Controls.Primitives.ToggleButton>("Detail.Earlier.Toggle");
        Assert.True(toggle.IsVisible);
        Assert.Equal("Earlier: done 3 Dec", toggle.Content);
        Assert.DoesNotContain("Detail.Earlier.Body", Ids(t));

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
