using System.Dynamic;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using TaskApp.App.Controls;
using TaskApp.App.Export;
using TaskApp.App.ScreenCapture;
using TaskApp.App.Settings;
using TaskApp.Core;
using TaskApp.Core.ScreenCapture;
using TaskApp.Extraction;
using TaskApp.Ui;
using TaskApp.Ui.Export;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Settings;
using TaskApp.Ui.Sync;

namespace TaskApp.App.Tests;

/// <summary>
/// A live region's text changes, and one announcement is raised for it (audit 2026-12-14, F8, F9; app audit L21, L22).
/// Nothing is shown: windows are built and never opened.
/// </summary>
public class LiveRegionTests
{
    [Fact]
    public void Triage_announces_the_count_the_pause_and_the_end() => Run(t =>
    {
        dynamic vm = new ExpandoObject();
        vm.ProgressText = "";
        vm.PausedText = "5 sorted — 2 more tomorrow.";
        vm.FinishedText = "All sorted.";
        vm.IsPaused = false;
        vm.IsFinished = false;
        vm.HasStatus = false;
        vm.Status = null;
        vm.CanOpenInOutlook = true;
        vm.HasOpenMessage = false;
        vm.OpenMessage = null;
        vm.HasCurrent = true;
        var view = new TaskApp.App.Rituals.TriageView { DataContext = (object)vm };
        t.Settle();
        Assert.Empty(t.Said);

        vm.ProgressText = "1 of 7";
        t.Expect("1 of 7");
        vm.ProgressText = "1 of 7";
        t.Expect();
        vm.IsPaused = true;
        t.Expect("5 sorted — 2 more tomorrow.");
        vm.IsPaused = false;
        vm.IsFinished = true;
        t.Expect("All sorted.");
        vm.HasStatus = true;
        vm.Status = "Couldn't save.";
        t.Expect("Couldn't save.");
        vm.IsFinished = false;
        vm.HasOpenMessage = true;
        vm.OpenMessage = "Couldn't find that mail in Outlook.";
        t.Expect("Couldn't find that mail in Outlook.");
        GC.KeepAlive(view);
    });

    [Fact]
    public void End_of_day_announces_its_heading_and_its_error() => Run(t =>
    {
        dynamic vm = new ExpandoObject();
        vm.Summary = "2 done today. 1 still open.";
        vm.HasSummary = false;
        vm.HasStatus = false;
        vm.Status = null;
        var view = new TaskApp.App.Rituals.EndOfDayView { DataContext = (object)vm };
        t.Settle();

        vm.HasSummary = true;
        t.Expect("2 done today. 1 still open.");
        vm.Summary = "2 done today. 1 carries over to tomorrow at 9.";
        t.Expect("2 done today. 1 carries over to tomorrow at 9.");
        vm.HasSummary = false;
        vm.HasStatus = true;
        vm.Status = "Couldn't load.";
        t.Expect("Couldn't load.");
        GC.KeepAlive(view);
    });

    [Fact]
    public void Now_announces_the_empty_title_and_the_end_of_the_ten_minutes() => Run(t =>
    {
        dynamic vm = new ExpandoObject();
        vm.EmptyTitle = "All clear.";
        vm.IsEmpty = false;
        vm.IsEnded = false;
        vm.ShowCard = true;
        var view = new TaskApp.App.Now.NowView { DataContext = (object)vm };
        t.Settle();
        Assert.Empty(t.Said);

        vm.ShowCard = false;
        vm.IsEmpty = true;
        t.Expect("All clear.");
        vm.IsEmpty = false;
        vm.ShowCard = true;
        vm.IsEnded = true;
        t.Expect("Ten minutes done. Keep going?");
        GC.KeepAlive(view);
    });

    [Fact]
    public void A_hidden_screen_stays_quiet() => Run(t =>
    {
        dynamic vm = new ExpandoObject();
        vm.ProgressText = "";
        var view = new TaskApp.App.Rituals.TriageView { DataContext = (object)vm, Visibility = Visibility.Collapsed };
        t.Settle();
        vm.ProgressText = "1 of 3";
        t.Expect();
        GC.KeepAlive(view);
    });

