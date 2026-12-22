using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Threading;
using TaskApp.App.Rituals;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Now;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Week;

namespace TaskApp.App.Tests;

/// <summary>Audit 2026-12-14 F14: the triage card's buttons stay where they are, whatever Outlook does with the mail preview,
/// and in view in a short window at a large text size. The view is laid out at the column's width and never shown; the
/// window tests use the real main window, off screen and never activated.</summary>
public class TriageLayoutTests
{
    private static readonly MailPreview Short = new("Sam Rivers", DateTimeOffset.UtcNow.AddHours(-1), ["Hello"]);
    private static readonly MailPreview Full = new("Sam Rivers", DateTimeOffset.UtcNow.AddHours(-1),
        [.. Enumerable.Range(1, 6).Select(i => $"Fictional line {i} of the budget review, long enough to wrap in the card.")]);

    public static TheoryData<string, double> Answers => new()
    {
        { "short", 1 }, { "full", 1 }, { "none", 1 }, { "closed", 1 },
        { "short", 2.25 }, { "full", 2.25 }, { "none", 2.25 }, { "closed", 2.25 },
    };

    [Theory]
    [MemberData(nameof(Answers))]
    public void The_buttons_do_not_move_when_Outlook_answers(string answer, double textScale) => Run(textScale, async t =>
    {
        t.AddMail("m-1");
        await t.Start();
        var before = t.KeepTop();

        var gate = t.Preview.Gate("m-1");
        if (answer == "closed") gate.SetException(new InvalidOperationException("Test: Outlook is closed"));
        else gate.SetResult(answer switch { "short" => Short, "full" => Full, _ => null });
        await t.Until(() => t.Vm.HasPreview || t.Vm.HasPreviewNote);

        Assert.Equal(before, t.KeepTop());
    });

    [Fact]
    public void A_task_without_a_mail_keeps_no_room_for_a_preview()
    {
        double without = 0, capture = 0;
        Run(1, async t =>
        {
            t.AddNoMail();
            await t.Start(preview: false);
            without = t.KeepTop();
        });
        Run(1, async t =>
        {
            t.AddNoMail();
            await t.Start();
            capture = t.KeepTop();
        });
        Assert.Equal(without, capture);
    }

    [Fact]
    public void The_next_card_moves_the_buttons_no_more_than_once() => Run(1, async t =>
    {
        t.AddMail("m-1");
        t.AddMail("m-2");
        await t.Start();
        t.Preview.Gate("m-1").SetResult(Full);
        await t.Until(() => t.Vm.HasPreview);
        var tops = new List<double> { t.KeepTop() };
        t.Vm.PropertyChanged += (_, _) => tops.Add(t.KeepTop()); // every step between the two cards, laid out

        await t.Vm.KeepCommand.ExecuteAsync();
        t.Preview.Gate("m-2").SetResult(Short);
        await t.Until(() => t.Vm.HasPreview);
        tops.Add(t.KeepTop());

        Assert.Single(tops.Distinct());
    });

