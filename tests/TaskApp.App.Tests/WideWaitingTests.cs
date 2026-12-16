using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using TaskApp.App.Controls;
using TaskApp.Core;
using TaskApp.Ui.Now;
using static TaskApp.App.Tests.WideAllTasksTests;
using static TaskApp.App.Tests.WideKeysTests;
using Stage = TaskApp.App.Tests.FocusAfterActionsTests.Stage;

namespace TaskApp.App.Tests;

/// <summary>Wide All tasks (docs/ui/WIDE-MODE.md, W4): what a row's buttons do is on the task at the right.</summary>
public class WideWaitingTests
{
    private static readonly string[] OnAsk = ["Detail.Chase", "Detail.Waiting.OpenLatest", "Detail.StillWaiting", "Detail.Done", "Detail.Drop"];

    [SkippableFact]
    public void An_ask_has_its_actions_at_the_right_and_rows_hold_only_text() => Asks(async (t, asks, _) =>
    {
        Assert.DoesNotContain(Descendants(t.Find<ListBox>("AllTasks.List")).OfType<Button>(), b => b.IsVisible);
        await Select(t, asks[0]);
        Assert.StartsWith("Waiting on Sam Rivers · asked ", t.Find<TextBlock>("Detail.Meta").Text);
        Assert.DoesNotContain("Detail.Status", Ids(t));
        Assert.DoesNotContain("Detail.OpenTaskMail", Ids(t));
        Assert.Equal(["Detail.Chase"], Primaries(t)); // Add is Secondary here
        Assert.Equal("Done waiting on Confirm the catering numbers", AutomationProperties.GetName(t.Find<Button>("Detail.Done")));
        Assert.All(OnAsk, id => Assert.Contains("Confirm the catering numbers", AutomationProperties.GetName(t.Find<Button>(id))));
        Keyboard.Focus(Row(t, 0)); // the Waiting on tab has no "Include done and dropped" to stand on
        Assert.Equal([.. OnAsk, "Detail.Comment"], Tabs(t, 6));

        await Select(t, t.AllTasks.Rows[0].Id);
        Assert.DoesNotContain(Ids(t), id => id is "Detail.Chase" or "Detail.StillWaiting" or "Detail.Drop");
        Assert.True(t.Detail.CanSetStatus);
        Assert.StartsWith("from Sam Rivers", t.Detail.Meta);
        Assert.Equal("Mark this task done", AutomationProperties.GetName(t.Find<Button>("Detail.Done")));
    });

    [SkippableFact]
    public void After_Chase_Still_waiting_Show_my_reply_and_Not_yet_the_same_task_stays() => Asks(async (t, asks, opener) =>
    {
        await Select(t, asks[0]);
        await t.Press("Detail.Chase");
        Assert.Equal(("sent-1", asks[0]), (Assert.Single(opener.Asked), t.Detail.TaskId));
        Assert.NotEqual("Detail.Comment", t.FocusedId);
        await t.Press("Detail.Waiting.OpenLatest");
        Assert.Equal(("sent-1", asks[0]), (Assert.Single(opener.AskedLatest), t.Detail.TaskId));
        Assert.NotEqual("Detail.Comment", t.FocusedId);
        var before = t.Service.Get(asks[0])!.Chases;
        await t.Press("Detail.StillWaiting");
        Assert.Equal((before + 1, asks[0], asks[0]), (t.Service.Get(asks[0])!.Chases, t.AllTasks.Selected?.Id, t.Detail.TaskId));
        Assert.Equal(("Still waiting · ", "Detail.Comment"), (t.AllTasks.UndoText, t.FocusedId));

        var owed = t.AllTasks.Rows[1].Id;
        var task = t.Service.Get(owed)!;
        var made = task.CreatedAt.AddHours(-2); // the test clock stands still, and Not yet has to come after the reply
        t.Store.Save(task with { CreatedAt = made, LastTouchedAt = made, RepliedAt = made.AddHours(1), ReplyId = "reply-1" }, TaskEventCause.Owner, made);
        await t.AllTasks.RefreshAsync();
        await Select(t, owed);
        Assert.StartsWith("You replied", t.Find<TextBlock>("Detail.ReplyLine").Text);
        await t.Focus("AllTasks.History");
        Assert.Equal(["Detail.ShowReply", "Detail.NotYet", "Detail.Start", "Detail.Done"], Tabs(t, 4));
        await t.Press("Detail.ShowReply");
        Assert.Equal(("reply-1", owed, "Detail.Comment"), (opener.Asked[^1], t.Detail.TaskId, t.FocusedId));
        await t.Press("Detail.NotYet");
        Assert.Equal((owed, owed, "Detail.Comment"), (t.AllTasks.Selected?.Id, t.Detail.TaskId, t.FocusedId));
        Assert.True(t.Service.Get(owed)!.OwnerHasActed);
        Assert.DoesNotContain("Detail.NotYet", Ids(t));
    });

