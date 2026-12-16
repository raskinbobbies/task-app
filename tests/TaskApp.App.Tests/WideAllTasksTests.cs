using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TaskApp.App.Controls;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Now;
using Stage = TaskApp.App.Tests.FocusAfterActionsTests.Stage;

namespace TaskApp.App.Tests;

/// <summary>Wide All tasks (docs/ui/WIDE-MODE.md, W3) in the real main window, off screen: the list with the selected task
/// beside it, and the same screen below the breakpoint.</summary>
public class WideAllTasksTests
{
    [SkippableTheory]
    [InlineData(900, 280)]
    [InlineData(1280, 339)]
    [InlineData(1920, 440)]
    public void The_list_is_beside_the_task(double width, double list) => Wide(async (t, _) =>
    {
        var (view, page) = (View(t), Page(t));
        var contexts = (view.DataContext, page.DataContext);
        var sheet = (Border)t.Window.FindName("Sheet");
        var sheetLeft = WideLayout.Sidebar + list;
        Assert.Equal(sheetLeft, Left(t, sheet), 1.0);
        Assert.Equal(sheetLeft, Left(t, view) + view.ActualWidth + 24, 1.0);
        var box = t.Find<TextBox>("Detail.Comment");
        Assert.InRange(box.ActualWidth, 320, 680);
        Assert.Equal(sheetLeft + (width - sheetLeft) / 2, Left(t, box) + box.ActualWidth / 2, 1.5); // centred on the sheet
        Assert.DoesNotContain("Detail.Back", Ids(t));
        Assert.DoesNotContain(Descendants(Row(t, 0)).OfType<Button>(), b => b.IsVisible); // a row holds only its text
        Assert.Equal(contexts, (view.DataContext, page.DataContext));
    }, width);

    [SkippableTheory]
    [InlineData(1280, 1.0)] // the laptop, maximised at 150 % scale
    [InlineData(1400, 1.5)]
    public void The_buttons_are_in_view_on_a_low_screen_and_with_larger_text(double width, double text) => Wide(async (t, _) =>
    {
        using var size = new TextSize(Application.Current.Resources, text);
        t.Window.Height = 672;
        await t.Settle();
        Assert.Contains("AllTasks.List", Ids(t)); // still wide
        Assert.DoesNotContain("AllTasks.Back", Ids(t));
        foreach (var id in new[] { "AllTasks.Filter", "AllTasks.History", "Detail.Done", "Detail.Comment", "Detail.Add", "Detail.Ask" })
        {
            var control = t.Find<FrameworkElement>(id);
            var at = control.TransformToAncestor(t.Window).TransformBounds(new Rect(control.RenderSize));
            Assert.True(at.Left >= 0 && at.Top >= 0 && at.Right <= width && at.Bottom <= 672, $"{id} is at {at}");
        }
    }, width);

    [SkippableFact]
    public void A_long_title_takes_two_lines() => Wide(async (t, _) =>
    {
        var id = t.Add("Send the finance team the revised staffing numbers for the first quarter, with the regional split they asked for").Id;
        await t.AllTasks.RefreshAsync();
        await t.Settle();
        var row = Row(t, t.AllTasks.ListRows.ToList().FindIndex(r => r.Id == id));
        Assert.Equal(40, Descendants(row).OfType<TextBlock>().Single(b => b.Name == "Summary").ActualHeight, 2.0);
    });