    [Fact]
    public void A_window_in_the_tray_stays_quiet() => Run(t =>
    {
        dynamic vm = new ExpandoObject();
        vm.ProgressText = "";
        var window = new Window { Content = new TaskApp.App.Rituals.TriageView { DataContext = (object)vm } };
        t.Settle();
        // A handle and not visible is what a window closed to the tray looks like. Nothing is shown.
        new WindowInteropHelper(window).EnsureHandle();
        vm.ProgressText = "1 of 3";
        t.Expect();
        window.Close();
    });

    [Fact]
    public void Triage_says_a_failed_retry_again() => Run(t =>
    {
        var store = TaskStore.InMemory();
        var vm = new TriageViewModel(new CoreGateway(new TaskService(store, new CoreOptions(), TimeProvider.System)));
        var view = new TaskApp.App.Rituals.TriageView { DataContext = vm };
        t.Settle();
        store.Dispose(); // every read fails from here on

        t.Pump(vm.StartAsync());
        t.Expect("Couldn't load triage.");
        t.Pump(((AsyncCommand)vm.RetryCommand).ExecuteAsync());
        t.Expect("Couldn't load triage.");
        GC.KeepAlive(view);
    });

    [Fact]
    public void End_of_day_says_a_failed_retry_again() => Run(t =>
    {
        var store = TaskStore.InMemory();
        var vm = new EndOfDayViewModel(new CoreGateway(new TaskService(store, new CoreOptions(), TimeProvider.System)));
        var view = new TaskApp.App.Rituals.EndOfDayView { DataContext = vm };
        t.Settle();
        store.Dispose();

        t.Pump(vm.LoadAsync());
        t.Expect("Couldn't load your day.");
        t.Pump(((AsyncCommand)vm.RetryCommand).ExecuteAsync());
        t.Expect("Couldn't load your day.");
        GC.KeepAlive(view);
    });

    [Fact]
    public void Quick_capture_announces_a_failed_save_each_time() => Run(t =>
    {
        var window = new QuickCaptureWindow(new FailingSink(), () => { });
        ((TextBox)window.FindName("CaptureText")).Text = "Send the draft plan";
        t.Settle();

        t.Pump(window.SaveAsync());
        t.Expect(TaskApp.Ui.Now.NowViewModel.SaveErrorText);
        t.Pump(window.SaveAsync());
        t.Expect(TaskApp.Ui.Now.NowViewModel.SaveErrorText);
        window.AllowClose = true;
        window.Close();
    });

