using System.IO;
using TaskApp.Ui.Onboarding;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Tests;

public sealed class OnboardingViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "taskapp-onboarding-tests-" + Guid.NewGuid().ToString("N"));

    private sealed class FakeOpener(bool available) : IWorkspaceOpener
    {
        public bool Available { get; set; } = available;
        public bool IsAvailable => Available;
        public Task<WorkspaceOpenResult> OpenTaskAsync(Guid taskId, string title, string? mailId, CancellationToken cancellationToken) =>
            Task.FromResult(WorkspaceOpenResult.Opened);
        public Task SendTaskStateAsync(TaskStateUpdate update, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendTaskDoneAsync(Guid taskId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendTaskReopenedAsync(Guid taskId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendThemeAsync(ThemeMode theme, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public void Step_navigation_moves_forward_and_back_with_step_indicator()
    {
        var opener = new FakeOpener(available: false);
        var vm = new OnboardingViewModel(new AppSettings(), opener, null, (_, _) => { });

        // Step 1: Quick tour
        Assert.Equal(1, vm.Step);
        Assert.Equal("Step 1 of 4", vm.StepIndicator);
        Assert.True(vm.IsStep1);
        Assert.False(vm.IsStep2OrLater);
        Assert.False(vm.CanGoBack);
        Assert.True(vm.CanGoNext);
        Assert.False(vm.FinishCommand.CanExecute(null));

        // Step 2: Mail scan window
        vm.NextCommand.Execute(null);
        Assert.Equal(2, vm.Step);
        Assert.Equal("Step 2 of 4", vm.StepIndicator);
        Assert.True(vm.IsStep2);
        Assert.True(vm.IsStep2OrLater);
        Assert.False(vm.IsStep3OrLater);
        Assert.True(vm.CanGoBack);
        Assert.True(vm.CanGoNext);
        Assert.False(vm.FinishCommand.CanExecute(null));

        // Step 3: Pair with Focus (entering Step 3 refreshes live Focus detection)
        opener.Available = true;
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        vm.NextCommand.Execute(null);
        Assert.Equal(3, vm.Step);
        Assert.Equal("Step 3 of 4", vm.StepIndicator);
        Assert.True(vm.IsStep3);
        Assert.True(vm.IsStep3OrLater);
        Assert.False(vm.IsStep4OrLater);
        Assert.True(vm.CanGoBack);
        Assert.True(vm.CanGoNext);
        Assert.False(vm.FinishCommand.CanExecute(null));
        Assert.Contains(nameof(OnboardingViewModel.IsFocusDetected), changed);
        Assert.Contains(nameof(OnboardingViewModel.FocusStatusText), changed);

        // Step 4: Summary & Start
        vm.NextCommand.Execute(null);
        Assert.Equal(4, vm.Step);
        Assert.Equal("Step 4 of 4", vm.StepIndicator);
        Assert.True(vm.IsStep4);
        Assert.True(vm.IsStep4OrLater);
        Assert.True(vm.CanGoBack);
        Assert.False(vm.CanGoNext);
        Assert.True(vm.FinishCommand.CanExecute(null));

        // Back through all steps to Step 1
        vm.BackCommand.Execute(null);
        Assert.Equal(3, vm.Step);
        Assert.True(vm.IsStep3);

        vm.BackCommand.Execute(null);
        Assert.Equal(2, vm.Step);
        Assert.True(vm.IsStep2);

        vm.BackCommand.Execute(null);
        Assert.Equal(1, vm.Step);
        Assert.True(vm.IsStep1);
    }

    [Fact]
    public void Lookback_selection_updates_summary_and_persists_on_finish()
    {
        AppSettings? saved = null;
        bool? wasSkipped = null;
        var vm = new OnboardingViewModel(new AppSettings(), null, null, (s, skipped) =>
        {
            saved = s;
            wasSkipped = skipped;
        });

        Assert.Equal(7, vm.LookbackDays);
        Assert.True(vm.IsLookback7);
        Assert.Equal("Scanning last 7 days of Outlook mail", vm.LookbackSummary);

        vm.IsLookback14 = true;
        Assert.Equal(14, vm.LookbackDays);
        Assert.False(vm.IsLookback7);
        Assert.True(vm.IsLookback14);
        Assert.Equal("Scanning last 14 days of Outlook mail", vm.LookbackSummary);

        vm.GoNext();
        vm.GoNext();
        vm.GoNext();
        vm.FinishCommand.Execute(null);

        Assert.NotNull(saved);
        Assert.False(wasSkipped);
        Assert.True(saved!.OnboardingCompleted);
        Assert.Equal(14, saved.InitialLookbackDays);
    }

    [Fact]
    public void Skip_marks_onboarding_completed_without_overwriting_existing_choices()
    {
        AppSettings? saved = null;
        bool? wasSkipped = null;
        var initial = new AppSettings { InitialLookbackDays = 30, OpenFocusOnStart = true, OnboardingCompleted = true };
        var vm = new OnboardingViewModel(initial, null, null, (s, skipped) =>
        {
            saved = s;
            wasSkipped = skipped;
        });

        vm.IsLookback3 = true;
        vm.EnableFocusBridge = false;
        vm.SkipCommand.Execute(null);

        Assert.NotNull(saved);
        Assert.True(wasSkipped);
        Assert.True(saved!.OnboardingCompleted);
        Assert.Equal(30, saved.InitialLookbackDays);
        Assert.True(saved.OpenFocusOnStart);
    }

    [Fact]
    public void Focus_bridge_defaults_on_when_Focus_is_detected_on_first_run_and_can_be_toggled()
    {
        var opener = new FakeOpener(available: true);
        AppSettings? saved = null;
        var vm = new OnboardingViewModel(new AppSettings(), opener, null, (s, _) => saved = s);

        Assert.True(vm.IsFocusDetected);
        Assert.Equal(OnboardingViewModel.FocusDetectedText, vm.FocusStatusText);
        Assert.True(vm.EnableFocusBridge);
        Assert.Equal("Focus bridge: On", vm.FocusSummary);

        vm.EnableFocusBridge = false;
        Assert.Equal("Focus bridge: Off", vm.FocusSummary);

        vm.GoNext();
        vm.GoNext();
        vm.GoNext();
        vm.Finish();

        Assert.NotNull(saved);
        Assert.False(saved!.OpenFocusOnStart);
    }

    [Fact]
    public void Focus_bridge_defaults_off_when_Focus_not_running_and_can_opt_in()
    {
        var opener = new FakeOpener(available: false);
        AppSettings? saved = null;
        var vm = new OnboardingViewModel(new AppSettings(), opener, null, (s, _) => saved = s);

        Assert.False(vm.IsFocusDetected);
        Assert.Equal(OnboardingViewModel.FocusNotRunningText, vm.FocusStatusText);
        Assert.False(vm.EnableFocusBridge);

        vm.EnableFocusBridge = true;
        vm.GoNext();
        vm.GoNext();
        vm.GoNext();
        vm.Finish();

        Assert.NotNull(saved);
        Assert.True(saved!.OpenFocusOnStart);
    }

    [Fact]
    public void Download_Focus_invokes_validated_https_uri_callback()
    {
        Uri? opened = null;
        var vm = new OnboardingViewModel(new AppSettings(), null, u => opened = u, (_, _) => { });

        vm.DownloadFocusCommand.Execute(null);

        Assert.Equal(new Uri("https://raskinbobbies.github.io/#focus"), opened);
        Assert.True(OnboardingViewModel.IsSafeHttpsUri(opened));
        Assert.False(OnboardingViewModel.IsSafeHttpsUri(new Uri("http://example.test")));
        Assert.False(OnboardingViewModel.IsSafeHttpsUri(new Uri("file:///C:/Windows/win.ini")));
    }

    [Fact]
    public void Existing_users_auto_skip_when_settings_lacked_flag_or_tasks_exist()
    {
        // Brand-new install: missing settings.json creates defaults with OnboardingCompleted = false.
        var freshStore = new SettingsStore(Path.Combine(_dir, "fresh", "settings.json"));
        var fresh = freshStore.Load().Settings;
        Assert.False(fresh.OnboardingCompleted);
        Assert.True(OnboardingViewModel.ShouldShowOnStartup(fresh, hasExistingTasks: false));

        // Existing user with tasks in SQLite: auto-skip even if flag is false.
        Assert.False(OnboardingViewModel.ShouldShowOnStartup(fresh, hasExistingTasks: true));

        // Upgrading user: existing settings.json written before OnboardingCompleted existed.
        var legacyDir = Path.Combine(_dir, "legacy");
        Directory.CreateDirectory(legacyDir);
        var legacyPath = Path.Combine(legacyDir, "settings.json");
        File.WriteAllText(legacyPath, """{ "QuickCaptureHotkey": "Ctrl+Alt+Space", "OpenFocusOnStart": true }""");

        var legacy = new SettingsStore(legacyPath).Load().Settings;
        Assert.True(legacy.OnboardingCompleted);
        Assert.False(OnboardingViewModel.ShouldShowOnStartup(legacy, hasExistingTasks: false));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}