    [SkippableFact]
    public void It_opens_on_the_top_row_and_the_task_follows_the_selection_after_the_pause() => Wide(async (t, tasks) =>
    {
        Assert.Same(Row(t, 0), Keyboard.FocusedElement);
        Assert.Equal(t.AllTasks.Rows[0].Id, t.Detail.TaskId);
        Assert.Equal(((SolidColorBrush)Application.Current.Resources["Brush.Accent"]).Color,
            ((SolidColorBrush)Descendants(Row(t, 0)).OfType<TextBlock>().Single(b => b.Name == "Summary").Foreground).Color);

        var opened = new List<Guid?>();
        t.AllTasks.ShowTask += opened.Add;
        Press(Key.Down);
        Press(Key.Down);
        Assert.Equal(t.AllTasks.Rows[0].Id, t.Detail.OpenId);
        Assert.Same(Row(t, 2), Keyboard.FocusedElement);
        await t.Until(() => t.Detail.TaskId == t.AllTasks.Rows[2].Id);
        Assert.Equal([t.AllTasks.Rows[2].Id], opened); // the one passed on the way never loaded

        foreach (var (key, row) in new[] { (Key.Down, 2), (Key.Home, 0), (Key.Up, 0), (Key.End, 2), (Key.PageUp, 0), (Key.PageDown, 2) })
        {
            Press(key);
            Assert.Same(Row(t, row), Keyboard.FocusedElement);
        }

        Row(t, 1).IsSelected = true; // what a click does
        await t.Until(() => t.Detail.TaskId == t.AllTasks.Rows[1].Id);
        Row(t, 1).SetCurrentValue(ListBoxItem.IsSelectedProperty, false); // Ctrl+click
        await t.Settle();
        Assert.True(Row(t, 1).IsSelected);
    });

    [SkippableFact]
    public void Done_on_the_task_selects_the_next_row_and_Undo_brings_it_back() => Wide(async (t, _) =>
    {
        var ids = t.AllTasks.Rows.Select(r => r.Id).ToArray();
        await t.Press("Detail.Done");
        Assert.Equal(TaskState.Done, t.Service.Get(ids[0])!.State);
        Assert.Equal((ids[1], ids[1]), (t.AllTasks.SelectedId, t.Detail.TaskId));
        Assert.Same(Row(t, 0), Keyboard.FocusedElement); // not the next task's Done
        Assert.DoesNotContain("Detail.Undo", Ids(t));
        Assert.Equal(TaskState.Active, t.Service.Get(ids[1])!.State);

        await t.Press("AllTasks.Undo");
        Assert.Equal((ids[0], ids[0]), (t.AllTasks.SelectedId, t.Detail.TaskId));
        Assert.Equal(TaskState.Active, t.Service.Get(ids[0])!.State);
        Assert.Same(Row(t, 0), Keyboard.FocusedElement);
        Assert.True(Row(t, 0).IsSelected);
    });

    [SkippableFact]
    public void The_second_click_of_a_double_click_does_not_reach_the_next_tasks_Done() => Wide((t, _) =>
    {
        var done = t.Find<Button>("Detail.Done");
        foreach (var clicks in new[] { 1, 2 })
        {
            var e = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent };
            typeof(MouseButtonEventArgs).GetField("_count", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(e, clicks);
            done.RaiseEvent(e);
            Assert.Equal(clicks == 2, e.Handled);
        }
        return Task.CompletedTask;
    });

    [SkippableFact]
    public void An_unfinished_update_stays_with_its_task() => Wide(async (t, _) =>
    {
        t.Find<TextBox>("Detail.Comment").Text = "Half a sentence";
        Row(t, 1).IsSelected = true;
        await t.Until(() => t.Detail.TaskId == t.AllTasks.Rows[1].Id);
        Assert.Equal("", t.Find<TextBox>("Detail.Comment").Text);
        Row(t, 0).IsSelected = true;
        await t.Until(() => t.Detail.TaskId == t.AllTasks.Rows[0].Id);
        Assert.Equal("Half a sentence", t.Find<TextBox>("Detail.Comment").Text);
    });

    [SkippableFact]
    public void Going_to_the_task_before_the_pause_is_over_goes_to_the_selected_one() => Wide(async (t, _) =>
    {
        Row(t, 2).IsSelected = true;
        Keyboard.Focus(t.Find<TextBox>("Detail.Comment"));
        Assert.Equal(t.AllTasks.Rows[2].Id, t.Detail.OpenId); // at once
        await t.Settle();
        Assert.Equal("Detail.Comment", t.FocusedId);
    });

