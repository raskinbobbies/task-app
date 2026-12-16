using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.App.Controls;
using NowView = TaskApp.App.Now.NowView;
using TaskApp.App.Shell;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Copilot;
using TaskApp.Ui.Meetings;
using TaskApp.Ui.Now;
using TaskApp.Ui.Plan;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Sync;
using TaskApp.Ui.Week;

namespace TaskApp.App.Tests;

/// <summary>
/// Audit 2026-12-14 F1, F4-F7, F12, F13 and F33: an action that hides or disables what had keyboard focus leaves it
/// somewhere useful, and coming back to the window leaves it where it was. Runs the real main window, off-screen and
/// never activated (it is told it is active by WM_ACTIVATE), so nothing is taken from whoever uses the PC.
/// </summary>
public class FocusAfterActionsTests
{
    private const string ProposalLine = "TASK | none | Robin Hale | meeting | none | Book the budget review room | none";

    [Fact]
    public void Only_a_missing_window_or_hidden_focus_counts_as_lost() => WpfHost.Run(() =>
    {
        Assert.True(DeferredFocus.IsLost(null));
        Assert.True(DeferredFocus.IsLost(new Window()));
        Assert.True(DeferredFocus.IsLost(new Button())); // not in any window: not shown
        Assert.False(DeferredFocus.IsLost(new System.Windows.Documents.Hyperlink()));
        return 0;
    });

    [SkippableFact(Skip = NarrowGone.Reason)]
    public void Coming_back_to_the_window_keeps_the_focus_it_had() => Run(async t =>
    {
        t.Add("Send the deck");
        await t.Open(Screen.AllTasks);
        await t.Focus("AllTasks.Done"); // in a row, which the reload on coming back must not cost it
        var row = Keyboard.FocusedElement;

        await t.LeaveAndComeBack();

        Assert.Same(row, Keyboard.FocusedElement);
    });

    [SkippableFact(Skip = NarrowGone.Reason)]
    public void Coming_back_with_focus_gone_goes_to_the_main_action() => Run(async t =>
    {
        var task = t.Add("Send the deck");
        await t.Open(Screen.AllTasks);
        await t.Focus("AllTasks.Done");
        t.Service.Done(task.Id); // closed elsewhere: the reload drops the row

        await t.LeaveAndComeBack();

        Assert.False(DeferredFocus.IsLost(Keyboard.FocusedElement), $"focus is on {Keyboard.FocusedElement}");
    });

    [SkippableFact(Skip = NarrowGone.Reason)]
    public void Undo_in_All_tasks_gives_focus_to_the_list() => Run(async t =>
    {
        t.Add("Send the deck");
        await t.Open(Screen.AllTasks);
        await t.Press("AllTasks.Done");
        await t.Press("AllTasks.Undo");

        await t.Until(() => (Keyboard.FocusedElement as FrameworkElement)?.Name == "ListScroll");
    });

    [SkippableFact]
    public void From_Copilot_keeps_focus_through_paste_keep_and_ignore() => Run(async t =>
    {
        await t.Open(Screen.Copilot);
        await t.Press("Copilot.Paste"); // an empty clipboard: the button stays, so it keeps focus (Copy would replace the answer)
        await t.Until(() => t.FocusedId == "Copilot.Paste");

        t.Host.Clipboard = $"{ProposalLine}\nTASK | broken one\nTASK | broken two\nEND TASKS 3";
        await t.Press("Copilot.Paste");
        await t.Until(() => t.FocusedId == "Copilot.Card.Keep");

        await t.Press("Copilot.Card.Keep"); // the last one: the page shows the prompt again
        await t.Until(() => t.FocusedId == "Copilot.Copy");

        t.Find<System.Windows.Controls.Primitives.ToggleButton>("Copilot.UnreadableGroup").IsChecked = true;
        await t.Settle();
        await t.PressFirst(id => id.EndsWith(".Ignore", StringComparison.Ordinal));
        await t.Until(() => t.FocusedId == "Copilot.UnreadableGroup"); // one line left
        await t.PressFirst(id => id.EndsWith(".Ignore", StringComparison.Ordinal));
        await t.Until(() => t.FocusedId == "Copilot.Copy");
    });

    [SkippableFact]
    public void Closing_the_Ask_Copilot_panel_or_discarding_gives_focus_to_its_button() => Run(async t =>
    {
        var task = t.Add("Send the deck");
        await t.Window.ShowDetail(task.Id);
        await t.Settle();
        await t.Press("Detail.Ask");
        await t.Focus("Detail.Ask.Prompt");
        await t.Key(Key.Escape);
        await t.Until(() => t.FocusedId == "Detail.Ask");

        await t.Press("Detail.Ask");
        t.Host.Clipboard = "nothing Task can read";
        await t.Press("Detail.Ask.Paste");
        await t.Until(() => t.FocusedId == "Detail.Ask.Paste");
        await t.Press("Detail.Ask.DiscardAll");
        await t.Until(() => t.FocusedId == "Detail.Ask");
    });

    [SkippableFact]
    public void The_reply_panel_takes_Enter_from_Start_and_gives_focus_back_when_it_closes() => Run(async t =>
    {
        t.Add("Send the Q1 numbers to the finance team");
        await t.Open(Screen.Now);
        await t.Until(() => t.Now.CanDraftReply);
        Assert.Contains(t.Shown<Button>(), b => b is { IsDefault: true, Name: "StartButton" });

        t.Now.OpenReplyPanelCommand.Execute(null);
        await t.Settle();
        await t.Until(() => (Keyboard.FocusedElement as FrameworkElement)?.Name == "ReplyNote");
        Assert.DoesNotContain(t.Shown<Button>(), b => b.IsDefault); // Enter in the note has no button to press

        await t.Key(Key.Escape);
        await t.Until(() => !t.Now.ReplyPanel!.IsOpen);
        await t.Until(() => (Keyboard.FocusedElement as FrameworkElement)?.Name == "StartButton");
    });

