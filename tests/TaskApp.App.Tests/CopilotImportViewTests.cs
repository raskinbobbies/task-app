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
        public string? ReadClipboardText() => null;
        public bool CopyToClipboard(string text) => true;
        public bool OpenInBrowser(Uri uri) => true;
        public IReadOnlyList<string> TenantHosts => [];
        public void ConfirmTenantHost(string host) { }
        public DateOnly? LastImportOn { get; set; }
        public void RecordImport(DateOnly day) => LastImportOn = day;
    }

    private static (CoreGateway Gateway, IDisposable Cleanup) CreateGateway(TimeProvider clock)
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

        Assert.Equal("1. Copy prompt", view.CopyButton.Content);
        Assert.Same(copyIcon, TaskApp.App.Controls.ButtonIcon.GetData(view.CopyButton));

        var paste = All<Button>(view).Single(b => AutomationProperties.GetAutomationId(b) == "Copilot.Paste");
        Assert.Equal("2. Paste reply", paste.Content);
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