    [SkippableFact]
    public void A_task_closed_elsewhere_stays_while_the_owner_is_on_it_and_goes_when_they_are_in_the_list() => Wide(async (t, _) =>
    {
        var ids = t.AllTasks.Rows.Select(r => r.Id).ToArray();
        await t.Focus("Detail.Comment");
        await t.LeaveAndComeBack(() => { t.Service.Done(ids[0]); return Task.CompletedTask; });
        Assert.Equal((ids[0], "Detail.Comment"), (t.Detail.TaskId, t.FocusedId));
        Assert.Null(t.AllTasks.Selected);

        await t.Key(Key.Escape); // nothing typed: to the list
        Assert.Equal((Screen.AllTasks, ids[1]), (t.Window.Screen, t.AllTasks.SelectedId));
        Assert.Same(Row(t, 0), Keyboard.FocusedElement);
        await t.LeaveAndComeBack(() => { t.Service.Done(ids[1]); return Task.CompletedTask; });
        Assert.Equal((ids[2], ids[2]), (t.AllTasks.SelectedId, t.Detail.TaskId));
        Assert.Same(Row(t, 0), Keyboard.FocusedElement);
    });

    [SkippableFact]
    public void With_no_rows_the_task_side_is_empty_and_the_list_says_why() => Wide(async (t, _) =>
    {
        await t.AllTasks.SetSearchAsync("zebra");
        await t.Settle();
        Assert.Contains("match", t.Find<TextBlock>("AllTasks.Empty").Text);
        Assert.Null(t.Detail.OpenId);
        Assert.DoesNotContain("Detail.Comment", Ids(t));
        await t.AllTasks.SetSearchAsync("room");
        await t.Settle();
        Assert.Equal("Book the room", t.Detail.Summary);
    });

    [SkippableFact]
    public void Moving_through_the_list_announces_nothing_and_a_row_tells_its_place() => Wide(async (t, _) =>
    {
        t.Service.AddComment(t.AllTasks.Rows[0].Id, "Fictional update");
        await t.Detail.RefreshAsync();
        await t.Settle();
        await t.Press("Detail.DeleteComment"); // its line shows, and goes with the task
        var said = 0;
        void Count(UIElement _) => said++;
        LiveRegion.Raised += Count;
        try
        {
            foreach (var row in new[] { 1, 2, 0 })
            {
                Row(t, row).IsSelected = true;
                await t.Until(() => t.Detail.TaskId == t.AllTasks.Rows[row].Id);
            }
        }
        finally { LiveRegion.Raised -= Count; }
        Assert.Equal(0, said);

        var list = UIElementAutomationPeer.CreatePeerForElement(t.Find<ListBox>("AllTasks.List"));
        Assert.Equal(("Tasks", "Task"), (list.GetName(), UIElementAutomationPeer.CreatePeerForElement(Page(t)).GetName()));
        var second = list.GetChildren().OfType<ListBoxItemAutomationPeer>().ElementAt(1);
        Assert.Equal((2, 3), (second.GetPositionInSet(), second.GetSizeOfSet()));
        Assert.StartsWith(t.AllTasks.Rows[1].Summary + ". ", second.GetName());
    });

    [SkippableFact(Skip = NarrowGone.Reason)]
    public void A_task_page_opened_from_the_list_moves_beside_it_and_back_with_focus_text_and_panel() => Wide(async (t, _) =>
    {
        await t.PressFirst(id => id == "AllTasks.Details");
        var id = t.Detail.TaskId;
        await t.Press("Detail.Ask");
        var box = t.Find<TextBox>("Detail.Comment");
        box.Text = "Half a sentence";
        await t.Focus("Detail.Comment");
        foreach (var (width, screen) in new[] { (1280, Screen.AllTasks), (800, Screen.Detail), (1280, Screen.AllTasks) })
        {
            t.Window.Width = width;
            await t.Settle();
            Assert.Equal((screen, id, "Half a sentence"), (t.Window.Screen, t.Detail.TaskId, t.Detail.CommentText));
            Assert.Same(box, Keyboard.FocusedElement);
            Assert.True(t.Detail.Ask!.IsOpen);
            if (width > 900) Assert.Equal(id, t.AllTasks.Selected?.Id);
        }
        Keyboard.Focus(Row(t, 0)); // an unfinished update is enough to stay with the task
        t.Window.Width = 800;
        await t.Settle();
        Assert.Equal(Screen.Detail, t.Window.Screen);
        Assert.True(Page(t).IsAncestorOf((DependencyObject)Keyboard.FocusedElement));
        box.Text = "";
        await t.Press("Detail.Back");
        Assert.Equal(Screen.AllTasks, t.Window.Screen);
    }, 800);

