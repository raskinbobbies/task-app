using System.IO;
using TaskApp.Core;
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
    public void Tour_and_setup_navigation_raises_TourScreenRequested_and_updates_indicators()
    {
        var opener = new FakeOpener(available: false);
        var vm = new OnboardingViewModel(new AppSettings(), opener, null, (_, _) => { });
        var requested = new List<OnboardingTourScreen>();
        vm.TourScreenRequested += requested.Add;

        // Tour 1: Triage & Refresh
        Assert.Equal(1, vm.Step);
        Assert.True(vm.IsTourActive);
        Assert.False(vm.IsSetupActive);
        Assert.Equal(1, vm.TourStop);
        Assert.Equal("Tour 1 of 7", vm.StepIndicator);
        Assert.Equal(OnboardingTourScreen.Now, vm.CurrentTourScreen);
        Assert.Equal(OnboardingSpotlightTarget.NavTriage, vm.CurrentSpotlightTarget);
        Assert.Equal("Triage & Refresh", vm.TourTitle);
        Assert.Contains("F5", vm.TourBody);
        Assert.False(vm.IsTourStop2OrLater);
        Assert.False(vm.CanGoBack);
        Assert.True(vm.CanGoNext);
        Assert.True(vm.SkipTourCommand.CanExecute(null));
        Assert.False(vm.FinishCommand.CanExecute(null));

        // Tour 2: Now actions & Done ▾ (still on Now, no redundant screen switch)
        vm.NextCommand.Execute(null);
        Assert.Equal(2, vm.TourStop);
        Assert.Equal("Tour 2 of 7", vm.StepIndicator);
        Assert.Equal(OnboardingTourScreen.Now, vm.CurrentTourScreen);
        Assert.Equal(OnboardingSpotlightTarget.HeroDecisions, vm.CurrentSpotlightTarget);
        Assert.Equal("Now actions & Done ▾", vm.TourTitle);
        Assert.Contains("Done never ignores future emails on the thread", vm.TourBody);
        Assert.Contains("Dismiss", vm.TourBody);
        Assert.Contains("Effort", vm.TourBody);
        Assert.DoesNotContain("Pause reading mail", vm.TourBody);
        Assert.True(vm.IsTourStop2OrLater);
        Assert.False(vm.IsTourStop3OrLater);
        Assert.True(vm.CanGoBack);
        Assert.Empty(requested);

        // Tour 3: Today's plan & Meetings (still on Now)
        vm.NextCommand.Execute(null);
        Assert.Equal(3, vm.TourStop);
        Assert.Equal("Tour 3 of 7", vm.StepIndicator);
        Assert.Equal(OnboardingTourScreen.Now, vm.CurrentTourScreen);
        Assert.Equal(OnboardingSpotlightTarget.TodayPlan, vm.CurrentSpotlightTarget);
        Assert.Equal("Today’s plan & Meetings", vm.TourTitle);
        Assert.Contains("indigo meetings", vm.TourBody);
        Assert.True(vm.IsTourStop3OrLater);
        Assert.False(vm.IsTourStop4OrLater);
        Assert.Empty(requested);

        // Tour 4: All tasks, Merge & Categories (switches to AllTasks)
        vm.NextCommand.Execute(null);
        Assert.Equal(4, vm.TourStop);
        Assert.Equal("Tour 4 of 7", vm.StepIndicator);
        Assert.Equal(OnboardingTourScreen.AllTasks, vm.CurrentTourScreen);
        Assert.Equal(OnboardingSpotlightTarget.AllTasks, vm.CurrentSpotlightTarget);
        Assert.Equal("All tasks, Merge & Categories", vm.TourTitle);
        Assert.Contains("Waiting on", vm.TourBody);
        Assert.Contains("Fold into…", vm.TourBody);
        Assert.True(vm.IsTourStop4OrLater);
        Assert.False(vm.IsTourStop5OrLater);
        Assert.Equal([OnboardingTourScreen.AllTasks], requested);

        // Tour 5: Ask Copilot (switches back to Now)
        vm.NextCommand.Execute(null);
        Assert.Equal(5, vm.TourStop);
        Assert.Equal("Tour 5 of 7", vm.StepIndicator);
        Assert.Equal(OnboardingTourScreen.Now, vm.CurrentTourScreen);
        Assert.Equal(OnboardingSpotlightTarget.NavCopilot, vm.CurrentSpotlightTarget);
        Assert.Equal("Ask Copilot (Teams & transcripts)", vm.TourTitle);
        Assert.Contains("Task never calls Copilot", vm.TourBody);
        Assert.True(vm.IsTourStop5OrLater);
        Assert.False(vm.IsTourStop6OrLater);
        Assert.Equal([OnboardingTourScreen.AllTasks, OnboardingTourScreen.Now], requested);

        // Tour 6: Contacts, Priority & Org Chart (still on Now)
        vm.NextCommand.Execute(null);
        Assert.Equal(6, vm.TourStop);
        Assert.Equal("Tour 6 of 7", vm.StepIndicator);
        Assert.Equal(OnboardingTourScreen.Now, vm.CurrentTourScreen);
        Assert.Equal(OnboardingSpotlightTarget.NavContacts, vm.CurrentSpotlightTarget);
        Assert.Equal("Contacts, Priority & Org Chart", vm.TourTitle);
        Assert.Contains("Org Chart Map", vm.TourBody);
        Assert.True(vm.IsTourStop6OrLater);
        Assert.False(vm.IsTourStop7OrLater);
        Assert.Equal([OnboardingTourScreen.AllTasks, OnboardingTourScreen.Now], requested);

        // Tour 7: Capture from anywhere (still on Now)
        vm.NextCommand.Execute(null);
        Assert.Equal(7, vm.TourStop);
        Assert.Equal("Tour 7 of 7", vm.StepIndicator);
        Assert.Equal(OnboardingTourScreen.Now, vm.CurrentTourScreen);
        Assert.Equal(OnboardingSpotlightTarget.NavAddTask, vm.CurrentSpotlightTarget);
        Assert.Equal("Capture from anywhere", vm.TourTitle);
        Assert.Contains("Ctrl+Alt+Space", vm.TourBody);
        Assert.True(vm.IsTourStop7OrLater);
        Assert.Equal([OnboardingTourScreen.AllTasks, OnboardingTourScreen.Now], requested);

        // Setup 1 of 3: Mail scan window (already on Now, clears spotlight target)
        vm.NextCommand.Execute(null);
        Assert.False(vm.IsTourActive);
        Assert.True(vm.IsSetupActive);
        Assert.Equal(1, vm.SetupStep);
        Assert.Equal("Setup 1 of 3", vm.StepIndicator);
        Assert.Equal(OnboardingSpotlightTarget.None, vm.CurrentSpotlightTarget);
        Assert.True(vm.IsSetupStep1);
        Assert.False(vm.IsSetupStep2OrLater);
        Assert.False(vm.SkipTourCommand.CanExecute(null));
        Assert.Equal([OnboardingTourScreen.AllTasks, OnboardingTourScreen.Now], requested);

        // Setup 2 of 3: Pair with Focus (refreshes live Focus detection)
        opener.Available = true;
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        vm.NextCommand.Execute(null);
        Assert.Equal(2, vm.SetupStep);
        Assert.Equal("Setup 2 of 3", vm.StepIndicator);
        Assert.True(vm.IsSetupStep2);
        Assert.True(vm.IsSetupStep2OrLater);
        Assert.False(vm.IsSetupStep3OrLater);
        Assert.Contains("syncs it to the other automatically", OnboardingViewModel.FocusIntro);
        Assert.Contains(nameof(OnboardingViewModel.IsFocusDetected), changed);
        Assert.Contains(nameof(OnboardingViewModel.FocusStatusText), changed);

        // Setup 3 of 3: You're all set
        vm.NextCommand.Execute(null);
        Assert.Equal(3, vm.SetupStep);
        Assert.Equal("Setup 3 of 3", vm.StepIndicator);
        Assert.True(vm.IsSetupStep3);
        Assert.True(vm.IsSetupStep3OrLater);
        Assert.False(vm.CanGoNext);
        Assert.True(vm.FinishCommand.CanExecute(null));

        // Back through Setup and Tour updates underlying screens and spotlight targets cleanly
        vm.BackCommand.Execute(null);
        Assert.True(vm.IsSetupStep2);
        vm.BackCommand.Execute(null);
        Assert.True(vm.IsSetupStep1);
        vm.BackCommand.Execute(null);
        Assert.Equal(7, vm.TourStop);
        Assert.Equal(OnboardingSpotlightTarget.NavAddTask, vm.CurrentSpotlightTarget);
        vm.BackCommand.Execute(null);
        Assert.Equal(6, vm.TourStop);
        Assert.Equal(OnboardingSpotlightTarget.NavContacts, vm.CurrentSpotlightTarget);
        vm.BackCommand.Execute(null);
        Assert.Equal(5, vm.TourStop);
        Assert.Equal(OnboardingSpotlightTarget.NavCopilot, vm.CurrentSpotlightTarget);
        vm.BackCommand.Execute(null);
        Assert.Equal(4, vm.TourStop);
        Assert.Equal(OnboardingSpotlightTarget.AllTasks, vm.CurrentSpotlightTarget);
        Assert.Equal(OnboardingTourScreen.AllTasks, requested[^1]);
        vm.BackCommand.Execute(null);
        Assert.Equal(3, vm.TourStop);
        Assert.Equal(OnboardingSpotlightTarget.TodayPlan, vm.CurrentSpotlightTarget);
        Assert.Equal(OnboardingTourScreen.Now, requested[^1]);
        vm.BackCommand.Execute(null);
        Assert.Equal(2, vm.TourStop);
        Assert.Equal(OnboardingSpotlightTarget.HeroDecisions, vm.CurrentSpotlightTarget);
        vm.BackCommand.Execute(null);
        Assert.Equal(1, vm.TourStop);
        Assert.Equal(OnboardingSpotlightTarget.NavTriage, vm.CurrentSpotlightTarget);
        Assert.False(vm.CanGoBack);
    }

    [Fact]
    public void Skip_tour_jumps_straight_to_setup_step_1_and_restores_Now_screen()
    {
        var vm = new OnboardingViewModel(new AppSettings(), null, null, (_, _) => { });
        var requested = new List<OnboardingTourScreen>();
        vm.TourScreenRequested += requested.Add;

        vm.GoNext(); // Tour 2 (Now)
        vm.GoNext(); // Tour 3 (Now)
        vm.GoNext(); // Tour 4 (AllTasks)
        Assert.Equal(OnboardingTourScreen.AllTasks, vm.CurrentTourScreen);

        vm.SkipTourCommand.Execute(null);

        Assert.False(vm.IsTourActive);
        Assert.True(vm.IsSetupActive);
        Assert.True(vm.IsSetupStep1);
        Assert.Equal("Setup 1 of 3", vm.StepIndicator);
        Assert.Equal(OnboardingSpotlightTarget.None, vm.CurrentSpotlightTarget);
        Assert.Equal([OnboardingTourScreen.AllTasks, OnboardingTourScreen.Now], requested);
    }

    [Fact]
    public void Lookback_options_expose_work_laptop_time_estimates_and_persist_on_finish()
    {
        Assert.Equal("~3–6 min", OnboardingViewModel.LookbackTimeEstimateFor(3));
        Assert.Equal("~8–15 min", OnboardingViewModel.LookbackTimeEstimateFor(7));
        Assert.Equal("~15–30 min", OnboardingViewModel.LookbackTimeEstimateFor(14));
        Assert.Equal("~30–60+ min", OnboardingViewModel.LookbackTimeEstimateFor(30));

        Assert.Equal("Fastest start", OnboardingViewModel.LookbackHintFor(3));
        Assert.Equal("Good balance", OnboardingViewModel.LookbackHintFor(7));
        Assert.Equal("Runs quietly in background", OnboardingViewModel.LookbackHintFor(14));
        Assert.Equal("Best while plugged in", OnboardingViewModel.LookbackHintFor(30));

        AppSettings? saved = null;
        bool? wasSkipped = null;
        var vm = new OnboardingViewModel(new AppSettings(), null, null, (s, skipped) =>
        {
            saved = s;
            wasSkipped = skipped;
        });

        Assert.Equal(7, vm.LookbackDays);
        Assert.True(vm.IsLookback7);
        Assert.Equal("~8–15 min", vm.LookbackTimeEstimate);
        Assert.Equal("Scanning last 7 days of Outlook mail (~8–15 min)", vm.LookbackSummary);

        vm.IsLookback14 = true;
        Assert.Equal(14, vm.LookbackDays);
        Assert.False(vm.IsLookback7);
        Assert.True(vm.IsLookback14);
        Assert.Equal("~15–30 min", vm.LookbackTimeEstimate);
        Assert.Equal("Scanning last 14 days of Outlook mail (~15–30 min)", vm.LookbackSummary);

        // Full Tour -> Setup -> Finish flow
        for (var i = 0; i < OnboardingViewModel.TotalSteps - 1; i++) vm.GoNext();
        vm.FinishCommand.Execute(null);

        Assert.NotNull(saved);
        Assert.False(wasSkipped);
        Assert.True(saved!.OnboardingCompleted);
        Assert.Equal(14, saved.InitialLookbackDays);
    }

    [Fact]
    public void Skip_setup_completes_immediately_without_overwriting_existing_choices()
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
    public void Shared_focus_setting_overrides_first_run_detection()
    {
        var opener = new FakeOpener(available: true);
        var vm = new OnboardingViewModel(new AppSettings(), opener, null, (_, _) => { }, sharedFocusEnabled: false);

        Assert.True(vm.IsFocusDetected);
        Assert.False(vm.EnableFocusBridge);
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

        vm.SkipTour();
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
        vm.SkipTour();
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

    [Fact]
    public void Optional_role_saves_MemoryKind_Role_on_finish_when_non_empty_and_updates_on_replay()
    {
        using var h = new Harness();
        var memory = new MemoryStore(h.Store, h.Clock);
        var vm = new OnboardingViewModel(new AppSettings(), null, null, (_, _) => { }, memory: memory);

        vm.MyRole = "  Finance Ops lead — owns monthly close  ";
        vm.SkipTour();
        vm.GoNext();
        vm.GoNext();
        vm.Finish();

        var note = Assert.Single(memory.List());
        Assert.Equal(MemoryKind.Role, note.Note.Fields.Kind);
        Assert.Equal("Finance Ops lead — owns monthly close", note.Note.Fields.Text);
        Assert.Equal(MemoryOrigin.Owner, note.Note.Origin);

        // Replaying onboarding with a new role updates the existing role note rather than duplicating.
        var replay = new OnboardingViewModel(new AppSettings(), null, null, (_, _) => { }, memory: memory);
        replay.MyRole = "VP Finance Ops";
        replay.SkipTour();
        replay.GoNext();
        replay.GoNext();
        replay.Finish();

        var updated = Assert.Single(memory.List());
        Assert.Equal(note.Note.Id, updated.Note.Id);
        Assert.Equal("VP Finance Ops", updated.Note.Fields.Text);
    }

    [Fact]
    public void Optional_role_does_nothing_when_blank_or_skipped()
    {
        using var h = new Harness();
        var memory = new MemoryStore(h.Store, h.Clock);

        // Blank / whitespace on Finish -> no note written.
        var blank = new OnboardingViewModel(new AppSettings(), null, null, (_, _) => { }, memory: memory);
        blank.MyRole = "   ";
        blank.SkipTour();
        blank.GoNext();
        blank.GoNext();
        blank.Finish();
        Assert.Empty(memory.List());

        // Non-empty on Skip -> no note written.
        var skipped = new OnboardingViewModel(new AppSettings(), null, null, (_, _) => { }, memory: memory);
        skipped.MyRole = "Finance Ops lead";
        skipped.Skip();
        Assert.Empty(memory.List());
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}