    [SkippableTheory]
    [InlineData("Detail.Drop", TaskState.Dropped)]
    [InlineData("Detail.Done", TaskState.Done)]
    public void Done_and_Drop_on_an_ask_go_to_the_next_row_and_Undo_comes_back(string button, TaskState state) => Asks(async (t, asks, _) =>
    {
        await Select(t, asks[0]);
        await t.Press(button);
        Assert.Equal((state, asks[1], asks[1]), (t.Service.Get(asks[0])!.State, t.AllTasks.Selected?.Id, t.Detail.TaskId));
        Assert.True(Assert.IsType<ListBoxItem>(Keyboard.FocusedElement).IsSelected);
        await t.Press("AllTasks.Undo");
        Assert.Equal((TaskState.Active, asks[0], asks[0]), (t.Service.Get(asks[0])!.State, t.AllTasks.Selected?.Id, t.Detail.TaskId));
        Assert.Contains(button, Ids(t));
    });

    [SkippableFact]
    public void A_task_still_loading_takes_no_action_and_no_click() => Asks(async (t, asks, opener) =>
    {
        await Select(t, asks[0]);
        var drop = t.Find<Button>("Detail.Drop");
        Assert.False(Click(drop, 1));
        Assert.True(Click(drop, 2)); // a double-click
        Assert.False(Click(t.Find<TextBox>("Detail.Comment"), 2)); // selects a word

        using var hold = new ManualResetEventSlim();
        var block = await Hold(t, hold);
        t.AllTasks.Selected = t.AllTasks.ListRows.Single(r => r.Id == asks[1]);
        Assert.True(Click(drop, 1)); // the pause: the first ask still stands there
        t.AllTasks.ShowNow();
        Assert.True(Click(drop, 1));
        foreach (var command in new[] { t.Detail.ChaseCommand, t.Detail.StillWaitingCommand, t.Detail.DropCommand, t.Detail.DoneCommand })
        {
            Assert.False(command.CanExecute(null));
            command.Execute(null);
        }
        hold.Set();
        await block;
        await t.Until(() => t.Detail.TaskId == asks[1]);
        Assert.Empty(opener.Asked);
        Assert.All(asks, id => Assert.Equal((TaskState.Active, 0), (t.Service.Get(id)!.State, t.Service.Get(id)!.Chases)));
        Assert.True(t.Detail.DropCommand.CanExecute(null));
    });

    [SkippableFact]
    public void A_second_or_held_Enter_on_an_action_does_nothing_where_focus_went() => Asks(async (t, asks, _) =>
    {
        await Select(t, asks[0]);
        await t.Focus("Detail.StillWaiting");
        Assert.False(Press(Key.Enter)); // the button's own
        Keyboard.Focus(t.Find<TextBox>("Detail.Comment"));
        Assert.True(Press(Key.Enter)); // twice
        await Task.Delay(600);
        Assert.True(Press(Key.Enter, repeat: true)); // held
        Assert.False(Press(Key.Enter)); // a new line of their own
    });