    [SkippableFact]
    public void Later_hiding_at_this_week_gives_focus_to_the_week() => Run(async t =>
    {
        t.Add("Send the deck", DateTimeOffset.Now.AddDays(-21)); // there is an earlier week to go to
        await t.Open(Screen.Week);
        await t.Press("Week.Earlier");
        await t.Press("Week.Later");

        await t.Until(() => (Keyboard.FocusedElement as FrameworkElement)?.Name == "Scroll");
    });

    [SkippableFact]
    public void Esc_on_Today_beside_the_card_closes_the_prep_box_and_gives_focus_to_its_icon() => Run(async t =>
    {
        var closed = false;
        t.Plan.Closed += () => closed = true;
        await t.Open(Screen.Now);
        await t.PressFirst(id => id.EndsWith(".Prep", StringComparison.Ordinal));
        await t.FocusFirst(id => id.EndsWith(".Prep.Prompt", StringComparison.Ordinal));

        await t.Key(Key.Escape);
        Assert.False(closed);
        await t.Until(() => t.FocusedId.EndsWith(".Prep", StringComparison.Ordinal));
        Assert.Equal(Screen.Now, t.Window.Screen); // Esc was the prep box's: Now does not hide the window for it
    });

    [SkippableFact]
    public void A_held_Enter_decides_one_proposal_only() => Run(async t =>
    {
        t.Host.Clipboard = $"{ProposalLine}\nTASK | none | Avery Quinn | teams | none | Send the deck to the finance team | none\nEND TASKS 2";
        await t.Open(Screen.Copilot);
        await t.Focus("Copilot.Paste");
        await t.Key(Key.Enter);
        await t.Until(() => t.FocusedId == "Copilot.Card.Keep");
        await t.Key(Key.Enter, repeat: true); // still held from Paste
        Assert.Equal("1 of 2", t.Copilot.ProgressText);

        await t.Focus("Copilot.Card.Dismiss");
        await t.Key(Key.Enter);
        await t.Until(() => t.Copilot.ProgressText == "2 of 2");
        await t.Until(() => t.FocusedId == "Copilot.Card.Dismiss"); // the next card's Dismiss
        for (var i = 0; i < 3; i++) await t.Key(Key.Enter, repeat: true);
        Assert.True(t.Copilot.HasCurrent);

        await t.Key(Key.Enter); // let go and pressed again
        await t.Until(() => !t.Copilot.HasCurrent);
    });

    [SkippableFact]
    public void The_reply_panel_has_the_one_Primary_and_opens_with_it_in_view() => Run(async t =>
    {
        // A three-line title, so the panel's own button starts below the fold of the 440 x 600 window.
        t.Add("Send the revised Q1 staffing numbers for the budget review to the finance team, with the notes from last week");
        t.Window.Height = 540; // shorter than the default, so Copy starts well below the fold, not by a couple of pixels
        await t.Open(Screen.Now);
        await t.Until(() => t.Now.CanDraftReply);
        Assert.Equal(["Now.Start"], t.Primaries());

        t.Now.OpenReplyPanelCommand.Execute(null);
        await t.Settle();
        Assert.Equal(["Now.Reply.Copy"], t.Primaries());
        Assert.DoesNotContain(t.Shown<Button>(), b => b.IsDefault); // Enter presses nothing that looks like a lesser action
        var page = t.Find<ScrollViewer>("", "PageScroll");
        var copy = t.Find<Button>("Now.Reply.Copy");
        var at = copy.TransformToAncestor(page).TransformBounds(new Rect(copy.RenderSize));
        Assert.True(at.Top >= 0 && at.Bottom <= page.ViewportHeight, $"Copy is at {at.Top:0}-{at.Bottom:0} of {page.ViewportHeight:0}");

        Keyboard.ClearFocus();
        await t.LeaveAndComeBack(); // a lost focus goes to the panel's Primary, not the quiet Start
        await t.Until(() => t.FocusedId == "Now.Reply.Copy");

        await t.Press("Now.Reply.Close");
        Assert.Equal(["Now.Start"], t.Primaries());
        await t.Until(() => t.FocusedId == "Now.Start");
    });

    [SkippableFact]
    public void A_held_Enter_chooses_nothing_in_a_menu() => Run(async t =>
    {
        var added = 0;
        t.Window.NowView.AddTaskRequested += () => added++;
        t.Add("Send the deck");
        await t.Open(Screen.Now);
        var shown = t.Now.TopId;

        await t.Press("Header.Menu");
        await t.FocusItem(t.Window.NowView, _ => true); // wide: its first Pause reading mail choice
        await t.Key(Key.Enter, repeat: true);
        Assert.Equal(0, added);
        Assert.False(t.Reading.IsPaused);
        await t.CloseMenu(t.Window.NowView);

        await t.Focus("Now.Start");
        await t.OpenMore(); // from the keyboard: its first item, a snooze, takes focus
        await t.Key(Key.Enter, repeat: true);
        Assert.Equal(shown, t.Now.TopId);

        await t.CloseMenu(t.Window.NowView);

        await t.Open(Screen.AllTasks);
        await t.Press("AllTasks.Filter");
        await t.FocusItem(t.Window.AllTasksView, _ => true);
        await t.Key(Key.Enter, repeat: true);
        Assert.Null(t.AllTasks.ContactId);
        await t.Key(Key.Enter); // let go and pressed again: it chooses
        await t.Until(() => t.AllTasks.ContactId is not null);
    });

