using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using TaskApp.Core;
using TaskApp.Ui.Now;
using static TaskApp.App.Tests.WideAllTasksTests;
using static TaskApp.App.Tests.WideKeysTests;
using static TaskApp.App.Tests.WideWaitingTests;
using Stage = TaskApp.App.Tests.FocusAfterActionsTests.Stage;

namespace TaskApp.App.Tests;

/// <summary>All tasks' two tabs, "Tasks" and "Waiting on (N)" (docs/ui/WIDE-MODE.md), in both layouts, on the hidden desktop.
/// The fixture has three tasks you owe and two asks you sent.</summary>
public class WideTabsTests
{
    private const string TasksTab = "AllTasks.Tab.Tasks", WaitingTab = "AllTasks.Tab.Waiting", AskedAgainTab = "AllTasks.Tab.AskedAgain";

    /// <summary>A tab picked via the sidebar in wide mode, or via UIA SelectionItem.Select on the tab strip in narrow mode.</summary>
    internal static async Task Pick(Stage t, string id)
    {
        if (t.Window.Layout.IsWide)
        {
            var navId = id switch
            {
                WaitingTab => "Nav.Waiting",
                AskedAgainTab => "Nav.AskedAgain",
                _ => "Nav.AllTasks",
            };
            t.Find<Button>(navId).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await t.Settle();
            return;
        }
        ((ISelectionItemProvider)TabPeer(t, id).GetPattern(PatternInterface.SelectionItem)).Select();
        await t.Settle();
    }

    /// <summary>What UI Automation hands a screen reader for the tab: the tab control's own child.</summary>
    private static AutomationPeer TabPeer(Stage t, string id)
    {
        var item = t.Find<TabItem>(id);
        return UIElementAutomationPeer.CreatePeerForElement(t.Find<TabControl>("AllTasks.Tabs")).GetChildren()
            .Single(p => p is ItemAutomationPeer { Item: var owner } && ReferenceEquals(owner, item));
    }

    private static bool IsOn(Stage t, string id) =>
        ((ISelectionItemProvider)TabPeer(t, id).GetPattern(PatternInterface.SelectionItem)).IsSelected;

    private static int Shown(Stage t, string id) => Ids(t).Count(i => i == id);

    [SkippableFact]
    public void The_strip_is_two_tabs_with_the_count_and_the_selected_one_for_a_screen_reader() => Asks(async (t, asks, _) =>
    {
        var strip = UIElementAutomationPeer.CreatePeerForElement(t.Find<TabControl>("AllTasks.Tabs"));
        Assert.Equal(AutomationControlType.Tab, strip.GetAutomationControlType());
        Assert.Equal(AutomationControlType.TabItem, TabPeer(t, TasksTab).GetAutomationControlType());
        Assert.Equal(("Tasks", "Waiting on (2)"), (t.Find<TabItem>(TasksTab).Header, t.Find<TabItem>(WaitingTab).Header));
        Assert.Equal(("Tasks", "Waiting on, 2 tasks"), (TabPeer(t, TasksTab).GetName(), TabPeer(t, WaitingTab).GetName()));
        Assert.Equal((true, false), (IsOn(t, TasksTab), IsOn(t, WaitingTab)));

        await Pick(t, WaitingTab);
        Assert.Equal((AllTasksTab.Waiting, false, true), (t.AllTasks.Tab, IsOn(t, TasksTab), IsOn(t, WaitingTab)));
        await Pick(t, TasksTab);
        Assert.Equal((AllTasksTab.Tasks, true, false), (t.AllTasks.Tab, IsOn(t, TasksTab), IsOn(t, WaitingTab)));

        // The strip is one Tab stop, after Back and before the search; focusing a tab (an arrow key) selects it.
        await t.Focus("AllTasks.Back");
        Assert.Equal([TasksTab, "AllTasks.Search", "AllTasks.Filter"], Tabs(t, 3));
        Keyboard.Focus(t.Find<TabItem>(WaitingTab));
        await t.Settle();
        Assert.Equal((AllTasksTab.Waiting, true), (t.AllTasks.Tab, IsOn(t, WaitingTab)));
        await t.Focus("AllTasks.Back");
        Assert.Equal([WaitingTab, "AllTasks.Search"], Tabs(t, 2)); // the stop is the selected tab
    }, 800);