    [SkippableFact(Skip = NarrowGone.Reason)]
    public void Narrowed_with_focus_in_the_list_it_is_the_list_with_its_search() => Wide(async (t, _) =>
    {
        await t.AllTasks.SetSearchAsync("the");
        await t.Settle();
        t.Window.Width = 800;
        await t.Settle();
        Assert.Equal((Screen.AllTasks, "the", false), (t.Window.Screen, t.AllTasks.SearchText, Page(t).IsVisible));
        Assert.False(Shell.DeferredFocus.IsLost(Keyboard.FocusedElement));
    });

    [SkippableFact(Skip = NarrowGone.Reason)]
    public void Narrowed_with_focus_on_the_task_it_is_the_task_page() => Wide(async (t, _) =>
    {
        await t.Focus("Detail.Done");
        t.Window.Width = 800;
        await t.Settle();
        Assert.Equal((Screen.Detail, "Detail.Done", ""), (t.Window.Screen, t.FocusedId, t.Detail.CommentText));
    });

    [SkippableFact]
    public void A_focus_the_list_lost_never_goes_to_the_task() => Wide(async (t, _) =>
    {
        Keyboard.ClearFocus();
        await t.Detail.RefreshAsync(); // the task's own repair would take it to the update box
        await t.Settle();
        Assert.NotEqual("Detail.Comment", t.FocusedId);
    });

    [SkippableFact]
    public void Open_in_Outlook_is_beside_Done() => Wide(async (t, _) =>
    {
        var opener = new Opener();
        t.Detail.UseMailOpener(opener);
        await t.Detail.RefreshAsync();
        await t.Press("Detail.OpenTaskMail");
        Assert.Equal(t.Service.Get(t.Detail.TaskId!.Value)!.SourceIds[0], Assert.Single(opener.Asked));
        Assert.Contains("Detail.Done", Ids(t));
    });

    internal sealed class Opener : IMailOpener
    {
        public List<string> Asked { get; } = [];
        public List<string> AskedLatest { get; } = [];
        public Task<MailOpenResult> OpenAsync(string entryId, CancellationToken cancellationToken)
        {
            Asked.Add(entryId);
            return Task.FromResult(MailOpenResult.Opened);
        }
        public Task<MailOpenResult> OpenLatestInThreadAsync(string entryId, CancellationToken cancellationToken)
        {
            AskedLatest.Add(entryId);
            return Task.FromResult(MailOpenResult.Opened);
        }
    }

    [SkippableFact]
    public void Opening_the_list_again_never_shows_the_last_task_while_it_loads() => Wide(async (t, _) =>
    {
        await t.Open(Screen.Now);
        Assert.NotNull(t.Detail.OpenId);
        var open = t.Window.SwitchTo(Screen.AllTasks);
        Assert.Equal((null, ""), (t.Detail.OpenId, t.Detail.Summary)); // before anything has loaded
        await open;
        await t.Settle();
        Assert.Equal(t.AllTasks.Rows[0].Id, t.Detail.TaskId);
    });

    [SkippableFact]
    public void A_list_set_up_before_it_shows_opens_with_its_top_task() => Wide(async (t, _) =>
    {
        await t.Open(Screen.Now);
        await t.AllTasks.OpenAsync(); // as from Week: a filter or the history, then the screen
        await t.AllTasks.SetHistoryAsync(true);
        await t.Window.SwitchTo(Screen.AllTasks, preloaded: true);
        await t.Settle();
        Assert.Equal(t.AllTasks.Rows[0].Id, t.Detail.TaskId);
    });