    public static TheoryData<int, double, bool> Windows
    {
        get
        {
            var cases = new TheoryData<int, double, bool>();
            foreach (var closed in new[] { false, true })
            {
                foreach (var scale in new[] { 1, 1.25, 1.5, 2 }) cases.Add(600, scale, closed);
                foreach (var scale in new[] { 1, 1.25, 1.5, 2 }) cases.Add(420, scale, closed);
            }
            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public void The_buttons_are_in_view_in_the_window(int height, double textScale, bool closed) => Run(textScale, async t =>
    {
        await t.Show(height, closed);

        foreach (var id in new[] { "Triage.Keep", "Triage.Snooze", "Triage.Dismiss", "Triage.Done" })
            t.AssertInView(t.Find<Button>(id));
    });

    [Fact]
    public void Where_it_all_fits_the_buttons_follow_the_content_and_nothing_scrolls() => Run(1, async t =>
    {
        await t.Show(900, closed: false);

        var scroll = t.Scroll;
        Assert.Equal(0, scroll.ScrollableHeight);
        Assert.False(scroll.Focusable);
        var keep = t.Find<Button>("Triage.Keep");
        Assert.InRange(t.Top(keep) - t.Top(scroll) - scroll.ActualHeight, 15, 17); // directly under the content
        Assert.True(t.Top(keep) < 600, $"Keep is pinned to the bottom: {t.Top(keep)}");
    });

    [Fact]
    public void Empty_triage_renders_centered_state_with_aligned_actions_and_status_box() => Run(1, async t =>
    {
        await t.StartEmpty();

        Assert.True(t.Vm.ShowEmptyState);
        var actions = t.ViewElement<FrameworkElement>("EmptyActions");
        var status = t.ViewElement<Border>("EmptyStatusBox");
        Assert.Equal(440, actions.ActualWidth, 0.5);
        Assert.Equal(440, status.ActualWidth, 0.5);
        Assert.Equal(t.ViewLeft(actions), t.ViewLeft(status), 0.5);
        Assert.False(string.IsNullOrWhiteSpace(t.Vm.EmptyStatusText));
    });

    internal sealed class Gated : IMailPreview
    {
        public int Asked;
        private readonly Dictionary<string, TaskCompletionSource<MailPreview?>> _gates = [];

        public TaskCompletionSource<MailPreview?> Gate(string id)
        {
            lock (_gates)
                return _gates.TryGetValue(id, out var gate) ? gate
                    : _gates[id] = new TaskCompletionSource<MailPreview?>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public Task<MailPreview?> GetAsync(string entryId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Asked);
            return Gate(entryId).Task;
        }
    }

    [Fact]
    public void Checked_mail_renders_its_header_and_actions_when_triage_is_empty() => Run(1, async t =>
    {
        t.AddChecked();
        await t.StartEmpty();
        var scroll = t.ViewElement<ScrollViewer>("CheckedScroll");
        Assert.Equal(Visibility.Visible, scroll.Visibility);
        Assert.True(scroll.ActualHeight > 0);
        var labels = Stage.Labels(scroll);
        Assert.Contains("Today", labels); // one email from today still has its day header
        Assert.Contains("Mark read", labels);
        Assert.Contains("Read", labels);
        Assert.Contains("+ Task", labels);
    });

    [Fact]
    public void Opened_badge_and_read_action_target_only_the_opened_row() => Run(1, async t =>
    {
        t.AddChecked();
        t.AddChecked("second");
        t.MarkOpened("mail");
        t.Vm.UseMailReadMarker(new ReadMarker());
        await t.StartEmpty();
        var panel = t.ViewElement<StackPanel>("CheckedPanel");
        var badge = Assert.Single(Stage.Descendants(panel).OfType<TextBlock>(),
            b => b.Text == "Opened" && b.ActualWidth > 0);
        Assert.True(Assert.IsType<TriageViewModel.CheckedRow>(badge.DataContext).IsOpened);
        var button = Stage.Descendants(t.ViewElement<Border>("CheckedBar")).OfType<Button>().Single(b => Equals(b.Content, "Mark 1 opened read"));
        Assert.True(button.ActualWidth > 0);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await t.Until(() => t.Vm.CheckedCount == 1 && t.Vm.CheckedActionsEnabled);
        Assert.Equal("second", Assert.Single(t.Vm.NoTaskEmails).Email.MailId);
        Assert.Equal(Visibility.Collapsed, button.Visibility);
    });

    [Fact]
    public void Checked_days_and_sender_groups_offer_scoped_read_actions() => Run(1, async t =>
    {
        t.AddChecked();
        t.AddChecked("past", daysAgo: 1);
        t.AddChecked("news1", CheckedEmailKind.Filtered);
        t.AddChecked("news2", CheckedEmailKind.Filtered, 1);
        t.Vm.UseMailReadMarker(new ReadMarker());
        await t.StartEmpty();
        t.Vm.FilteredExpanded = true;
        t.Layout();
        var scroll = t.ViewElement<ScrollViewer>("CheckedScroll");
        Assert.Contains("Today", Stage.Labels(scroll));
        Assert.Contains("Yesterday", Stage.Labels(scroll));
        var day = t.Vm.NoTaskDayGroups[1];
        var dayRead = Stage.Descendants(scroll).OfType<Button>().Single(b => ReferenceEquals(b.Tag, day.Rows));
        dayRead.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await t.Until(() => t.Vm.NoTaskEmails.Count == 1 && t.Vm.CheckedActionsEnabled);
        t.Layout();
        Assert.Equal("mail", Assert.Single(t.Vm.NoTaskEmails).Email.MailId);
        var group = Assert.Single(t.Vm.FilteredSenderGroups);
        var toggle = Stage.Descendants(scroll).OfType<System.Windows.Controls.Primitives.ToggleButton>()
            .Single(b => b.DataContext == group);
        Assert.Equal("Sender, 2 emails", AutomationProperties.GetName(toggle));
        int Reads() => Stage.Labels(scroll).Count(label => label == "Read");
        Assert.Equal(1, Reads()); // today's; the sender's two are closed
        toggle.IsChecked = true;
        t.Layout();
        Assert.True(group.Expanded);
        Assert.Equal(3, Reads());
        toggle.IsChecked = false;
        t.Layout();
        Assert.Equal(1, Reads());
        var read = Stage.Descendants(scroll).OfType<Button>().Single(b => b.DataContext == group);
        Assert.Equal("Mark 2 from Sender as read in Outlook", AutomationProperties.GetName(read));
        read.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await t.Until(() => !t.Vm.HasFiltered);
        Assert.Single(t.Vm.NoTaskEmails);
    });

    [Fact]
    public void Empty_triage_scrolls_through_all_checked_mail_until_a_card_arrives() => Run(1, async t =>
    {
        for (var i = 0; i < 20; i++) t.AddChecked($"checked-{i}");
        await t.StartEmpty();
        var outer = t.ViewElement<ScrollViewer>("EmptyScroll");
        var list = t.ViewElement<ScrollViewer>("CheckedScroll");
        var panel = t.ViewElement<StackPanel>("CheckedPanel");
        Assert.Same(t.ViewElement<Border>("EmptyCheckedHost"), panel.Parent);
        Assert.Equal(double.PositiveInfinity, list.MaxHeight);
        Assert.Equal(ScrollBarVisibility.Disabled, list.VerticalScrollBarVisibility);
        Assert.True(outer.ScrollableHeight > 0);
        Assert.True(list.ActualHeight > t.Height * 0.42);
        list.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
            { RoutedEvent = Mouse.PreviewMouseWheelEvent });
        t.Layout();
        Assert.True(outer.VerticalOffset > 0);
        Assert.Equal(0, list.VerticalOffset);

        t.AddMail("new");
        await t.Vm.RefreshAsync();
        t.Layout();
        Assert.True(t.Vm.ShowPair);
        Assert.Same(t.ViewElement<Border>("BottomCheckedHost"), panel.Parent);
        Assert.Equal(ScrollBarVisibility.Auto, list.VerticalScrollBarVisibility);
        Assert.Equal(Math.Max(136, t.Height * 0.42 - 64), list.MaxHeight);
    });

    [Fact]
    public void Checked_focus_survives_refresh_and_blocks_card_keys() => Run(1, async t =>
    {
        t.AddChecked();
        await t.Show(760, false);
        t.Vm.CheckedExpanded = true;
        await t.Settle();
        var toggle = t.Find<System.Windows.Controls.Primitives.ToggleButton>(null, "CheckedToggleButton");
        Window.GetWindow(toggle)!.Activate();
        toggle.Focus();
        await t.Vm.RefreshAsync();
        await t.Settle();
        Assert.True(toggle.IsKeyboardFocused);
        foreach (var key in new[] { Key.K, Key.S, Key.D, Key.N, Key.O, Key.U })
        {
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(toggle)!, 0, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            toggle.RaiseEvent(args);
            Assert.True(args.Handled);
        }
        Assert.Equal(2, t.Vm.RemainingCount);

        t.Vm.UseMailReadMarker(new ReadMarker());
        var read = t.Find<Button>(null, "ReadCheckedButton");
        var actions = ((StackPanel)read.Parent).Children.OfType<Button>().ToArray();
        Assert.Equal([0.9, 0.45, 0.45], actions.Select(b => b.Opacity));
        Assert.All(actions, b => Assert.True(b.IsTabStop && b.Focusable && b.IsVisible));
        read.Focus();
        Assert.All(actions, b => Assert.Equal(1.0, b.Opacity));
        await t.Vm.MarkCheckedReadAsync(t.Vm.NoTaskEmails);
        await t.Settle();
        var undo = t.Find<Button>(null, "CheckedUndo");
        Assert.True(undo.IsKeyboardFocused);
        undo.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(undo)!, 0, Key.U)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        await t.Until(() => !t.Vm.CanUndoChecked);
        Assert.Single(t.Vm.NoTaskEmails);
    });

