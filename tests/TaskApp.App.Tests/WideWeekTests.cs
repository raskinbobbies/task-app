using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Now;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Week;

namespace TaskApp.App.Tests;

/// <summary>Wide mode W6 (docs/ui/WIDE-MODE.md): Week with a column per day. The real main window, off screen.</summary>
public class WideWeekTests
{
    [Theory]
    [InlineData(900, 600, 1)]
    [InlineData(1280, 672, 1)]
    [InlineData(1360, 600, 1.5)]
    public void Days_in_columns_then_Slipped_beside_Owed_and_nothing_is_cut_off(int width, int height, double textScale) => Run(textScale, async t =>
    {
        await t.Show(width, height);
        Assert.True(t.Window.Layout.IsWide);

        var days = t.Days();
        Assert.Equal(6, days.Count); // Monday to Friday, and the Sunday with something done; not the empty Saturday
        Assert.All(days, d => Assert.Equal(t.At(days[0]).Y, t.At(d).Y, 0.5));
        Assert.Equal(days.Select(d => t.At(d).X).Order(), days.Select(d => t.At(d).X));
        var workspace = width - WideLayout.Sidebar;
        var column = Math.Min(1240, workspace - 48);
        var columnLeft = WideLayout.Sidebar + (workspace - column) / 2.0;
        const double cardInset = 17; // 1 px border + 16 px padding
        Assert.Equal(columnLeft + cardInset, t.At(days[0]).X, 1.5);
        Assert.Equal(column - 2 * cardInset, t.At(days[^1]).X + days[^1].ActualWidth - t.At(days[0]).X, 1.5);

        var slipped = t.Find<FrameworkElement>("Week.Slipped.Heading");
        var owed = t.Find<FrameworkElement>("Week.Owed.Heading");
        Assert.Equal(t.At(slipped).Y, t.At(owed).Y, 0.5);
        const double cardGap = 16;
        Assert.Equal(t.At(slipped).X + (column - cardGap) / 2.0 + cardGap, t.At(owed).X, 1.5);
        var summary = t.Visible<TextBlock>().First(x => x.Text.StartsWith("Late"));
        var detail = t.Visible<TextBlock>().First(x => x.Text.StartsWith("Due "));
        Assert.True(t.At(detail).X > t.At(summary).X + 100 && t.At(detail).Y < t.At(summary).Y + summary.ActualHeight, "the reason is not at the row's right");

        var name = t.Visible<TextBlock>().First(x => x.Text == "Jonas Berg");
        var count = t.Visible<TextBlock>().First(x => x.Text.StartsWith("1 open"));
        Assert.Equal(t.At(owed).X + (column - cardGap) / 2.0 - 2 * cardInset - 2, t.At(count).X + count.ActualWidth, 1.0); // the count at the row's right, inside its card padding
        Assert.True(t.At(name).X < t.At(owed).X + 2);

        // Previous week button sits on the left, title and dates centered in the middle.
        var title = t.Find<FrameworkElement>("Week.Title");
        var range = t.Find<FrameworkElement>("Week.Range");
        Assert.True(t.At(range).X > t.At(title).X + title.ActualWidth);
        var headerCenter = (t.At(title).X + t.At(range).X + range.ActualWidth) / 2.0;
        Assert.Equal(columnLeft + column / 2.0, headerCenter, 2.0);
        var earlier = t.Find<Button>("Week.Earlier");
        Assert.InRange(t.At(earlier).Y - t.At(title).Y, -12, 12);
        Assert.Equal(columnLeft, t.At(earlier).X, 1.5);
        Assert.True(t.At(earlier).X + earlier.ActualWidth < t.At(title).X);

        // Nothing reaches past the window's sides, no text is wider than what it was given, and the page scrolls to the rest.
        var scroll = t.Find<ScrollViewer>(null, "Scroll");
        foreach (var text in t.Visible<TextBlock>().Where(x => x.Text.Length > 0 && x.TextTrimming == TextTrimming.None))
        {
            Assert.True(t.At(text).X >= 0 && t.At(text).X + text.ActualWidth <= width + 0.5, $"'{text.Text}' runs off the side");
            Assert.True(text.DesiredSize.Width - text.Margin.Left - text.Margin.Right <= text.RenderSize.Width + 0.5, $"'{text.Text}' is cut off");
        }
        foreach (var button in t.Visible<Button>().Where(b => scroll.IsAncestorOf(b)))
        {
            button.BringIntoView();
            await t.Settle();
            var at = button.TransformToAncestor(scroll).Transform(default);
            Assert.True(at.X >= 4 && at.X + button.ActualWidth + 4 <= scroll.ViewportWidth + 0.5, $"the focus ring is cut at the side: {at.X}");
            Assert.True(at.Y >= -0.5 && at.Y + button.ActualHeight <= scroll.ViewportHeight + 0.5, $"can't be scrolled to: {at.Y}");
        }
    });

