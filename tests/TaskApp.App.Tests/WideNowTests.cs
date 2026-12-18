using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.App.Now;
using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Ui;
using TaskApp.Ui.Now;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Sync;
using TaskApp.Ui.Week;

namespace TaskApp.App.Tests;

/// <summary>Wide Now (docs/ui/WIDE-MODE.md): one raised workspace canvas, centered column, the hero task with its actions
/// (Tomorrow and Not for me included) at the left, and the header's Refresh. Today beside it: WidePlanTests. The real main window, off screen.</summary>
public class WideNowTests
{
    [Fact]
    public void Wide_puts_the_hero_task_at_the_left_in_one_centered_canvas_and_the_actions_are_on_the_card() => Run(async t =>
    {
        t.Add(8);
        await t.Show(1440, 800);
        Assert.True(t.Window.Layout.IsWide);
        var sheet = (Border)t.Window.FindName("Sheet");
        Assert.Equal(Visibility.Visible, sheet.Visibility);
        // GitHub Actions' 1024px virtual display clamps the 1440px window width, so compare against ActualWidth.
        Assert.Equal(t.Window.ActualWidth - WideLayout.Sidebar, sheet.ActualWidth, 1);

        var column = t.Find<FrameworkElement>(null, "ContentColumn");
        // The column's side margins come out of the canvas once the window is too narrow for the full width.
        var room = sheet.ActualWidth - column.Margin.Left - column.Margin.Right;
        Assert.Equal(Math.Min(WideLayout.NowCanvas, room), column.ActualWidth, 0.5);

        // Clean top bar: no redundant "Now" heading; quiet Triage button in header before Refresh and Menu when triage is empty.
        Assert.Null(t.Window.NowView.FindName("NowHeading"));
        Assert.False(t.Window.NowView.FindName("TriageBanner") is UIElement { IsVisible: true });
        var triage = t.Find<Button>("Header.Triage");
        var refresh = t.Find<Button>("Header.Refresh");
        var menu = t.Find<Button>("Header.Menu");
        Assert.Equal("Triage", triage.Content);
        Assert.True(t.At(triage).X < t.At(refresh).X);
        Assert.True(Math.Abs(t.At(triage).Y - t.At(refresh).Y) < 12);
        Assert.DoesNotContain(t.Visible<FrameworkElement>(), e => e.Name is "CaptureHint" or "QuickWinsToggle");

        // Hero card offers Details and Ask Copilot about this directly.
        Assert.NotNull(t.Find<Button>("Now.Details"));
        Assert.NotNull(t.Find<Button>("Now.AskCopilot"));

        // Hero title uses larger hero scale; card drops its outer shadow; "Up next" and "Then" are gone (Today stands there).
        var summary = t.Find<TextBlock>("Now.Summary");
        Assert.True(summary.FontSize >= 24);
        Assert.False(t.Window.NowView.FindName("CardShadow") is UIElement { IsVisible: true });
        Assert.Null(t.Window.NowView.FindName("UpNextSection"));
        Assert.DoesNotContain(t.Visible<FrameworkElement>(), e => AutomationProperties.GetAutomationId(e) is "Now.AllTasks" or "Now.UpNext");

        // The card sits in the left column; with a plan, Today (WidePlanTests) takes the right one.
        var card = t.Find<FrameworkElement>(null, "Card");
        var left = t.Find<FrameworkElement>(null, "LeftStack");
        Assert.Equal(t.At(left).X, t.At(card).X, 0.5);
    });

    [Fact]
    public void Triage_banner_appears_above_hero_card_when_items_wait_and_hides_header_link() => Run(async t =>
    {
        t.Add(2);
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        foreach (var (name, i) in new[] { ("Sam Patel", 1), ("Jordan Lee", 2), ("Priya Nair", 3), ("Maya Lin", 4) })
        {
            t.Store.Save(new TaskItem
            {
                Id = Guid.NewGuid(), Summary = $"Incoming ask {i}", Requester = name,
                SourceKind = SourceKind.Email, SourceIds = [$"triage-{i}"],
                CreatedAt = at.AddMinutes(i), AskedAt = at.AddMinutes(i), LastTouchedAt = at.AddMinutes(i),
                State = TaskState.New,
            }, TaskEventCause.Mail, at.AddMinutes(i));
        }

        await t.Show(1440, 800);

        // Banner is visible directly above the hero card; redundant header triage link is hidden.
        var banner = t.Find<Border>("Now.TriageBanner");
        var card = t.Find<FrameworkElement>(null, "Card");
        Assert.True(t.At(banner).Y < t.At(card).Y);
        Assert.Equal(t.At(card).X, t.At(banner).X, 0.5);
        Assert.Equal("4 new asks to triage", t.Find<TextBlock>("Now.TriageBannerTitle").Text);
        Assert.Equal("from Sam Patel, Jordan Lee, +2", t.Find<TextBlock>("Now.TriageBannerSenders").Text);

        var review = t.Find<Button>("Now.Triage");
        Assert.Equal("Review →", review.Content);
        Assert.Same(t.Vm.OpenTriageCommand, review.Command);
        Assert.DoesNotContain(t.Visible<Button>(), b => AutomationProperties.GetAutomationId(b) == "Header.Triage");
    });