    [SkippableFact]
    public void A_task_still_opening_when_the_window_gets_wide_is_the_selected_one() => Wide(async (t, _) =>
    {
        var id = t.AllTasks.Rows[2].Id;
        using var hold = new ManualResetEventSlim();
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var block = t.Core.RunAsync(s => t.Store.Atomic(() => { holding.SetResult(); return hold.Wait(TimeSpan.FromSeconds(20)); }));
        await holding.Task;
        var open = t.Window.ShowDetail(id); // Details in the narrow list
        t.Window.Width = 1280;
        await t.Settle();
        hold.Set();
        await Task.WhenAll(block, open);
        await t.Settle();
        Assert.Equal((Screen.AllTasks, id, id), (t.Window.Screen, t.AllTasks.Selected?.Id, t.Detail.TaskId));
        Assert.True(View(t).IsVisible);
    }, 800);

    [SkippableFact]
    public void A_task_opened_from_Now_stays_its_own_page_when_the_window_gets_wide() => Wide(async (t, tasks) =>
    {
        await t.Open(Screen.Now);
        await t.Window.ShowDetail(tasks[0].Id);
        t.Window.Width = 1280;
        await t.Settle();
        Assert.Equal((Screen.Detail, 680.0, false), (t.Window.Screen, Page(t).ActualWidth, View(t).IsVisible));
        await t.Press("Detail.Back");
        Assert.Equal(Screen.Now, t.Window.Screen);
    }, 800);

    [SkippableFact]
    public void The_list_lines_up_with_the_search_box_and_its_rows_clear_the_scrollbar() => Wide(async (t, _) =>
    {
        for (var i = 0; i < 25; i++) t.Add($"Fictional task {i}");
        await t.AllTasks.RefreshAsync();
        await t.Settle();
        var search = t.Find<TextBox>("AllTasks.Search");
        var list = t.Find<ListBox>("AllTasks.List");
        var chrome = (FrameworkElement)Row(t, 0).Template.FindName("Chrome", Row(t, 0));
        var bar = Descendants(list).OfType<System.Windows.Controls.Primitives.ScrollBar>().Single(b => b.Orientation == Orientation.Vertical);
        Assert.True(bar.IsVisible);
        Assert.Equal(Left(t, search), Left(t, chrome), 0.5);
        Assert.InRange(Left(t, bar) - (Left(t, chrome) + chrome.ActualWidth), 6, 10);
        var pane = (FrameworkElement)list.Parent; // the scrollbar sits in the pane padding; the rows end where the pane does (Everyone's right edge)
        Assert.Equal(Left(t, pane) + pane.ActualWidth, Left(t, chrome) + chrome.ActualWidth, 0.5);
    });
    internal static FrameworkElement View(Stage t) => (FrameworkElement)t.Window.FindName("AllTasksView");
    internal static FrameworkElement Page(Stage t) => (FrameworkElement)t.Window.FindName("DetailView");
    internal static ListBoxItem Row(Stage t, int index) =>
        (ListBoxItem)t.Find<ListBox>("AllTasks.List").ItemContainerGenerator.ContainerFromIndex(index);
    internal static IEnumerable<string> Ids(Stage t) => t.Shown<FrameworkElement>().Select(AutomationProperties.GetAutomationId);
    private static double Left(Stage t, FrameworkElement element) => element.TranslatePoint(default, t.Window).X;

    private static void Press(Key key)
    {
        var target = (UIElement)Keyboard.FocusedElement;
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target)!, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
    }

    internal static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var inner in Descendants(child)) yield return inner;
        }
    }

    internal static void Wide(Func<Stage, TaskItem[], Task> test, double width = 1280) => FocusAfterActionsTests.Run(async t =>
    {
        using var size = new TextSize(Application.Current.Resources, 1); // whatever this PC is set to
        TaskItem[] tasks = [t.Add("Send the deck"), t.Add("Book the room"), t.Add("Order the badge printer")];
        // As App.xaml.cs: every owner action also refreshes what shows, beside the refresh the action does itself.
        t.Core.Changed += () => t.Window.Dispatcher.BeginInvoke(async () =>
        {
            await t.Now.RefreshAsync();
            if (t.Window.Screen == Screen.AllTasks) await t.AllTasks.RefreshAsync();
            if (t.Window.ShowsTask) await t.Detail.RefreshAsync();
        });
        t.Window.Width = width;
        await t.Open(Screen.AllTasks);
        await test(t, tasks);
    });
}