    [SkippableFact]
    public void Wide_hides_the_tab_strip_and_updates_the_heading_while_narrow_keeps_tabs_visible() => Asks(async (t, _, _) =>
    {
        Assert.DoesNotContain("AllTasks.Tabs", Ids(t));
        Assert.Equal("All tasks", t.Find<TextBlock>("AllTasks.Heading").Text);

        await Pick(t, WaitingTab);
        Assert.Equal((AllTasksTab.Waiting, "Waiting on"), (t.AllTasks.Tab, t.Find<TextBlock>("AllTasks.Heading").Text));

        await Pick(t, AskedAgainTab);
        Assert.Equal((AllTasksTab.AskedAgain, "Asked again"), (t.AllTasks.Tab, t.Find<TextBlock>("AllTasks.Heading").Text));

        await Pick(t, TasksTab);
        Assert.Equal((AllTasksTab.Tasks, "All tasks"), (t.AllTasks.Tab, t.Find<TextBlock>("AllTasks.Heading").Text));

        // Ctrl+Tab still cycles sections and updates the heading in wide mode.
        await t.Focus("AllTasks.Search");
        Assert.True(Press(Key.Tab, ModifierKeys.Control));
        await t.Settle();
        Assert.Equal((AllTasksTab.Waiting, "Waiting on"), (t.AllTasks.Tab, t.Find<TextBlock>("AllTasks.Heading").Text));

        // Narrow mode restores the horizontal tab strip and static "All tasks" heading.
        t.Window.Width = 800;
        await t.Settle();
        Assert.Contains("AllTasks.Tabs", Ids(t));
        Assert.Equal("All tasks", t.Find<TextBlock>("AllTasks.Heading").Text);
    }, 1280);

    [SkippableTheory]
    [InlineData(1280)]
    [InlineData(800)]
    public void With_nothing_waiting_the_tab_stays_without_a_count(double width) => Wide(async (t, _) =>
    {
        if (width < 900) Assert.Equal(("Tasks", "Waiting on"), (t.Find<TabItem>(TasksTab).Header, t.Find<TabItem>(WaitingTab).Header));
        else Assert.Equal("Waiting on", t.AllTasks.WaitingTabLabel);
        await Pick(t, WaitingTab);
        Assert.Equal("Nothing waiting on an answer.", t.AllTasks.EmptyText);
        Assert.True(t.AllTasks.IsEmpty);
        Assert.Equal(0, Shown(t, "AllTasks.Row"));
    }, width);

    [SkippableTheory]
    [InlineData(1280)]
    [InlineData(800)]
    public void Tasks_has_no_waiting_rows_and_Waiting_on_has_only_them_with_their_actions(double width) => Asks(async (t, asks, _) =>
    {
        Assert.Equal(0, Shown(t, "AllTasks.Waiting.Chase"));
        Assert.Equal(width > 900 ? 3 : 0, Shown(t, "AllTasks.Row")); // narrow rows are not list items
        Assert.Equal(width > 900 ? 0 : 3, Shown(t, "AllTasks.Details"));
        await Pick(t, WaitingTab);
        Assert.Equal(width > 900 ? 2 : 0, Shown(t, "AllTasks.Row"));
        Assert.Equal(width > 900 ? 0 : 2, Shown(t, "AllTasks.Waiting.Chase"));
        Assert.Equal(width > 900 ? 0 : 2, Shown(t, "AllTasks.Waiting.Drop"));
        Assert.Equal(0, Shown(t, "AllTasks.Details")); // both asks are Chase rows
        Assert.DoesNotContain("AllTasks.History", Ids(t)); // done and dropped belong to Tasks
    }, width);

    [SkippableFact]
    public void Each_tab_keeps_its_own_selection_and_a_switch_loses_no_unfinished_text() => Asks(async (t, asks, _) =>
    {
        var owed = t.AllTasks.Rows[1].Id;
        await Select(t, owed);
        t.Find<TextBox>("Detail.Comment").Text = "Half an update";
        await Pick(t, WaitingTab);
        Assert.Equal((asks[0], asks[0]), (t.AllTasks.SelectedId, t.Detail.TaskId)); // a tab's first row, the first time
        Assert.True(Row(t, 0).IsSelected);
        await Select(t, asks[1]);
        t.Find<TextBox>("Detail.Comment").Text = "Waiting update";

        await Pick(t, TasksTab);
        Assert.Equal((owed, owed, "Half an update"), (t.AllTasks.SelectedId, t.Detail.TaskId, t.Detail.CommentText));
        Assert.True(Row(t, 1).IsSelected);
        await Pick(t, WaitingTab);
        Assert.Equal((asks[1], asks[1], "Waiting update"), (t.AllTasks.SelectedId, t.Detail.TaskId, t.Detail.CommentText));
        Assert.True(Row(t, 1).IsSelected);
    });

