using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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

/// <summary>Today (unified Plan my day + End of day) in narrow and wide modes. The real main window, off screen.</summary>
public class WidePlanTests
{
    [Theory]
    [InlineData(900, 600, 1)]
    [InlineData(1280, 672, 1)]
    [InlineData(1360, 672, 1.5)]
    public void Today_shows_schedule_and_wrap_up_side_by_side_in_wide_mode_and_prompt_preview_collapsed_by_default(int width, int height, double textScale) => Run(textScale, async t =>
    {
        await t.Show(width, height);
        Assert.True(t.Window.Layout.IsWide);

        var day = t.Find<FrameworkElement>(null, "DaySide");
        var wrapUp = t.Find<FrameworkElement>(null, "WrapUpSide");
        Assert.Equal(t.At(day).Y, t.At(wrapUp).Y, 1.5);
        Assert.Equal(24, t.At(wrapUp).X - t.At(day).X - day.ActualWidth, 2.0);
        Assert.Equal(Visibility.Collapsed, t.Window.PlanView.BackButton.Visibility);

        Assert.Equal("Today", t.Find<TextBlock>("Plan.Title").Text);
        Assert.Equal("1 done", t.Find<TextBlock>("Plan.Stats.Done").Text);
        Assert.Contains("open", t.Find<TextBlock>("Plan.Stats.Open").Text);
        Assert.Equal("ends 17:00", t.Find<TextBlock>("Plan.Stats.Ends").Text);

        // Copilot prompt preview defaults to collapsed; toggling reveals the read-only prompt TextBox.
        Assert.Null(t.FindOrNull<TextBox>("Plan.Copilot.Prompt"));
        var toggle = t.Find<ToggleButton>("Plan.Copilot.PreviewToggle");
        Assert.False(toggle.IsChecked);
        toggle.IsChecked = true;
        await t.Settle();

        var box = t.Find<TextBox>("Plan.Copilot.Prompt");
        Assert.Equal(t.Vm.CopilotPrompt, box.Text);

        await t.Vm.CopyPlanCommand.ExecuteAsync();
        await t.Settle();
        Assert.Equal(PlanViewModel.CopilotCopiedText, t.Find<TextBlock>("Plan.Copilot.Notice").Text);

        foreach (var (name, said) in new[] { ("DaySide", "Remaining today"), ("WrapUpSide", "Done today and wrap up") })
        {
            var peer = UIElementAutomationPeer.CreatePeerForElement(t.Find<NamedSide>(null, name));
            Assert.Equal((said, true, AutomationControlType.Group), (peer.GetName(), peer.IsControlElement(), peer.GetAutomationControlType()));
        }
    });

    [Fact]
    public void Today_shows_done_tasks_carry_over_and_undo_and_routes_EndOfDay_to_wrap_up_first() => Run(1, async t =>
    {
        await t.Show(1000, 700);

        var doneButton = t.Find<Button>("EndOfDay.Done.1");
        var opened = new List<Guid>();
        t.Vm.DetailRequested += id => opened.Add(id);
        doneButton.Command.Execute(doneButton.CommandParameter);
        Assert.Equal([t.DoneTaskId], opened);

        // Carry over moves open tasks and reveals Undo; Undo restores them.
        var carry = t.Find<Button>("EndOfDay.Carry");
        await ((AsyncCommand)carry.Command).ExecuteAsync();
        await t.Settle();
        Assert.Null(t.FindOrNull<Button>("EndOfDay.Carry"));
        var undo = t.Find<Button>("EndOfDay.Undo");
        await ((AsyncCommand)undo.Command).ExecuteAsync();
        await t.Settle();
        Assert.NotNull(t.FindOrNull<Button>("EndOfDay.Carry"));
        Assert.Null(t.FindOrNull<Button>("EndOfDay.Undo"));

        // Opening via Screen.EndOfDay routes to Today with Wrap up first.
        await t.Window.SwitchTo(Screen.EndOfDay);
        await t.WaitForPlan();
        Assert.Equal(Screen.Plan, t.Window.Screen);
        Assert.True(t.Vm.WrapUpFirst);
    });

