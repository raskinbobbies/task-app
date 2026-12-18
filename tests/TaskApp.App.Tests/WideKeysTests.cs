using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using TaskApp.Core;
using TaskApp.Ui.Now;
using static TaskApp.App.Tests.WideAllTasksTests;
using Stage = TaskApp.App.Tests.FocusAfterActionsTests.Stage;

namespace TaskApp.App.Tests;

/// <summary>Wide All tasks' keys between the list and the task, and what crossing the breakpoint keeps (docs/ui/WIDE-MODE.md).
/// Keys are WPF events raised on the focused element; nothing is sent to the system.</summary>
public class WideKeysTests
{
    [SkippableTheory]
    [InlineData(ModifierKeys.None)]
    [InlineData(ModifierKeys.Shift)]
    public void F6_goes_between_the_list_and_the_task(ModifierKeys shift) => Wide(async (t, _) =>
    {
        Row(t, 1).IsSelected = true;
        Keyboard.Focus(Row(t, 1));
        Assert.True(Press(Key.F6, shift));
        await t.Until(() => t.FocusedId == "Detail.Comment"); // it was still loading
        Assert.Equal(t.AllTasks.Rows[1].Id, t.Detail.TaskId);
        Assert.True(Press(Key.F6, shift, repeat: true)); // held: no flicker between the two
        await t.Settle();
        Assert.Equal("Detail.Comment", t.FocusedId);

        t.Find<TextBox>("Detail.Comment").Text = "Half a sentence";
        Press(Key.F6, shift);
        await t.Settle();
        Assert.Same(Row(t, 1), Keyboard.FocusedElement);
        Assert.Equal("Half a sentence", t.Detail.CommentText);
        Assert.False(Press(Key.F6, ModifierKeys.Control));
    });

    [SkippableFact]
    public void Enter_on_a_row_goes_to_its_update_box_once_the_task_has_loaded_and_no_further() => Wide(async (t, _) =>
    {
        using var hold = new ManualResetEventSlim();
        var block = await Hold(t, hold);
        Keyboard.Focus(Row(t, 0));
        Press(Key.Down);
        Assert.True(Press(Key.Enter));
        await t.Settle();
        Assert.Same(Row(t, 1), Keyboard.FocusedElement); // never the last task's box
        hold.Set();
        await block;
        await Landed(t);
        Assert.Equal(t.AllTasks.Rows[1].Id, t.Detail.TaskId);

        Assert.True(Press(Key.Enter)); // pressed twice
        await Task.Delay(600);
        Assert.True(Press(Key.Enter, repeat: true)); // or still held
        Assert.False(Press(Key.Enter)); // a new line of their own
        Assert.False(Press(Key.Enter, repeat: true));

        await t.Settle();
        Keyboard.Focus(Row(t, 1));
        Press(Key.Enter); // loaded already: at once
        Assert.Equal("Detail.Comment", t.FocusedId);
        Press(Key.A);
        Assert.False(Press(Key.Enter)); // they type fast
    });

    [SkippableFact]
    public void Going_on_in_the_list_while_the_task_loads_stays_in_the_list() => Wide(async (t, _) =>
    {
        foreach (var then in new Action[] { () => Press(Key.Tab), () => Keyboard.Focus(t.Find<TextBox>("AllTasks.Search")) })
        {
            using var hold = new ManualResetEventSlim();
            var block = await Hold(t, hold);
            Row(t, t.AllTasks.ListRows.IndexOf(t.AllTasks.Selected!) == 1 ? 2 : 1).IsSelected = true;
            Keyboard.Focus(Row(t, t.AllTasks.ListRows.IndexOf(t.AllTasks.Selected!)));
            Press(Key.Enter);
            then();
            hold.Set();
            await block;
            await t.Until(() => t.Detail.HasTask);
            Assert.NotEqual("Detail.Comment", t.FocusedId);
        }
        await t.AllTasks.SetSearchAsync("zebra");
        await t.Focus("AllTasks.Search");
        Press(Key.F6); // nothing at the right to go to
        await t.AllTasks.SetSearchAsync("room");
        await t.Until(() => t.Detail.HasTask);
        Assert.Equal("AllTasks.Search", t.FocusedId);
    });