    [Theory]
    [InlineData(true, 5)] // nothing done: the workdays stand empty
    [InlineData(false, 7)] // a seven day week
    public void An_empty_week_and_a_seven_day_week_stand_in_even_columns(bool empty, int columns) => Run(1, async t =>
    {
        if (!empty) t.Workdays = Workweek.Parse(["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"]);
        await t.Show(900, 600, seed: !empty);

        var days = t.Days();
        Assert.Equal(columns, days.Count);
        Assert.All(days, d => Assert.Equal(days[0].ActualWidth, d.ActualWidth, 1.0));
        Assert.True(days[0].ActualWidth >= 68, $"column {days[0].ActualWidth}");
        Assert.True(days.All(d => t.At(d).X + d.ActualWidth <= 900 - 23));
    });

    [Fact]
    public void Header_centers_week_label_between_previous_and_next_buttons() => Run(1, async t =>
    {
        t.Done(21, 1); // two+ weeks of history so both Previous and Next show on Last week
        await t.Show(1280, 672);
        await t.Vm.StepAsync(1);
        await t.Settle();

        var workspace = 1280 - WideLayout.Sidebar;
        var column = Math.Min(1240, workspace - 48);
        var columnLeft = WideLayout.Sidebar + (workspace - column) / 2.0;

        var earlier = t.Find<Button>("Week.Earlier");
        var title = t.Find<FrameworkElement>("Week.Title");
        var range = t.Find<FrameworkElement>("Week.Range");
        var later = t.Find<Button>("Week.Later");

        Assert.InRange(t.At(earlier).Y - t.At(title).Y, -12, 12);
        Assert.InRange(t.At(later).Y - t.At(title).Y, -12, 12);
        Assert.True(t.At(earlier).X + earlier.ActualWidth < t.At(title).X);
        Assert.True(t.At(range).X + range.ActualWidth < t.At(later).X);
        Assert.Equal(columnLeft, t.At(earlier).X, 1.5);
        Assert.Equal(columnLeft + column, t.At(later).X + later.ActualWidth, 1.5);
        Assert.Equal(columnLeft + column / 2.0, (t.At(title).X + t.At(range).X + range.ActualWidth) / 2.0, 2.0);
    });

    [Fact]
    public void A_screen_reader_hears_each_day_with_its_date_and_count() => Run(1, async t =>
    {
        await t.Show(1280, 800);

        var peers = t.Days().Select(d => UIElementAutomationPeer.CreatePeerForElement(d)).ToList();
        Assert.All(peers, p => Assert.True(p.IsControlElement()));
        Assert.Equal(["Thursday 4 December, nothing done", "Friday 5 December, nothing done", "Sunday 7 December, 1 done",
            "Monday 8 December, nothing done", "Tuesday 9 December, 7 done", "Today, Wednesday 10 December, 1 done"],
            peers.Select(p => p.GetName()));
    });