    [SkippableFact(Skip = NarrowGone.Reason)]
    public void Below_the_breakpoint_rows_and_the_task_page_are_as_they_were() => Asks(async (t, asks, _) =>
    {
        await Select(t, asks[0]);
        await t.Focus("Detail.Chase");
        t.Window.Width = 800; // focus on the task: its page
        await t.Settle();
        Assert.Equal((Screen.Detail, "Detail.Comment"), (t.Window.Screen, t.FocusedId));
        Assert.StartsWith("from Sam Rivers", t.Detail.Meta);
        Assert.True(t.Detail.CanSetStatus);
        Assert.Equal(["Detail.Done"], Ids(t).Where(id => OnAsk.Contains(id)));
        Assert.Equal(["Detail.Add"], Primaries(t));
        t.Window.Width = 1280;
        await t.Settle();
        Assert.Contains("Detail.Chase", Ids(t));

        await t.Focus("AllTasks.Filter");
        t.Window.Width = 800;
        await t.Settle();
        Assert.Equal(AllTasksTab.Waiting, t.AllTasks.Tab); // the tab is the view model's: it crosses the breakpoint
        foreach (var id in new[] { "Chase", "StillWaiting", "Done", "Drop" })
            Assert.Equal(2, Ids(t).Count(i => i == "AllTasks.Waiting." + id));
    });

    [SkippableFact]
    public void A_task_set_to_waiting_leaves_Tasks_for_the_Waiting_on_tab_and_keeps_its_ordinary_page() => Asks(async (t, asks, _) =>
    {
        var own = t.AllTasks.Rows[0].Id;
        await Select(t, own);
        await t.Focus("Detail.Comment"); // working on it: the page stays where the row left
        await t.Detail.SetStatusCommand.ExecuteAsync(t.Detail.StatusChoices.Single(c => c.Progress == TaskProgress.Waiting));
        await t.Until(() => t.AllTasks.OwnWaitingRows.Count == 1);
        await t.Settle();
        Assert.Equal((null, own, own), (t.AllTasks.Selected?.Id, t.AllTasks.SelectedId, t.Detail.TaskId));
        Assert.Equal("Waiting on (3)", t.AllTasks.WaitingTabLabel);
        Assert.True(t.Detail.CanSetStatus);
        Assert.DoesNotContain("Detail.Drop", Ids(t));

        await WideTabsTests.Pick(t, "AllTasks.Tab.Waiting");
        Assert.Equal(AllTasksTab.Waiting, t.AllTasks.Tab);
        Assert.Equal(own, t.AllTasks.ListRows[^1].Id); // after the asks you sent
        await Select(t, own);
        Assert.True(Row(t, t.AllTasks.ListRows.Count - 1).IsSelected);
        Assert.DoesNotContain("Detail.Drop", Ids(t));
    });

    [SkippableFact]
    public void A_reply_that_comes_while_the_task_shows_brings_its_line() => Asks(async (t, _, _) =>
    {
        var task = t.Service.Get(t.Detail.TaskId!.Value)!;
        Assert.DoesNotContain("Detail.NotYet", Ids(t));
        t.Store.Save(task with { RepliedAt = task.LastTouchedAt.AddMinutes(1), ReplyId = "reply-1" }, TaskEventCause.Owner, task.CreatedAt);
        await t.AllTasks.RefreshAsync(); // the list only: the task may have reloaded before it
        await t.Settle();
        Assert.Contains("Detail.NotYet", Ids(t));
    });

    [SkippableFact]
    public void Moving_between_asks_announces_nothing() => Asks(async (t, asks, _) =>
    {
        var said = 0;
        void Count(UIElement _) => said++;
        LiveRegion.Raised += Count;
        try { foreach (var id in new[] { asks[0], asks[1], t.AllTasks.Rows[0].Id, asks[0] }) await Select(t, id); }
        finally { LiveRegion.Raised -= Count; }
        Assert.Equal(0, said);
    });

