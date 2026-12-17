using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Meetings;
using System.Windows.Media;
using TaskApp.Extraction;
using TaskApp.Ui.Sync;

namespace TaskApp.App.Tests;

/// <summary>
/// Builds every view and window start-up (or a later click) creates, on the shared STA thread and Application, and
/// applies their templates, without showing anything. A XAML or resource error that WPF only raises when the element
/// loads fails here instead of on a user's PC. Dependencies are in-memory fakes (an in-memory store, no Outlook, no model).
/// Not exercised: Loaded-time work (an unshown window raises no Loaded, and pumping the dispatcher to idle shuts the
/// shared Application down), the Settings and Memory windows, real data.
/// </summary>
public class ViewLoadTests
{
    private sealed class NoSink : ICaptureSink
    {
        public Task SaveAsync(SourceMessage message, CaptureOrigin origin, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static CoreGateway Gateway(out TaskStore store)
    {
        store = TaskStore.InMemory();
        return new CoreGateway(new TaskService(store, new CoreOptions(), TimeProvider.System));
    }

    private sealed class FakeActions : IStatusActions
    {
        public void OpenOutlook() { }
        public Task TryOutlookAgainAsync() => Task.CompletedTask;
        public string? PickModelFile() => null;
        public Task UseModelAsync(string path) => Task.CompletedTask;
        public Task RetrySkippedAsync() => Task.CompletedTask;
        public void ReadNow() { }
        public Task ClearSkippedAsync() => Task.CompletedTask;
    }

    private sealed class FakeModel : IModelSetup
    {
        public long SizeBytes => 2_497_281_120;
        public void Dispose() { }
        public Task<string?> FindInstalledAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<string> DownloadAsync(IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken) => Task.FromResult("model.gguf");
        public Task<string> ImportAsync(string file, IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken) => Task.FromResult("model.gguf");
    }

    internal static StatusViewModel Status() => new(new FakeActions(), new FakeModel());

    /// <summary>Applies the templates of the element and everything under it (a template can add children), and
    /// realizes what WPF would only parse on first use: each element's own resources, its style, and the item and content
    /// templates (the views get no items, so an ItemTemplate would never be built).</summary>
    private static void ApplyAll(DependencyObject root) => ApplyAll(root, new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance));

    // An element is in both the logical and the visual tree: without the visited set each level doubles the work.
    private static void ApplyAll(DependencyObject root, HashSet<DependencyObject> seen)
    {
        if (!seen.Add(root)) return;
        if (root is FrameworkElement element)
        {
            element.ApplyTemplate();
            ResourceLoadTests.CheckDictionary(element.Resources);
            ResourceLoadTests.CheckValues([element.Style]);
        }
        else if (root is FrameworkContentElement content) ResourceLoadTests.CheckDictionary(content.Resources);
        switch (root)
        {
            case ItemsControl items:
                ResourceLoadTests.CheckValues([items.ItemTemplate, items.ItemContainerStyle, items.ItemsPanel]);
                break;
            case ContentControl contentControl:
                ResourceLoadTests.CheckValues([contentControl.ContentTemplate]);
                break;
        }
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()) ApplyAll(child, seen);
        if (root is Visual)
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                ApplyAll(VisualTreeHelper.GetChild(root, i), seen);
    }

    private static void Build(Func<FrameworkElement> make)
    {
        WpfHost.Run(() =>
        {
            WpfHost.AppResources();
            var element = make();
            ApplyAll(element);
            if (element is Window window) window.Close();  // never shown: Close only releases it
            return 0;
        });
    }

    public static TheoryData<string> Views() => new() { "Now", "AllTasks", "Plan", "EndOfDay", "Triage", "Status", "Week", "TaskDetail", "Copilot", "Onboarding" };