    [Fact]
    public void And_n_more_is_reached_by_Tab_and_shows_the_rest_in_its_column() => Run(1, async t =>
    {
        await t.Show(1280, 800);
        var tuesday = t.Days()[4];
        Assert.Equal(5, Shown(tuesday));

        // Top first (Earlier), then the page: its days left to right (done items + "and N more"), then who is owed, then the sidebar.
        Keyboard.Focus(t.Find<Button>("Week.Earlier"));
        var order = new List<string>();
        while (order.Count < 25 && (order.Count == 0 || order[^1] != "Week.Earlier"))
        {
            ((UIElement)Keyboard.FocusedElement).MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            var id = AutomationProperties.GetAutomationId((UIElement)Keyboard.FocusedElement);
            order.Add(id.StartsWith("Week.Owed.") ? "owed" : id.StartsWith("Week.Done.") ? "done" : id);
        }
        Assert.Equal(["done", "done", "done", "done", "done", "done", "Week.Day.20251209.More", "done", "owed", "owed", "owed", "Nav.Now", "Week.Earlier"], order);

        var more = t.Find<Button>("Week.Day.20251209.More");
        Assert.Equal("and 2 more, Tuesday 9 December", AutomationProperties.GetName(more));
        Keyboard.Focus(more);
        more.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(more)!, 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
        await t.Settle();

        Assert.Equal(7, Shown(tuesday));
        Assert.Same(more, Keyboard.FocusedElement);
        Assert.Equal("Show fewer", more.Content);
    });

    [Fact(Skip = NarrowGone.Reason)]
    public void Crossing_keeps_focus_and_the_opened_day_and_narrow_is_as_it_was() => Run(1, async t =>
    {
        await t.Show(440, 600);
        var before = t.Narrow();
        Keyboard.Focus(t.Find<Button>("Week.Done.More")); // the done tasks' button: another one in each layout
        await t.Settle();

        await t.Resize(1000);
        var more = t.Find<Button>("Week.Day.20251209.More");
        Assert.Same(more, Keyboard.FocusedElement);
        t.Vm.Days[4].ToggleCommand.Execute(null);
        await t.Vm.RefreshAsync(); // the window came forward again
        await t.Settle();
        Assert.Same(more, t.Find<Button>("Week.Day.20251209.More"));
        Assert.Equal(7, Shown(t.Days()[4]));

        await t.Resize(440);
        Assert.Same(t.Find<Button>("Week.Done.More"), Keyboard.FocusedElement);
        await AsBefore();

        foreach (var id in new[] { "Week.Earlier", "owed" })
        {
            var on = t.Visible<Button>().First(b => AutomationProperties.GetAutomationId(b) is var a
                && (id == "owed" ? a.StartsWith("Week.Owed.") : a == id));
            Keyboard.Focus(on);
            foreach (var width in new[] { 1000, 440 })
            {
                await t.Resize(width);
                Assert.Same(on, Keyboard.FocusedElement);
            }
            await AsBefore();
        }
        await t.Resize(1000);
        await t.Vm.StepAsync(1);
        await t.Vm.StepAsync(-1);
        await t.Settle();
        Assert.Equal(5, Shown(t.Days()[4])); // another week and back: cut at five again
        await t.Resize(440);
        await AsBefore();

        async Task AsBefore() // every return to narrow, against the layout from before the first crossing
        {
            t.Find<ScrollViewer>(null, "Scroll").ScrollToTop();
            await t.Settle();
            Assert.Equal(before, t.Narrow());
        }
    });

    [Fact(Skip = NarrowGone.Reason)]
    public void Widening_returns_focus_to_the_day_it_came_from() => Run(1, async t =>
    {
        t.Done(2, 6); // Monday: an "and N more" to the left of Tuesday's
        await t.Show(1000, 600);
        Keyboard.Focus(t.Find<Button>("Week.Day.20251209.More"));

        await t.Resize(440);
        Assert.Same(t.Find<Button>("Week.Done.More"), Keyboard.FocusedElement);
        await t.Resize(1000);
        Assert.Same(t.Find<Button>("Week.Day.20251209.More"), Keyboard.FocusedElement);

        // Coming to the done tasks' button afresh, it came from no day: the first one.
        await t.Resize(440);
        Keyboard.Focus(t.Find<Button>("Week.Back"));
        Keyboard.Focus(t.Find<Button>("Week.Done.More"));
        await t.Resize(1000);
        Assert.Same(t.Find<Button>("Week.Day.20251208.More"), Keyboard.FocusedElement);
    });