    [SkippableFact]
    public void Coming_back_to_another_task_closes_More_and_leaves_the_header_menu() => Run(async t =>
    {
        t.Add("Send the deck");
        t.Add("Book the room");
        t.Add("Call the venue");
        await t.Open(Screen.Now);
        await t.Focus("Now.Start");
        await t.OpenMore();
        var shown = t.Now.TopId!.Value;

        await t.LeaveAndComeBack(() => { t.Service.Done(shown); return Task.CompletedTask; }); // the reload swaps the card

        await t.Until(() => t.Now.TopId != shown && !t.Menu(t.Window.NowView).IsOpen && t.FocusedId == "Now.Summary");
        await t.Key(Key.Enter, repeat: true);
        Assert.Null(t.Service.Get(t.Now.TopId!.Value)!.SnoozedUntil);

        await t.Press("Header.Menu");
        await t.FocusItem(t.Window.NowView, _ => true);
        var item = Keyboard.FocusedElement;
        shown = t.Now.TopId!.Value;
        await t.LeaveAndComeBack(() => { t.Service.Done(shown); return Task.CompletedTask; });
        await t.Until(() => t.Now.TopId != shown);
        Assert.True(t.Menu(t.Window.NowView).IsOpen);
        Assert.Same(item, Keyboard.FocusedElement);
    });

    [SkippableFact]
    public void A_background_refresh_that_swaps_the_card_closes_More_and_its_day_picker() => Run(async t =>
    {
        t.Add("Send the deck");
        t.Add("Book the room");
        t.Add("Call the venue");
        await t.Open(Screen.Now);
        await t.Focus("Now.Start");
        await t.OpenMore();
        await t.Now.RefreshAsync(); // the same card: the menu stays
        await t.Settle();
        Assert.True(t.Menu(t.Window.NowView).IsOpen);

        var shown = t.Now.TopId!.Value;
        t.Service.Done(shown);
        await t.Now.RefreshAsync();
        await t.Until(() => t.Now.TopId != shown && !t.Menu(t.Window.NowView).IsOpen && t.FocusedId == "Now.Summary");

        await t.SeeCard(); // M waits until the new card has been on screen a moment
        await t.Focus("Now.Start");
        await t.OpenMore();
        var day = await t.PickADay();
        shown = t.Now.TopId!.Value;
        t.Service.Done(shown);
        await t.Now.RefreshAsync();
        await t.Until(() => t.Now.TopId != shown && !day.IsVisible && t.FocusedId == "Now.Summary");
    });

    [SkippableFact]
    public void Enter_picks_the_focused_day_and_a_held_Enter_does_not() => Run(async t =>
    {
        var task = t.Add("Send the deck");
        await t.Open(Screen.Now);
        await t.Focus("Now.Start");
        await t.OpenMore();
        await t.PickADay(); // opens on the first pickable day
        await t.Key(Key.Enter, repeat: true);
        Assert.Null(t.Service.Get(task.Id)!.SnoozedUntil);

        await t.Key(Key.Right);
        var day = (DateTime)Assert.IsType<CalendarDayButton>(Keyboard.FocusedElement).DataContext;
        Assert.Equal(t.Now.FirstPickableDay.AddDays(1), DateOnly.FromDateTime(day));
        await t.Key(Key.Enter);
        await t.Until(() => t.Service.Get(task.Id)!.SnoozedUntil is not null);
        Assert.Equal(DateOnly.FromDateTime(day), DateOnly.FromDateTime(t.Service.Get(task.Id)!.SnoozedUntil!.Value.UtcDateTime));
    });

    [SkippableFact]
    public void Enter_on_the_calendar_itself_picks_only_a_day_on_screen() => Run(async t =>
    {
        var task = t.Add("Send the deck");
        await t.Open(Screen.Now);
        // Opened by clicks alone: nothing here needs the menu or the popup to take focus.
        await t.Press("Now.More");
        t.Menu(t.Window.NowView).Items.OfType<MenuItem>().First(i => Equals(i.Header, "Pick a day…"))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await t.Until(() => t.Picker is { IsOpen: true, Child: Calendar { IsLoaded: true } });
        var calendar = (Calendar)t.Picker!.Child;
        var day = calendar.SelectedDate!.Value;

        calendar.DisplayDate = day.AddMonths(2); // paged away: the selected day is not on screen
        Assert.False(await t.EnterOn(calendar));
        calendar.DisplayDate = day;
        calendar.DisplayMode = CalendarMode.Year;
        Assert.False(await t.EnterOn(calendar));
        Assert.Null(t.Service.Get(task.Id)!.SnoozedUntil);

        calendar.DisplayMode = CalendarMode.Month;
        Assert.True(await t.EnterOn(calendar));
        await t.Until(() => t.Service.Get(task.Id)!.SnoozedUntil is not null);
    });

    [SkippableFact]
    public void Esc_in_the_day_picker_gives_focus_back_to_Now() => Run(async t =>
    {
        t.Add("Send the deck");
        await t.Open(Screen.Now);
        await t.Press("Now.More"); // by clicks, like the test above: no menu has to take focus
        t.Menu(t.Window.NowView).Items.OfType<MenuItem>().First(i => Equals(i.Header, "Pick a day…"))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await t.Until(() => t.Picker is { IsOpen: true, Child: Calendar { IsLoaded: true } });
        await t.Until(() => t.Picker!.Child.IsKeyboardFocusWithin);

        await t.Key(Key.Escape);

        await t.Until(() => !t.Picker!.IsOpen && t.FocusedId == "Now.Start");
    });

