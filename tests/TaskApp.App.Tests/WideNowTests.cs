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

/// <summary>Wide Now (docs/ui/WIDE-MODE.md, 2026-12-15): one raised workspace canvas, centered 680 px column, hero task
/// above borderless compact "Up next", and the header's Refresh. The real main window, off screen.</summary>
public class WideNowTests
{
    [Fact]
    public void Wide_stacks_hero_task_above_compact_Up_next_in_a_single_centered_680_px_canvas() => Run(async t =>
    {
        t.Add(8);
        await t.Show(1320, 800);
        Assert.True(t.Window.Layout.IsWide);
        var sheet = (Border)t.Window.FindName("Sheet");
        Assert.Equal(Visibility.Visible, sheet.Visibility);
        Assert.Equal(1320 - WideLayout.Sidebar, sheet.ActualWidth, 1);

        var column = t.Find<FrameworkElement>(null, "ContentColumn");
        Assert.Equal(WideLayout.NowCanvas, column.ActualWidth, 0.5);

        // Clean top bar: Triage button in header before Refresh and Menu; Quick wins and footer hint gone.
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

        // Hero title uses larger hero scale; card drops its outer shadow; Up next sits directly underneath.
        var summary = t.Find<TextBlock>("Now.Summary");
        Assert.True(summary.FontSize >= 24);
        Assert.False(t.Window.NowView.FindName("CardShadow") is UIElement { IsVisible: true });

        var list = t.Find<ListBox>("Now.UpNext");
        var rows = Rows(list);
        Assert.Equal(t.Vm.UpNext.Select(r => r.Summary), rows.Select(r => ((NextRow)r.DataContext).Summary));
        Assert.Equal(NowViewModel.UpNextMax, rows.Count);
        Assert.Equal(t.Vm.Next, t.Vm.UpNext.Take(2));
        Assert.DoesNotContain(t.Visible<FrameworkElement>(), e => AutomationProperties.GetAutomationId(e) == "Now.AllTasks"); // "Then" is gone
        Assert.DoesNotContain(t.Visible<FrameworkElement>(), e => AutomationProperties.GetAutomationId(e) == "Now.UpNext.AllTasks"); // sidebar already has All tasks
        foreach (var row in rows)
        {
            Assert.True(row.ActualHeight >= 36 && row.ActualHeight <= 44, $"Expected compact single-line row, got {row.ActualHeight:0.0} px");
        }

        var card = t.Find<FrameworkElement>(null, "Card");
        var upNext = t.Find<FrameworkElement>(null, "UpNextSection");
        Assert.True(t.At(upNext).Y >= t.At(card).Y + card.ActualHeight - 0.5);
        Assert.Equal(t.At(card).X, t.At(upNext).X, 0.5);
        var peer = UIElementAutomationPeer.CreatePeerForElement(list);
        Assert.Equal(("Up next", AutomationControlType.List), (peer.GetName(), peer.GetAutomationControlType()));
        Assert.Equal(NowViewModel.UpNextMax, peer.GetChildren().Count);
        Assert.Equal(t.Vm.UpNext[0].Spoken, UIElementAutomationPeer.CreatePeerForElement(rows[0]).GetName());

        t.Reading.Pause(PauseLength.OneHour); // a status line pushes the hero and Up next down together
        await t.Settle();
        Assert.True(t.Window.NowView.StatusLines.ActualHeight > 0);
        Assert.True(t.At(upNext).Y >= t.At(card).Y + card.ActualHeight - 0.5);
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

        // Hidden while focus timer runs, along with Up next.
        await t.Vm.StartFocusCommand.ExecuteAsync(null);
        await t.Settle();
        Assert.DoesNotContain(t.Visible<FrameworkElement>(), e => AutomationProperties.GetAutomationId(e) == "Now.ContextPreview");
        Assert.False(t.Window.NowView.FindName("UpNextSection") is UIElement { IsVisible: true });
    });