    [Fact]
    public void Done_split_button_and_Dismiss_are_on_the_card_beside_More_and_act_cleanly() => Run(async t =>
    {
        t.Add(4);
        await t.Show(1280, 800);
        var top = t.Vm.TopId!.Value;
        var ids = new[] { "Now.Start", "Now.Done", "Now.DoneMore", "Now.Dismiss", "Now.More" };
        var buttons = ids.Select(id => t.Find<Button>(id)).ToList();
        Assert.Equal("Done", buttons[1].Content);
        Assert.Null(buttons[2].Content); // compact chevron split trigger
        Assert.Equal("Dismiss", buttons[3].Content);
        Assert.Same(t.Vm.DoneCommand, buttons[1].Command);
        Assert.Same(t.Vm.DismissCommand, buttons[3].Command);
        Assert.Equal("Dismiss (N)", buttons[3].ToolTip);
        Assert.DoesNotContain(t.Visible<Button>(), b => AutomationProperties.GetAutomationId(b) == "Now.NotForMe");
        Assert.DoesNotContain(t.Visible<Button>(), b => AutomationProperties.GetAutomationId(b) == "Now.Tomorrow");
        Assert.DoesNotContain(t.Visible<Button>(), b => AutomationProperties.GetAutomationId(b) == "Now.DoneForNow");

        // Left half of Done split button marks Done in 1 click.
        buttons[1].Command.Execute(null);
        await t.Until(() => t.Vm.TopId != top);
        Assert.Equal(TaskState.Done, t.Store.Get(top)!.State);
        Assert.True(t.Vm.HasUndo);

        // Right half opens menu with Pause & pick up later… and Tomorrow.
        var second = t.Vm.TopId!.Value;
        buttons[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var menuField = typeof(TaskApp.App.Now.NowView).GetField("_doneMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var menu = Assert.IsType<ContextMenu>(menuField.GetValue(t.Window.NowView));
        try
        {
            var items = menu.Items.OfType<MenuItem>().ToList();
            Assert.Equal(["Pause & pick up later…", "Tomorrow"], items.Select(i => (string)i.Header));
            Assert.Equal(["Now.DoneForNow", "Now.Tomorrow"], items.Select(AutomationProperties.GetAutomationId));
            items[1].Command.Execute(null);
        }
        finally
        {
            menu.IsOpen = false;
        }
        await t.Until(() => t.Vm.TopId != second);
        Assert.Equal(TaskState.Snoozed, t.Store.Get(second)!.State);
        Assert.True(t.Store.Get(second)!.SnoozedUntil > DateTimeOffset.UtcNow);
        Assert.Equal(DateOnly.FromDateTime(DateTime.Now).AddDays(1), t.Vm.FirstPickableDay);

        // Single Dismiss button executes DismissCommand (Dropped, NotMine = false).
        var third = t.Vm.TopId!.Value;
        t.Find<Button>("Now.Dismiss").Command.Execute(null);
        await t.Until(() => t.Vm.TopId != third);
        Assert.Equal(TaskState.Dropped, t.Store.Get(third)!.State);
        Assert.False(t.Store.Get(third)!.NotMine);
    });

    [Fact]
    public void Wide_shows_latest_note_or_comment_context_preview_and_hides_it_in_focus() => Run(async t =>
    {
        var at = DateTimeOffset.UtcNow.AddDays(-5);
        var id = Guid.NewGuid();
        t.Store.Save(new TaskItem
        {
            Id = id, Summary = "Draft Q4 budget", Requester = "Sam Rivers", Notes = "First line of note\nSecond line of note",
            SourceKind = SourceKind.ManualCapture, SourceIds = [Guid.NewGuid().ToString("N")],
            CreatedAt = at, AskedAt = at, LastTouchedAt = at, State = TaskState.Active,
        }, TaskEventCause.Owner, at);
        await t.Show(1280, 800);

        var preview = t.Find<TextBlock>("Now.ContextPreview");
        Assert.Equal("First line of note Second line of note", preview.Text);

        // Latest timeline comment takes precedence over the older task note.
        t.Service.AddComment(id, "Waiting on legal sign-off");
        await t.Vm.RefreshAsync();
        await t.Settle();
        Assert.Equal("Waiting on legal sign-off", t.Find<TextBlock>("Now.ContextPreview").Text);

        // Hidden while the focus timer runs.
        await t.Vm.StartFocusCommand.ExecuteAsync(null);
        await t.Settle();
        Assert.DoesNotContain(t.Visible<FrameworkElement>(), e => AutomationProperties.GetAutomationId(e) == "Now.ContextPreview");
    });

    [Fact]
    public void Now_Details_opens_task_detail_Back_returns_and_Ask_Copilot_copies_in_place() => Run(async t =>
    {
        t.Add(2);
        await t.Show(1280, 800);
        var top = t.Vm.TopId!.Value;

        t.Find<Button>("Now.Details").Command!.Execute(null);
        await t.Until(() => t.Window.Screen == Screen.Detail);
        Assert.Equal(top, t.Detail.OpenId);

        await t.Detail.CloseCommand.ExecuteAsync(null);
        await t.Until(() => t.Window.Screen == Screen.Now);

        // Ask Copilot copies a prompt in one click and stays on Now.
        t.Find<Button>("Now.AskCopilot").Command!.Execute(null);
        await t.Until(() => t.Vm.FocusMessage == TaskApp.Ui.Copilot.TaskHelpPrompt.CopiedText);
        Assert.Equal(Screen.Now, t.Window.Screen);
    });

    [Theory]
    [InlineData(440)]
    [InlineData(1280)]
    public void Utility_icons_stay_usable_while_a_task_is_started(int width) => Run(async t =>
    {
        var at = DateTimeOffset.UtcNow.AddDays(-5);
        t.Store.Save(new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Send the Q3 numbers", Requester = "Sam Rivers", SourceKind = SourceKind.Email,
            SourceIds = ["AAA1"], CreatedAt = at, AskedAt = at, LastTouchedAt = at, State = TaskState.Active,
        }, TaskEventCause.Owner, at);
        t.Vm.UseMailOpener(new OpensMail());
        await t.Show(width, 800);

        await t.Vm.StartFocusCommand.ExecuteAsync(null);
        await t.Settle();

        Assert.True(t.Vm.IsRunning);
        foreach (var id in new[] { "Now.OpenInOutlook", "Now.OpenLatest", "Now.AskCopilot", "Now.Details" })
            Assert.True(t.Find<Button>(id).IsEnabled, id); // Find only returns visible elements
    });

    [Theory]
    [InlineData(440)]
    [InlineData(1280)]
    public void Refresh_is_in_the_header_before_the_menu_and_off_while_reading_is_paused(int width) => Run(async t =>
    {
        t.Add(2);
        await t.Show(width, 700);
        var refresh = t.Find<Button>("Header.Refresh");
        var menu = t.Find<Button>("Header.Menu");
        Assert.Equal(t.At(menu).Y, t.At(refresh).Y, 0.5);
        Assert.True(t.At(refresh).X < t.At(menu).X, "Refresh stands before Menu (action -> overflow)");
        Assert.Equal("Check for new mail now", AutomationProperties.GetName(refresh));
        Assert.Equal("Check for new mail now (F5)", refresh.ToolTip);
        Assert.True(refresh.IsEnabled);
        Keyboard.Focus(refresh);
        refresh.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
        Assert.Same(menu, Keyboard.FocusedElement);

        t.Reading.Pause(PauseLength.OneHour);
        await t.Settle();
        Assert.False(refresh.IsEnabled);
        Assert.Equal("Reading is paused", refresh.ToolTip);
        Assert.True(ToolTipService.GetShowOnDisabled(refresh));
        await t.Key(Key.F5);
        Assert.Equal(0, t.Actions.Checks);
        t.Reading.Resume();
        await t.Settle();
        Assert.True(refresh.IsEnabled);
    });

    [Fact]
    public void Activating_Refresh_returns_focus_to_the_card_so_shortcuts_keep_working() => Run(async t =>
    {
        t.Add(2);
        await t.Show(1280, 700);
        var refresh = t.Find<Button>("Header.Refresh");
        var start = t.Find<Button>("Now.Start");
        Assert.Same(refresh, Keyboard.Focus(refresh));

        await t.Key(Key.Enter);
        Assert.Equal(1, t.Actions.Checks);
        Assert.False(refresh.IsEnabled);
        Assert.Same(start, Keyboard.FocusedElement);
        Assert.True(t.Window.NowView.IsKeyboardFocusWithin);

        await t.Key(Key.Q);
        Assert.True(t.Vm.EnergyLow);
        t.Actions.Running.SetResult();
        await t.Settle();
    });

    [Fact]
    public void F5_checks_once_and_leaves_focus_on_the_card() => Run(async t =>
    {
        t.Add(2);
        await t.Show(1280, 700);
        var start = t.Find<Button>("Now.Start");
        Keyboard.Focus(start);

        await t.Key(Key.F5);
        await t.Key(Key.F5); // the first is still running: nothing
        Assert.Equal(1, t.Actions.Checks);
        Assert.False(t.Find<Button>("Header.Refresh").IsEnabled);
        Assert.Same(start, Keyboard.FocusedElement);
        Assert.Contains(t.Visible<TextBlock>(), x => x.Text == StatusViewModel.CheckingText);

        t.Actions.Running.SetResult();
        await t.Settle();
        Assert.True(t.Find<Button>("Header.Refresh").IsEnabled);
        Assert.Contains(t.Visible<TextBlock>(), x => x.Text == StatusViewModel.CheckedNoNewText);
        Assert.False(t.Vm.IsRunning);
    });

    [Fact]
    public void Wide_header_menu_omits_sidebar_items_and_keeps_mail_pause_resume() => Run(async t =>
    {
        t.Add(2);
        await t.Show(1280, 700);

        List<string> OpenMenuIds()
        {
            var menuButton = t.Find<Button>("Header.Menu");
            menuButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var field = typeof(TaskApp.App.Now.NowView).GetField("_menu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var menu = (ContextMenu)field.GetValue(t.Window.NowView)!;
            var ids = menu.Items.OfType<MenuItem>().Select(AutomationProperties.GetAutomationId).ToList();
            menu.IsOpen = false;
            return ids;
        }

        // Wide mode (reading active): only the Pause reading mail choices — none of the 6 sidebar items.
        var wideActive = OpenMenuIds();
        Assert.NotEmpty(wideActive);
        foreach (var omitted in new[] { "HeaderMenu.AddTask", "HeaderMenu.Plan", "HeaderMenu.Copilot", "HeaderMenu.Week", "HeaderMenu.AllTasks", "HeaderMenu.Settings" })
            Assert.DoesNotContain(omitted, wideActive);

        // Wide mode (reading paused): only Resume reading mail.
        t.Reading.Pause(PauseLength.OneHour);
        await t.Settle();
        Assert.Equal(["HeaderMenu.ResumeReading"], OpenMenuIds());
        t.Reading.Resume();
    });

    internal sealed class CountingActions : IStatusActions
    {
        public int Checks;
        public TaskCompletionSource Running { get; } = new();
        public void OpenOutlook() { }
        public Task TryOutlookAgainAsync() => Task.CompletedTask;
        public string? PickModelFile() => null;
        public Task UseModelAsync(string path) => Task.CompletedTask;
        public Task RetrySkippedAsync() => Task.CompletedTask;
        public void ReadNow() { }
        public Task ClearSkippedAsync() => Task.CompletedTask;
        public Task CheckNowAsync()
        {
            Checks++;
            return Running.Task;
        }
    }

    private sealed class OpensMail : IMailOpener
    {
        public Task<MailOpenResult> OpenAsync(string entryId, CancellationToken cancellationToken) => Task.FromResult(MailOpenResult.Opened);
        public Task<MailOpenResult> OpenLatestInThreadAsync(string entryId, CancellationToken cancellationToken) => Task.FromResult(MailOpenResult.Opened);
    }

    private sealed class NoHandle : IDisposable { public void Dispose() { } }

    /// <summary>The app's Copilot host, as far as Now's reply panel needs one: nothing is copied anywhere.</summary>
    private sealed class NoCopilot : TaskApp.Ui.Copilot.ICopilotHost
    {
        public string? ReadClipboardText() => null;
        public bool CopyToClipboard(string copied) => true;
        public bool OpenInBrowser(Uri uri) => true;
        public IReadOnlyList<string> TenantHosts => [];
        public void ConfirmTenantHost(string host) { }
        public DateOnly? LastImportOn => null;
        public void RecordImport(DateOnly day) { }
    }

    private sealed class Model : IModelSetup
    {
        public long SizeBytes => 1;
        public void Dispose() { }
        public Task<string?> FindInstalledAsync(CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string> DownloadAsync(IProgress<ModelDownloadProgress> progress, CancellationToken ct) => Task.FromResult("");
        public Task<string> ImportAsync(string file, IProgress<ModelDownloadProgress> progress, CancellationToken ct) => Task.FromResult("");
    }

    private sealed class Stage
    {
        private readonly TaskService _service;
        private int _added;

        public Stage()
        {
            _service = new TaskService(Store, new CoreOptions(), TimeProvider.System);
            Core = new CoreGateway(_service);
            Vm = new NowViewModel(Core, TimeProvider.System);
            Vm.UseAskCopilot(new NoCopilot());
            Vm.UseReplyPanel(new NoCopilot(), _ => null); // as the app does: the closed panel takes no Tab stops
            Detail = new TaskDetailViewModel(Core, TimeProvider.System);
            Detail.UseCopilot(new NoCopilot());
            Status = new StatusViewModel(Actions, new Model());
            Reading = new ReadingViewModel(TimeProvider.System, _ => { }, _ => { }, (_, _) => new NoHandle());
            Status.UseReading(Reading);
        }

        public TaskStore Store { get; } = TaskStore.InMemory();
        public TaskService Service => _service;
        public CoreGateway Core { get; }
        public NowViewModel Vm { get; }
        public TaskDetailViewModel Detail { get; }
        public CountingActions Actions { get; } = new();
        public StatusViewModel Status { get; }
        public ReadingViewModel Reading { get; }
        public MainWindow Window { get; private set; } = null!;

        /// <summary>Owed tasks with no due date, each asked a day before the last, so the oldest ranks first and the rows'
        /// facts ("asked 3 days ago") don't depend on the date.</summary>
        public void Add(int count, string name = "Owed")
        {
            for (var i = 0; i < count; i++)
            {
                var at = DateTimeOffset.UtcNow.AddDays(-30 + _added++);
                Store.Save(new TaskItem
                {
                    Id = Guid.NewGuid(), Summary = $"{name} {i + 1}", Requester = "Sam Rivers", SourceKind = SourceKind.ManualCapture,
                    SourceIds = [Guid.NewGuid().ToString("N")], CreatedAt = at, AskedAt = at, LastTouchedAt = at, State = TaskState.Active,
                }, TaskEventCause.Owner, at);
            }
        }

        public async Task Show(int width, int height)
        {
            Window = new MainWindow(Vm, new TriageViewModel(Core), new EndOfDayViewModel(Core), new AllTasksViewModel(Core),
                new WeekViewModel(Core, TimeProvider.System, TimeSpan.Zero), "Ctrl+Alt+Space", Status)
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000,
                ShowActivated = false, ShowInTaskbar = false, AllowClose = true,
            };
            Window.SetDetail(Detail);
            Vm.DetailRequested += id => _ = Window.ShowDetail(id);
            Window.Show();
            (Window.Width, Window.Height) = (width, height);
            await Window.SwitchTo(Screen.Now);
            await Vm.RefreshAsync();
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

        public Point At(FrameworkElement element) => element.TransformToAncestor(Window).Transform(default);

        /// <summary>The key as WPF routes it: the preview down the window, then the press itself if nothing took it.</summary>
        public async Task Key(Key key)
        {
            var target = (UIElement)Keyboard.FocusedElement;
            foreach (var routed in new[] { Keyboard.PreviewKeyDownEvent, Keyboard.KeyDownEvent })
            {
                var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target)!, 0, key) { RoutedEvent = routed };
                target.RaiseEvent(e);
                if (e.Handled) break;
            }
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

        public async Task Until(Func<bool> condition)
        {
            var limit = DateTime.UtcNow.AddSeconds(30);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < limit, "Still waiting: it hangs.");
                await Task.Delay(5);
            }
            await Settle();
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

    private static void Run(Func<Stage, Task> test) => WpfHost.Run(() =>
    {
        using var size = new TextSize(WpfHost.AppResources(), 1);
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