    [SkippableFact]
    public void A_card_swapped_under_the_day_picker_puts_focus_on_its_heading_and_Enter_starts_nothing() => Run(async t =>
    {
        t.SlowSettle(); // the checks before the card settles take time on a busy PC
        t.Add("Send the deck");
        t.Add("Book the room");
        await t.Open(Screen.Now);
        await t.Press("Now.More");
        t.Menu(t.Window.NowView).Items.OfType<MenuItem>().First(i => Equals(i.Header, "Pick a day…"))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await t.Until(() => t.Picker is { IsOpen: true, Child.IsKeyboardFocusWithin: true });

        var shown = t.Now.TopId!.Value;
        t.Service.Done(shown);
        await t.Now.RefreshAsync(); // Enter must not start the task that took its place

        await t.Until(() => t.Now.TopId != shown && !t.Picker!.IsOpen && t.FocusedId == "Now.Summary");
        // On the heading Enter would go to the default button, Start: the view takes it until the card has been seen.
        Assert.True(await t.EnterOn((UIElement)Keyboard.FocusedElement));
        await t.Key(Key.F);
        Assert.False(t.Now.IsRunning);

        await t.SeeCard();
        Assert.False(await t.EnterOn((UIElement)Keyboard.FocusedElement)); // seen: Enter goes to Start as before
        await t.Key(Key.F);
        await t.Until(() => t.Now.IsRunning);
    });

    [Fact]
    public void Held_keys_still_type_in_boxes() => WpfHost.Run(() =>
    {
        var note = new TextBox { AcceptsReturn = true };
        Assert.False(HeldKeys.Presses(Key.Enter, ModifierKeys.None, note));
        Assert.True(HeldKeys.Presses(Key.Enter, ModifierKeys.Control, note)); // Ctrl+Enter adds the update
        Assert.True(HeldKeys.Presses(Key.Enter, ModifierKeys.None, new TextBox())); // one line: Enter goes to the default button
        Assert.True(HeldKeys.Presses(Key.Enter, ModifierKeys.None, new TextBox { AcceptsReturn = true, IsReadOnly = true }));
        Assert.True(HeldKeys.Presses(Key.Enter, ModifierKeys.None, new ScrollViewer()));
        Assert.False(HeldKeys.Presses(Key.Space, ModifierKeys.None, note));
        Assert.True(HeldKeys.Presses(Key.Space, ModifierKeys.None, new Button()));
        Assert.False(HeldKeys.Presses(Key.Down, ModifierKeys.None, new Button()));
        return 0;
    });

    [SkippableFact]
    public void Coming_back_to_another_task_on_Now_goes_to_its_heading() => Run(async t =>
    {
        t.SlowSettle(); // the checks before the card settles take time on a busy PC
        t.Add("Send the deck");
        t.Add("Book the room");
        await t.Open(Screen.Now);
        await t.Focus("Now.Done");
        await t.LeaveAndComeBack();
        await t.Until(() => t.FocusedId == "Now.Done"); // the same card keeps it

        var shown = t.Now.TopId!.Value;
        await t.LeaveAndComeBack(() => { t.Service.Done(shown); return Task.CompletedTask; }); // the reload on coming back swaps the card
        Assert.NotEqual(shown, t.Now.TopId);
        await t.Until(() => t.FocusedId == "Now.Summary");

        await t.SeeCard();
        await t.Focus("Now.Done");
        t.Add("Call the venue");
        shown = t.Now.TopId!.Value;
        await t.LeaveAndComeBack(() => { t.Service.Done(shown); return t.Now.RefreshAsync(); }); // a sync swaps it while away
        Assert.NotEqual(shown, t.Now.TopId);
        await t.Until(() => t.FocusedId == "Now.Summary");
    });

    [SkippableTheory]
    [InlineData("Now.Done")]
    [InlineData("Now.Start")]
    public void A_card_swapped_by_a_refresh_takes_focus_off_its_buttons(string button) => Run(async t =>
    {
        t.SlowSettle(); // the checks before the card settles take time on a busy PC
        t.Add("Send the deck");
        t.Add("Book the room");
        await t.Open(Screen.Now);
        await t.Focus(button);
        var shown = t.Now.TopId!.Value;

        await t.Now.RefreshAsync(); // the same card: focus stays
        await t.Settle();
        Assert.Equal(button, t.FocusedId);

        t.Service.Done(shown);
        await t.Now.RefreshAsync(); // a sync, say
        await t.Settle();

        Assert.NotEqual(shown, t.Now.TopId);
        Assert.Equal("Now.Summary", t.FocusedId);

        // D, F and N don't act on a card the owner hasn't had time to see.
        var next = t.Now.TopId!.Value;
        foreach (var key in new[] { Key.D, Key.F, Key.N })
            await t.Key(key);
        Assert.Equal(next, t.Now.TopId);
        Assert.False(t.Now.IsRunning);
        Assert.True(t.Service.Get(next)!.IsOpen);

        await t.SeeCard();
        await t.Key(Key.D);
        await t.Until(() => !t.Service.Get(next)!.IsOpen);
    });