    [SkippableFact]
    public void A_held_Esc_whose_first_press_a_menu_took_empties_nothing() => Wide(async (t, _) =>
    {
        await t.Focus("Detail.Comment");
        t.Find<TextBox>("Detail.Comment").Text = "Half a sentence";
        Assert.True(Press(Key.Escape, repeat: true));
        Assert.Equal("Half a sentence", t.Detail.CommentText);
    });

    [SkippableFact]
    public void Typing_while_Enter_waits_for_the_task_opens_no_menu_and_still_arrives() => Wide(async (t, _) =>
    {
        using var hold = new ManualResetEventSlim();
        var block = await Hold(t, hold);
        Keyboard.Focus(Row(t, 0));
        Press(Key.Down);
        Press(Key.Enter);
        Press(Key.W);
        Assert.True(Press(Key.E));
        Assert.True(Type("/"));
        Assert.Null(typeof(Now.AllTasksView).GetField("_menu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(View(t)));
        Assert.Same(Row(t, 1), Keyboard.FocusedElement);
        hold.Set();
        await block;
        await Landed(t);
    });

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)] // its rows are there before it shows, as when the app opens it on one contact
    public void A_list_opened_fresh_starts_at_the_top(bool preloaded) => Wide(async (t, _) =>
    {
        await Fill(t);
        Scroll(t).ScrollToVerticalOffset(600);
        await t.Focus("Detail.Comment");
        await t.Open(Screen.Now);
        if (preloaded) await t.AllTasks.OpenAsync();
        await t.Window.SwitchTo(Screen.AllTasks, preloaded);
        await t.Settle();
        Assert.Equal(0, Scroll(t).VerticalOffset);
    });

    /// <summary>Wide All tasks with three tasks you owe and two asks you sent.</summary>
    internal static void Asks(Func<Stage, Guid[], Opener, Task> test, double width = 1280) => Wide(async (t, tasks) =>
    {
        t.Service.Options = t.Service.Options with { TrackWaiting = true, OfferDoneOnReply = true };
        var opener = new Opener();
        t.AllTasks.UseMailOpener(opener);
        Guid Ask(string summary, string sent, int hours)
        {
            var id = Guid.NewGuid();
            t.Store.Save(tasks[1] with { Id = id, SourceKind = SourceKind.Sent, SourceIds = [sent], Summary = summary, Direction = TaskDirection.Waiting, ChaseAt = tasks[1].CreatedAt.AddHours(hours) },
                TaskEventCause.Owner, tasks[1].CreatedAt);
            return id;
        }
        Guid[] asks = [Ask("Confirm the catering numbers", "sent-1", 24), Ask("Get the lease copy", "sent-2", 48)];
        await t.AllTasks.RefreshAsync();
        await t.Settle();
        Assert.Equal(asks, t.AllTasks.WaitingRows.Select(r => r.Id));
        await test(t, asks, opener);
    }, width);

    /// <summary>Selects a task's row, on the tab it is on.</summary>
    internal static async Task Select(Stage t, Guid id)
    {
        var tab = t.AllTasks.WaitingRows.Concat(t.AllTasks.OwnWaitingRows).Any(r => r.Id == id) ? AllTasksTab.Waiting : AllTasksTab.Tasks;
        if (t.AllTasks.Tab != tab)
        {
            t.AllTasks.SetTab(tab);
            await t.Settle();
        }
        t.AllTasks.Selected = t.AllTasks.ListRows.Single(r => r.Id == id);
        await t.Until(() => t.Detail.TaskId == id);
        await t.Settle();
    }

    private static string[] Primaries(Stage t) => [.. Descendants(Page(t)).OfType<Button>()
        .Where(b => b.IsVisible && b.Style?.BasedOn == Application.Current.Resources["Button.Primary"]).Select(AutomationProperties.GetAutomationId)];

    /// <summary>Raises a mouse press on the element; whether the page took it away.</summary>
    private static bool Click(UIElement on, int clicks)
    {
        var e = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent };
        typeof(MouseButtonEventArgs).GetField("_count", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(e, clicks);
        on.RaiseEvent(e);
        return e.Handled;
    }
}