    [SkippableTheory]
    [InlineData(1280)]
    [InlineData(800)]
    public void The_search_narrows_the_open_tab_and_the_count_shows_what_the_other_has(double width) => Asks(async (t, asks, _) =>
    {
        await t.AllTasks.SetSearchAsync("catering");
        await t.Settle();
        Assert.Equal("Waiting on (1)", width < 900 ? t.Find<TabItem>(WaitingTab).Header : t.AllTasks.WaitingTabLabel);
        Assert.Equal(0, Shown(t, width > 900 ? "AllTasks.Row" : "AllTasks.Details")); // nothing on Tasks matches
        Assert.Contains(t.Shown<TextBlock>(), b => b.Text.StartsWith("Nothing matches", StringComparison.Ordinal));

        await Pick(t, WaitingTab);
        Assert.Equal(1, Shown(t, width > 900 ? "AllTasks.Row" : "AllTasks.Waiting.Chase"));
        Assert.DoesNotContain(t.Shown<TextBlock>(), b => b.Text.StartsWith("Nothing", StringComparison.Ordinal));
        await t.AllTasks.SetSearchAsync("zebra");
        await t.Settle();
        Assert.Equal("Waiting on", width < 900 ? t.Find<TabItem>(WaitingTab).Header : t.AllTasks.WaitingTabLabel);
        Assert.Contains(t.Shown<TextBlock>(), b => b.Text.StartsWith("Nothing waiting matches", StringComparison.Ordinal));

        await t.AllTasks.SetSearchAsync("");
        await t.Settle();
        Assert.Equal(2, Shown(t, width > 900 ? "AllTasks.Row" : "AllTasks.Waiting.Chase"));
    }, width);

    [SkippableFact]
    public void Done_and_Undo_on_a_waiting_row_work_in_the_narrow_list_and_survive_a_switch() => Asks(async (t, asks, _) =>
    {
        await Pick(t, WaitingTab);
        await t.PressFirst(id => id == "AllTasks.Waiting.Done");
        Assert.Equal(TaskState.Done, t.Service.Get(asks[0])!.State);
        Assert.Equal(("Waiting on (1)", true), (t.Find<TabItem>(WaitingTab).Header, t.AllTasks.HasUndo));

        await Pick(t, TasksTab); // "Done · Undo" sits above the tabs' lists
        Assert.Contains("AllTasks.Undo", Ids(t));
        await t.Press("AllTasks.Undo");
        Assert.Equal((TaskState.Active, "Waiting on (2)", AllTasksTab.Tasks), (t.Service.Get(asks[0])!.State, t.Find<TabItem>(WaitingTab).Header, t.AllTasks.Tab));
        await Pick(t, WaitingTab);
        Assert.Equal(2, Shown(t, "AllTasks.Waiting.Done"));
    }, 800);

    [SkippableTheory]
    [InlineData(1280)]
    [InlineData(800)]
    public void Each_tab_keeps_its_scroll_place(double width) => Asks(async (t, asks, _) =>
    {
        await Fill(t);
        Scroll(t).ScrollToVerticalOffset(700);
        if (width < 900)
        {
            await t.Focus(TasksTab); // a click or an arrow key: focus is on the strip, so no row takes it and scrolls to itself
            await t.Focus(WaitingTab);
        }
        else
        {
            await t.Focus("Nav.Waiting"); // a real sidebar click moves focus off the list
            await Pick(t, WaitingTab);
        }
        Assert.Equal(AllTasksTab.Waiting, t.AllTasks.Tab);
        Assert.Equal(0, Scroll(t).VerticalOffset);
        if (width < 900) await t.Focus(TasksTab);
        else
        {
            await t.Focus("Nav.AllTasks");
            await Pick(t, TasksTab);
        }
        Assert.Equal(AllTasksTab.Tasks, t.AllTasks.Tab);
        Assert.Equal(700, Scroll(t).VerticalOffset, 1.0);
    }, width);

    [SkippableTheory]
    [InlineData(1280)]
    [InlineData(800)]
    public void A_jump_to_a_waiting_row_opens_the_Waiting_on_tab_with_the_row_selected(double width) => Asks(async (t, asks, _) =>
    {
        await t.Open(Screen.Now);
        await t.AllTasks.OpenAsync();
        t.AllTasks.JumpToWaiting(asks[1]);
        await t.Window.SwitchTo(Screen.AllTasks, preloaded: true);
        await t.Settle();
        Assert.Equal((AllTasksTab.Waiting, asks[1]), (t.AllTasks.Tab, t.AllTasks.SelectedId));
        if (width > 900)
        {
            Assert.Equal("Waiting on", t.Find<TextBlock>("AllTasks.Heading").Text);
            Assert.Equal("Active", t.Find<Button>("Nav.Waiting").Tag);
            Assert.Equal((true, asks[1]), (Row(t, 1).IsSelected, t.Detail.TaskId));
        }
        else
        {
            Assert.True(IsOn(t, WaitingTab));
            Assert.Equal(2, Shown(t, "AllTasks.Waiting.Chase"));
        }

        await t.Open(Screen.Now); // opened the usual way, it lands on Tasks again
        await t.Window.SwitchTo(Screen.AllTasks);
        await t.Settle();
        Assert.Equal(AllTasksTab.Tasks, t.AllTasks.Tab);
        if (width > 900) Assert.Equal("All tasks", t.Find<TextBlock>("AllTasks.Heading").Text);
        else Assert.True(IsOn(t, TasksTab));
    }, width);