    [Fact]
    public void Crossing_with_focus_outside_the_page_keeps_the_same_part_in_view() => Run(1, async t =>
    {
        t.Done(2, 6);
        await t.Show(1000, 360);
        Keyboard.Focus(t.Find<Button>("Week.Earlier"));
        var scroll = t.Find<ScrollViewer>(null, "Scroll");
        double Y() => t.Find<FrameworkElement>("Week.Slipped.Heading").TranslatePoint(default, scroll).Y;
        scroll.ScrollToVerticalOffset(scroll.VerticalOffset + Y() - 2); // Slipped at the top
        await t.Settle();

        foreach (var width in new[] { 440, 1000, 440 })
        {
            await t.Resize(width);
            Assert.InRange(Y(), -40, scroll.ViewportHeight - 40);
        }
    });

    [Fact]
    public void Just_after_midnight_east_of_UTC_the_days_are_the_local_ones() => Run(1, async t =>
    {
        t.Clock.Zone = TimeZoneInfo.CreateCustomTimeZone("test+8", TimeSpan.FromHours(8), "test+8", "test+8");
        // 00:10 on Wednesday 10 December there, still Tuesday in UTC.
        var midnight = new DateTimeOffset(2025, 12, 9, 16, 0, 0, TimeSpan.Zero);
        t.DoneAt(midnight.AddMinutes(-10), 2);
        t.DoneAt(midnight.AddMinutes(5), 1);
        t.Clock.At = midnight.AddMinutes(10);
        await t.Show(1000, 600, seed: false);

        var names = t.Days().Select(d => UIElementAutomationPeer.CreatePeerForElement(d).GetName()).ToList();
        Assert.Equal(["Tuesday 9 December, 2 done", "Today, Wednesday 10 December, 1 done"], names.Where(n => n.Contains(" December") && !n.Contains("nothing")));
    });

    [Fact(Skip = NarrowGone.Reason)]
    public void Crossing_keeps_the_focused_button_in_view() => Run(1, async t =>
    {
        await t.Show(1000, 420);
        var owed = t.Visible<Button>().Last(b => AutomationProperties.GetAutomationId(b).StartsWith("Week.Owed."));
        Keyboard.Focus(owed);
        await t.Settle();

        await t.Resize(440);

        var scroll = t.Find<ScrollViewer>(null, "Scroll");
        var at = owed.TransformToAncestor(scroll).Transform(default);
        Assert.InRange(at.Y, -0.5, scroll.ViewportHeight - owed.ActualHeight + 0.5);
    });

    private static int Shown(DependencyObject day) => Inside<TextBlock>(day).Count(x => x.IsVisible && x.Text.StartsWith("Sent"));