    [SkippableFact]
    public void A_task_arriving_on_the_empty_card_takes_focus_on_its_heading_and_keys_wait() => Run(async t =>
    {
        t.SlowSettle(); // the checks before the card settles take time on a busy PC
        await t.Open(Screen.Now);
        await t.Until(() => t.Now.IsEmpty && t.FocusedId == "Now.AddTask");

        var task = t.Add("Send the deck");
        await t.Now.RefreshAsync(); // a sync brings it

        await t.Until(() => t.Now.TopId == task.Id && t.FocusedId == "Now.Summary");
        Assert.True(await t.EnterOn((UIElement)Keyboard.FocusedElement));
        await t.Key(Key.D);
        Assert.True(t.Service.Get(task.Id)!.IsOpen);

        await t.SeeCard();
        await t.Key(Key.F);
        await t.Until(() => t.Now.IsRunning);
    });

    [SkippableFact]
    public void Enter_from_outside_the_card_starts_no_unseen_card() => Run(async t =>
    {
        t.Add("Send the deck");
        t.Add("Book the room");
        await t.Open(Screen.Now);
        var view = t.Window.NowView;
        Assert.True(view.StartButton.IsDefault);
        Keyboard.Focus(view.TriageButton); // outside the card: Enter there goes to the default button
        await t.Settle();

        t.SlowSettle();
        var shown = t.Now.TopId!.Value;
        t.Service.Done(shown);
        await t.Now.RefreshAsync();
        await t.Settle();

        Assert.NotEqual(shown, t.Now.TopId);
        Assert.Same(view.TriageButton, Keyboard.FocusedElement); // nothing swapped under it: focus stays (F1)
        Assert.False(view.StartButton.IsDefault); // so Enter, Shift+Enter or Ctrl+Enter presses nothing
        await t.Until(() => view.StartButton.IsDefault); // seen: Enter starts it again
    });

    [SkippableFact]
    public void A_settle_timer_that_fires_early_still_gives_Start_its_default_role_back() => Run(async t =>
    {
        t.Add("Send the deck");
        t.Add("Book the room");
        await t.Open(Screen.Now);
        var view = t.Window.NowView;
        NowView.SettleTime = TimeSpan.FromSeconds(1); // the timer's interval
        t.Service.Done(t.Now.TopId!.Value);
        await t.Now.RefreshAsync();
        NowView.SettleTime = TimeSpan.FromSeconds(2.5); // so its first tick comes before the card has settled

        await Task.Delay(TimeSpan.FromSeconds(1.5));
        Assert.False(view.StartButton.IsDefault);
        await t.Until(() => view.StartButton.IsDefault); // no key press asked
    });

    [SkippableFact]
    public void A_swap_does_not_have_the_Undo_line_read_again() => Run(async t =>
    {
        t.Add("Send the deck");
        t.Add("Book the room");
        t.Add("Order the badges");
        await t.Open(Screen.Now);
        var said = new List<string>();
        void Heard(UIElement e) => said.Add(e is FrameworkElement f ? f.Name : "");
        LiveRegion.Raised += Heard;
        try
        {
            await t.Press("Now.Done");
            Assert.Equal(["UndoText"], said);
            await t.Focus("Now.Summary");
            said.Clear();

            t.Service.Done(t.Now.TopId!.Value);
            await t.Now.RefreshAsync(); // swaps the card under the focused heading
            await t.Settle();
            await t.Now.RefreshAsync();
            await t.Settle();

            Assert.True(t.Now.HasUndo);
            Assert.Equal(["Summary"], said);
        }
        finally { LiveRegion.Raised -= Heard; }
    });

    [SkippableFact]
    public void A_held_Enter_from_before_the_swap_never_starts_the_new_card() => Run(async t =>
    {
        t.Add("Send the deck");
        t.Add("Book the room");
        await t.Open(Screen.Now);
        await t.Focus("Now.Start");
        var shown = t.Now.TopId!.Value;
        t.Service.Done(shown);
        await t.Now.RefreshAsync();
        await t.Until(() => t.FocusedId == "Now.Summary");

        await t.SeeCard();
        Assert.True(await t.EnterOn((UIElement)Keyboard.FocusedElement, repeat: true)); // the window drops repeats
        Assert.False(t.Now.IsRunning);
    });

    [SkippableFact]
    public void Showing_the_window_again_counts_as_seeing_the_card() => Run(async t =>
    {
        t.Add("Send the deck");
        t.Add("Book the room");
        await t.Open(Screen.Now);
        t.SlowSettle();
        var shown = t.Now.TopId!.Value;
        MarkActive(t.Window, false);
        await t.Settle();
        t.Service.Done(shown);
        await t.Now.RefreshAsync(); // swapped while the window is open behind another
        await t.Settle();
        Assert.False(t.Window.NowView.CardSettled);

        t.Window.Hide(); // to the tray, then opened again
        await t.Settle();
        t.Window.Show();
        MarkActive(t.Window, true);
        await t.Settle();

        Assert.True(t.Window.NowView.CardSettled);
        Assert.True(t.Window.NowView.StartButton.IsDefault);
    });

    [SkippableFact]
    public void The_wait_counts_only_time_in_the_window() => Run(async t =>
    {
        t.Add("Send the deck");
        t.Add("Book the room");
        await t.Open(Screen.Now);
        var shown = t.Now.TopId!.Value;

        t.SlowSettle();
        t.Service.Done(shown);
        await t.Now.RefreshAsync(); // swapped in front of the owner, who leaves at once
        await t.LeaveAndComeBack(t.SeeCard); // away all this time: not seen

        await t.Until(() => t.FocusedId == "Now.Summary");
        await t.Key(Key.D);
        Assert.True(t.Service.Get(t.Now.TopId!.Value)!.IsOpen);
    });