    [Fact]
    public void Now_Details_and_Ask_Copilot_open_task_detail_and_Back_returns_to_Now() => Run(async t =>
    {
        t.Add(2);
        await t.Show(1280, 800);
        var top = t.Vm.TopId!.Value;

        t.Find<Button>("Now.Details").Command!.Execute(null);
        await t.Until(() => t.Window.Screen == Screen.Detail);
        Assert.Equal(top, t.Detail.OpenId);
        Assert.False(t.Detail.Ask?.IsOpen == true);

        await t.Detail.CloseCommand.ExecuteAsync(null);
        await t.Until(() => t.Window.Screen == Screen.Now);

        t.Find<Button>("Now.AskCopilot").Command!.Execute(null);
        await t.Until(() => t.Window.Screen == Screen.Detail);
        Assert.Equal(top, t.Detail.OpenId);
        Assert.True(t.Detail.Ask?.IsOpen);
    });

    [Fact]
    public void With_nothing_after_the_card_the_list_says_so() => Run(async t =>
    {
        t.Add(1);
        await t.Show(1280, 800);
        Assert.Equal(NowViewModel.UpNextEmptyText, t.Find<TextBlock>("Now.UpNext.Empty").Text);
        Assert.Empty(Rows(t.Find<ListBox>("Now.UpNext")));
    });

    /// <summary>Below the breakpoint, every part of Now where it stood after the Focus alignment (2026-12-15: Segoe UI
    /// Variable Text and 32×32 header icon buttons). The header is left out: Refresh joins it in both layouts.</summary>
    [Fact(Skip = NarrowGone.Reason)]
    public void Narrow_Now_is_as_before() => Run(async t =>
    {
        t.Add(4);
        await t.Show(440, 700);
        Assert.False(t.Window.Layout.IsWide);
        var parts = t.Visible<FrameworkElement>()
            .Where(e => AutomationProperties.GetAutomationId(e) is { Length: > 0 } id && id.StartsWith("Now.") || e.Name is "QuickWinsToggle" or "CaptureHint")
            .Select(e => $"{AutomationProperties.GetAutomationId(e)}{e.Name} {t.At(e).X:0},{t.At(e).Y:0} {e.ActualWidth:0}x{e.ActualHeight:0}");
        var then = t.Visible<TextBlock>().Where(x => x.Text.StartsWith("Owed ")).Select(x => $"{x.Text} {t.At(x).X:0},{t.At(x).Y:0} {x.ActualWidth:0}");
        var actual = string.Join("; ", [.. parts, .. then]);
        const string expected = "QuickWinsToggle 24,660 133x20; CaptureHint 169,662 247x16; Now.SummarySummary 45,143 350x30; "
            + "Now.StartStartButton 45,221 120x36; Now.Done 171,221 55x36; Now.More 233,221 73x36; Now.AllTasksAllTasksButton 358,298 65x26; "
            + "Owed 1 45,143 350; Owed 2 26,338 277; Owed 3 26,374 277";
        Assert.True(actual == expected, $"Narrow Now changed:\n{actual}");
    });

    [Fact]
    public void A_row_opens_its_task_and_Back_returns_to_Now_with_the_same_card() => Run(async t =>
    {
        t.Add(4);
        await t.Show(1280, 800);
        var top = t.Vm.TopId;
        var list = t.Find<ListBox>("Now.UpNext");
        var second = (NextRow)Rows(list)[1].DataContext;

        Rows(list)[1].RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        await t.Until(() => t.Window.Screen == Screen.Detail);
        Assert.Equal(second.Id, t.Detail.OpenId);
        Assert.Equal(top, t.Vm.TopId);

        await t.Detail.CloseCommand.ExecuteAsync(null);
        await t.Until(() => t.Window.Screen == Screen.Now);
        Assert.Equal(top, t.Vm.TopId);

        // Enter on a focused row does the same, and Start (the default button) does nothing.
        var row = Rows(t.Find<ListBox>("Now.UpNext"))[0];
        Assert.True(row.Focus());
        await t.Key(Key.Enter);
        await t.Until(() => t.Window.Screen == Screen.Detail);
        Assert.Equal(((NextRow)row.DataContext).Id, t.Detail.OpenId);
        Assert.False(t.Vm.IsRunning);
    });