    private static IEnumerable<T> Inside<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) yield return found;
            foreach (var inner in Inside<T>(child)) yield return inner;
        }
    }

    /// <summary>Wednesday 10 December 2025, moved back to seed what was done on other days.</summary>
    private sealed class Clock : TimeProvider
    {
        public static readonly DateTimeOffset Now = new(2025, 12, 10, 10, 0, 0, TimeSpan.Zero);
        public DateTimeOffset At = Now;
        public TimeZoneInfo Zone = TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => At;
        public override TimeZoneInfo LocalTimeZone => Zone;
    }

    private sealed class Stage
    {
        private readonly Clock _clock = new();
        public Clock Clock => _clock;
        private readonly TaskService _service;
        private int _mail;

        public Stage()
        {
            var store = TaskStore.InMemory();
            _service = new TaskService(store, new CoreOptions(), _clock);
            Core = new CoreGateway(_service);
            Vm = new WeekViewModel(Core, _clock, TimeSpan.Zero, () => Workdays);
        }

        public IReadOnlySet<DayOfWeek> Workdays { get; set; } = Workweek.Parse(Workweek.Default);
        public CoreGateway Core { get; }
        public WeekViewModel Vm { get; }
        public MainWindow Window { get; private set; } = null!;

        private TaskItem Add(string summary, string from = "Sam Rivers", DateTimeOffset? due = null)
        {
            var id = "m-" + ++_mail;
            var mail = new SourceMessage(id, SourceKind.Email, from, from.Replace(' ', '.').ToLowerInvariant() + "@example.test",
                ["me@example.test"], [], summary, "Could you do this?", _clock.At.AddHours(-1), null);
            return _service.Keep(_service.Ingest(mail, new ExtractedAsk(id, true, summary, from, due, Effort.Medium, 0.9)).Task!.Id);
        }

        public void Done(int daysAgo, int count)
        {
            DoneAt(Clock.Now.AddDays(-daysAgo), count);
            _clock.At = Clock.Now;
        }

        public void DoneAt(DateTimeOffset at, int count)
        {
            _clock.At = at;
            for (var i = 0; i < count; i++) _service.Done(Add($"Sent the fictional quarterly budget pack {at:MMdd.HHmm}.{i}").Id);
        }

        public async Task Show(int width, int height, bool seed = true)
        {
            if (seed)
            {
                Done(3, 1); // Sunday
                Done(1, 7); // Tuesday: the one busy day
                Done(0, 1);
                for (var i = 0; i < 4; i++) Add($"Late reply to the fictional landlord {i}", due: Clock.Now.AddDays(-1));
                Add("Approve the plan", "Jonas Berg");
                Add("Book the room", "Priya Nair");
                _clock.At = Clock.Now.AddDays(-10);
                Add("Asked last week"); // so Earlier shows
                _clock.At = Clock.Now;
            }
            else
            {
                var now = _clock.At; // a test may have moved it
                _clock.At = now.AddDays(-10);
                Add("Asked last week");
                _clock.At = now;
            }
            Window = new MainWindow(new NowViewModel(Core, _clock), new TriageViewModel(Core), new EndOfDayViewModel(Core),
                new AllTasksViewModel(Core), Vm, "Ctrl+Alt+Space", ViewLoadTests.Status())
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000,
                ShowActivated = false, ShowInTaskbar = false, AllowClose = true,
            };
            Window.Show();
            (Window.Width, Window.Height) = (width, height);
            await Window.SwitchTo(Screen.Week);
            await Settle();
        }

        public async Task Resize(double width)
        {
            Window.Width = width;
            await Settle();
        }

        public IEnumerable<T> Visible<T>() where T : FrameworkElement => Inside<T>(Window).Where(e => e.IsVisible);

        public T Find<T>(string? id, string? name = null) where T : FrameworkElement => Visible<FrameworkElement>()
            .Where(e => id is null ? e.Name == name : AutomationProperties.GetAutomationId(e) == id).OfType<T>().First();

        public T Find<T>(string id) where T : FrameworkElement => Find<T>(id, null);

        public List<GroupBox> Days() => Visible<GroupBox>().ToList();

        public Point At(FrameworkElement element) => element.TransformToAncestor(Window).Transform(default);

        /// <summary>Where the narrow week's parts stand.</summary>
        public List<Rect> Narrow() => [.. new[] { "Week.Back", "Week.Title", "Week.Range", "Week.Earlier", "Week.Done.Heading", "Week.Done.More",
            "Week.Slipped.Heading", "Week.Owed.Heading", "Week.Owed.List" }
            .Select(id => Find<FrameworkElement>(id)).Select(e => new Rect(At(e), e.RenderSize))];

        public async Task Settle()
        {
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(40);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            }
        }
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
                stage?.Window?.Close();
                frame.Continue = false;
            }
        });
        Dispatcher.PushFrame(frame);
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        return 0;
    });
}