    [SkippableFact]
    public void Search_and_the_contact_menu_open_from_the_task_but_not_from_its_text_box() => Wide(async (t, _) =>
    {
        await t.Focus("Detail.Done");
        Assert.True(Press(Key.F, ModifierKeys.Control));
        Assert.Equal("AllTasks.Search", t.FocusedId);
        await t.Focus("Detail.Comment");
        Assert.True(Press(Key.F, ModifierKeys.Control));
        Assert.Equal("AllTasks.Search", t.FocusedId);

        await t.Focus("Detail.Comment");
        Assert.False(Type("/"));
        Assert.False(Press(Key.E));
        Assert.Equal("Detail.Comment", t.FocusedId);
        await t.Focus("Detail.Done");
        Assert.True(Type("/"));
        Assert.Equal("AllTasks.Search", t.FocusedId);

        await t.Focus("Detail.Done");
        Assert.True(Press(Key.E));
        var menu = Menu();
        var contact = menu.Items.OfType<MenuItem>().First();
        menu.IsOpen = false;
        await t.Settle();
        await t.Focus("Detail.Done");
        contact.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await t.Settle();
        Assert.Equal((true, "AllTasks.Clear"), (t.AllTasks.IsFiltered, t.FocusedId));

        // From one contact to another: the first one's task doesn't stay at the right.
        var mail = new SourceMessage("m-noor", SourceKind.Email, "Noor Haddad", "noor.haddad@example.test", ["me@example.test"], [], "Check the invoice", "Could you do this?", DateTimeOffset.UtcNow, null);
        var theirs = t.Service.Ingest(mail, new ExtractedAsk(mail.SourceId, true, "Check the invoice", "Noor Haddad", null, Effort.Medium, 0.9)).Task!.Id;
        t.Service.Keep(theirs);
        await t.AllTasks.RefreshAsync();
        await t.Focus("Detail.Done");
        Press(Key.E);
        menu = Menu();
        contact = menu.Items.OfType<MenuItem>().Single(i => AutomationProperties.GetName(i).Contains("Noor"));
        menu.IsOpen = false;
        await t.Focus("Detail.Done");
        contact.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await t.Settle();
        Assert.Equal((theirs, theirs), (t.AllTasks.Selected?.Id, t.Detail.TaskId));

        ContextMenu Menu() => (ContextMenu)typeof(Now.AllTasksView).GetField("_menu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(View(t))!;
    });

    [SkippableFact]
    public void Esc_takes_one_step_at_a_time_from_the_task_to_Now() => Wide(async (t, _) =>
    {
        t.AllTasks.Closed += async () => await t.Window.SwitchTo(Screen.Now); // as App.xaml.cs
        await t.Press("Detail.Ask");
        await t.Focus("Detail.Comment");
        t.Find<TextBox>("Detail.Comment").Text = "Half a sentence";
        await t.AllTasks.SetSearchAsync("the");
        await t.Settle();

        await t.Key(Key.Escape);
        Assert.Equal(("", true, "Detail.Comment"), (t.Detail.CommentText, t.Detail.Ask!.IsOpen, t.FocusedId));
        await t.Key(Key.Escape, repeat: true); // held
        Assert.True(t.Detail.Ask.IsOpen);
        await t.Key(Key.Escape);
        Assert.Equal((false, "Detail.Comment"), (t.Detail.Ask.IsOpen, t.FocusedId));
        await t.Key(Key.Escape);
        Assert.Same(Row(t, 0), Keyboard.FocusedElement);
        Assert.Equal((Screen.AllTasks, "the"), (t.Window.Screen, t.AllTasks.SearchText));

        await t.Focus("AllTasks.Search");
        await t.Key(Key.Escape);
        Assert.Equal((Screen.AllTasks, ""), (t.Window.Screen, t.AllTasks.SearchText));
        await t.Key(Key.Escape, repeat: true);
        Assert.Equal(Screen.AllTasks, t.Window.Screen);
        await t.Key(Key.Escape);
        Assert.Equal(Screen.Now, t.Window.Screen);
        Assert.True(Press(Key.Escape, repeat: true)); // Esc on Now closes the window
    });

    [SkippableFact]
    public void A_comment_edits_inline_Esc_cancels_it_first_and_Save_rewrites_it() => Wide(async (t, _) =>
    {
        var id = t.Detail.TaskId!.Value;
        var comment = t.Service.AddComment(id, "Fictional update");
        await t.Detail.RefreshAsync();
        await t.Settle();
        bool EditBoxShown() => t.Shown<TextBox>().Any(b => AutomationProperties.GetAutomationId(b) == "Detail.Comment.EditBox");
        Assert.False(EditBoxShown());
        t.Find<TextBox>("Detail.Comment").Text = "Half a sentence";

        await t.Press("Detail.Comment.Edit");
        await t.Until(() => t.FocusedId == "Detail.Comment.EditBox");
        Assert.Equal("Fictional update", t.Find<TextBox>("Detail.Comment.EditBox").Text);
        Assert.Contains(t.Shown<Button>(), b => AutomationProperties.GetAutomationId(b) == "Detail.Comment.Save");
        Assert.Contains(t.Shown<Button>(), b => AutomationProperties.GetAutomationId(b) == "Detail.Comment.Cancel");

        // Esc leaves the edit before it empties the update box or leaves the task.
        await t.Key(Key.Escape);
        Assert.False(t.Detail.IsEditingComment);
        Assert.False(EditBoxShown());
        Assert.Equal("Half a sentence", t.Detail.CommentText);
        Assert.True(t.Window.ShowsTask);
        Assert.Equal("Fictional update", t.Service.History(id).Single(e => e.Seq == comment.Seq).Text);

        await t.Press("Detail.Comment.Edit");
        await t.Until(() => t.FocusedId == "Detail.Comment.EditBox");
        t.Find<TextBox>("Detail.Comment.EditBox").Text = "Fictional update, edited";
        await t.Press("Detail.Comment.Save");
        await t.Until(() => !t.Detail.IsEditingComment && !EditBoxShown());

        Assert.Equal("Fictional update, edited", t.Service.History(id).Single(e => e.Seq == comment.Seq).Text);
        Assert.Contains(t.Detail.Lines, l => l.Seq == comment.Seq && l.Text == "Fictional update, edited");
        await t.Until(() => t.FocusedId == "Detail.Comment");
        Assert.Equal("Half a sentence", t.Detail.CommentText);
    });

    [SkippableFact]
    public void Going_to_the_list_keeps_a_deleted_comments_Undo_and_another_task_ends_it() => Wide(async (t, tasks) =>
    {
        t.Service.AddComment(t.Detail.TaskId!.Value, "Fictional update");
        await t.Detail.RefreshAsync();
        await t.Settle();
        await t.Press("Detail.DeleteComment");
        Assert.Equal("Detail.RestoreComment", t.FocusedId);
        await t.Key(Key.Escape);
        Assert.Same(Row(t, 0), Keyboard.FocusedElement);
        Assert.True(t.Detail.HasDeletedComment);

        // Also when the task has left the list, where Esc otherwise selects the first row.
        await t.Focus("Detail.RestoreComment");
        var id = t.Detail.TaskId;
        t.Service.Done(id!.Value);
        await t.AllTasks.RefreshAsync();
        await t.Settle();
        Assert.Null(t.AllTasks.Selected);
        await t.Key(Key.Escape);
        Assert.Same(Row(t, 0), Keyboard.FocusedElement);
        await Task.Delay(300); // a selected row's task follows after a pause
        Assert.Equal((id, true), (t.Detail.TaskId, t.Detail.HasDeletedComment));

        Press(Key.Enter);
        await Landed(t);
        Assert.Equal((t.AllTasks.Rows[0].Id, false), (t.Detail.TaskId, t.Detail.HasDeletedComment));
    });

    [SkippableFact]
    public void Tab_goes_through_the_list_side_then_down_the_task() => Wide(async (t, _) =>
    {
        t.Service.AddComment(t.Detail.TaskId!.Value, "Fictional update");
        await t.Detail.RefreshAsync();
        t.Find<TextBox>("Detail.Comment").Text = "Half a sentence"; // Add is on
        await t.Focus("AllTasks.Search");
        Assert.Equal(["AllTasks.Filter", "AllTasks.CategoryFilter", "AllTasks.Row", "AllTasks.History", "Detail.Category"], Tabs(t, 5));
        var rest = Tabs(t, 15);
        Assert.Equal(["Detail.Start", "Detail.Done", "Detail.Dismiss", "Detail.Ask", "Detail.More", "Detail.Comment", "Detail.Add", "Detail.DeleteComment"],
            rest.Where(id => id is "Detail.Start" or "Detail.Done" or "Detail.Dismiss" or "Detail.Ask" or "Detail.More" or "Detail.Comment" or "Detail.Add" or "Detail.DeleteComment"));
    });

    [SkippableFact]
    public void With_no_row_selected_the_list_is_still_a_stop_and_F6_and_the_arrows_work() => Wide(async (t, tasks) =>
    {
        await t.Focus("Detail.Comment");
        var id = t.Detail.TaskId!.Value;
        await t.LeaveAndComeBack(() => { t.Service.Done(id); return Task.CompletedTask; });
        Assert.Null(t.AllTasks.Selected);
        await t.Focus("AllTasks.Filter");
        Assert.Equal(["AllTasks.CategoryFilter", "AllTasks.Row", "AllTasks.History"], Tabs(t, 3));

        await t.Focus("Detail.Comment");
        Press(Key.F6);
        await t.Settle();
        Assert.Same(Row(t, 0), Keyboard.FocusedElement);
        await t.AllTasks.RefreshAsync();
        await t.Settle();
        Assert.Same(Row(t, 0), Keyboard.FocusedElement); // a refresh doesn't take it to the filter
        Assert.Equal((id, null), (t.Detail.TaskId, t.AllTasks.Selected)); // a look at the list changes nothing
        Press(Key.Down);
        Assert.Equal(t.AllTasks.Rows[1].Id, t.AllTasks.Selected?.Id);
        Assert.Same(Row(t, 1), Keyboard.FocusedElement);
    });

    [SkippableFact]
    public void A_long_list_scrolls_to_the_row_the_keys_select() => Wide(async (t, _) =>
    {
        await Fill(t);
        foreach (var (key, row) in new[] { (Key.End, 32), (Key.Up, 31), (Key.Home, 0) })
        {
            Press(key);
            Row(t, row).BringIntoView(); // what focus does after a real key press
            await t.Settle();
            Assert.True(InView(t, Row(t, row)), $"row {row}");
        }
    });

    [SkippableFact]
    public void The_list_keeps_its_place_across_the_breakpoint_both_ways() => Wide(async (t, _) =>
    {
        await Fill(t);
        await t.Focus("AllTasks.Search");
        Scroll(t).ScrollToVerticalOffset(700);
        await t.Settle();
        var top = TopRow(t);
        Assert.NotEqual(t.AllTasks.ListRows[0].Id, top);
        // In view already: narrowing to the list brings the selected row into view.
        t.AllTasks.SelectShown(t.AllTasks.ListRows.SkipWhile(r => r.Id != top).ElementAt(1).Id);

        t.Window.Width = 800;
        await t.Settle();
        Assert.Equal((top, "AllTasks.Search"), (TopRow(t), t.FocusedId));
        t.Window.Width = 1280;
        await t.Settle();
        Assert.Equal(700, Scroll(t).VerticalOffset, 1.0); // to the part of a row
        t.Window.Width = 800;
        await t.Settle();
        Scroll(t).ScrollToVerticalOffset(Scroll(t).VerticalOffset + 400);
        await t.Settle();
        top = TopRow(t);
        t.Window.Width = 1280;
        await t.Settle();
        Assert.Equal((top, "AllTasks.Search"), (TopRow(t), t.FocusedId));

        t.Window.Width = 800;
        await t.Settle();
        Scroll(t).ScrollToTop();
        await t.Settle();
        t.Window.Width = 1280; // not where this side was last
        await t.Settle();
        Assert.Equal(0, Scroll(t).VerticalOffset);
    });

    [SkippableFact]
    public void An_Undo_that_lands_after_the_owner_went_to_the_next_task_leaves_it_under_their_typing() => Wide(async (t, _) =>
    {
        var next = t.AllTasks.Rows[1].Id;
        await t.Press("Detail.Done");
        using var hold = new ManualResetEventSlim();
        var block = await Hold(t, hold);
        var undo = t.AllTasks.UndoCommand.ExecuteAsync(); // pressed; its save waits
        Keyboard.Focus(t.Find<TextBox>("Detail.Comment"));
        t.Find<TextBox>("Detail.Comment").Text = "Half a sentence";
        hold.Set();
        await Task.WhenAll(block, undo);
        await t.Settle();
        Assert.Equal(3, t.AllTasks.ListRows.Count);
        Assert.Equal((next, next, "Half a sentence", "Detail.Comment"), (t.Detail.TaskId, t.AllTasks.Selected?.Id, t.Detail.CommentText, t.FocusedId));
    });

    internal static async Task Fill(Stage t)
    {
        for (var i = 0; i < 30; i++) t.Add($"Fictional task {i}" + (i % 3 == 0 ? " with a title long enough to need a second line in a list as narrow as this one is" : ""));
        await t.AllTasks.RefreshAsync();
        await t.Settle();
    }

    internal static ScrollViewer Scroll(Stage t) => Descendants(View(t)).OfType<ScrollViewer>().First(s => s.IsVisible && Descendants(s).OfType<ItemsPresenter>().Any());

    private static bool InView(Stage t, FrameworkElement e)
    {
        var top = e.TranslatePoint(default, Scroll(t)).Y;
        return top >= 0 && top + e.ActualHeight <= Scroll(t).ViewportHeight + 0.5; // half a pixel: a last row flush with the bottom
    }

    /// <summary>The first row with any of it in view, in either layout.</summary>
    private static Guid TopRow(Stage t) => Descendants(Scroll(t)).OfType<FrameworkElement>()
        .Where(e => e is ListBoxItem || e is ContentPresenter { Content: TaskRow } && ItemsControl.ItemsControlFromItemContainer(e) is not null)
        .Where(e => e.TranslatePoint(new Point(0, e.ActualHeight), Scroll(t)).Y > 0.5)
        .Select(e => e.DataContext is ListRow row ? row.Id : ((TaskRow)e.DataContext).Id).First();

    internal static List<string> Tabs(Stage t, int count) => [.. Enumerable.Range(0, count).Select(_ =>
    {
        ((UIElement)Keyboard.FocusedElement).MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
        return t.FocusedId;
    })];

    /// <summary>Holds the store, so the next load waits.</summary>
    internal static async Task<Task> Hold(Stage t, ManualResetEventSlim hold)
    {
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var block = t.Core.RunAsync(_ => t.Store.Atomic(() => { holding.SetResult(); return hold.Wait(TimeSpan.FromSeconds(20)); }));
        await holding.Task;
        return block;
    }

    /// <summary>Waits for the update box to have focus, and not a moment longer: what a second quick Enter does is next.</summary>
    internal static async Task Landed(Stage t)
    {
        for (var i = 0; i < 400 && t.FocusedId != "Detail.Comment"; i++) await Task.Delay(5);
        Assert.Equal("Detail.Comment", t.FocusedId);
    }

    /// <summary>Raises the preview of a key press on the focused element; whether something took it.</summary>
    internal static bool Press(Key key, ModifierKeys modifiers = ModifierKeys.None, bool repeat = false)
    {
        var target = (UIElement)Keyboard.FocusedElement;
        var device = modifiers == ModifierKeys.None ? Keyboard.PrimaryDevice : new HeldModifiers(modifiers);
        var e = new KeyEventArgs(device, PresentationSource.FromVisual(target)!, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        if (repeat) typeof(KeyEventArgs).GetMethod("SetRepeat", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(e, [true]);
        target.RaiseEvent(e);
        return e.Handled;
    }

    internal static bool Type(string text)
    {
        var e = new TextCompositionEventArgs(Keyboard.PrimaryDevice, new TextComposition(InputManager.Current, Keyboard.FocusedElement, text)) { RoutedEvent = TextCompositionManager.PreviewTextInputEvent };
        Keyboard.FocusedElement.RaiseEvent(e);
        return e.Handled;
    }

    /// <summary>A keyboard that says Ctrl or Shift is down, so no key has to be.</summary>
    private sealed class HeldModifiers(ModifierKeys held) : KeyboardDevice(InputManager.Current)
    {
        protected override KeyStates GetKeyStatesFromSystem(Key key) =>
            key == Key.LeftShift && held.HasFlag(ModifierKeys.Shift) || key == Key.LeftCtrl && held.HasFlag(ModifierKeys.Control) ? KeyStates.Down : KeyStates.None;
    }
}