    [Theory]
    [InlineData(Key.D)]
    [InlineData(Key.F)]
    [InlineData(Key.N)]
    [InlineData(Key.S)]
    [InlineData(Key.M)]
    public void A_focused_row_keeps_the_cards_keys_from_acting(Key key) => Run(async t =>
    {
        t.Add(4);
        await t.Show(1280, 800);
        var top = t.Vm.TopId;
        var row = Rows(t.Find<ListBox>("Now.UpNext"))[0];
        Assert.True(row.Focus());

        await t.Key(key);

        Assert.Equal(top, t.Vm.TopId);
        Assert.False(t.Vm.IsRunning);
        Assert.False(t.Vm.HasUndo);
        Assert.Same(row, Keyboard.FocusedElement);
        Assert.Equal(TaskState.Active, t.Store.Get(top!.Value)!.State);
    });

    [Fact]
    public void Up_and_Down_move_inside_the_list_and_Tab_leaves_it_in_one_step() => Run(async t =>
    {
        t.Add(5);
        await t.Show(1280, 800);
        var rows = Rows(t.Find<ListBox>("Now.UpNext"));
        Keyboard.Focus(t.Find<Button>("Now.Start"));
        var seen = new List<object>();
        for (var i = 0; i < 5; i++)
        {
            ((UIElement)Keyboard.FocusedElement).MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            seen.Add(Keyboard.FocusedElement);
        }
        Assert.Single(seen, e => rows.Contains(e)); // one stop
        Assert.Same(rows[0], seen.First(e => rows.Contains(e)));

        Assert.True(rows[0].Focus());
        await t.Key(Key.Down);
        Assert.Same(rows[1], Keyboard.FocusedElement);
        await t.Key(Key.Up);
        Assert.Same(rows[0], Keyboard.FocusedElement);
    });

    [Fact]
    public void A_background_refresh_updates_the_list_and_moves_neither_focus_nor_the_cards_buttons() => Run(async t =>
    {
        t.Add(3);
        await t.Show(1280, 800);
        var start = t.Find<Button>("Now.Start");
        Assert.Same(start, Keyboard.Focus(start));
        var at = Buttons(t);

        t.Add(1, "Arrived later");
        await t.Vm.RefreshAsync();
        await t.Settle();

        Assert.Contains("Arrived later 1", Rows(t.Find<ListBox>("Now.UpNext")).Select(r => ((NextRow)r.DataContext).Summary));
        Assert.Same(start, Keyboard.FocusedElement);
        Assert.Equal(at, Buttons(t));
    });

    [Fact(Skip = NarrowGone.Reason)]
    public void Crossing_the_breakpoint_keeps_focus_on_the_card_and_a_row_hands_it_to_the_card() => Run(async t =>
    {
        t.Add(4);
        await t.Show(1280, 800);
        var start = t.Find<Button>("Now.Start");
        Keyboard.Focus(start);
        foreach (var width in new[] { 440, 1280, 440 })
        {
            await t.Resize(width);
            Assert.Same(start, Keyboard.FocusedElement);
        }

        await t.Resize(1280);
        Assert.True(Rows(t.Find<ListBox>("Now.UpNext"))[0].Focus());
        await t.Resize(440);
        Assert.Same(start, Keyboard.FocusedElement);
        Assert.False(t.Window.NowView.FindName("UpNextSection") is UIElement { IsVisible: true });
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

    private static List<ListBoxItem> Rows(ListBox list) =>
        [.. Enumerable.Range(0, list.Items.Count).Select(i => (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(i))];

    private static List<string> Buttons(Stage t) =>
        [.. new[] { "Now.Start", "Now.Done", "Now.More" }.Select(id => t.Find<FrameworkElement>(id)).Select(e => $"{t.At(e).X:0},{t.At(e).Y:0}")];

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
            Vm.AskCopilotRequested += id => _ = Window.ShowDetail(id, openAsk: true);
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