    [Theory(Skip = NarrowGone.Reason)]
    [InlineData("Plan.Line.2.Prep.Copy")]
    [InlineData("Plan.Copilot.Prompt")]
    [InlineData("Plan.Copilot.Copy")]
    public void Crossing_the_breakpoint_keeps_the_elements_focus_and_the_open_prep_and_announces_nothing(string focus) => Run(1, async t =>
    {
        await t.Show(440, 600);
        Keyboard.Focus(t.Find<Button>("Plan.Back"));
        await t.Settle();
        t.Find<Button>("Plan.Line.2.Prep").Command.Execute(null);
        t.Vm.IsPromptPreviewOpen = true;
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

    [Fact(Skip = NarrowGone.Reason)]
    public void Below_the_breakpoint_the_page_is_one_scrolled_column_as_before() => Run(1, async t =>
    {
        await t.Show(1000, 600);
        await t.Resize(899);
        var page = t.Find<ScrollViewer>("Plan.Scroll");
        var day = t.Find<NamedSide>(null, "DaySide");
        var wrapUp = t.Find<NamedSide>(null, "WrapUpSide");
        Assert.Equal(392, page.ActualWidth);
        Assert.True(page.ScrollableHeight > 0);
        Assert.True(t.At(wrapUp).Y > t.At(day).Y);
        Assert.False(UIElementAutomationPeer.CreatePeerForElement(day).IsControlElement());
        Assert.False(UIElementAutomationPeer.CreatePeerForElement(wrapUp).IsControlElement());

        t.Find<FrameworkElement>("Plan.Line.1").RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
        { RoutedEvent = UIElement.MouseWheelEvent });
        await t.Settle();
        Assert.True(page.VerticalOffset > 0);
    });

    [Fact]
    public void Focus_stays_in_Today_after_Carry_over_so_U_undoes_and_Esc_in_PromptBox_returns_to_toggle() => Run(1, async t =>
    {
        await t.Show(1000, 640);
        // Focus PromptBox, press Esc -> collapses PromptBox and returns focus to Preview prompt toggle.
        t.Vm.IsPromptPreviewOpen = true;
        await t.Settle();
        var promptBox = t.Find<TextBox>("Plan.Copilot.Prompt");
        Assert.Same(promptBox, Keyboard.Focus(promptBox));
        await t.Settle();
        promptBox.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(promptBox)!, 0, Key.Escape)
        { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        await t.Settle();
        Assert.False(t.Vm.IsPromptPreviewOpen);
        Assert.Same(t.Find<ToggleButton>("Plan.Copilot.PreviewToggle"), Keyboard.FocusedElement);

        // Focus CarryButton, run Carry over -> CarryButton hides, focus stays inside PlanView, and pressing U triggers Undo.
        var carry = t.Find<Button>("EndOfDay.Carry");
        Assert.Same(carry, Keyboard.Focus(carry));
        await ((AsyncCommand)carry.Command).ExecuteAsync();
        await t.Settle();
        Assert.Null(t.FindOrNull<Button>("EndOfDay.Carry"));
        Assert.True(t.Window.PlanView.IsKeyboardFocusWithin, "Focus dropped out of PlanView after Carry over");

        var focused = (UIElement)Keyboard.FocusedElement;
        focused.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(focused)!, 0, Key.U)
        { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        await t.Settle();
        Assert.NotNull(t.FindOrNull<Button>("EndOfDay.Carry"));
        Assert.Null(t.FindOrNull<Button>("EndOfDay.Undo"));
        Assert.True(t.Window.PlanView.IsKeyboardFocusWithin, "Focus dropped out of PlanView after Undo");
    });

    [Fact]
    public void Meeting_rows_render_shaded_calendar_block_while_task_rows_stay_transparent() => Run(1, async t =>
    {
        await t.Show(1000, 700);

        var meeting = t.Vm.Lines.First(line => line.IsMeeting);
        var task = t.Vm.Lines.First(line => !line.IsMeeting);

        var meetingRow = t.Find<Grid>(meeting.AutomationId);
        var taskRow = t.Find<Grid>(task.AutomationId);

        var controlFill = WpfHost.AppResources()["Brush.ControlFill"] ?? Application.Current.FindResource("Brush.ControlFill");
        var calendarIcon = Application.Current.FindResource("Icon.Calendar");

        var meetingSurface = Inside<Border>(meetingRow).Single(b => b.Name == "RowSurface");
        var meetingBar = Inside<Border>(meetingRow).Single(b => b.Name == "MeetingAccentBar");
        var meetingIcon = Inside<Icon>(meetingRow).Single(i => i.Name == "MeetingIcon");
        Assert.Equal(controlFill, meetingSurface.Background);
        Assert.Equal(new Thickness(10, 7, 10, 7), meetingSurface.Padding);
        Assert.Equal(Visibility.Visible, meetingBar.Visibility);
        Assert.Equal(Visibility.Visible, meetingIcon.Visibility);
        Assert.Same(calendarIcon, meetingIcon.Data);

        var taskSurface = Inside<Border>(taskRow).Single(b => b.Name == "RowSurface");
        var taskBar = Inside<Border>(taskRow).Single(b => b.Name == "MeetingAccentBar");
        var taskIcon = Inside<Icon>(taskRow).Single(i => i.Name == "MeetingIcon");
        Assert.Equal(Brushes.Transparent, taskSurface.Background);
        Assert.Equal(new Thickness(10, 5, 10, 5), taskSurface.Padding);
        Assert.Equal(Visibility.Collapsed, taskBar.Visibility);
        Assert.Equal(Visibility.Collapsed, taskIcon.Visibility);

        // Shared Time column stays aligned across meeting and task rows.
        Assert.Equal(t.At(t.Find<TextBlock>(meeting.TimeId)).X, t.At(t.Find<TextBlock>(task.TimeId)).X, 0.5);
    });

    [Fact]
    public void Task_rows_in_schedule_and_wont_fit_open_detail_and_reorder_buttons_move_tasks() => Run(1, async t =>
    {
        await t.Show(1000, 700);

        var taskLines = t.Vm.Lines.Where(l => !l.IsMeeting).ToList();
        Assert.True(taskLines.Count >= 2);
        var firstTask = taskLines[0];
        var secondTask = taskLines[1];
        var meeting = t.Vm.Lines.First(l => l.IsMeeting);
        var wontFit = t.Vm.WontFit[0];

        // Meeting rows have no task open or reorder buttons.
        Assert.Null(t.FindOrNull<Button>(meeting.OpenId));
        Assert.Null(t.FindOrNull<Button>(meeting.MoveUpId));
        Assert.Null(t.FindOrNull<Button>(meeting.MoveDownId));

        // Task rows in Remaining today and Won't fit today open TaskDetailView via OpenTaskCommand.
        var opened = new List<Guid>();
        t.Vm.DetailRequested += id => opened.Add(id);
        var firstOpen = t.Find<Button>(firstTask.OpenId);
        Assert.Same(t.Vm.OpenTaskCommand, firstOpen.Command);
        firstOpen.Command.Execute(firstOpen.CommandParameter);
        var wontFitOpen = t.Find<Button>(wontFit.OpenId);
        wontFitOpen.Command.Execute(wontFitOpen.CommandParameter);
        Assert.Equal([firstTask.TaskId!.Value, wontFit.TaskId!.Value], opened);

        // Top task disables MoveUp and enables MoveDown; MoveDown swaps it with the second task.
        var firstUp = t.Find<Button>(firstTask.MoveUpId);
        var firstDown = t.Find<Button>(firstTask.MoveDownId);
        Assert.False(firstUp.IsEnabled);
        Assert.True(firstDown.IsEnabled);

        firstDown.Command.Execute(firstDown.CommandParameter);
        await t.Settle();

        var afterDown = t.Vm.Lines.Where(l => !l.IsMeeting).ToList();
        Assert.Equal(secondTask.TaskId, afterDown[0].TaskId);
        Assert.Equal(firstTask.TaskId, afterDown[1].TaskId);

        // MoveUp on the moved task restores the original order.
        var movedUp = t.Find<Button>(afterDown[1].MoveUpId);
        Assert.True(movedUp.IsEnabled);
        movedUp.Command.Execute(movedUp.CommandParameter);
        await t.Settle();

        var afterUp = t.Vm.Lines.Where(l => !l.IsMeeting).ToList();
        Assert.Equal(firstTask.TaskId, afterUp[0].TaskId);
        Assert.Equal(secondTask.TaskId, afterUp[1].TaskId);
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
        public Guid DoneTaskId { get; private set; }

        public async Task Show(int width, int height)
        {
            var service = new TaskService(TaskStore.InMemory(), new CoreOptions(), new Morning());
            var doneMail = new SourceMessage("mail-done", SourceKind.Email, "Sam Rivers", "sam.rivers@example.test", ["me@example.test"], [],
                "Morning check-in", "Please send the notes.", Morning.Now.AddHours(-2), null);
            DoneTaskId = service.Ingest(doneMail, new ExtractedAsk(doneMail.SourceId, true,
                "Send morning check-in notes", "Sam Rivers", null, Effort.Quick, 0.9)).Task!.Id;
            service.Keep(DoneTaskId);
            service.Done(DoneTaskId);

            for (var i = 1; i <= 16; i++)
            {
                var mail = new SourceMessage($"mail-{i}", SourceKind.Email, "Sam Rivers", "sam.rivers@example.test", ["me@example.test"], [],
                    "Budget numbers", "Could you do this?", Morning.Now.AddHours(-1), null);
                service.Keep(service.Ingest(mail, new ExtractedAsk(mail.SourceId, true,
                    $"Prepare the fictional quarterly budget summary number {i}", "Sam Rivers", null, Effort.Large, 0.9)).Task!.Id);
            }
            var core = new CoreGateway(service);
            Vm = new PlanViewModel(core, _ => Task.FromResult(Meetings), () => new TimeOnly(17, 0), new Morning(), copyToClipboard: _ => true);
            Window = new MainWindow(new NowViewModel(core, new Morning()), new TriageViewModel(core), new EndOfDayViewModel(core, new Morning()),
                new AllTasksViewModel(core), new WeekViewModel(core, new Morning(), TimeSpan.Zero), "Ctrl+Alt+Space", ViewLoadTests.Status())
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000,
                ShowActivated = false, ShowInTaskbar = false, AllowClose = true,
            };
            Window.SetPlan(Vm);
            Window.Show();
            (Window.Width, Window.Height) = (width, height);
            await Window.SwitchTo(Screen.Plan);
            await WaitForPlan();
        }

        public async Task WaitForPlan()
        {
            var limit = DateTime.UtcNow.AddSeconds(30);
            while (!Vm.HasPlan)
            {
                Assert.True(DateTime.UtcNow < limit, "Still waiting for Today: it hangs.");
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

        public T? FindOrNull<T>(string? id, string? name = null) where T : FrameworkElement => Shown()
            .Where(e => id is null ? e.Name == name : AutomationProperties.GetAutomationId(e) == id).OfType<T>().FirstOrDefault();

        public T Find<T>(string? id, string? name = null) where T : FrameworkElement =>
            FindOrNull<T>(id, name) ?? throw new InvalidOperationException($"Not found: {id ?? name}");

        public T Find<T>(string id) where T : FrameworkElement => Find<T>(id, null);

        public Point At(FrameworkElement element) => element.TransformToAncestor(Window).Transform(default);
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