    [Fact]
    public void Opening_checked_mail_keeps_focus_on_the_same_emails_open_button() => Run(1, async t =>
    {
        t.AddChecked("target");
        t.AddChecked("other");
        await t.Show(760, false);
        t.Vm.UseMail(_ => "FYI", new SuccessfulOpener());
        t.Vm.CheckedExpanded = true;
        await t.Settle();
        var panel = t.Find<StackPanel>(null, "CheckedPanel");
        Button Target() => Stage.Descendants(panel).OfType<Button>().Single(b =>
            b.Name == "OpenButton" && b.DataContext is TriageViewModel.CheckedRow { Email.MailId: "target" });
        Window.GetWindow(panel)!.Activate();
        await t.Settle();
        string ReadName() => AutomationProperties.GetName(Stage.Descendants(panel).OfType<Button>().Single(b =>
            b.Name == "ReadCheckedButton" && b.DataContext is TriageViewModel.CheckedRow { Email.MailId: "target" }));
        var original = Target();
        Assert.Equal("Mark as read in Outlook - FYI", ReadName());
        Assert.True(original.Focus());
        original.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await t.Until(() => t.Vm.OpenedCount == 1 && t.Vm.CheckedActionsEnabled);
        await t.Settle();
        var refreshed = Target();
        Assert.Same(original, refreshed);
        Assert.Equal("Mark as read in Outlook - FYI, opened", ReadName());
        Assert.True(refreshed.IsKeyboardFocused, $"Focused {Keyboard.FocusedElement} {(Keyboard.FocusedElement as FrameworkElement)?.Name}");
        refreshed.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await t.Until(() => t.Vm.CheckedActionsEnabled);
        await t.Settle();
        Assert.Same(refreshed, Target());
        Assert.True(refreshed.IsKeyboardFocused, $"Focused {Keyboard.FocusedElement} {(Keyboard.FocusedElement as FrameworkElement)?.Name}");
    });