    [SkippableFact]
    public void Ctrl_Tab_switches_from_the_list_and_Esc_goes_back_to_Now_not_to_the_other_tab() => Asks(async (t, asks, _) =>
    {
        t.AllTasks.Closed += async () => await t.Window.SwitchTo(Screen.Now); // as App.xaml.cs
        Keyboard.Focus(Row(t, 0));
        Assert.True(Press(Key.Tab, ModifierKeys.Control));
        await t.Settle();
        Assert.Equal((AllTasksTab.Waiting, true), (t.AllTasks.Tab, Keyboard.FocusedElement is ListBoxItem { IsSelected: true })); // focus stays in the list
        Assert.True(Press(Key.Tab, ModifierKeys.Control | ModifierKeys.Shift));
        await t.Settle();
        Assert.Equal((AllTasksTab.Tasks, true), (t.AllTasks.Tab, Keyboard.FocusedElement is ListBoxItem { IsSelected: true }));

        await t.Focus("AllTasks.Search"); // from the search box too
        Assert.True(Press(Key.Tab, ModifierKeys.Control));
        Assert.Equal(("AllTasks.Search", AllTasksTab.Waiting), (t.FocusedId, t.AllTasks.Tab));

        Keyboard.Focus(Row(t, 0));
        await t.Key(Key.Escape); // never just a tab switch
        Assert.Equal(Screen.Now, t.Window.Screen);
    });

    [SkippableFact]
    public void Arrow_and_Home_End_keys_switch_and_focus_tabs_on_the_strip() => Asks(async (t, _, _) =>
    {
        await t.Focus(TasksTab);
        Assert.True(Press(Key.Right));
        await t.Settle();
        Assert.Equal((AllTasksTab.Waiting, true, WaitingTab), (t.AllTasks.Tab, IsOn(t, WaitingTab), t.FocusedId));

        Assert.True(Press(Key.Right));
        await t.Settle();
        Assert.Equal((AllTasksTab.AskedAgain, true, AskedAgainTab), (t.AllTasks.Tab, IsOn(t, AskedAgainTab), t.FocusedId));

        Assert.True(Press(Key.Right)); // wraps
        await t.Settle();
        Assert.Equal((AllTasksTab.Tasks, true, TasksTab), (t.AllTasks.Tab, IsOn(t, TasksTab), t.FocusedId));

        Assert.True(Press(Key.Left)); // wraps back
        await t.Settle();
        Assert.Equal((AllTasksTab.AskedAgain, true, AskedAgainTab), (t.AllTasks.Tab, IsOn(t, AskedAgainTab), t.FocusedId));

        Assert.True(Press(Key.Home));
        await t.Settle();
        Assert.Equal((AllTasksTab.Tasks, true, TasksTab), (t.AllTasks.Tab, IsOn(t, TasksTab), t.FocusedId));

        Assert.True(Press(Key.End));
        await t.Settle();
        Assert.Equal((AllTasksTab.AskedAgain, true, AskedAgainTab), (t.AllTasks.Tab, IsOn(t, AskedAgainTab), t.FocusedId));
    }, 800);

    [SkippableFact]
    public void Ctrl_Tab_from_the_history_switch_in_narrow_keeps_focus_in_All_tasks_so_keys_keep_working() => Asks(async (t, _, _) =>
    {
        t.AllTasks.Closed += async () => await t.Window.SwitchTo(Screen.Now);
        await t.Focus("AllTasks.History");
        Assert.True(Press(Key.Tab, ModifierKeys.Control));
        await t.Settle();
        Assert.Equal(AllTasksTab.Waiting, t.AllTasks.Tab);
        Assert.True(t.Window.AllTasksView.IsKeyboardFocusWithin);

        Assert.True(Press(Key.Tab, ModifierKeys.Control));
        await t.Settle();
        Assert.Equal(AllTasksTab.AskedAgain, t.AllTasks.Tab);
        Assert.True(t.Window.AllTasksView.IsKeyboardFocusWithin);

        Assert.True(Press(Key.Tab, ModifierKeys.Control));
        await t.Settle();
        Assert.Equal(AllTasksTab.Tasks, t.AllTasks.Tab);
        Assert.True(t.Window.AllTasksView.IsKeyboardFocusWithin);

        await t.Key(Key.Escape);
        Assert.Equal(Screen.Now, t.Window.Screen);
    }, 800);
}