    [SkippableFact]
    public void The_owners_own_Done_on_Now_does_not_count_as_a_swap() => Run(async t =>
    {
        t.Add("Send the deck");
        t.Add("Book the room");
        await t.Open(Screen.Now);
        var shown = t.Now.TopId!.Value;

        await t.Press("Now.Done");

        Assert.NotEqual(shown, t.Now.TopId);
        Assert.Equal("Now.Start", t.FocusedId); // as before: the main action of the card the owner asked for
    });

    [SkippableFact]
    public void Deleting_a_comment_gives_focus_to_its_Undo_and_that_Undo_to_the_box_and_is_announced() => Run(async t =>
    {
        var task = t.Add("Send the deck");
        t.Service.AddComment(task.Id, "Fictional update");
        await t.Window.ShowDetail(task.Id);
        await t.Settle();
        await t.Press("Detail.Done"); // its own Undo stays, and is never where focus lands after the comment's
        Assert.Equal("Detail.Undo", t.FocusedId); // not "Ask Copilot about this", which took any lost focus
        var said = new List<string>();
        void Heard(UIElement e) => said.Add(AutomationProperties.GetAutomationId(e));
        LiveRegion.Raised += Heard;
        try
        {
            await t.Press("Detail.DeleteComment");
            Assert.Equal("Detail.RestoreComment", t.FocusedId);
            Assert.Contains("Detail.DeletedText", said);

            await t.Press("Detail.RestoreComment");
            Assert.Equal("Detail.Comment", t.FocusedId);
        }
        finally { LiveRegion.Raised -= Heard; }
    });

    [SkippableFact]
    public void Coming_back_to_another_triage_card_goes_to_the_main_action() => Run(async t =>
    {
        t.Add("Send the deck", keep: false);
        t.Add("Book the room", keep: false);
        await t.Open(Screen.Triage);
        await t.Focus("Triage.Done");
        await t.LeaveAndComeBack();
        await t.Until(() => t.FocusedId == "Triage.Done");

        await t.LeaveAndComeBack(() => t.Triage.SnoozeCommand.ExecuteAsync());
        Assert.True(t.Triage.HasCurrent);
        await t.Until(() => t.FocusedId == "Triage.Keep");
    });

    [SkippableFact]
    public void A_box_clicked_while_focus_is_being_repaired_keeps_it() => Run(async t =>
    {
        await t.Open(Screen.AllTasks);
        var search = t.Find<TextBox>("AllTasks.Search");
        Keyboard.ClearFocus();
        DeferredFocus.RepairIfLost(t.Window, () => t.Find<Button>("AllTasks.Filter")); // finds focus gone
        _ = t.Window.Dispatcher.BeginInvoke(() => Keyboard.Focus(search), DispatcherPriority.Loaded); // the click, right after that check
        await t.Settle();
        Assert.Same(search, Keyboard.FocusedElement);
        Keyboard.ClearFocus();
        MarkActive(t.Window, false);
        MarkActive(t.Window, true); // the same through the window's own repair
        _ = t.Window.Dispatcher.BeginInvoke(() => Keyboard.Focus(search), DispatcherPriority.Loaded);
        await t.Settle();
        Assert.Same(search, Keyboard.FocusedElement);
    });

    internal sealed class FakeHost : ICopilotHost
    {
        public string? Clipboard { get; set; }
        public string? ReadClipboardText() => Clipboard;
        public bool CopyToClipboard(string text) => true;
        public bool OpenInBrowser(Uri uri) => true;
        public IReadOnlyList<string> TenantHosts => [];
        public void ConfirmTenantHost(string host) { }
        public DateOnly? LastImportOn => null;
        public void RecordImport(DateOnly day) { }
    }