    [Theory, MemberData(nameof(Views))]
    public void A_view_loads_and_applies_its_templates(string name) => Build(() => name switch
    {
        "Now" => new TaskApp.App.Now.NowView(),
        "AllTasks" => new TaskApp.App.Now.AllTasksView(),
        "Plan" => new TaskApp.App.Plan.PlanView(),
        "EndOfDay" => new TaskApp.App.Rituals.EndOfDayView(),
        "Triage" => new TaskApp.App.Rituals.TriageView(),
        "Status" => new TaskApp.App.Status.StatusView(),
        "Week" => new TaskApp.App.Week.WeekView(),
        "TaskDetail" => new TaskApp.App.Now.TaskDetailView(),
        "Copilot" => new TaskApp.App.Copilot.CopilotView(),
        "Onboarding" => new TaskApp.App.Onboarding.OnboardingView(),
        _ => throw new ArgumentException(name),
    });

    [Fact]
    public void The_main_window_loads_with_every_screen_and_its_data_context() => Build(() =>
    {
        // As App.OnStartup builds it: the only place Now, Triage, End of day, All tasks and Week get a DataContext.
        var core = Gateway(out _);
        var window = new MainWindow(new TaskApp.Ui.Now.NowViewModel(core, TimeProvider.System), new TaskApp.Ui.Rituals.TriageViewModel(core),
            new TaskApp.Ui.Rituals.EndOfDayViewModel(core), new TaskApp.Ui.Now.AllTasksViewModel(core), new TaskApp.Ui.Week.WeekViewModel(core),
            "Ctrl+Alt+Space", new StatusViewModel(new FakeActions(), new FakeModel()));
        window.SetPlan(new TaskApp.Ui.Plan.PlanViewModel(core, null, () => new TimeOnly(17, 0)));
        return window;
    });

    [Fact]
    public void The_quick_capture_window_loads() => Build(() => new QuickCaptureWindow(new NoSink(), () => { }));

    [Fact]
    public void The_meeting_prompt_window_loads() =>
        Build(() => new TaskApp.App.Meetings.MeetingPromptWindow(new MeetingPromptViewModel(new NoSink(), null, TimeProvider.System)));

    [Fact]
    public void The_export_window_loads() => Build(() =>
    {
        var files = new TaskApp.App.Export.ExportFiles();
        return new TaskApp.App.Export.ExportWindow(new TaskApp.Ui.Export.ExportViewModel(Gateway(out _), files), files);
    });

    [Fact]
    public void The_contacts_window_loads() => Build(() =>
    {
        var core = Gateway(out var store);
        return new TaskApp.App.Contacts.ContactsWindow(new TaskApp.Ui.Contacts.ContactsViewModel(core, store, new ContactEditor(store, TimeProvider.System)));
    });

