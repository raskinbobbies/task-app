using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.App.Controls;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Meetings;
using TaskApp.Ui.Now;
using TaskApp.Ui.Plan;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Week;

namespace TaskApp.App.Tests;

/// <summary>Wide mode W7 (docs/ui/WIDE-MODE.md): Plan my day with the day on the left and the Copilot prompt on the right.
/// The real main window, off screen.</summary>
public class WidePlanTests
{
    [Theory]
    [InlineData(900, 600, 1)]
    [InlineData(1280, 672, 1)]
    [InlineData(1360, 672, 1.5)]
    public void The_day_is_on_the_left_the_prompt_on_the_right_and_Copy_stays_in_view(int width, int height, double textScale) => Run(textScale, async t =>
    {
        await t.Show(width, height);
        Assert.True(t.Window.Layout.IsWide);

        var day = t.Find<FrameworkElement>(null, "DaySide");
        var prompt = t.Find<FrameworkElement>(null, "CopilotSide");
        var workspace = width - WideLayout.Sidebar;
        var column = Math.Min(1032, workspace - 48);
        Assert.Equal(WideLayout.Sidebar + (workspace - column) / 2.0, t.At(day).X, 1.5); // centred in the workspace
        Assert.Equal(column, t.At(prompt).X + prompt.ActualWidth - t.At(day).X, 1.5);
        Assert.Equal(56, t.At(prompt).X - t.At(day).X - day.ActualWidth, 1.5);
        Assert.Equal(1.15, day.ActualWidth / prompt.ActualWidth, 0.01);
        Assert.Equal(t.At(t.Find<FrameworkElement>("Plan.Line.1")).Y, t.At(t.Find<FrameworkElement>("Plan.Copilot.Heading")).Y, 1.5);
        Assert.Equal(Visibility.Collapsed, t.Window.PlanView.BackButton.Visibility);

        Assert.Equal(0, t.Find<ScrollViewer>("Plan.Scroll").ScrollableHeight); // the sides scroll, not the page
        if (height <= 600 || textScale > 1) Assert.True(t.Find<ScrollViewer>(null, "DayScroll").ScrollableHeight > 0);
        var box = t.Find<TextBox>("Plan.Copilot.Prompt");
        Assert.True(box.ExtentHeight > box.ViewportHeight, "the prompt scrolls in its box");
        Assert.Equal(t.At(t.Find<FrameworkElement>("Plan.Title")).X, t.At(t.Find<FrameworkElement>("Plan.Line.1")).X, 1.0);
        var row = t.Find<Button>("Plan.Line.2.Prep");
        var left = t.Find<ScrollViewer>(null, "DayScroll");
        Assert.True(row.TransformToAncestor(left).Transform(default).X + row.ActualWidth + 4 <= left.ViewportWidth, "its focus ring is whole");

        var copy = t.Find<Button>("Plan.Copilot.Copy");
        await t.Vm.CopyPlanCommand.ExecuteAsync();
        await t.Settle();
        Assert.Equal(t.At(box).Y + box.ActualHeight + 8, t.At(copy).Y, 1.5);
        var notice = t.Find<TextBlock>("Plan.Copilot.Notice");
        t.AssertInView(box, copy, notice);
        Assert.True(t.At(notice).Y + notice.ActualHeight <= t.Window.ActualHeight - 19);
        Assert.Equal(t.Vm.CopilotPrompt, box.Text);
    });

    [Fact]
    public void With_room_the_prompt_box_is_as_tall_as_its_text_and_Copy_follows_it() => Run(1, async t =>
    {
        await t.Show(1280, 1000);
        var box = t.Find<TextBox>("Plan.Copilot.Prompt");
        Assert.True(box.ActualHeight > 150);
        Assert.InRange(box.ExtentHeight - box.ViewportHeight, -1000, 1);
        Assert.Equal(t.At(box).Y + box.ActualHeight + 8, t.At(t.Find<Button>("Plan.Copilot.Copy")).Y, 1.5);
        Assert.True(t.At(box).Y + box.ActualHeight < 900, "not stretched to the bottom");
    });