    /// <summary>Clicks Read on one row after another without moving: each next one must be where the last one was.</summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 1.5)]
    [InlineData(true, 1.5)]
    public void The_next_Read_comes_to_a_mouse_that_stays_put(bool docked, double textScale) => Run(textScale, async t =>
    {
        for (var i = 0; i < 4; i++) t.AddChecked($"today-{i}");
        for (var i = 0; i < 3; i++) t.AddChecked($"past-{i}", daysAgo: 1);
        for (var i = 0; i < 2; i++) t.AddChecked($"news-{i}", CheckedEmailKind.Filtered, sender: "News");
        t.AddChecked("solo", CheckedEmailKind.Filtered, 1, "Solo");
        t.AddChecked("last", CheckedEmailKind.Filtered, 1, "Last");
        t.Vm.UseMailReadMarker(new ReadMarker());
        if (docked) t.AddMail("m-1");
        t.Preview.Gate("today-0").SetResult(Short);
        t.Preview.Gate("today-3").SetResult(null);
        t.Preview.Gate("today-2").SetResult(Short);
        t.Preview.Gate("today-1").SetResult(Full);
        t.Vm.UsePreview(t.Preview);
        if (docked) await t.Start(preview: false);
        else await t.StartEmpty();
        t.Vm.CheckedExpanded = true;
        t.Vm.FilteredExpanded = true;
        t.Vm.FilteredSenderGroups[0].Expanded = true;
        t.Layout();
        Assert.Same(t.ViewElement<Border>(docked ? "BottomCheckedHost" : "EmptyCheckedHost"), t.ViewElement<StackPanel>("CheckedPanel").Parent);
        var list = t.ViewElement<ItemsControl>("CheckedList");
        var snippets = Stage.Descendants(list).OfType<TextBlock>().Where(b => b.Name == "CheckedSnippetText").ToArray();
        Assert.Contains(snippets, b => b.Text == "");
        Assert.Contains(snippets, b => b.Text == "Hello");
        Assert.Contains(snippets, b => b.Text.Length > 200);
        Assert.All(snippets, b => Assert.Equal(Math.Ceiling(2 * b.LineHeight), b.ActualHeight, 0.5));
        var rows = Stage.Descendants(list).OfType<Border>().Where(b => b.Name == "Row").ToArray();
        Assert.Equal(snippets.Length, rows.Length);
        Assert.All(rows, row => Assert.Equal(rows[0].ActualHeight, row.ActualHeight));
        Button Read(int row) => Stage.Descendants(list).OfType<Button>()
            .Single(b => b.Name == "ReadCheckedButton" && b.DataContext == t.Vm.CheckedItems.OfType<TriageViewModel.CheckedRow>().ElementAt(row));

        var top = t.ViewTop(Read(0));
        var barTop = t.ViewTop(t.ViewElement<Border>("CheckedBar"));
        for (var left = t.Vm.CheckedCount - 1; left > 0; left--)
        {
            Read(0).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(left, t.Vm.CheckedCount);
            Assert.InRange(t.ViewTop(Read(0)) - top, -1, 1);
            await t.Until(() => t.Vm.CheckedReadNotice?.StartsWith(left == 10 ? "Marked" : $"{11 - left} ") == true);
            t.Layout(); // Undo is there now, and Core's refresh has run
            Assert.InRange(t.ViewTop(Read(0)) - top, -1, 1);
            Assert.Equal(barTop, t.ViewTop(t.ViewElement<Border>("CheckedBar")), 0.5);
        }

        t.ViewElement<StackPanel>("CheckedPanel").RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseLeaveEvent });
        Assert.Equal(0, list.MinHeight);
        Assert.Equal(default, list.Margin);
        Assert.True(double.IsNaN(t.ViewElement<ScrollViewer>("CheckedScroll").Height));
    });

    /// <summary>The same across two open senders whose emails alternate: the first one's newest going must not bring the
    /// second one up.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_next_Read_stays_put_across_interleaved_senders(bool docked) => Run(1, async t =>
    {
        for (var i = 0; i < 6; i++) t.AddChecked($"news-{i}", CheckedEmailKind.Filtered, sender: i % 2 == 0 ? "First" : "Second", minutesAgo: i);
        t.Vm.UseMailReadMarker(new ReadMarker());
        if (docked) t.AddMail("m-1");
        t.Vm.UsePreview(t.Preview);
        if (docked) await t.Start(preview: false);
        else await t.StartEmpty();
        t.Vm.CheckedExpanded = true;
        t.Vm.FilteredExpanded = true;
        foreach (var sender in t.Vm.FilteredSenderGroups) sender.Expanded = true;
        t.Layout();
        var list = t.ViewElement<ItemsControl>("CheckedList");
        Button Read() => Stage.Descendants(list).OfType<Button>()
            .Single(b => b.Name == "ReadCheckedButton" && b.DataContext == t.Vm.CheckedItems.OfType<TriageViewModel.CheckedRow>().First());

        var top = t.ViewTop(Read());
        var order = new List<string>();
        for (var left = 5; left >= 0; left--)
        {
            order.Add(((TriageViewModel.CheckedRow)Read().DataContext).Email.MailId);
            Read().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await t.Until(() => t.Vm.CheckedReadNotice?.StartsWith(left == 5 ? "Marked" : $"{6 - left} ") == true);
            t.Layout();
            if (left > 0) Assert.InRange(t.ViewTop(Read()) - top, -1, 1);
        }
        Assert.Equal(["news-0", "news-2", "news-4", "news-1", "news-3", "news-5"], order);
    });

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    public void The_bar_trims_its_notice_and_never_covers_its_actions(double textScale) => Run(textScale, async t =>
    {
        foreach (var id in new[] { "a", "b", "c", "d", "e" }) t.AddChecked(id);
        t.MarkOpened("a");
        t.MarkOpened("b");
        await t.Show(760, false);
        t.Vm.UseMailReadMarker(new ReadMarker());
        t.Vm.UseMail(_ => "FYI", new NoMail());
        t.Vm.CheckedExpanded = true;
        await t.Vm.ReadCheckedRowAsync(t.Vm.NoTaskEmails.Single(r => r.Email.MailId == "c"));
        await t.Vm.OpenCheckedAsync(t.Vm.NoTaskEmails.Single(r => r.Email.MailId == "d"));
        await t.Settle();
        Assert.True(t.Vm is { HasCheckedNotice: true, ShowMarkOpened: true, CanUndoChecked: true });
        var notice = t.Find<TextBlock>(null, "CheckedNoticeText");
        var mark = t.Find<Button>(null, "MarkOpenedButton");
        var undo = t.Find<Button>(null, "CheckedUndo");
        var bar = t.Find<Border>(null, "CheckedBar");
        double Left(FrameworkElement e) => e.TransformToAncestor(bar).Transform(default).X;
        Assert.True(Left(notice) + notice.ActualWidth <= Left(mark));
        Assert.True(Left(mark) + mark.ActualWidth <= Left(undo));
        Assert.True(Left(undo) + undo.ActualWidth <= bar.ActualWidth + 0.5);
        t.AssertInView(mark);
        t.AssertInView(undo);
        var markLeftSingle = Left(mark);
        await t.Vm.ReadCheckedRowAsync(t.Vm.NoTaskEmails.Single(r => r.Email.MailId == "e"));
        await t.Settle();
        Assert.Equal("Undo last", t.Vm.UndoCheckedLabel);
        Assert.InRange(Math.Abs(Left(mark) - markLeftSingle), 0, 0.5);
    });

    [Fact]
    public void Leaving_the_page_drops_the_previews() => Run(1, async t =>
    {
        t.AddChecked();
        t.Preview.Gate("mail").SetResult(Short);
        await t.Show(760, false);
        t.Vm.CheckedExpanded = true;
        var row = Assert.Single(t.Vm.NoTaskEmails);
        await t.Until(() => row.Snippet == "Hello");
        await t.GoTo(Screen.AllTasks);
        Assert.Empty(row.Snippet);
        await t.Vm.RefreshAsync();
        Assert.Empty(row.Snippet);
        await t.GoTo(Screen.Triage);
        t.Vm.CheckedExpanded = true;
        await t.Until(() => t.Vm.NoTaskEmails[0].Snippet == "Hello");
    });

    [Fact]
    public void Reading_by_keyboard_moves_focus_to_the_next_Read_and_then_the_one_before() => Run(1, async t =>
    {
        for (var i = 0; i < 3; i++) t.AddChecked($"mail-{i}");
        await t.Show(760, false);
        t.Vm.UseMailReadMarker(new ReadMarker());
        t.Vm.CheckedExpanded = true;
        await t.Settle();
        var panel = t.Find<StackPanel>(null, "CheckedPanel");
        Window.GetWindow(panel)!.Activate();
        await t.Settle();
        var ids = t.Vm.NoTaskEmails.Select(r => r.Email.MailId).ToArray();
        Button Read(string id) => Stage.Descendants(panel).OfType<Button>().Single(b =>
            b.Name == "ReadCheckedButton" && b.DataContext is TriageViewModel.CheckedRow row && row.Email.MailId == id);
        async Task Press(string id)
        {
            var count = t.Vm.CheckedCount;
            Read(id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await t.Until(() => t.Vm.CheckedCount == count - 1 && t.Vm.CanUndoChecked);
            await t.Settle();
        }

        Assert.True(Read(ids[1]).Focus());
        await Press(ids[1]);
        Assert.True(Read(ids[2]).IsKeyboardFocused, $"Focused {Keyboard.FocusedElement}");
        var pressU = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(panel)!, 0, Key.U) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        await Press(ids[2]);
        Assert.True(Read(ids[0]).IsKeyboardFocused, $"Focused {Keyboard.FocusedElement}");
        await Press(ids[0]);
        var undo = t.Find<Button>(null, "CheckedUndo");
        Assert.True(undo.IsKeyboardFocused, $"Focused {Keyboard.FocusedElement}");
        undo.RaiseEvent(pressU); // U works from the bar, and is Undo for the emails, not the card
        await t.Until(() => t.Vm.CheckedCount == 1);
        Assert.Equal(2, t.Vm.RemainingCount);
    });

    private sealed class SuccessfulOpener : IMailOpener
    {
        public Task<MailOpenResult> OpenAsync(string entryId, CancellationToken cancellationToken) =>
            Task.FromResult(MailOpenResult.Opened);
    }

    private sealed class ReadMarker : IMailReadMarker
    {
        public Task MarkReadAsync(IReadOnlyList<string> ids, CancellationToken ct) => throw new NotSupportedException();
        public Task<MailReadResult> MarkReadWithResultAsync(IReadOnlyList<string> ids, CancellationToken ct) =>
            Task.FromResult(new MailReadResult(MailReadStatus.Ok, ids, [], [], []));
        public Task<MailReadResult> MarkUnreadAsync(IReadOnlyList<string> ids, CancellationToken ct) =>
            MarkReadWithResultAsync(ids, ct);
    }

    private sealed class Stage
    {
        private readonly TaskService _service = new(TaskStore.InMemory(), new CoreOptions(), TimeProvider.System);
        private readonly TriageView _view = new();
        private readonly CoreGateway _core;
        private MainWindow? _window;

        public Stage() => Vm = new TriageViewModel(_core = new CoreGateway(_service));

        public TriageViewModel Vm { get; }
        public Gated Preview { get; } = new();

        public void AddMail(string id, SourceKind kind = SourceKind.Email)
        {
            var mail = new SourceMessage(id, kind, "Sam Rivers", "sam.rivers@example.test", ["me@example.test"], [],
                "Budget numbers", "Could you do this?", DateTimeOffset.UtcNow.AddHours(-1), null);
            _service.Ingest(mail, new ExtractedAsk(id, true, "Send the budget numbers " + id, "Sam Rivers", null, Effort.Medium, 0.9));
        }

        public void MarkOpened(string id) => _service.MarkCheckedEmailOpened(id);

        public void AddChecked(string id = "mail", CheckedEmailKind kind = CheckedEmailKind.NoTask, int daysAgo = 0,
            string sender = "Sender", int minutesAgo = 0) => _service.RecordCheckedEmail(id, sender, null, "FYI", DateTimeOffset.Now.AddDays(-daysAgo).AddMinutes(-minutesAgo), kind, false);

        public static string[] Labels(DependencyObject root) =>
            Descendants(root).OfType<TextBlock>().Select(text => text.Text).ToArray();

        public void AddNoMail() => AddMail("chat-1", SourceKind.TeamsDigest);

        public async Task Start(bool preview = true)
        {
            _view.DataContext = Vm;
            if (preview) Vm.UsePreview(Preview);
            await Vm.StartAsync();
            await Until(() => Vm.HasCurrent);
        }

        public async Task StartEmpty()
        {
            _view.DataContext = Vm;
            await Vm.StartAsync();
            await Until(() => Vm.ShowEmptyState);
            Layout();
        }

        public double Height => _view.ActualHeight;

        public void Layout()
        {
            _view.Measure(new Size(800, 700));
            _view.Arrange(new Rect(0, 0, 800, 700));
            _view.UpdateLayout();
        }

        public T ViewElement<T>(string name) where T : FrameworkElement => (T)_view.FindName(name)!;
        public double ViewTop(FrameworkElement element) => element.TransformToAncestor(_view).Transform(default).Y;
        public double ViewLeft(FrameworkElement element) => element.TransformToAncestor(_view).Transform(default).X;

        /// <summary>The real window at 440 wide on triage, with a long summary, a subject line and a full or missed preview.</summary>
        public async Task Show(int height, bool closed)
        {
            AddMail("m-1");
            AddMail("m-2");
            foreach (var id in new[] { "m-1", "m-2" })
                if (closed) Preview.Gate(id).SetException(new InvalidOperationException("Test: Outlook is closed"));
                else Preview.Gate(id).SetResult(Full);
            Vm.UseMail(_ => "Budget review for the fictional quarter", new NoMail());
            Vm.UsePreview(Preview);
            _window = new MainWindow(new NowViewModel(_core, TimeProvider.System), Vm, new EndOfDayViewModel(_core),
                new AllTasksViewModel(_core), new WeekViewModel(_core, TimeProvider.System, TimeSpan.Zero), "Ctrl+Alt+Space", ViewLoadTests.Status())
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000,
                ShowActivated = false, ShowInTaskbar = false, AllowClose = true,
            };
            _window.Show();
            (_window.Width, _window.Height) = (440, height);
            await _window.SwitchTo(Screen.Triage);
            await Until(() => Vm.HasPreview || Vm.HasPreviewNote);
            await Settle();
        }

        public Task GoTo(Screen screen) => _window!.SwitchTo(screen);

        public void Close() => _window?.Close();

        public ScrollViewer Scroll => Find<ScrollViewer>(null, "CardScroll");

        public T Find<T>(string? id, string? name = null) where T : FrameworkElement => Descendants(_window!).OfType<T>()
            .First(e => e.IsVisible && (id is null ? e.Name == name : AutomationProperties.GetAutomationId(e) == id));

        public double Top(FrameworkElement element) => element.TransformToAncestor(_window!).Transform(default).Y;

        /// <summary>Nothing cuts it off: a click just inside its top and its bottom edge reaches it.</summary>
        public void AssertInView(Button button)
        {
            foreach (var y in new[] { 2, button.ActualHeight - 2 })
            {
                var at = button.TransformToAncestor(_window!).Transform(new Point(button.ActualWidth / 2, y));
                var hit = _window!.InputHitTest(at) as DependencyObject;
                while (hit is not null && hit != button) hit = VisualTreeHelper.GetParent(hit);
                Assert.True(hit == button, $"{AutomationProperties.GetAutomationId(button)} is cut off at y {at.Y:0} of {_window.ActualHeight:0}");
            }
        }

        public async Task Settle()
        {
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(40);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            }
        }

        public double KeepTop()
        {
            _view.Measure(new Size(392, 2000));
            _view.Arrange(new Rect(0, 0, 392, 2000));
            _view.UpdateLayout();
            var keep = Descendants(_view).OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "Triage.Keep");
            return keep.TransformToAncestor(_view).Transform(default).Y;
        }

        public async Task Until(Func<bool> condition)
        {
            var limit = DateTime.UtcNow.AddSeconds(30);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < limit, "Still waiting for the view model: it hangs.");
                await Task.Delay(5);
            }
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        }

        public static IEnumerable<DependencyObject> Descendants(DependencyObject root)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                yield return child;
                foreach (var inner in Descendants(child)) yield return inner;
            }
        }
    }

    internal sealed class NoMail : IMailOpener
    {
        public Task<MailOpenResult> OpenAsync(string entryId, CancellationToken cancellationToken) => Task.FromResult(MailOpenResult.NotFound);
    }

    private static void Run(double textScale, Func<Stage, Task> test) => WpfHost.Run(() =>
    {
        using var size = new TextSize(WpfHost.AppResources(), textScale);
        var frame = new DispatcherFrame();
        Exception? failed = null;
        Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
        {
            Stage? stage = null;
            try { await test(stage = new Stage()); }
            catch (Exception e) { failed = e; }
            finally
            {
                stage?.Close();
                frame.Continue = false;
            }
        });
        Dispatcher.PushFrame(frame);
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        return 0;
    });
}
