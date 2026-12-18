using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using TaskApp.App.Copilot;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Copilot;
using TaskApp.Ui.Now;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Sync;
using TaskApp.Ui.Week;

namespace TaskApp.App.Tests;

public class CopilotImportViewTests
{
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class StubHost : ICopilotHost
    {
        public string? Clipboard { get; set; }
        public int Reads { get; private set; }
        public string? ReadClipboardText() { Reads++; return Clipboard; }
        public bool CopyToClipboard(string text) => true;
        public bool OpenInBrowser(Uri uri) => true;
        public IReadOnlyList<string> TenantHosts => [];
        public void ConfirmTenantHost(string host) { }
        public DateOnly? LastImportOn { get; set; }
        public void RecordImport(DateOnly day) => LastImportOn = day;
    }

    private static (CoreGateway Gateway, TaskStore Store) CreateGateway(TimeProvider clock)
    {
        var store = TaskStore.InMemory();
        var service = new TaskService(store, new CoreOptions(), clock);
        var gateway = new CoreGateway(service);
        return (gateway, store);
    }

    [Fact]
    public void Ready_state_is_centered_with_aligned_import_card_and_steps_and_prompt_is_collapsed_behind_toggle() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero));
        var (gateway, cleanup) = CreateGateway(clock);
        using var _ = cleanup;
        var host = new StubHost();
        var vm = new CopilotImportViewModel(gateway, host, clock);
        var view = new CopilotView { DataContext = vm };
        void Bind()
        {
            view.Measure(new Size(800, 700));
            view.Arrange(new Rect(0, 0, 800, 700));
            view.UpdateLayout();
            view.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
        }
        Bind();

        Assert.Null(view.FindName("Switcher"));
        var title = All<TextBlock>(view).Single(t => AutomationProperties.GetAutomationId(t) == "Copilot.Ready.Title");
        var subtitle = All<TextBlock>(view).Single(t => AutomationProperties.GetAutomationId(t) == "Copilot.Ready.Subtitle");
        var lastImport = All<TextBlock>(view).Single(t => AutomationProperties.GetAutomationId(t) == "Copilot.LastImport");
        var importCard = All<Border>(view).Single(b => AutomationProperties.GetAutomationId(b) == "Copilot.ImportCard");
        var stepStrip = All<Border>(view).Single(b => AutomationProperties.GetAutomationId(b) == "Copilot.Steps");

        Assert.Equal("Pull asks from Teams & meetings", title.Text);
        Assert.Equal("Copy today's prompt into M365 Copilot, then paste its answer back here.", subtitle.Text);
        Assert.Equal("Not imported yet", lastImport.Text);
        Assert.Equal(540, importCard.Width);
        Assert.Equal(540, stepStrip.Width);
        Assert.DoesNotContain(All<TextBlock>(view), t => AutomationProperties.GetAutomationId(t) is "Copilot.Title" or "Copilot.Summary" or "Copilot.ClipboardNote");

        Assert.Equal(Visibility.Collapsed, view.PromptBox.Visibility);
        Assert.True(view.PromptBox.IsReadOnly);
        Assert.Equal("Copilot.Prompt", AutomationProperties.GetAutomationId(view.PromptBox));

        var toggle = All<ToggleButton>(view).Single(t => AutomationProperties.GetAutomationId(t) == "Copilot.TogglePrompt");
        Assert.Equal("Show prompt ▾", toggle.Content);

        vm.ShowPromptText = true;
        Bind();
        Assert.Equal(Visibility.Visible, view.PromptBox.Visibility);
        Assert.Equal("Hide prompt ▴", toggle.Content);
        Assert.Contains("Wednesday 9 December 2026 (2026-12-09)", view.PromptBox.Text);
        return 0;
    });

    [Fact]
    public void Picking_a_date_from_the_Since_calendar_updates_the_prompt_and_disallows_future_dates() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var today = new DateOnly(2026, 12, 16);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero));
        var (gateway, cleanup) = CreateGateway(clock);
        using var _ = cleanup;
        var vm = new CopilotImportViewModel(gateway, new StubHost(), clock);
        var view = new CopilotView { DataContext = vm };
        void Bind()
        {
            view.Measure(new Size(600, 600));
            view.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
        }
        Bind();

        Assert.Equal("Copilot.Since", AutomationProperties.GetAutomationId(view.SinceButton));
        Assert.Equal("Wed 9 Dec", view.SinceButton.Content);

        // Open the calendar popup via the Since button.
        view.SinceButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Bind();

        Assert.NotNull(view.SincePickerPopup);
        var popup = view.SincePickerPopup!;
        Assert.True(popup.IsOpen);
        var calendar = Assert.IsType<Calendar>(popup.Child);
        Assert.Equal(today.AddDays(-CopilotImportViewModel.MaxDays).ToDateTime(TimeOnly.MinValue), calendar.DisplayDateStart);
        Assert.Equal(today.ToDateTime(TimeOnly.MinValue), calendar.DisplayDateEnd);

        // Pick a date in the calendar (Enter on the selected date) and confirm prompt + button update immediately.
        var picked = new DateOnly(2026, 12, 12);
        calendar.SelectedDate = picked.ToDateTime(TimeOnly.MinValue);
        calendar.DisplayDate = picked.ToDateTime(TimeOnly.MinValue);
        var enter = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(calendar) ?? new StubSource(), 0, Key.Enter)
        {
            RoutedEvent = UIElement.PreviewKeyDownEvent,
        };
        calendar.RaiseEvent(enter);
        Bind();

        Assert.False(popup.IsOpen);
        Assert.Equal(picked, vm.Since);
        Assert.Equal("Sat 12 Dec", view.SinceButton.Content);
        Assert.Contains("Saturday 12 December 2026 (2026-12-12)", view.PromptBox.Text);
        return 0;
    });

    [Fact]
    public void Import_bar_is_unified_and_card_uses_icon_open_link_same_as_and_no_stop_button() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero));
        var (gateway, cleanup) = CreateGateway(clock);
        using var _ = cleanup;
        var vm = new CopilotImportViewModel(gateway, new StubHost(), clock);
        var view = new CopilotView { DataContext = vm };
        view.Measure(new Size(600, 600));
        view.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);

        var copyIcon = Application.Current.FindResource("Icon.Copy");
        var pasteIcon = Application.Current.FindResource("Icon.ClipboardPaste");
        var openIcon = Application.Current.FindResource("Icon.ExternalLink");
        var iconStyle = (Style)Application.Current.FindResource("Button.Icon");
        var linkStyle = (Style)Application.Current.FindResource("Button.Link");

        Assert.Equal("Copy prompt", view.CopyButton.Content);
        Assert.Same(copyIcon, TaskApp.App.Controls.ButtonIcon.GetData(view.CopyButton));

        var paste = All<Button>(view).Single(b => AutomationProperties.GetAutomationId(b) == "Copilot.Paste");
        Assert.Equal("Paste reply", paste.Content);
        Assert.Same(pasteIcon, TaskApp.App.Controls.ButtonIcon.GetData(paste));
        Assert.Equal("Paste reply (Ctrl+V)", paste.ToolTip);

        vm.CopyCommand.Execute(null);
        view.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
        Assert.True(vm.HasCopied);
        Assert.Equal("Copied ✓", view.CopyButton.Content);

        vm.ShowPromptText = true;
        view.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
        Assert.Equal(Visibility.Visible, view.PromptBox.Visibility);
        vm.PasteCommand.Execute(null);
        view.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
        Assert.False(vm.ShowPromptText);
        Assert.Equal(Visibility.Collapsed, view.PromptBox.Visibility);

        var open = All<Button>(view).Single(b => AutomationProperties.GetAutomationId(b) == "Copilot.Card.Open");
        Assert.Same(iconStyle, open.Style);
        Assert.Same(openIcon, TaskApp.App.Controls.ButtonIcon.GetData(open));

        var sameAs = All<Button>(view).Single(b => AutomationProperties.GetAutomationId(b) == "Copilot.Card.SameAs");
        Assert.Same(linkStyle, sameAs.Style);
        Assert.Equal(HorizontalAlignment.Left, sameAs.HorizontalAlignment);

        Assert.DoesNotContain(All<Button>(view), b => AutomationProperties.GetAutomationId(b) == "Copilot.Card.DoneForNow");

        var pasteAnother = All<Button>(view).Single(b => AutomationProperties.GetAutomationId(b) == "Copilot.Card.PasteAnother");
        Assert.Equal("Paste another", pasteAnother.Content);
        Assert.Same(pasteIcon, TaskApp.App.Controls.ButtonIcon.GetData(pasteAnother));

        var dismiss = All<Button>(view).Single(b => AutomationProperties.GetAutomationId(b) == "Copilot.Card.Dismiss");
        Assert.Equal("Not for me", dismiss.Content);
        Assert.Equal("Not for me", dismiss.ToolTip);

        var keepAnyway = All<Button>(view).Single(b => AutomationProperties.GetAutomationId(b) == "Copilot.Card.AddAnyway");
        Assert.Equal("Keep anyway", keepAnyway.Content);

        var skipRest = All<Button>(view).Single(b => AutomationProperties.GetAutomationId(b) == "Copilot.DismissRest");
        Assert.Equal("Skip the rest", skipRest.Content);
        Assert.Equal("Skip every task still waiting", skipRest.ToolTip);

        var backToTasks = All<Button>(view).Single(b => AutomationProperties.GetAutomationId(b) == "Copilot.BackToProposals");
        Assert.Equal("Back to tasks", backToTasks.Content);

        var allDone = All<TextBlock>(view).Single(t => AutomationProperties.GetAutomationId(t) == "Copilot.AllDone");
        Assert.Equal("All sorted.", allDone.Text);

        var card = All<Border>(view).Single(b => AutomationProperties.GetName(b) == "Copilot task");
        Assert.NotNull(card);
        return 0;
    });

    [Fact]
    public void Done_button_exists_and_D_key_completes_card_while_ignoring_repeat() => RunAsync(async () =>
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero));
        var (gateway, store) = CreateGateway(clock);
        using var _ = store;
        var host = new StubHost
        {
            Clipboard =
                "TASK | none | Avery Quinn | teams | 2026-12-15 | Send the deck to the finance team | none\n" +
                "TASK | none | Robin Hale | meeting | 2026-12-15 | Book the budget review room | none\n" +
                "END TASKS 2",
        };
        var vm = new CopilotImportViewModel(gateway, host, clock);
        await vm.OpenAsync();
        await vm.PasteFromClipboardAsync();

        var view = new CopilotView { DataContext = vm };
        view.Measure(new Size(600, 600));
        view.Arrange(new Rect(0, 0, 600, 600));
        view.UpdateLayout();
        await view.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);

        var ghostStyle = (Style)Application.Current.FindResource("Button.Ghost");
        var done = All<Button>(view).Single(b => AutomationProperties.GetAutomationId(b) == "Copilot.Done");
        Assert.Same(ghostStyle, done.Style);
        Assert.Equal("Done", done.Content);
        Assert.Equal("Already done (D)", done.ToolTip);
        Assert.Equal("Already done", AutomationProperties.GetName(done));

        var firstSummary = vm.Current!.Summary;

        async Task PressD(bool repeat)
        {
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(view) ?? new StubSource(), 0, Key.D)
            {
                RoutedEvent = UIElement.PreviewKeyDownEvent,
            };
            if (repeat)
                typeof(KeyEventArgs).GetMethod("SetRepeat", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(args, [true]);
            Assert.Equal(repeat, args.IsRepeat);
            view.RaiseEvent(args);
            var deadline = Environment.TickCount64 + 3000;
            while (!vm.DoneCommand.CanExecute(null) && vm.HasCurrent && Environment.TickCount64 < deadline)
                await Task.Delay(10);
            await view.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        }

        // Held/repeat D key is ignored and leaves the first card untouched.
        await PressD(repeat: true);
        Assert.Equal(firstSummary, vm.Current!.Summary);
        Assert.DoesNotContain(store.All(null), t => t.State == TaskState.Done);

        // Fresh D key completes the current card as Done and advances to the next one.
        await PressD(repeat: false);
        var completed = Assert.Single(store.All(null), t => t.State == TaskState.Done);
        Assert.Equal(firstSummary, completed.Summary);
        Assert.NotEqual(firstSummary, vm.Current!.Summary);
        Assert.Equal("2 of 2", vm.ProgressText);
    });

    [Fact]
    public void Now_morning_copilot_paste_triggers_immediate_triage_while_nav_copilot_does_not() => RunAsync(async () =>
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero));
        var (gateway, store) = CreateGateway(clock);
        using var _ = store;
        var host = new StubHost
        {
            Clipboard =
                "TASK | none | Avery Quinn | teams | 2026-12-15 | Send the deck to the finance team | none\n" +
                "TASK | none | Robin Hale | meeting | 2026-12-15 | Book the budget review room | none\n" +
                "END TASKS 2",
        };
        var now = new NowViewModel(gateway, clock);
        now.UseMorningCopilot(host, () => true, () => null, _ => { });
        var triage = new TriageViewModel(gateway, clock);
        var eod = new EndOfDayViewModel(gateway, clock);
        var all = new AllTasksViewModel(gateway, () => false, clock);
        var week = new WeekViewModel(gateway, clock);
        var copilot = new CopilotImportViewModel(gateway, host, clock);
        var window = new MainWindow(now, triage, eod, all, week, "", ViewLoadTests.Status())
        {
            AllowClose = true,
            ShowInTaskbar = false,
        };
        window.SetCopilot(copilot);

        // 1. Clicking Ask Copilot in the sidebar opens the screen WITHOUT reading the clipboard.
        var navCopilot = (Button)window.FindName("NavCopilot");
        navCopilot.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await WaitForAsync(() => window.Screen == Screen.Copilot && copilot.ShowImport);
        Assert.Equal(0, host.Reads);
        Assert.False(copilot.ShowCard);

        // 2. Returning to Now and clicking "Paste reply →" jumps straight into Copilot triage.
        await window.SwitchTo(Screen.Now);
        await now.OpenMorningCopilotPasteCommand.ExecuteAsync();
        await WaitForAsync(() => window.Screen == Screen.Copilot && copilot.ShowCard);
        Assert.Equal(1, host.Reads);
        Assert.Equal("1 of 2", copilot.ProgressText);
        Assert.NotNull(copilot.Current);

        // 3. With an empty clipboard, "Paste reply →" stays cleanly on Copilot with the helpful error.
        host.Clipboard = "";
        await window.SwitchTo(Screen.Now);
        await now.OpenMorningCopilotPasteCommand.ExecuteAsync();
        await WaitForAsync(() => window.Screen == Screen.Copilot && copilot.Status == CopilotImportViewModel.NoTextText);
        Assert.Equal(2, host.Reads);
    });

    private static void RunAsync(Func<Task> test) => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var frame = new DispatcherFrame();
        Exception? failed = null;
        Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
        {
            try { await test(); }
            catch (Exception ex) { failed = ex; }
            finally { frame.Continue = false; }
        });
        Dispatcher.PushFrame(frame);
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        return 0;
    });

    private static async Task WaitForAsync(Func<bool> ready)
    {
        var deadline = Environment.TickCount64 + 3000;
        while (!ready() && Environment.TickCount64 < deadline)
            await Task.Delay(15);
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        Assert.True(ready(), "Timed out waiting for UI state.");
    }

    private sealed class StubSource : PresentationSource
    {
        public override System.Windows.Media.Visual? RootVisual { get; set; }
        public override bool IsDisposed => false;
        protected override System.Windows.Media.CompositionTarget? GetCompositionTargetCore() => null;
    }

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T found) yield return found;
            foreach (var inner in All<T>(child)) yield return inner;
        }
    }
}