    [Fact]
    public void Tab_takes_the_day_then_the_prompt_and_Copy_and_both_sides_have_a_name() => Run(1, async t =>
    {
        await t.Show(1000, 600);
        Assert.Equal(["Nav.Now", "", "Plan.Line.2.Prep", "Plan.Line.4.Prep", "Plan.Line.6.Prep", "Plan.Copilot.Prompt", "Plan.Copilot.Copy"],
            t.Tabs(from: "Plan.Copilot.Copy", stop: "Plan.Copilot.Copy")); // "": the day, a stop while there is something to scroll; Nav.Now: the sidebar rail (one stop)
        Keyboard.Focus(t.Window.PlanView.MainAction);
        ((UIElement)Keyboard.FocusedElement).MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
        Assert.Same(t.Find<ScrollViewer>(null, "DayScroll"), Keyboard.FocusedElement);

        foreach (var (name, said) in new[] { ("DaySide", "Your day"), ("CopilotSide", "For Copilot") })
        {
            var peer = UIElementAutomationPeer.CreatePeerForElement(t.Find<NamedSide>(null, name));
            Assert.Equal((said, true, AutomationControlType.Group), (peer.GetName(), peer.IsControlElement(), peer.GetAutomationControlType()));
        }
        var pane = UIElementAutomationPeer.CreatePeerForElement(t.Find<ScrollViewer>(null, "DayScroll"));
        Assert.Equal(("The day's list", true), (pane.GetName(), pane.IsControlElement()));
    });

    [Theory]
    [InlineData("Plan.Line.2.Prep.Copy")]
    [InlineData("Plan.Copilot.Prompt")]
    [InlineData("Plan.Copilot.Copy")]
    public void Crossing_the_breakpoint_keeps_the_elements_focus_and_the_open_prep_and_announces_nothing(string focus) => Run(1, async t =>
    {
        await t.Show(440, 600);
        Keyboard.Focus(t.Find<Button>("Plan.Back")); // the first focus activates the window, which makes the plan again
        await t.Settle();
        t.Find<Button>("Plan.Line.2.Prep").Command.Execute(null);
        await t.Vm.CopyPlanCommand.ExecuteAsync();
        await t.Settle();
        var on = t.Find<FrameworkElement>(focus);
        Assert.Same(on, Keyboard.Focus(on));
        var box = t.Find<TextBox>("Plan.Copilot.Prompt");
        var prep = t.Find<TextBox>("Plan.Line.2.Prep.Prompt");
        box.Select(5, 20);
        var text = box.Text;
        var said = 0;
        void Count(UIElement _) => said++;
        LiveRegion.Raised += Count;
        try
        {
            foreach (var width in new[] { 1000, 440, 1000 })
            {
                await t.Resize(width);
                Assert.Same(on, t.Find<FrameworkElement>(focus));
                Assert.Same(on, Keyboard.FocusedElement);
                Assert.Same(box, t.Find<TextBox>("Plan.Copilot.Prompt"));
                Assert.Same(prep, t.Find<TextBox>("Plan.Line.2.Prep.Prompt"));
                Assert.Equal((text, 5, 20), (box.Text, box.SelectionStart, box.SelectionLength));
            }
        }
        finally { LiveRegion.Raised -= Count; }
        Assert.Equal(0, said);
    });

    [Fact]
    public void Focus_below_the_fold_of_its_side_is_scrolled_to_after_widening() => Run(1.5, async t =>
    {
        await t.Show(440, 420);
        Keyboard.Focus(t.Find<Button>("Plan.Back"));
        await t.Settle();
        var last = t.Preps().Last();
        Keyboard.Focus(last);
        t.Find<ScrollViewer>("Plan.Scroll").ScrollToTop();
        await t.Settle();

        await t.Resize(1360);

        var scroll = t.Find<ScrollViewer>(null, "DayScroll");
        var at = last.TransformToAncestor(scroll).Transform(default);
        Assert.InRange(at.Y, 0, scroll.ViewportHeight - last.ActualHeight + 1);
    });