    [Fact]
    public void The_screen_capture_box_announces_its_problem_and_a_failed_add() => Run(t =>
    {
        const string problem = "No readable text found.";
        var window = new ScreenCaptureConfirmWindow(new ScreenTextDraft("", null, "Send the draft plan"), problem, new FailingSink());
        window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent)); // what showing it would do
        t.Expect(problem);
        t.Pump(window.AddAsync());
        t.Expect("Couldn't add the task. Your text is still here; try again.");
        var status = (TextBlock)t.Last!;
        Assert.Equal(AutomationLiveSetting.Assertive, AutomationProperties.GetLiveSetting(status));
        window.Close();
    });

    [Fact]
    public void Export_announces_its_error() => Run(t =>
    {
        using var store = TaskStore.InMemory();
        var vm = new ExportViewModel(new CoreGateway(new TaskService(store, new CoreOptions(), TimeProvider.System)), new FailingFiles());
        var window = new ExportWindow(vm, new ExportFiles());
        t.Settle();
        Assert.Empty(t.Said);

        t.Pump(vm.ExportAsync());
        t.Settle();
        Assert.NotNull(vm.Error);
        t.Expect(vm.Error!);
        window.Close();
    });

    [Fact]
    public void Settings_announces_the_start_up_note_the_shortcut_warning_and_the_pause() => Run(t =>
    {
        var vm = Settings(out var window, registry: new BlockedRegistry());
        t.Settle();
        Assert.Empty(t.Said);

        vm.SignIn.IsOn = true;
        t.Expect(vm.SignIn.Note);
        vm.SignIn.IsOn = true; // refused again, in the same words
        t.Expect(vm.SignIn.Note);

        Select(window, "Settings.Tab.Shortcuts");
        Layout(window);
        t.Settle();
        t.Said.Clear();
        var field = vm.Hotkeys[0];
        field.StartRecording();
        field.OnKeyDown(true, true, false, false, "E");
        Assert.NotNull(field.Warning);
        t.Expect(field.Warning!);

        // The pause line is on a tab that isn't selected: quiet.
        vm.Reload(new AppSettings { ReadingPausedUntil = TaskApp.Ui.Sync.ReadingViewModel.UntilResumed });
        t.Expect();
        vm.Reload(new AppSettings());

        Select(window, "Settings.Tab.MailData");
        t.Settle();
        t.Said.Clear();
        vm.Reload(new AppSettings { ReadingPausedUntil = TaskApp.Ui.Sync.ReadingViewModel.UntilResumed });
        t.Expect("Mail reading is paused until you resume it.");
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public void Settings_announces_the_model_once_per_state_and_not_per_percent() => Run(t =>
    {
        var installer = new Installer();
        var status = new StatusViewModel(new NoActions(), installer);
        t.Pump(status.CheckModelAsync());
        var vm = Settings(out var window, status: status, installer: installer);
        t.Pump(vm.LoadAsync());
        Select(window, "Settings.Tab.MailData");
        t.Settle();
        t.Said.Clear();

        vm.ModelButton!.Execute(null);
        t.Expect(vm.ModelSummary);
        installer.Progress!.Report(new ModelDownloadProgress(installer.SizeBytes / 2, installer.SizeBytes));
        t.Settle();
        Assert.Contains("50%", vm.ModelSummary);
        t.Expect();

        installer.Download.SetException(new IOException("disk full"));
        t.Settle();
        Assert.True(vm.HasModelError);
        Assert.Equal(1, t.Said.Count(x => x == vm.ModelError));
        Assert.Equal(1, t.Said.Count(x => x == vm.ModelSummary));
        window.Close();
        vm.Dispose();
    });

    [Fact]
    public void The_settings_file_line_comes_and_goes_with_the_file() => Run(t =>
    {
        var vm = Settings(out var window);
        var line = (TextBlock)window.FindName("ProblemText");
        t.Settle();
        Assert.Equal("", line.Text);

        var app = (App)Application.Current;
        var dir = Directory.CreateTempSubdirectory("taskapp-tests-").FullName;
        var store = new SettingsStore(Path.Combine(dir, "settings.json")); // never the owner's file
        string[] names = ["_settingsStore", "_settingsStamp", "_settingsBroken", "_settingsVm"];
        var before = names.Select(n => Field(n).GetValue(app)).ToArray();
        try
        {
            Field("_settingsStore").SetValue(app, store);
            Field("_settingsVm").SetValue(app, vm);
            var read = typeof(App).GetMethod("ReadIfEditedByHand", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("App.ReadIfEditedByHand is gone; update this test.");
            void Edit(string json, int minute)
            {
                File.WriteAllText(store.Path, json);
                File.SetLastWriteTimeUtc(store.Path, new DateTime(2099, 1, 1, 0, minute, 0, DateTimeKind.Utc));
                read.Invoke(app, null);
            }

            Edit("{ broken", 1);
            Assert.Contains("Task won't save over it until it's fixed.", line.Text);
            t.Expect(line.Text);
            Edit("""{ "WaitingDefaultApplied": true }""", 2);
            Assert.Equal("", line.Text);
            Assert.True(vm.ShowAutoSaveNote);
            t.Expect();

            Edit("{ broken", 3);
            t.Expect(line.Text);
            Edit("""{ "WaitingDefaultApplied": true }""", 2); // a restored backup, with the last good file's time
            Assert.Equal("", line.Text);
        }
        finally
        {
            for (var i = 0; i < names.Length; i++) Field(names[i]).SetValue(app, before[i]);
            Directory.Delete(dir, recursive: true);
            window.Close();
            vm.Dispose();
        }
    });

    private static FieldInfo Field(string name) =>
        typeof(App).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException($"App.{name} is gone; update this test.");

    private static SettingsViewModel Settings(out SettingsWindow window, IAutostartRegistry? registry = null,
        StatusViewModel? status = null, Installer? installer = null)
    {
        installer ??= new Installer();
        var vm = new SettingsViewModel(new AppSettings(), "settings.json", new NoHotkeys(), _ => { }, _ => { }, TimeProvider.System,
            model: ModelCatalog.Default, findModel: ct => installer.FindInstalledAsync(ct), modelInstall: status,
            autostart: registry, exePath: @"C:\Fictional\Task\Task.exe");
        window = new SettingsWindow(vm, loadProblem: null);
        Layout(window);
        return vm;
    }

    private static void Layout(Window window)
    {
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(480, 680));
        root.Arrange(new Rect(0, 0, 480, 680));
        root.UpdateLayout();
    }

    private static void Select(SettingsWindow window, string id)
    {
        var tabs = (TabControl)window.FindName("Tabs");
        tabs.SelectedItem = tabs.Items.Cast<TabItem>().Single(i => AutomationProperties.GetAutomationId(i) == id);
    }

    private static void Run(Action<Listener> test) => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var logOff = AppLog.Off;
        AppLog.Off = true;
        var listener = new Listener();
        LiveRegion.Raised += listener.Hear;
        try { test(listener); }
        finally
        {
            LiveRegion.Raised -= listener.Hear;
            AppLog.Off = logOff;
            SynchronizationContext.SetSynchronizationContext(context);
        }
        return 0;
    });

    private sealed class Listener
    {
        public List<string> Said { get; } = [];
        public UIElement? Last { get; private set; }

        public void Hear(UIElement element)
        {
            Last = element;
            Said.Add(((TextBlock)element).Text);
        }

        public void Settle() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

        public void Pump(Task task)
        {
            var until = DateTime.UtcNow.AddSeconds(20);
            while (!task.IsCompleted && DateTime.UtcNow < until) Settle();
            Assert.True(task.IsCompleted, "the task did not finish");
            task.GetAwaiter().GetResult();
        }

        /// <summary>Exactly these announcements since the last look.</summary>
        public void Expect(params string[] texts)
        {
            Settle();
            Assert.Equal(texts, Said);
            Said.Clear();
        }
    }

    private sealed class FailingSink : ICaptureSink, IScreenCaptureSink
    {
        public Task SaveAsync(SourceMessage message, CaptureOrigin origin, CancellationToken cancellationToken) =>
            Task.FromException(new IOException("disk full"));

        public Task SaveAsync(SourceMessage message, CancellationToken cancellationToken) =>
            Task.FromException(new IOException("disk full"));
    }

    private sealed class FailingFiles : IExportFiles
    {
        public string? PickPath(string suggestedName, ExportFormat format) => throw new IOException("no dialog");
        public void Write(string path, string text, ExportFormat format) => throw new IOException("disk full");
    }

    private sealed class BlockedRegistry : IAutostartRegistry
    {
        public string? Read(string valueName) => null;
        public void Write(string valueName, string command) => throw new UnauthorizedAccessException();
        public void Delete(string valueName) { }
        public bool IsDisabledInStartupApps(string valueName) => false;
        public void EnableInStartupApps(string valueName) { }
    }

    private sealed class NoHotkeys : IHotkeyRegistrar
    {
        public HotkeyRefusal? TryApply(HotkeySlot slot, string hotkey) => null;
        public string? ProblemWith(HotkeySlot slot) => null;
    }

    private sealed class NoActions : IStatusActions
    {
        public void OpenOutlook() { }
        public Task TryOutlookAgainAsync() => Task.CompletedTask;
        public string? PickModelFile() => null;
        public Task UseModelAsync(string path) => Task.CompletedTask;
        public Task RetrySkippedAsync() => Task.CompletedTask;
        public void ReadNow() { }
        public Task ClearSkippedAsync() => Task.CompletedTask;
    }

    private sealed class Installer : IModelSetup
    {
        public TaskCompletionSource<string> Download { get; } = new();
        public IProgress<ModelDownloadProgress>? Progress { get; private set; }
        public long SizeBytes => ModelCatalog.Default.SizeBytes;
        public void Dispose() { }
        public Task<string?> FindInstalledAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<string> ImportAsync(string file, IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken) =>
            DownloadAsync(progress, cancellationToken);

        public Task<string> DownloadAsync(IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken)
        {
            Progress = progress;
            return Download.Task;
        }
    }
}