    /// <summary>Today at 09:00 UTC, so a plan always has day left (the zone is UTC too).</summary>
    private sealed class Morning : TimeProvider
    {
        private readonly DateTimeOffset _now = new(DateTime.UtcNow.Date.AddHours(9), TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    /// <summary>The real main window with in-memory data, and what a test does to it.</summary>
    internal sealed class Stage
    {
        public Stage()
        {
            Service = new TaskService(Store, new CoreOptions(), _clock);
            var core = Core = new CoreGateway(Service);
            Now = new NowViewModel(core, _clock);
            Now.UseReplyPanel(Host, _ => new ReplyMail("Q1 numbers for the budget review", _clock.GetUtcNow().AddDays(-1)));
            var start = _clock.GetUtcNow().AddHours(2);
            Plan = new PlanViewModel(core, _ => Task.FromResult<IReadOnlyList<CalendarMeeting>>(
                [new CalendarMeeting("c1", "Budget review", start, start.AddHours(1)) { Organizer = "Sam Rivers", HasAttendees = true }]),
                () => new TimeOnly(17, 0), _clock, copyToClipboard: _ => true);
            Window = new MainWindow(Now, Triage = new TriageViewModel(core), new EndOfDayViewModel(core), AllTasks = new AllTasksViewModel(core, clock: _clock),
                new WeekViewModel(core, _clock, TimeSpan.Zero), "Ctrl+Alt+Space", WithReading(Reading))
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000,
                ShowActivated = false, ShowInTaskbar = false, AllowClose = true,
            };
            Window.SetPlan(Plan);
            Window.SetCopilot(Copilot = new CopilotImportViewModel(core, Host, _clock));
            Detail = new TaskDetailViewModel(core, _clock);
            Detail.UseCopilot(Host);
            Window.SetDetail(Detail);
            AllTasks.DetailRequested += id => _ = Window.ShowDetail(id);
        }

        private readonly Morning _clock = new();
        /// <summary>Mail reading, so wide Now's header menu has its Pause reading mail items (the rest moved to the sidebar).</summary>
        public ReadingViewModel Reading { get; } = new(TimeProvider.System, _ => { }, _ => { }, (_, _) => new NoHandle());

        private static StatusViewModel WithReading(ReadingViewModel reading)
        {
            var status = ViewLoadTests.Status();
            status.UseReading(reading);
            return status;
        }

        private sealed class NoHandle : IDisposable { public void Dispose() { } }
        public TaskStore Store { get; } = TaskStore.InMemory();
        public TaskService Service { get; }
        public CoreGateway Core { get; }
        public FakeHost Host { get; } = new();
        public NowViewModel Now { get; }
        public TriageViewModel Triage { get; }
        public AllTasksViewModel AllTasks { get; }
        public CopilotImportViewModel Copilot { get; }
        public PlanViewModel Plan { get; }
        public TaskDetailViewModel Detail { get; }
        public MainWindow Window { get; }

        public string FocusedId => Keyboard.FocusedElement is DependencyObject d ? AutomationProperties.GetAutomationId(d) : "(none)";

        public TaskItem Add(string summary, DateTimeOffset? at = null, bool keep = true)
        {
            var when = at ?? _clock.GetUtcNow().AddHours(-1);
            var mail = new SourceMessage($"m-{Guid.NewGuid():N}", SourceKind.Email, "Sam Rivers", "sam.rivers@example.test", ["me@example.test"], [],
                summary, "Could you do this?", when, null);
            var ask = new ExtractedAsk(mail.SourceId, true, summary, "Sam Rivers", null, Effort.Medium, 0.9);
            var task = Service.Ingest(mail, ask).Task!;
            return keep ? Service.Keep(task.Id) : task;
        }

        public IEnumerable<T> Shown<T>() where T : UIElement => Descendants(Window).OfType<T>().Where(e => e.IsVisible);

        private FrameworkElement First(Func<string, bool> id) =>
            Shown<FrameworkElement>().FirstOrDefault(e => id(AutomationProperties.GetAutomationId(e)))
            ?? throw new InvalidOperationException("Not on screen. Focus is on " + FocusedId);

        public T Find<T>(string id) where T : FrameworkElement => (T)First(i => i == id);

        public T Find<T>(string id, string name) where T : FrameworkElement => Shown<T>().Single(e => e.Name == name && AutomationProperties.GetAutomationId(e) == id);

        /// <summary>The automation ids of the shown buttons drawn as Primary.</summary>
        public string[] Primaries()
        {
            var primary = (Style)Window.FindResource("Button.Primary");
            bool Is(Style? style) => style is not null && (style == primary || Is(style.BasedOn));
            return [.. Shown<Button>().Where(b => Is(b.Style)).Select(AutomationProperties.GetAutomationId)];
        }

        /// <summary>The menu <paramref name="view"/> last opened; it keeps it in a private field.</summary>
        public ContextMenu Menu(UserControl view) => MenuOrNull(view)!;

        private static ContextMenu? MenuOrNull(UserControl view) =>
            (ContextMenu?)view.GetType().GetField("_menu", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view);

        public async Task FocusItem(UserControl view, Func<MenuItem, bool> which) =>
            // Waits for the menu to open and the item to take focus: a busy PC can be slower than one settle.
            await Until(() => MenuOrNull(view) is { IsOpen: true } menu && menu.Items.OfType<MenuItem>().First(which).Focus());

        /// <summary>The More menu from the keyboard (M), once its first item has focus.</summary>
        public async Task OpenMore()
        {
            await Key(System.Windows.Input.Key.M);
            await Until(() => MenuOrNull(Window.NowView) is { IsOpen: true } menu
                && Keyboard.FocusedElement is MenuItem item && menu.Items.Contains(item));
        }

        /// <summary>"Pick a day…" in the open More menu, once a day has focus.</summary>
        public async Task<CalendarDayButton> PickADay()
        {
            await FocusItem(Window.NowView, i => Equals(i.Header, "Pick a day…"));
            await Key(System.Windows.Input.Key.Enter);
            await Until(() => Keyboard.FocusedElement is CalendarDayButton);
            return (CalendarDayButton)Keyboard.FocusedElement;
        }

        /// <summary>Closes the menu and waits until focus is out of it, so a late hand-back cannot undo the next step.</summary>
        public async Task CloseMenu(UserControl view)
        {
            var menu = Menu(view);
            menu.IsOpen = false;
            await Until(() => !menu.IsOpen && !menu.IsKeyboardFocusWithin);
        }

        public Popup? Picker => (Popup?)Window.NowView.GetType().GetField("_picker", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Window.NowView);

        /// <summary>Enter on <paramref name="target"/> itself; whether it was taken.</summary>
        public async Task<bool> EnterOn(UIElement target, bool repeat = false)
        {
            var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target)!, 0, System.Windows.Input.Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            if (repeat) typeof(KeyEventArgs).GetMethod("SetRepeat", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(e, [true]);
            target.RaiseEvent(e);
            await Settle();
            return e.Handled;
        }

        public async Task Open(Screen screen)
        {
            await Window.SwitchTo(screen);
            await Settle();
            // The stage starts on an empty Now, so the first task shown arrives on the empty card: let it settle.
            if (screen == Screen.Now) await Until(() => Window.NowView.CardSettled);
        }

        public Task Focus(string id) => FocusFirst(i => i == id);

        public async Task FocusFirst(Func<string, bool> id)
        {
            await Until(() => Shown<FrameworkElement>().Any(e => id(AutomationProperties.GetAutomationId(e))));
            var element = First(id);
            Assert.Same(element, Keyboard.Focus(element));
            await Settle();
        }

        public Task Press(string id) => PressFirst(i => i == id);

        /// <summary>Focuses the button and presses it (Click and command, as Enter does), then waits for what it started.</summary>
        public async Task PressFirst(Func<string, bool> id)
        {
            await FocusFirst(id);
            ((IInvokeProvider)new ButtonAutomationPeer((Button)First(id))).Invoke();
            await Settle();
        }

        /// <summary>The key as WPF routes it: the preview down the window, then the press itself if nothing took it.</summary>
        public async Task Key(Key key, bool repeat = false)
        {
            var target = (UIElement)Keyboard.FocusedElement;
            foreach (var routed in new[] { Keyboard.PreviewKeyDownEvent, Keyboard.KeyDownEvent })
            {
                var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target)!, 0, key) { RoutedEvent = routed };
                // WPF marks a repeat through this internal call, and there is no public way to make one.
                if (repeat) typeof(KeyEventArgs).GetMethod("SetRepeat", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(e, [true]);
                Assert.Equal(repeat, e.IsRepeat);
                target.RaiseEvent(e);
                if (e.Handled) break;
            }
            await Settle();
        }