    [Fact]
    public void Below_the_breakpoint_the_page_is_one_scrolled_column_as_before() => Run(1, async t =>
    {
        await t.Show(1000, 600);
        await t.Resize(899);
        var page = t.Find<ScrollViewer>("Plan.Scroll");
        var day = t.Find<ScrollViewer>(null, "DayScroll");
        var side = t.Find<NamedSide>(null, "CopilotSide");
        var box = t.Find<TextBox>("Plan.Copilot.Prompt");
        Assert.Equal(392, page.ActualWidth);
        Assert.True(page.ScrollableHeight > 0);
        Assert.Equal(0, day.ScrollableHeight);
        Assert.False(day.Focusable);
        Assert.Equal(150, box.ActualHeight, 1.0);
        Assert.Equal(392, side.ActualWidth);
        var more = t.Find<FrameworkElement>("Plan.WontFit.More");
        Assert.Equal(t.At(more).Y + more.ActualHeight + 24, t.At(side).Y, 1.5);
        Assert.False(UIElementAutomationPeer.CreatePeerForElement(side).IsControlElement());
        var pane = UIElementAutomationPeer.CreatePeerForElement(day);
        Assert.Equal(("", false), (pane.GetName(), pane.IsControlElement()));

        // The wheel over the day still scrolls the page.
        t.Find<FrameworkElement>("Plan.Line.1").RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
        { RoutedEvent = UIElement.MouseWheelEvent }); // raised inside the app: no input is sent
        await t.Settle();
        Assert.True(page.VerticalOffset > 0);

        // So do the scroll keys, from a button in the day. Raised inside the app: no input is sent.
        Keyboard.Focus(t.Find<Button>("Plan.Back")); // the first focus activates the window, which makes the plan again
        await t.Settle();
        var taken = false;
        day.AddHandler(Keyboard.KeyDownEvent, new KeyEventHandler((_, e) => taken = e.Handled), handledEventsToo: true);
        async Task Press(Key key)
        {
            var button = t.Find<Button>("Plan.Line.2.Prep");
            button.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(button)!, 0, key) { RoutedEvent = Keyboard.KeyDownEvent });
            await t.Settle();
            Assert.False(taken, $"the day took {key}");
        }
        foreach (var (key, down) in new[] { (Key.PageDown, true), (Key.PageUp, false) })
        {
            if (down) page.ScrollToTop();
            else page.ScrollToEnd();
            await t.Settle();
            var from = page.VerticalOffset;
            await Press(key);
            Assert.True(down ? page.VerticalOffset > from : page.VerticalOffset < from, $"{key} didn't scroll the page");
        }
        // Arrows scroll the page or move focus, Home and End go sideways: only that the day leaves them to the page.
        foreach (var key in new[] { Key.Down, Key.Up, Key.Left, Key.Right, Key.Home, Key.End }) await Press(key);
    });

    [Fact]
    public void A_window_that_grows_under_the_focused_day_leaves_focus_on_Back() => Run(1, async t =>
    {
        await t.Show(1000, 500);
        var day = t.Find<ScrollViewer>(null, "DayScroll");
        Assert.Same(day, Keyboard.Focus(day));

        t.Window.Height = 1400;
        await t.Settle();

        Assert.False(day.Focusable);
        Assert.Same(t.Window.PlanView.MainAction, Keyboard.FocusedElement);
        Assert.True(t.Window.PlanView.IsKeyboardFocusWithin);
    });

    private sealed class Morning : TimeProvider
    {
        public static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class Stage
    {
        private static readonly IReadOnlyList<CalendarMeeting> Meetings =
        [
            new("m-1", "Fictional design review", Morning.Now.AddHours(2), Morning.Now.AddHours(3), HasAttendees: true),
            new("m-2", "Fictional customer visit", Morning.Now.AddHours(5), Morning.Now.AddHours(6), HasAttendees: true),
            new("m-3", "Fictional one to one", Morning.Now.AddHours(7.5), Morning.Now.AddHours(8), HasAttendees: true),
        ];

        public PlanViewModel Vm { get; private set; } = null!;
        public MainWindow Window { get; private set; } = null!;

        public async Task Show(int width, int height)
        {
            var service = new TaskService(TaskStore.InMemory(), new CoreOptions(), new Morning());
            for (var i = 1; i <= 16; i++)
            {
                var mail = new SourceMessage($"mail-{i}", SourceKind.Email, "Sam Rivers", "sam.rivers@example.test", ["me@example.test"], [],
                    "Budget numbers", "Could you do this?", Morning.Now.AddHours(-1), null);
                service.Keep(service.Ingest(mail, new ExtractedAsk(mail.SourceId, true,
                    $"Prepare the fictional quarterly budget summary number {i}", "Sam Rivers", null, Effort.Large, 0.9)).Task!.Id);
            }
            var core = new CoreGateway(service);
            Vm = new PlanViewModel(core, _ => Task.FromResult(Meetings), () => new TimeOnly(17, 0), new Morning(), copyToClipboard: _ => true);
            Window = new MainWindow(new NowViewModel(core, new Morning()), new TriageViewModel(core), new EndOfDayViewModel(core),
                new AllTasksViewModel(core), new WeekViewModel(core, new Morning(), TimeSpan.Zero), "Ctrl+Alt+Space", ViewLoadTests.Status())
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000,
                ShowActivated = false, ShowInTaskbar = false, AllowClose = true,
            };
            Window.SetPlan(Vm);
            Window.Show();
            (Window.Width, Window.Height) = (width, height);
            await Window.SwitchTo(Screen.Plan);
            var limit = DateTime.UtcNow.AddSeconds(30);
            while (!Vm.HasPlan)
            {
                Assert.True(DateTime.UtcNow < limit, "Still waiting for the plan: it hangs.");
                await Task.Delay(5);
            }
            await Settle();
        }

        public async Task Resize(double width)
        {
            Window.Width = width;
            await Settle();
        }

        public async Task Settle()
        {
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(40);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            }
        }

        private IEnumerable<FrameworkElement> Shown() => Inside<FrameworkElement>(Window).Where(e => e.IsVisible);

        public T Find<T>(string? id, string? name = null) where T : FrameworkElement => Shown()
            .Where(e => id is null ? e.Name == name : AutomationProperties.GetAutomationId(e) == id).OfType<T>().First();

        public T Find<T>(string id) where T : FrameworkElement => Find<T>(id, null);

        public IEnumerable<Button> Preps() => Shown().OfType<Button>().Where(b => AutomationProperties.GetAutomationId(b).EndsWith(".Prep"));

        public Point At(FrameworkElement element) => element.TransformToAncestor(Window).Transform(default);

        public IInputElement First(string from)
        {
            Keyboard.Focus(Find<Button>(from));
            ((UIElement)Keyboard.FocusedElement).MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            return Keyboard.FocusedElement;
        }

        public List<string> Tabs(string from, string stop)
        {
            Keyboard.Focus(Find<Button>(from));
            var seen = new List<string>();
            while (seen.Count < 12 && seen.LastOrDefault() != stop)
            {
                ((UIElement)Keyboard.FocusedElement).MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                seen.Add(AutomationProperties.GetAutomationId((UIElement)Keyboard.FocusedElement));
            }
            return seen;
        }

        /// <summary>Nothing cuts it off: a point just inside its top and bottom edge reaches it.</summary>
        public void AssertInView(params FrameworkElement[] elements)
        {
            foreach (var element in elements)
                foreach (var y in new[] { 2, element.ActualHeight - 2 })
                {
                    var at = element.TransformToAncestor(Window).Transform(new Point(Math.Min(element.ActualWidth / 2, 12), y));
                    var hit = Window.InputHitTest(at) as DependencyObject;
                    while (hit is not null && hit != element) hit = VisualTreeHelper.GetParent(hit);
                    Assert.True(hit == element, $"{AutomationProperties.GetAutomationId(element)} is cut off at y {at.Y:0} of {Window.ActualHeight:0}");
                }
        }
    }

    private static IEnumerable<T> Inside<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) yield return found;
            foreach (var inner in Inside<T>(child)) yield return inner;
        }
    }

    private static void Run(double textScale, Func<Stage, Task> test) => WpfHost.Run(() =>
    {
        using var size = new TextSize(WpfHost.AppResources(), textScale);
        var frame = new DispatcherFrame();
        Exception? failed = null;
        Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
        {
            var stage = new Stage();
            try { await test(stage); }
            catch (Exception e) { failed = e; }
            finally
            {
                stage.Window?.Close();
                frame.Continue = false;
            }
        });
        Dispatcher.PushFrame(frame);
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        return 0;
    });
}