    [Fact]
    public void The_memory_window_loads_and_resizes_from_the_bottom_edge() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var core = Gateway(out var store);
        var window = new TaskApp.App.Memory.MemoryWindow(new TaskApp.Ui.Memory.MemoryViewModel(
            core, new MemoryStore(store, TimeProvider.System), new ContactStore(store)));
        ApplyAll(window);
        Assert.Equal(ResizeMode.CanResize, window.ResizeMode);
        Assert.Equal(480, window.MinHeight);
        window.Close();
        return 0;
    });

    [Fact]
    public void The_contacts_window_resizes_from_the_bottom_edge_and_its_Back_is_the_shared_one_at_the_top() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var core = Gateway(out var store);
        var window = new TaskApp.App.Contacts.ContactsWindow(
            new TaskApp.Ui.Contacts.ContactsViewModel(core, store, new ContactEditor(store, TimeProvider.System)));
        ApplyAll(window);
        Assert.Equal(ResizeMode.CanResize, window.ResizeMode);
        Assert.Equal(480, window.MinHeight);
        var back = Assert.IsType<Button>(window.FindName("BackButton"));
        Assert.Same(Application.Current.Resources["Button.Back"], back.Style);
        Assert.Equal("Back", AutomationProperties.GetName(back));
        // First in its panel: drawn first and tabbed first, never docked at the bottom.
        var panel = Assert.IsType<DockPanel>(back.Parent);
        Assert.Same(back, panel.Children[0]);
        Assert.Equal(Dock.Top, DockPanel.GetDock(back));
        window.Close();
        return 0;
    });

    private sealed class NoHotkeys : TaskApp.Ui.Settings.IHotkeyRegistrar
    {
        public TaskApp.Ui.Settings.HotkeyRefusal? TryApply(TaskApp.Ui.Settings.HotkeySlot slot, string hotkey) => null;
        public string? ProblemWith(TaskApp.Ui.Settings.HotkeySlot slot) => null;
    }

    [Fact]
    public void The_settings_window_loads_every_tab_and_ShowYou_selects_You() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var vm = new TaskApp.Ui.Settings.SettingsViewModel(new TaskApp.Ui.Settings.AppSettings(), System.IO.Path.Combine("data", "settings.json"),
            new NoHotkeys(), _ => { }, _ => { }, TimeProvider.System);
        var window = new TaskApp.App.Settings.SettingsWindow(vm, null);
        var tabs = Assert.IsType<TabControl>(window.FindName("Tabs"));
        Assert.Equal(7, tabs.Items.Count);
        // Bindings activate as a dispatcher task at DataBind priority; run just those (not the idle queue).
        window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.DataBind);
        Assert.Equal(0, tabs.SelectedIndex); // opens on General
        // Only the selected tab's page is built, so each is selected in turn and its templates applied.
        foreach (var tab in Enum.GetValues<TaskApp.Ui.Settings.SettingsTab>())
        {
            vm.SelectedTab = tab;
            Assert.Equal((int)tab, tabs.SelectedIndex);
            ApplyAll(window);
            // The strip is one Tab stop: only the selected header is one.
            for (var i = 0; i < tabs.Items.Count; i++)
                Assert.Equal(i == (int)tab, ((TabItem)tabs.Items[i]).IsTabStop);
        }
        tabs.SelectedIndex = 2; // the strip writes back to the view model
        Assert.Equal(TaskApp.Ui.Settings.SettingsTab.Shortcuts, vm.SelectedTab);
        window.ShowYou();
        Assert.Equal(TaskApp.Ui.Settings.SettingsTab.You, vm.SelectedTab);
        Assert.Equal(3, tabs.SelectedIndex);
        window.ShowCategories();
        Assert.Equal(TaskApp.Ui.Settings.SettingsTab.Categories, vm.SelectedTab);
        Assert.Equal(1, tabs.SelectedIndex);
        window.Close();
        vm.Dispose();
        return 0;
    });

    private sealed class SinceHost : TaskApp.Ui.Copilot.ICopilotHost
    {
        public DateOnly? LastImportOn { get; init; }
        public string? ReadClipboardText() => null;
        public bool CopyToClipboard(string text) => false;
        public bool OpenInBrowser(Uri uri) => false;
        public IReadOnlyList<string> TenantHosts => [];
        public void ConfirmTenantHost(string host) { }
        public void RecordImport(DateOnly day) { }
    }

    private sealed class DayClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    [Fact]
    public void The_Since_box_keeps_its_day_the_day_after_an_import() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var clock = new DayClock();
        var vm = new TaskApp.Ui.Copilot.CopilotImportViewModel(Gateway(out _), new SinceHost { LastImportOn = new(2026, 12, 14) }, clock);
        var view = new TaskApp.App.Copilot.CopilotView { DataContext = vm };
        var button = view.SinceButton;
        // Lets the bindings run; not down to idle, which would end the shared Application.
        void Bind()
        {
            view.Measure(new Size(600, 600));
            button.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
        }
        Bind();
        Assert.Equal("Today", button.Content);

        clock.Now = clock.Now.AddDays(1);
        _ = vm.OpenAsync(); // Since and SinceLabel are set before its first await
        Bind();

        Assert.Equal("Yesterday", button.Content);
        Assert.False(Validation.GetHasError(button));
        return 0;
    });
}