        /// <summary>Waits until a card the owner hadn't seen has been on screen long enough for its keys to act.</summary>
        public Task SeeCard() => Task.Delay(NowView.SettleTime + TimeSpan.FromMilliseconds(150));

        /// <summary>A longer wait for an unseen card, so a busy PC can't let it settle before a test checks its keys.
        /// Each attempt puts the default back.</summary>
        public void SlowSettle() => NowView.SettleTime = TimeSpan.FromSeconds(2);

        public async Task LeaveAndComeBack(Func<Task>? whileAway = null)
        {
            MarkActive(Window, false);
            await Settle();
            if (whileAway is not null) await whileAway();
            await Settle();
            MarkActive(Window, true);
            await Settle();
        }

        /// <summary>Lets the store's background work and everything it queued on the dispatcher finish.</summary>
        public async Task Settle()
        {
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(40);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            }
        }

        /// <summary>Waits up to 10 s, then settles. The failure says where things stood.</summary>
        public async Task Until(Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string waitingFor = "")
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var met = condition();
            while (!met && clock.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(20);
                met = condition();
            }
            var focused = Keyboard.FocusedElement as FrameworkElement;
            Assert.True(met, $"Gave up on: {waitingFor}. Focus: {focused?.GetType().Name ?? "nothing"} {focused?.Name} {FocusedId}; "
                + $"More or header menu open: {MenuOrNull(Window.NowView)?.IsOpen}; mouse capture: {Mouse.Captured?.GetType().Name ?? "none"}");
            await Settle();
        }
    }

    /// <summary>Runs <paramref name="test"/> on the WPF thread with its dispatcher pumping. An attempt that failed after
    /// another app took the desktop focus proves nothing, so it runs again on a fresh <see cref="Stage"/>.</summary>
    internal static void Run(Func<Stage, Task> test)
    {
        const int attempts = 3;
        Exception? last = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            var (ready, taken, failure) = Attempt(test);
            last = failure ?? last;
            if (taken) continue;
            // Another app can own the desktop (a full-screen game): the machine's state, not a product bug.
            Skip.IfNot(ready, "the test window could not be marked active or take keyboard focus (another app owns the desktop), so it proves nothing");
            return;
        }
        Skip.If(true, $"another app took the desktop focus during each of {attempts} attempts, so they prove nothing. Last failure: {last?.ToString() ?? "none"}");
    }

    /// <summary>One go. Throws the test's failure, unless another app took the desktop focus: Windows then sends the window
    /// WM_ACTIVATEAPP(false), which focus moving or vanishing inside this app never does (nor <see cref="MarkActive"/>).</summary>
    private static (bool Ready, bool Taken, Exception? Failure) Attempt(Func<Stage, Task> test) => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var frame = new DispatcherFrame();
        var ready = false;
        var deactivated = false;
        var taken = false;
        Exception? failed = null;
        Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
        {
            Stage? stage = null;
            try
            {
                stage = new Stage();
                stage.Window.Show();
                HwndSource.FromHwnd(new WindowInteropHelper(stage.Window).Handle).AddHook(
                    (nint _, int message, nint active, nint _, ref bool _) =>
                    {
                        if (message == 0x001C && active == 0) deactivated = true;
                        return 0;
                    });
                MarkActive(stage.Window, true);
                await stage.Settle();
                ready = stage.Window.IsActive && Keyboard.FocusedElement is UIElement focused && Window.GetWindow(focused) == stage.Window;
                if (ready) await test(stage);
            }
            catch (Exception e) { failed = e; }
            finally
            {
                taken = deactivated && (failed is not null || !ready); // read before Close, which deactivates too; a pass stands
                stage?.Window.Close();
                NowView.SettleTime = NowView.DefaultSettleTime;
                frame.Continue = false;
            }
        });
        Dispatcher.PushFrame(frame);
        if (failed is not null && !taken) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        return (ready, taken, failed);
    });

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var inner in Descendants(child)) yield return inner;
        }
    }

    /// <summary>Sends the window WM_ACTIVATE, as Windows would: <c>Activate()</c> would take the foreground.</summary>
    private static void MarkActive(Window window, bool active) =>
        SendMessage(new WindowInteropHelper(window).Handle, 0x0006, active ? 1 : 0, 0);

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint hWnd, uint msg, nint wParam, nint lParam);
}
