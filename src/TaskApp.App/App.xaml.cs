using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using TaskApp.Ui;
using TaskApp.App.Meetings;
using TaskApp.App.Memory;
using TaskApp.App.ScreenCapture;
using TaskApp.App.Settings;
using TaskApp.App.Shell;
using TaskApp.Ui.Settings;
using TaskApp.App.Sync;
using TaskApp.App.Theme;
using TaskApp.App.Contacts;
using TaskApp.App.Export;
using TaskApp.Ui.Export;
using TaskApp.Ui.Focus;
using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Ui.Contacts;
using TaskApp.Pipeline;
using TaskApp.Ui.Meetings;
using TaskApp.Ui.Memory;
using TaskApp.Ui.Now;
using TaskApp.Ui.Onboarding;
using TaskApp.Ui.Plan;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Sync;
using TaskApp.Ui.Updates;
using TaskApp.Ui.Week;
using TaskApp.Ui.Testing;
using ThemeMode = TaskApp.Ui.Settings.ThemeMode;

namespace TaskApp.App;

public partial class App : Application
{
    private SingleInstance? _instance;
    private TrayIcon? _tray;
    private ScreenCaptureFlow? _screenCapture;
    private GlobalHotkeys? _hotkeys;
    private MainWindow? _main;
    private QuickCaptureWindow? _capture;
    private TaskStore? _store;
    private bool _storeTemporary;
    private NowViewModel? _now;
    private TriageViewModel? _triage;
    private PlanViewModel? _plan;
    private IWorkspaceOpener? _focusOpener;
    private FocusPipeServer? _focusServer;
    private SharedBridgeState? _sharedBridge;
    private IDisposable? _sharedBridgeWatcher;
    private OnboardingViewModel? _onboarding;
    private CoreGateway? _core;
    private RitualSchedule? _rituals;
    private AppSync? _sync;
    private bool _syncStarted;
    private ReadingViewModel? _reading;
    private readonly TriageScanNotifier _triageNotifier = new();
    private string _nowTip = "Task";
    /// <summary>Ends an expired "Pause reading mail" (checked every 15 s).</summary>
    private readonly DispatcherTimer _readingTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private UsageMeter? _usage;
    private bool _storeFailed;
    private readonly DispatcherTimer _endOfDayTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly DispatcherTimer _refreshTimer = new();
    private readonly DispatcherTimer _meetingTimer = new() { Interval = MeetingEndWatcher.CheckEvery };
    /// <summary>Picks up hand edits of settings.json every 30 s. Its own timer: stopping the meeting prompts after
    /// repeated failures used to stop this too.</summary>
    private readonly DispatcherTimer _settingsTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private MeetingPromptWindow? _meetingPrompt;
    private MeetingEndWatcher? _meetingWatcher;
    private MeetingVoice? _voice;
    private readonly SettingsStore _settingsStore = new(SettingsStore.DefaultPath);
    private AppSettings _appSettings = new();
    private DateTime _settingsStamp;
    private GitHubReleaseUpdater? _updateClient;
    private UpdateViewModel? _updates;
    private IDisposable? _startupUpdateCheck;
    private DispatcherTimer? _periodicUpdateCheck;
    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(4);
    private readonly Dictionary<HotkeySlot, (string Text, int Id)> _hotkeyIds = [];
    /// <summary>Test switches (<c>--fake-mail</c>, <c>--fake-model</c>, and <c>TASK_NOW</c>); off unless TASK_DATA_DIR is set.</summary>
    private TestSeams _seams = TestSeams.None;
    private TimeProvider Clock => _seams.Clock;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            OnFatal("appdomain", args.ExceptionObject as Exception ?? new Exception(args.ExceptionObject?.ToString()));
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Error("unobserved task", args.Exception);
            args.SetObserved();
        };

        // Before anything is written (the handover below logs): tasks, settings and logs must never land in a synced
        // folder.
        var synced = PipelinePaths.IsUnderSyncedFolder(AppPaths.DataDir, PipelinePaths.SyncedRoots());
        AppLog.Off = synced;
        _instance = new SingleInstance();
        if (IsQuitRequest(e.Args))
        {
            // The installer and uninstaller ask a running Task to quit this way, then wait for the name to go.
            if (!_instance.IsPrimary) _instance.SendToPrimary(QuitCommand);
            Shutdown();
            return;
        }
        var startInTray = synced
            ? IsBackgroundStart(e.Args)
            : UpdateRelaunch.ShouldStartInTray(IsBackgroundStart(e.Args));
        var waited = !_instance.IsPrimary;
        if (waited && !HandOver(_instance, startInTray)) return;
        _instance.Listen(command => Dispatcher.BeginInvoke(() => HandleCommand(command)));

        if (synced)
        {
            ShowNotice("Task didn't start", $"Task won't keep work data in a OneDrive folder: {AppPaths.DataDir}\n\n" +
                $"Change or remove {AppPaths.DataDirVariable}, then start Task again.", MessageBoxImage.None);
            Shutdown();
            return;
        }
        if (AppPaths.Current.Problem is { } ignored) AppLog.Write(ignored);
        AppLog.Write($"data folder: {AppPaths.DataDir} " +
            $"({(AppPaths.Current.IsOverridden ? AppPaths.DataDirVariable : "default")})");
        _seams = TestSeams.Parse(e.Args, AppPaths.Current.IsOverridden, Environment.GetEnvironmentVariable(TestSeams.NowVariable),
            theme: Environment.GetEnvironmentVariable(TestSeams.ThemeVariable));
        ThemeManager.ForceDark = _seams.DarkTheme;
        foreach (var note in _seams.Notes) AppLog.Write($"test switches: {note}");

        // Tray first, so any later startup problem can be reported from it.
        _tray = new TrayIcon(
            open: () => Dispatcher.BeginInvoke(() => ShowMain()),
            quickCapture: () => Dispatcher.BeginInvoke(ShowQuickCapture),
            screenCapture: () => Dispatcher.BeginInvoke(() => _screenCapture?.Start()),
            endOfDay: () => Dispatcher.BeginInvoke(() => OpenScreen(Screen.EndOfDay)),
            settings: () => Dispatcher.BeginInvoke(ShowSettings),
            quit: () => Dispatcher.BeginInvoke(Quit));
        _sessionEnd = new SessionEnd(EndSession);

        var stamp = SettingsWriteTime();
        var (settings, problem) = LoadSettings();
        _appSettings = settings;
        // A file that doesn't load is never saved over (see SaveSettings) and is re-read every 30 s until it does.
        _settingsBroken = problem;
        _settingsStamp = problem is null ? stamp : default;
        if (problem is null) _appSettings = settings = KeepReplySwitchTime(settings);
        UiLog.Sink = AppLog.Error;
        UiLog.InfoSink = AppLog.Write;
        if (!AppPaths.Current.IsOverridden)
        {
            _sharedBridge = new SharedBridgeState();
            _sharedBridgeWatcher = _sharedBridge.Watch(enabled => Dispatcher.BeginInvoke(() => ApplySharedBridgeChange(enabled)));
            var enabled = _sharedBridge.ReconcileOnStartup(settings.OpenFocusOnStart);
            if (enabled != settings.OpenFocusOnStart)
            {
                _appSettings = settings = settings with { OpenFocusOnStart = enabled };
                if (problem is null) SaveSharedBridgeSetting(settings);
            }
        }
        // Tracking on for the first time (an address is set and the start-over isn't recorded yet): Sent Items starts at now, not
        // at the old build's last poll (maybe weeks back), which would be read and judged in one go at start-up.
        var waitingStartsAtNow = problem is null && CoreSettings.WaitingNeedsStart(settings);
        if (problem is not null)
        {
            Warn("Task settings not loaded",
                $"{problem} Fix {_settingsStore.Path}; Task picks it up within 30 s.");
        }

        ThemeManager.Mode = settings.Theme;
        ThemeManager.Start(this);
        StartUsageLog();

        var core = _core = new CoreGateway(new TaskService(OpenStore(), CoreSettings.OptionsFor(settings), Clock, AppLog.Write));
        // Existing users who already have tasks in SQLite never see first-run onboarding.
        var hasExistingTasks = _store is { } existingStore && existingStore.All(null).Count > 0;
        if (problem is null && !settings.OnboardingCompleted && hasExistingTasks)
        {
            _appSettings = settings = settings with { OnboardingCompleted = true };
            try { SaveSettings(settings); }
            catch (Exception ex) { AppLog.Error("settings: mark onboarding completed", ex); }
        }
        // Seed existing triage IDs before background sync starts so startup never fires a "new asks" balloon.
        _triageNotifier.Observe(core.Service.TriageQueue().Select(t => t.Id), viewingActiveTriage: false);
        // The one-time contacts backfill, off the UI thread. It logs its own failures; this catches the store's.
        _ = core.RunAsync(s => { s.StartContacts(); return 0; }).ContinueWith(
            t => AppLog.Error("contacts start", t.Exception!.GetBaseException()), TaskContinuationOptions.OnlyOnFaulted);
        _now = new NowViewModel(core, Clock);
        // Never contact Focus during TASK_DATA_DIR test runs.
        _focusOpener = AppPaths.Current.IsOverridden ? null : new FocusPipeOpener();
        ApplyFocusBridge(settings.OpenFocusOnStart);
        if (_storeTemporary) _now.MarkStoreTemporary();
        // A test switch in use shows in the tray, so a stray TASK_NOW or --fake-* can't go unnoticed.
        _now.TrayTooltipChanged += text => { _nowTip = text; ApplyTrayTooltip(); };
        _now.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(NowViewModel.TriageCount) or "" or null)
                _tray?.SetTriageCount(_now.TriageCount);
        };
        // Never steal focus when the timer ends: a quiet balloon and a taskbar flash; the owner comes back by choice.
        _now.FocusEnded += () =>
        {
            _tray?.ShowGentle("Ten minutes done", "Keep going, or mark it done.", () => Dispatcher.BeginInvoke(() => ShowMain()));
            _main?.FlashTaskbar();
        };
        _now.TriageRequested += () => OpenScreen(Screen.Triage);
        var triage = _triage = new TriageViewModel(core, Clock);
        var endOfDay = new EndOfDayViewModel(core, Clock);
        var allTasks = _allTasks = new AllTasksViewModel(core, () => _now.EnergyLow, Clock);
        var week = new WeekViewModel(core, Clock, workdays: () => (_rituals?.Settings ?? new RitualSettings()).Workdays);
        allTasks.Closed += () => _ = _main?.SwitchTo(Screen.Now);
        allTasks.ContactsRequested += () => ShowContacts();
        allTasks.ManageCategoriesRequested += () => { ShowSettings(); _settings?.ShowCategories(); };
        triage.Closed += () => _ = _main?.SwitchTo(Screen.Now);
        endOfDay.Closed += () => _ = _main?.SwitchTo(Screen.Now);
        week.Closed += () => _ = _main?.SwitchTo(Screen.Now);
        // From Copilot: the clipboard, the browser and two settings. It never calls Copilot (docs/COPILOT.md).
        var copilotHost = new TaskApp.App.Copilot.AppCopilotHost(() => _appSettings, () => { ApplyHandEdits(); return _appSettings; }, SaveCopilotSetting);
        var copilot = new TaskApp.Ui.Copilot.CopilotImportViewModel(core, copilotHost, Clock);
        copilot.AddAsTaskRequested += text => _capture?.ShowWithText(text);
        // A name under "Who you owe most" opens All tasks on that contact; "and N more" done tasks open it with history
        // on. The list is set up before it shows, so the unfiltered list never flashes.
        async void OpenAllTasks(Func<Task> setUp, string what)
        {
            try
            {
                if (_main is null) return;
                await allTasks.OpenAsync();
                await setUp();
                await _main.SwitchTo(Screen.AllTasks, preloaded: true);
            }
            catch (Exception ex) { AppLog.Error(what, ex); }
        }
        week.ContactRequested += contact => OpenAllTasks(() => allTasks.ChooseAsync(contact), "week contact");
        week.HistoryRequested += () => OpenAllTasks(() => allTasks.SetHistoryAsync(true), "week history");
        week.SummarizeForCopilotRequested += () => ShowExport(forCopilotDone: true);
        // Captures and actions change tasks; the view refreshes on the UI thread. New asks join a running triage.
        core.Changed += () => Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                await _now.RefreshAsync();
                if (_main?.Screen == Screen.Triage) await triage.RefreshAsync();
                if (_main?.Screen == Screen.AllTasks) await allTasks.RefreshAsync();
                if (_main?.Screen == Screen.Week) await week.RefreshAsync();
                if (_main is not null) await _main.RefreshTodayAsync(); // beside the Now card, or on its own screen
                if (_main?.Screen == Screen.Copilot) await copilot.LoadAsync();
                if (_main?.Screen == Screen.Contacts && _contactsPage is not null) await _contactsPage.RefreshAsync();
                if (_main?.ShowsTask == true && _detailVm is { } detailVm) await detailVm.RefreshAsync();
                if (_contactsVm is { } contacts) await contacts.RefreshAsync();
                if (_settingsVm is { } settingsVm) await settingsVm.LoadCategoriesAsync();
                await NotifyNewTriageAsync();
            }
            catch (OperationCanceledException) { } // quitting: not an error
            catch (Exception ex) { AppLog.Error("refresh after a change", ex); }
        });
        // Refresh at least once a minute, and when a snoozed task wakes, so the card, tray tooltip and triage
        // count stay current while the window sits in the background.
        _now.RefreshScheduled += () =>
        {
            _refreshTimer.Stop();
            _refreshTimer.Interval = _now.RefreshDelay();
            _refreshTimer.Start();
        };
        _refreshTimer.Tick += (_, _) =>
        {
            _refreshTimer.Stop();
            _ = _now.RefreshAsync();
            if (_main?.Screen == Screen.AllTasks) _ = allTasks.RefreshAsync();
        };
        // After sleep the timer's time is stale (snoozes may have woken overnight): refresh straight away.
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _ = _now.RefreshAsync();

        _rituals = new RitualSchedule(new RitualStateStore(RitualStateStore.DefaultPath), RitualSettingsFrom(settings),
            Clock);
        _endOfDayTimer.Tick += (_, _) => OfferRituals();
        _endOfDayTimer.Start();

        var workMemory = _store is { } store ? new MemoryStore(store, Clock, AppLog.Write) : null;
        _sync = new AppSync(core, _storeFailed, Dispatcher, settings, _seams,
            workMemory,
            waitingStartsAtNow, () => Dispatcher.BeginInvoke(RecordWaitingStarted),
            workMemory: workMemory);
        _sync.FoldersListed += RepointSkippedFolders;
        StartReading(_sync, settings);
        ConfigureLocalAi(settings.LocalAiBridgeEnabled);
        _sync.Status.SetUpAddress = () => { ShowSettings(); _settings?.ShowAddresses(); };
        _sync.Status.NeedsOwnAddress = settings.OwnerAddresses.Count == 0;
        IMailOpener? mailOpener = _sync.CanOpenMail ? _sync : null; // a fake-mail run has no mailbox to open
        IMailReadMarker? mailReadMarker = _sync.CanOpenMail ? _sync : null;
        Func<bool> markReadEnabled = () => _appSettings.MarkOutlookReadOnTriage;
        Func<string, string?> subjectOf = id => _sync?.Session.Host?.SubjectOf(id);
        triage.UseMail(subjectOf, mailOpener);
        // Explicit checked-email actions always use the marker. Only automatic task decisions consult the setting.
        triage.UseMailReadMarker(mailReadMarker, markReadEnabled);
        _now.UseMailReadMarker(mailReadMarker, markReadEnabled);
        _now.UseAskCopilot(copilotHost); // Ask Copilot about this: one click copies a prompt; Task never calls Copilot
        _now.UseReplyPanel(copilotHost, id => _sync?.Session.Host?.MailOf(id)); // Draft a reply: a prompt to copy into Copilot; Task writes no draft
        _now.UseMorningCopilot(
            copilotHost,
            isEnabled: () => _appSettings.MorningCopilotCheckIn,
            dismissedOn: () => _appSettings.MorningCopilotDismissedOn,
            saveDismissedOn: SaveMorningCopilotDismissed,
            isScanningMail: () => _reading?.Phase is ReadingPhase.Checking or ReadingPhase.Reading || _sync?.OlderMail.IsRunning == true);
        triage.UsePreview(_sync.CanOpenMail ? _sync : null); // a live read of the card's mail; a fake-mail run has none
        _now.UsePreview(_sync.CanOpenMail ? _sync : null);
        _now.UseSummarizer(_sync.CanOpenMail ? _sync.MailSummarizer : null, subjectOf);
        // "Show my reply" needs an opener even in a fake-mail run (which has no mailbox): its own writes the id it was asked for.
        _now.UseMailOpener(mailOpener, mailOpener ?? (_seams.FakeMailDir is { } fakeDir ? new RecordingMailOpener(fakeDir) : null));
        // The contacts page's Chase opens sent mail the same way (and a fake-mail run records it, as for the list).
        _sentMailOpener = mailOpener ?? (_seams.FakeMailDir is { } fakeListDir ? new RecordingMailOpener(fakeListDir) : null);
        allTasks.UseMailOpener(mailOpener, _sentMailOpener);
        _main = new MainWindow(_now, triage, endOfDay, allTasks, week, settings.QuickCaptureHotkey, _sync.Status);
        _main.RememberPlace(settings.MainWindow, SaveMainWindow);
        _main.AddTaskRequested += ShowQuickCapture;
        _main.WeekRequested += () => OpenScreen(Screen.Week);
        _main.SetCopilot(copilot);
        var contactsPage = _contactsPage = new ContactsPageViewModel(core, Clock, ContactsPageViewModel.DefaultSearchDebounce);
        if (_sync.CanOpenMail) contactsPage.UseOrgEnricher(_sync); // a fake-mail run has no address book
        contactsPage.ManageRequested += () => ShowContacts();
        _main.SetContacts(contactsPage);
        _main.CopilotRequested += () => OpenScreen(Screen.Copilot);
        _main.CopilotPasteRequested += OpenCopilotAndPaste;
        _main.SettingsRequested += ShowSettings;
        _main.UpdatesRequested += () => { ShowSettings(); _settings?.ShowUpdates(); };
        // The task page: from a Now menu item or an All tasks row. A change elsewhere refreshes it while it shows.
        var detail = _detailVm = new TaskDetailViewModel(core, Clock);
        detail.ManageCategoriesRequested += () => { ShowSettings(); _settings?.ShowCategories(); };
        detail.UseWorkspaceOpener(settings.OpenFocusOnStart ? _focusOpener : null);
        detail.UseMailOpener(mailOpener);
        detail.UseMeetingScheduler(_sync.CanOpenMail ? _sync : null); // Schedule meeting…: an unsent invite, never sent by Task
        detail.UseMailReadMarker(mailReadMarker, markReadEnabled);
        detail.UsePreview(_sync.CanOpenMail ? _sync : null);
        detail.UseSummarizer(_sync.CanOpenMail ? _sync.MailSummarizer : null, subjectOf);
        detail.UseCopilot(copilotHost); // Ask Copilot about this: one click copies a prompt; Task never calls Copilot
        _main.SetDetail(detail);
        _now.DetailRequested += id => _ = _main.ShowDetail(id);
        allTasks.DetailRequested += id => _ = _main.ShowDetail(id);
        week.DetailRequested += id => _ = _main.ShowDetail(id);
        // Today (unified Plan my day + End of day): reads the calendar, ranking, and done/carry-over state.
        var plan = _plan = new PlanViewModel(core, ct => _sync.TodayMeetingsAsync(ct), () => _rituals.Settings.EndOfDayAt, Clock,
            () => _now.EnergyLow, copyToClipboard: TaskApp.App.Copilot.PrivateClipboard.SetText,
            recordMeetingActions: PromptMeetingActionsAsync, wrapUp: endOfDay);
        plan.Closed += () => _ = _main?.SwitchTo(Screen.Now);
        plan.DetailRequested += id => _ = _main.ShowDetail(id);
        _main.SetPlan(plan);
        _main.PlanRequested += () => OpenScreen(Screen.Plan);
        // One push-to-talk (microphone + local Whisper) for the quick-capture box and the meeting prompt: one model
        // download, one recognizer. The recorder's own stop goes to both; only the one recording acts on it.
        _voice = new MeetingVoice(Dispatcher, () => { _meetingPrompt?.OnRecordingStopped(); _capture?.OnRecordingStopped(); },
            _seams.FakeVoiceWav, _seams.FakeModel);
        var clipboardExtractor = new ClipboardTaskExtractor(
            () => _sync?.Session.Host?.Generator,
            new BusyProcessGuard(),
            getOwnerName: () => _appSettings.OwnerName,
            getWorkContext: workMemory is null ? null : () => WorkContext.From(workMemory));
        _capture = new QuickCaptureWindow(
            new TaskCaptureSink(core, () => TaskApp.Ui.Settings.OwnerPreFilter.OptionsFor(_appSettings).OwnerNames),
            notSavedWhileHidden: () => _tray?.ShowWarning("Capture not saved — draft kept",
                $"Open quick capture to try again. Details are in {AppLog.Path}."),
            Clock, _voice, clipboardExtractor);

        StartMeetingPrompt(core, _sync, _now, _voice);
        _settingsTimer.Tick += (_, _) =>
        {
            try { ApplyHandEdits(); }
            catch (Exception ex) { OnTimerError("Settings file checks", _settingsTimer, ex); }
        };
        _settingsTimer.Start();

        _hotkeys = new GlobalHotkeys();
        _hotkeys.Lost += OnHotkeyLost;
        _screenCapture = new ScreenCaptureFlow(new WindowsOcrService(), new GatewayScreenCaptureSink(core), Clock);
        RegisterHotkey(HotkeySlot.QuickCapture, settings.QuickCaptureHotkey);
        RegisterHotkey(HotkeySlot.ClipboardCapture, settings.ClipboardCaptureHotkey);
        RegisterHotkey(HotkeySlot.ScreenCapture, settings.ScreenCaptureHotkey);

        // Startup problems as one balloon (several in a row replaced each other before they could be read).
        var startup = _startupWarnings ?? [];
        _startupWarnings = null;
        if (TrayNoticeQueue.Combine(startup, AppLog.Path) is { } notice) _tray.Show(notice);
        _started = true;

        var showOnboarding = problem is null && OnboardingViewModel.ShouldShowOnStartup(settings, hasExistingTasks) && !startInTray;
        if (showOnboarding) OpenOnboarding();

        // Starting Task opens its window: with only a tray icon (hidden in the overflow on Windows 11) a first launch
        // looked like nothing had happened. "--background" is for a start nobody asked for (sign-in), tray only.
        if (!startInTray) ShowMain(afterWaiting: waited);

        // Background sync starts once startup is done (or once first-run onboarding completes, so the chosen lookback applies).
        if (!showOnboarding)
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, StartSyncIfNeeded);

        // Built-in GitHub Releases updater: quiet background check after 10s when enabled and not in test mode.
        _updateClient = new GitHubReleaseUpdater();
        _updates = new UpdateViewModel(
            _updateClient,
            path => Updates.InstallerLauncher.LaunchAndShutdown(path, () => Dispatcher.BeginInvoke(Quit)),
            AppVersion.CurrentTag,
            a => Dispatcher.BeginInvoke(a));
        _updates.UpdateAvailableChanged += tag => Dispatcher.BeginInvoke(() => _main?.SetUpdateAvailable(tag));
        if (settings.CheckForUpdates && !AppPaths.Current.IsOverridden && !_seams.Any)
        {
            _startupUpdateCheck = After(TimeSpan.FromSeconds(10), () =>
            {
                if (!_quitting && _appSettings.CheckForUpdates)
                    _ = _updates.CheckQuietlyAsync();
            });
            // Left open all day: look again every 4 hours (quietly) so a new release is still noticed.
            _periodicUpdateCheck = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = UpdateCheckInterval };
            _periodicUpdateCheck.Tick += (_, _) =>
            {
                if (!_quitting && _appSettings.CheckForUpdates)
                    _ = _updates.CheckQuietlyAsync();
            };
            _periodicUpdateCheck.Start();
        }
    }

    private async void StartSyncIfNeeded()
    {
        if (_syncStarted || _sync is null || _quitting) return;
        _syncStarted = true;
        try { await _sync.StartAsync(); }
        catch (OperationCanceledException) { } // quitting: not an error
        catch (Exception ex)
        {
            AppLog.Error("sync start", ex);
            Warn("Task couldn't start mail sync", $"Restart Task to try again. Details are in {AppLog.Path}.");
        }
    }

    private void OpenOnboarding()
    {
        if (_main is null) return;
        bool? sharedEnabled = _sharedBridge?.TryRead(out var enabled) == true ? enabled : null;
        var memory = _store is { } s ? new MemoryStore(s, Clock, AppLog.Write) : null;
        var vm = _onboarding = new OnboardingViewModel(_appSettings, _focusOpener, OpenHttpsUri, CompleteOnboarding, sharedEnabled, memory);
        _main.ShowOnboarding(vm);
    }

    private void CompleteOnboarding(AppSettings updated, bool skipped)
    {
        try
        {
            ApplyHandEdits();
            var next = skipped
                ? _appSettings with { OnboardingCompleted = true }
                : _appSettings with
                {
                    OnboardingCompleted = true,
                    InitialLookbackDays = updated.InitialLookbackDays,
                    MarkOutlookReadOnTriage = updated.MarkOutlookReadOnTriage,
                    OpenFocusOnStart = updated.OpenFocusOnStart,
                };
            if (next.OpenFocusOnStart != _appSettings.OpenFocusOnStart)
                _sharedBridge?.Write(next.OpenFocusOnStart);
            _appSettings = next;
            try { SaveSettings(next); }
            catch (SettingsFileBrokenException) { }
            catch (Exception ex) { AppLog.Error("settings: save onboarding", ex); }
            finally { _settingsVm?.Reload(next); }
            ApplySettings(next);
        }
        catch (Exception ex) { AppLog.Error("onboarding: apply", ex); }

        _onboarding = null;
        _main?.HideOnboarding();
        if (_main is not null) _ = _main.SwitchTo(Screen.Now);

        if (!_syncStarted) StartSyncIfNeeded();
        else if (!skipped && _sync is not null) _ = _sync.CheckNowAsync();
    }

    private static void OpenHttpsUri(Uri uri)
    {
        if (!OnboardingViewModel.IsSafeHttpsUri(uri)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { AppLog.Error("onboarding: open link", ex); }
    }

    /// <summary>
    /// Another copy holds the single-instance name. If it answers, it gets the command ("open"; a background start
    /// only checks it is there, so it raises nothing) and this copy exits. If it doesn't (it is quitting, or hung),
    /// this copy waits for the name (<see cref="InstanceHandover.Wait"/>): it then runs, or says Task is still closing and exits. False
    /// when this copy exits.
    /// </summary>
    private bool HandOver(SingleInstance instance, bool background)
    {
        var command = background ? "ping" : "open";
        if (instance.SendToPrimary(command, attempts: 2)) { Shutdown(); return false; }
        AppLog.Write("single instance: the running copy didn't answer; waiting for it to close");
        var result = InstanceHandover.Resolve(instance.TryClaim, () => instance.SendToPrimary(command, attempts: 1),
            TimeProvider.System, System.Threading.Thread.Sleep);
        AppLog.Write($"single instance: {result}");
        if (result == InstanceStart.Primary) return true;
        if (result == InstanceStart.StillClosing && !background) ShowStillClosing();
        else Shutdown();
        return false;
    }

    /// <summary>No window or tray yet: a tray icon just for one quiet balloon, gone after a few seconds.</summary>
    private void ShowStillClosing()
    {
        try
        {
            ThemeManager.Start(this);
            _tray = TrayIcon.MessageOnly(InstanceHandover.StillClosingMenu);
            _tray.ShowGentle(InstanceHandover.StillClosingTitle, InstanceHandover.StillClosingText);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            timer.Tick += (_, _) => { timer.Stop(); Shutdown(); };
            timer.Start();
        }
        catch (Exception ex)
        {
            AppLog.Error("single instance: still-closing balloon", ex);
            Shutdown();
        }
    }

    /// <summary>Command-line switch: start in the tray without opening the window.</summary>
    public const string BackgroundArgument = "--background";

    /// <summary>Command-line switch: ask the running Task to quit, then exit (starts nothing if none runs).</summary>
    public const string QuitArgument = "--quit";

    /// <summary>The single-instance command <see cref="QuitArgument"/> sends.</summary>
    internal const string QuitCommand = "quit";

    internal static bool IsQuitRequest(string[] args) => args.Contains(QuitArgument, StringComparer.OrdinalIgnoreCase);

    private static bool IsBackgroundStart(string[] args) => args.Contains(BackgroundArgument, StringComparer.OrdinalIgnoreCase);

    /// <summary>Startup problems, collected until startup ends; null afterwards (warnings then show straight away).</summary>
    private List<TrayNotice>? _startupWarnings = [];
    private bool _started;
    private ErrorReporter? _errors;
    private ErrorReporter Errors => _errors ??= new ErrorReporter(new CrashGuard(TimeProvider.System), new ErrorOutput(this), AppLog.Path);

    private sealed class ErrorOutput(App app) : IErrorOutput
    {
        public void LogError(string context, Exception exception) => AppLog.Error(context, exception);
        public void LogLine(string line) => AppLog.Write(line);
        public void Notify(TrayNotice notice)
        {
            try { app._tray?.Show(notice); }
            catch (Exception ex) { AppLog.Error("unhandled: balloon", ex); }
        }
    }

    private void Warn(string title, string text)
    {
        AppLog.Write($"warning: {title}: {text}");
        if (_startupWarnings is { } startup) startup.Add(new TrayNotice(title, text, Warning: true));
        else _tray?.ShowWarning(title, text);
    }

    /// <summary>
    /// An exception nobody handled on the UI thread (a click handler, a timer). Once the app is up it is logged and
    /// the app keeps running, with a quiet balloon; closing without a word lost the tray icon and the shortcuts.
    /// Still fatal: during startup, errors the process can't recover from, and one that keeps coming back.
    /// </summary>
    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs args)
    {
        if (NoticeErrors.Swallow(args, ref _notice, _startFailureShown != 0, AppLog.Error)) return;
        // Logged every time (muted repeats too); one balloon per distinct error and one more if it keeps coming back.
        if (!_started || Errors.Unhandled(args.Exception) == CrashVerdict.Fatal)
        {
            // Stays unhandled, so the process ends once any notice OnFatal showed is closed.
            NoticeErrors.KeepFatal(args, error => OnFatal("dispatcher", error));
            return;
        }
        args.Handled = true;
    }

    /// <summary>A timer's tick failed. Logged and told once; only if the same error keeps coming back is the timer
    /// stopped for this session, with one notice, rather than failing on every tick for good.</summary>
    private void OnTimerError(string feature, DispatcherTimer timer, Exception ex)
    {
        if (Errors.TimerFailed(feature, ex)) timer.Stop();
    }

    /// <summary>
    /// "Any actions from …?" after a meeting: checks the calendar every 30 s on the UI thread (the read itself runs on
    /// Outlook's STA thread). Skipped during a 10-minute focus. Off from Settings (or <c>MeetingPrompt: false</c> in
    /// settings.json, picked up by <see cref="ApplyHandEdits"/>).
    /// A meeting already asked about (Add, Nothing or ignored) isn't asked about again after a restart.
    /// </summary>
    private void StartMeetingPrompt(CoreGateway core, AppSync sync, NowViewModel now, MeetingVoice voice)
    {
        var prompt = _meetingPrompt = new MeetingPromptWindow(
            new MeetingPromptViewModel(new TaskCaptureSink(core), voice, Clock));
        var scheduler = new MeetingEndScheduler();
        var watcher = _meetingWatcher = new MeetingEndWatcher(ct => sync.EndedMeetingsAsync(scheduler.Delay + scheduler.Window, ct),
            inFocus: () => now.Focus == FocusState.Running, enabled: () => _appSettings.MeetingPrompt,
            Clock, scheduler, alreadyAnswered: id => core.RunAsync(s => s.HasMeetingTask(id)),
            asked: new MeetingsAsked(MeetingsAsked.DefaultPath, Clock), show: prompt.ShowForAsync);
        prompt.IsVisibleChanged += (_, _) =>
            _tray?.SetMeetingActions(prompt.IsVisible ? () => Dispatcher.BeginInvoke(prompt.ActivateForTyping) : null);
        var checking = false;
        _meetingTimer.Tick += async (_, _) =>
        {
            if (checking) return;
            checking = true;
            try { await watcher.CheckAsync(CancellationToken.None); }
            catch (Exception ex) { OnTimerError("Meeting prompts", _meetingTimer, ex); }
            finally { checking = false; }
        };
        _meetingTimer.Start();
    }

    /// <summary>Owner clicked "Actions" on a meeting row in Plan my day: open and focus the capture prompt now.</summary>
    private async Task PromptMeetingActionsAsync(CalendarMeeting meeting)
    {
        if (_meetingWatcher is null || _meetingPrompt is null) return;
        await _meetingWatcher.PromptNowAsync(meeting);
        _meetingPrompt.ActivateForTyping();
    }

    /// <summary>Every 30 s: applies a hand edit of settings.json (see <see cref="ReadIfEditedByHand"/>).</summary>
    /// <param name="change">What the owner just changed in Task, put over the file before it is applied.</param>
    private void ApplyHandEdits(Func<AppSettings, AppSettings>? change = null)
    {
        var wasBroken = _settingsBroken is not null;
        if (ReadIfEditedByHand() is { } disk)
        {
            if (change is not null) disk = change(disk);
            // With the window open, merge into it (its unsaved changes win); it then raises Applied.
            if (_settingsVm is not null) _settingsVm.Reload(disk);
            else ApplySettings(disk);
            // The file loads again: save what the window couldn't save meanwhile (this also clears its error).
            if (wasBroken) _settingsVm?.Flush();
        }
    }

    /// <summary>Loads settings.json, trying again twice after a short pause, so a file that is locked or half
    /// written by an editor's save isn't taken as broken.</summary>
    /// <param name="retry">False for a file already known not to load: it is re-read every 30 s anyway, and
    /// the pauses would stall the UI thread each time.</param>
    /// <summary>
    /// "Reading mail… 3 left", "Pause reading mail", the tray's mark and menu. The pause is kept in settings.json, so it
    /// outlasts a restart; it is applied before sync starts, so a paused Task reads nothing on launch.
    /// </summary>
    private void StartReading(AppSync sync, AppSettings settings)
    {
        var reading = _reading = new ReadingViewModel(Clock, paused => sync.Session.ReadingPaused = paused,
            SaveReadingPause, After);
        sync.Status.UseReading(reading);
        // The same numbered snapshots the status lines get (a late one is dropped there too).
        sync.Session.StatusChanged += (status, sequence) => Dispatcher.BeginInvoke(() => reading.Update(status, sequence));
        reading.Changed += () =>
        {
            // The dot is for the model working on mail; "checking Outlook" is only in the tooltip.
            _tray?.SetResumeText(reading.ResumeMenuText);
            _tray?.SetState(reading.Phase switch
            {
                ReadingPhase.Paused => TrayState.Paused,
                ReadingPhase.Reading => TrayState.Reading,
                _ => TrayState.Normal,
            });
            ApplyTrayTooltip();
            _now?.RefreshMorningCopilot();
        };
        _tray?.UseReadingMenu(
            checkNow: () => Dispatcher.BeginInvoke(CheckMailNow),
            pause: length => Dispatcher.BeginInvoke(() => reading.Pause(length)),
            resume: () => Dispatcher.BeginInvoke(reading.Resume));
        _readingTimer.Tick += (_, _) =>
        {
            try { reading.Tick(); }
            catch (Exception ex) { OnTimerError("Mail pause", _readingTimer, ex); }
        };
        _readingTimer.Start();
        // "Until tomorrow" and the times shown use the local zone, which .NET caches: a changed clock or zone (travel,
        // daylight saving) would leave them in the old one.
        SystemEvents.TimeChanged += OnTimeChanged;
        reading.Apply(settings.ReadingPausedUntil);
    }

    private static void OnTimeChanged(object? sender, EventArgs e) => TimeZoneInfo.ClearCachedData();

    /// <summary>The tray tooltip: what Task is doing with mail while it reads or is paused, else the Now task.</summary>
    private void ApplyTrayTooltip()
    {
        var text = _reading?.TrayTooltip ?? _nowTip;
        _tray?.SetTooltip(_seams.Any ? "[test mode] " + text : text);
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread after <paramref name="delay"/>; Dispose cancels it.</summary>
    private IDisposable After(TimeSpan delay, Action action)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = delay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            action();
        };
        timer.Start();
        return new TimerHandle(timer);
    }

    private sealed class TimerHandle(DispatcherTimer timer) : IDisposable
    {
        public void Dispose() => timer.Stop();
    }

    /// <summary>Tray "Check mail now": reads Outlook now. The tray offers it only while reading isn't paused.</summary>
    private async void CheckMailNow()
    {
        try { if (_sync is not null) await _sync.Session.PollNowAsync(PipelineHost.MailSource); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLog.Error("check mail now", ex); }
    }

    /// <summary>The sent source has been started over for waiting on others: record it, so the next start reads on from the watermark.
    /// A failed save is logged; the next start then starts over again, which only moves the start to now.</summary>
    private void RecordWaitingStarted()
    {
        try
        {
            ApplyHandEdits(); // a fresh hand edit is taken first, not overwritten
            var next = _appSettings with { WaitingStartedOver = true };
            _appSettings = next;
            try { SaveSettings(next); }
            finally { _settingsVm?.Reload(next); }
        }
        catch (Exception ex) { AppLog.Error("settings: record the waiting start-over", ex); }
    }

    /// <summary>Stores the mail pause in settings.json (null: not paused) and tells an open Settings window, so its
    /// next save doesn't bring the old value back. A save that fails is the caller's to log; the pause still holds.</summary>
    internal void SaveReadingPause(DateTimeOffset? until)
    {
        // A fresh hand edit is taken first, not overwritten. It is applied with the new pause in it: the file still has the
        // old one, and applying that would undo the owner's click (ApplySettings hands it back to the reading status).
        ApplyHandEdits(disk => disk with { ReadingPausedUntil = until });
        var next = _appSettings with { ReadingPausedUntil = until };
        _appSettings = next;
        try { SaveSettings(next); }
        finally { _settingsVm?.Reload(next); }
    }

    /// <summary>Stores a change the From Copilot page made (a confirmed SharePoint host, the last paste day) in settings.json
    /// and tells an open Settings window. A save that fails throws to the page, which handles it.</summary>
    private void SaveCopilotSetting(AppSettings next)
    {
        _appSettings = next;
        try { SaveSettings(next); }
        finally
        {
            _settingsVm?.Reload(next);
            _now?.RefreshMorningCopilot();
        }
    }

    private void SaveMorningCopilotDismissed(string day)
    {
        ApplyHandEdits();
        SaveCopilotSetting(_appSettings with { MorningCopilotDismissedOn = day });
    }

    /// <summary>The owner moved, resized, maximised or restored the main window. A save that fails is logged; the window
    /// then opens next time as it last did.</summary>
    private void SaveMainWindow(WindowPlace place)
    {
        try
        {
            ApplyHandEdits(); // a fresh hand edit is taken first, not overwritten
            var next = _appSettings with { MainWindow = place };
            _appSettings = next;
            try { SaveSettings(next); }
            finally { _settingsVm?.Reload(next); }
        }
        catch (SettingsFileBrokenException) { } // already logged and shown; not once per drag
        catch (Exception ex) { AppLog.Error("settings: window size", ex); }
    }

    /// <summary>A folder walk finished (off the UI thread): a skipped folder whose entry went dead moves to the folder of its
    /// path, in settings.json and in an open Settings window, whether or not the Mail &amp; data tab is shown.</summary>
    private void RepointSkippedFolders(IReadOnlyList<SkippedFolder> listed, bool complete) =>
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                ApplyHandEdits(); // a fresh hand edit of the skip list is taken first, not overwritten
                // Settings always win: AppSync re-pointed its own copy from a background thread, which can race a Settings
                // save (e.g. the owner removed the dead entry), so its copy is set from settings whether or not they change.
                if (SkipRepoint.Apply(_appSettings.SkippedFolders, listed, complete) is not { } moved) { _sync?.UpdateMailFolders(_appSettings); return; }
                var next = _appSettings with { SkippedFolders = moved };
                _appSettings = next;
                try { SaveSettings(next); }
                finally { _settingsVm?.Reload(next); _sync?.UpdateMailFolders(next); }
            }
            catch (Exception ex) { AppLog.Error("re-point skipped folders", ex); }
        });

    private SettingsLoadResult LoadSettings(bool retry = true)
    {
        var result = _settingsStore.Load();
        for (var i = 0; retry && i < 2 && result.Problem is not null; i++)
        {
            System.Threading.Thread.Sleep(150);
            result = _settingsStore.Load();
        }
        return result;
    }

    /// <summary>The whole file, when its write time changed since Task last read or wrote it (a hand edit); else
    /// null. Task's own saves record their write time, so they never come back here. A file that doesn't load
    /// is ignored until it changes again (e.g. locked mid-save: tried again next check).</summary>
    private AppSettings? ReadIfEditedByHand()
    {
        // The time read before Load: an editor write that lands while loading is picked up next check.
        var stamp = SettingsWriteTime();
        // A broken file is read again whatever its time: a restored backup can carry the last good one.
        if (stamp == _settingsStamp && _settingsBroken is null) return null;
        var (settings, problem) = LoadSettings(retry: _settingsBroken is null);
        if (problem is not null)
        {
            // E.g. a JSON typo in a hand edit (the stamp isn't recorded, so it is read again next check). Saves are refused until it loads again (see SaveSettings).
            if (problem != _settingsBroken) AppLog.Write($"settings: hand edit not loaded: {problem}");
            _settingsBroken = problem;
            _settingsVm?.SetLoadProblem(problem); // an open Settings window says so
            return null;
        }
        _settingsBroken = null;
        _settingsVm?.SetLoadProblem(null);
        _settingsStamp = stamp;
        return KeepReplySwitchTime(settings);
    }

    /// <summary>
    /// A file loaded with "Offer Done" on and no switch-on time (turned on by a hand edit) gets now, saved at once, so a
    /// restart doesn't move it. A file from before the waiting release gets "Track what I ask others" on, once, the same way.
    /// A failed save is logged; the time still holds for this session.
    /// </summary>
    private AppSettings KeepReplySwitchTime(AppSettings settings)
    {
        var stamped = CoreSettings.WithWaitingDefault(CoreSettings.WithReplySwitchTime(settings, Clock.GetUtcNow()));
        if (ReferenceEquals(stamped, settings)) return settings;
        try { SaveSettings(stamped); }
        catch (Exception ex) { AppLog.Error("settings: keep the reply switch time", ex); }
        return stamped;
    }

    /// <summary>Why settings.json doesn't load (at startup, or after a hand edit), else null. Saves are refused
    /// meanwhile, so the owner's file is never replaced by defaults.</summary>
    private string? _settingsBroken;

    private DateTime SettingsWriteTime()
    {
        try { return System.IO.File.GetLastWriteTimeUtc(_settingsStore.Path); }
        catch (Exception) { return default; }
    }

    /// <summary>Saves from the Settings window (UI thread) and records the write time, so the 30 s check
    /// doesn't treat Task's own write as a hand edit.</summary>
    private void SaveSettings(AppSettings settings)
    {
        if (_settingsBroken is { } problem)
            throw new SettingsFileBrokenException(
                $"{problem.Replace(" Using defaults.", "")} Task won't save over it until it's fixed. Changes here work until Task closes.");
        _settingsStore.Save(settings);
        _settingsStamp = SettingsWriteTime();
    }

    /// <summary>Opens task.db in <see cref="AppPaths.DataDir"/>. If that fails (e.g. a newer app wrote it), runs on an
    /// in-memory store for this session and says so, rather than not starting.</summary>
    private TaskStore OpenStore()
    {
        var path = System.IO.Path.Combine(AppPaths.DataDir, "task.db");
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            _store = TaskStore.Open(path);
            if (_store.MigrationNote is { } note) AppLog.Write($"task.db {note}");
            return _store;
        }
        catch (Exception ex)
        {
            AppLog.Error("open store", ex);
            _storeFailed = true; // sync stays off: its queue would mark mail read while the tasks vanish on exit
            Warn("Task can't open its task list",
                $"Nothing will be saved this session. Details are in {AppLog.Path}.");
            _storeTemporary = true;
            return _store = TaskStore.InMemory();
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        _usage?.Reset(); // the window that spanned the sleep says nothing about Task
        Dispatcher.BeginInvoke(async () =>
        {
            try { if (_now is not null) await _now.RefreshAsync(); }
            catch (OperationCanceledException) { } // quitting: not an error
            catch (Exception ex) { AppLog.Error("refresh after sleep", ex); }
        });
    }

    private Action HotkeyAction(HotkeySlot slot) => slot switch
    {
        HotkeySlot.QuickCapture => OnQuickCaptureHotkey,
        HotkeySlot.ClipboardCapture => ShowClipboardCapture,
        _ => () => _screenCapture?.Start(),
    };

    /// <summary>At startup. "" means the owner turned the shortcut off.</summary>
    private void RegisterHotkey(HotkeySlot slot, string hotkey)
    {
        // Another app may own the shortcut. The tray menu still works; say so rather than failing to start.
        if (Hold(slot, hotkey) is { } problem)
            Warn("Task shortcut unavailable", $"{problem} Change it in Settings.");
    }

    /// <summary>Why the saved shortcut isn't registered, per slot (shown in the Settings window).</summary>
    private readonly Dictionary<HotkeySlot, string> _hotkeyProblems = [];

    /// <summary>
    /// Releases what <paramref name="slot"/> holds and registers <paramref name="hotkey"/> ("" leaves it off). A
    /// shortcut that breaks the rules (a hand-edited "Shift+A" or "Ctrl+C") or that Windows refuses is recorded as
    /// wanted but not held (id -1) with its reason, so it isn't retried until the wanted text changes. Returns the
    /// reason, or null.
    /// </summary>
    private string? Hold(HotkeySlot slot, string hotkey)
    {
        if (_hotkeyIds.Remove(slot, out var old) && old.Id >= 0) _hotkeys!.Unregister(old.Id);
        _hotkeyProblems.Remove(slot);
        if (hotkey.Length == 0) return null;
        var problem = HotkeyGesture.ProblemWithSaved(hotkey);
        if (problem is null)
        {
            try
            {
                _hotkeyIds[slot] = (hotkey, _hotkeys!.Register(hotkey, HotkeyAction(slot)));
                UpdateCaptureHint();
                return null;
            }
            catch (Exception ex) { problem = ex.Message; }
        }
        AppLog.Write($"hotkey: {slot} {hotkey} not registered: {problem}");
        _hotkeyIds[slot] = (hotkey, -1);
        _hotkeyProblems[slot] = problem;
        UpdateCaptureHint();
        return problem;
    }

    /// <summary>A held shortcut couldn't be registered again after a recording in Settings (another app took it
    /// meanwhile): recorded as wanted but not held, like any refused one, so the Now hint and Settings say so.</summary>
    private void OnHotkeyLost(int id, string problem)
    {
        foreach (var (slot, held) in _hotkeyIds.ToList())
        {
            if (held.Id != id) continue;
            AppLog.Write($"hotkey: {slot} {held.Text} not registered again after recording: {problem}");
            _hotkeyIds[slot] = (held.Text, -1);
            _hotkeyProblems[slot] = problem;
            UpdateCaptureHint();
            _settingsVm?.ShowHotkeyProblem(slot);
        }
    }

    /// <summary>The Now footer hint, header menu and tray menu name the quick-capture shortcut only while it is
    /// registered (off or refused: no hint).</summary>
    private void UpdateCaptureHint()
    {
        var held = _hotkeyIds.TryGetValue(HotkeySlot.QuickCapture, out var qc) && qc.Id >= 0 ? qc.Text : "";
        _main?.SetCaptureHint(held);
        _tray?.SetCaptureHint(held);
    }

    /// <summary>From the Settings window: swap one shortcut. If the new one can't be registered, the old one is
    /// registered again (the window keeps it) and the reason goes back to the window.</summary>
    private HotkeyRefusal? SwapHotkey(HotkeySlot slot, string hotkey)
    {
        if (_hotkeys is null) return new HotkeyRefusal("Shortcuts aren't running.");
        var had = _hotkeyIds.TryGetValue(slot, out var old);
        var oldText = had ? old.Text : "";
        if (Hold(slot, hotkey) is not { } problem) return null;
        if (oldText == hotkey) return new HotkeyRefusal(problem); // a retry of the saved one: stays wanted
        if (oldText.Length == 0)
        {
            _hotkeyIds.Remove(slot); // it was off and stays off
            _hotkeyProblems.Remove(slot);
            UpdateCaptureHint();
            return new HotkeyRefusal(problem);
        }
        var oldHeld = old.Id >= 0;
        if (Hold(slot, oldText) is null) return new HotkeyRefusal(problem); // the old one works again: "Kept X"
        return new HotkeyRefusal(problem, oldHeld ? OldShortcut.Lost : OldShortcut.NotHeld);
    }

    private sealed class HotkeyRegistrar(App app) : IHotkeyRegistrar
    {
        public HotkeyRefusal? TryApply(HotkeySlot slot, string hotkey) => app.SwapHotkey(slot, hotkey);
        public string? ProblemWith(HotkeySlot slot) => app._hotkeyProblems.GetValueOrDefault(slot);
    }

    /// <summary>A change from the Settings window, applied live: rituals now, owner name from the next mail check.</summary>
    private void ApplySettings(AppSettings settings)
    {
        ConfigureLocalAi(settings.LocalAiBridgeEnabled);
        var bridgeChanged = settings.OpenFocusOnStart != _appSettings.OpenFocusOnStart;
        _appSettings = settings;
        ThemeManager.SetMode(settings.Theme);
        // Shortcuts changed in the window are already registered; ones from a hand edit are registered here.
        foreach (var slot in Enum.GetValues<HotkeySlot>())
        {
            var text = slot switch
            {
                HotkeySlot.QuickCapture => settings.QuickCaptureHotkey,
                HotkeySlot.ClipboardCapture => settings.ClipboardCaptureHotkey,
                _ => settings.ScreenCaptureHotkey,
            };
            // Compared with what is wanted, held or not, so a refused hand edit isn't retried on every change.
            var wanted = _hotkeyIds.TryGetValue(slot, out var had) ? had.Text : "";
            if (text != wanted && _hotkeys is not null && Hold(slot, text) is { } problem)
                _tray?.ShowWarning("Task shortcut unavailable", $"{problem} Change it in Settings.");
        }
        if (_rituals is not null) _rituals.Settings = RitualSettingsFrom(settings, warn: false);
        _sync?.UpdateOwner(settings);
        _now?.Preview.ClearSummaryCache();
        _detailVm?.Preview.ClearSummaryCache();
        _sync?.UpdateMailFolders(settings);
        if (_sync is not null) _sync.Status.NeedsOwnAddress = settings.OwnerAddresses.Count == 0;
        _reading?.Apply(settings.ReadingPausedUntil);
        ApplyFocusBridge(settings.OpenFocusOnStart);
        if (bridgeChanged) _sharedBridge?.Write(settings.OpenFocusOnStart);
        _ = _core?.RunAsync(s => s.Options = CoreSettings.OptionsFor(settings, s.Options));
        _now?.RefreshMorningCopilot();
        UpdateCaptureHint(); // off or refused: no hint
    }

    private void ApplyFocusBridge(bool enabled)
    {
        var focusOpener = enabled ? _focusOpener : null;
        _core?.UseWorkspaceOpener(focusOpener);
        _now?.UseWorkspaceOpener(focusOpener);
        _detailVm?.UseWorkspaceOpener(focusOpener);
        SyncFocusPipeServer(enabled);
    }

    private void ApplySharedBridgeChange(bool enabled)
    {
        if (_quitting || enabled == _appSettings.OpenFocusOnStart) return;
        // A Task switch may have written a newer state while this notification waited for the dispatcher.
        if (_sharedBridge?.TryRead(out var latest) != true || latest != enabled) return;

        var disk = ReadIfEditedByHand();
        var next = (disk ?? _appSettings) with { OpenFocusOnStart = enabled };
        _appSettings = _appSettings with { OpenFocusOnStart = enabled };
        SaveSharedBridgeSetting(next);
        ApplyFocusBridge(enabled);
        if (_onboarding is not null) _onboarding.EnableFocusBridge = enabled;
        if (_settingsVm is { } vm)
        {
            vm.ReloadFromSharedBridge(enabled);
            if (disk is not null) vm.Reload(next);
        }
        else if (disk is not null)
        {
            ApplySettings(next);
        }
    }

    private void SaveSharedBridgeSetting(AppSettings settings)
    {
        try { SaveSettings(settings); }
        catch (SettingsFileBrokenException) { }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            AppLog.Error("settings: save shared focus bridge", ex);
        }
    }

    private void SyncFocusPipeServer(bool enabled)
    {
        if (AppPaths.Current.IsOverridden || !enabled || _quitting || _core is null || _now is null)
        {
            if (_focusServer is { } old)
            {
                _focusServer = null;
                old.Dispose();
            }
            return;
        }
        if (_focusServer is not null) return;
        var server = new FocusPipeServer(
            _core,
            Clock,
            work => Dispatcher.InvokeAsync(work).Task,
            id => _now.TryKeepGoing(id),
            () => IsQuitting,
            onNoteAdded: (id, text) => _now.NotifyNoteAdded(id, text),
            onSetTheme: ApplyThemeFromFocus,
            viewNameSuggester: new ViewNameSuggester(() => _sync?.Session.Host?.Generator, new BusyProcessGuard()),
            // Lazy: this runs before _sync exists at start-up, so an eager read would leave reply off all session.
            mailReplyOpenerProvider: () => _sync is { CanOpenMail: true } sync ? sync : null);
        _focusServer = server;
        server.Start();
    }

    /// <summary>Applies a theme change sent by Focus over the local pipe without echoing it back or stealing focus.</summary>
    private void ApplyThemeFromFocus(ThemeMode mode)
    {
        if (_quitting) return;
        try
        {
            ApplyHandEdits(disk => disk with { Theme = mode });
            var next = _appSettings with { Theme = mode };
            _appSettings = next;
            ThemeManager.SetMode(mode);
            try { SaveSettings(next); }
            catch (SettingsFileBrokenException) { } // already logged and shown
            catch (Exception ex) { AppLog.Error("settings: save theme from focus", ex); }
            finally { _settingsVm?.Reload(next); }
        }
        catch (Exception ex) { AppLog.Error("focus: apply theme", ex); }
    }

    private void HandleCommand(string command)
    {
        if (command == "open") ShowMain();
        else if (command == QuitCommand) Quit();
    }

    /// <summary>Set when Quit starts: the windows are closing, so nothing may open them again.</summary>
    private bool _quitting;

    /// <summary>Opens the window; on the first open of the day with something waiting, on triage.</summary>
    /// <param name="afterWaiting">This copy waited for the old one to close: Windows may not let it take the
    /// foreground by itself any more, so it is raised above the other windows for a moment.</param>
    private async void ShowMain(bool afterWaiting = false)
    {
        if (_quitting || _main is null || _core is null || _rituals is null) return;
        if (!_main.IsVisible && _main.Screen == Screen.Now)
        {
            try
            {
                var waiting = await _core.RunAsync(s => s.TriageQueue().Count);
                if (_rituals.TryClaimTriageOffer(waiting)) await _main.SwitchTo(Screen.Triage);
            }
            catch (Exception ex) { AppLog.Error("triage offer", ex); }
        }
        if (_quitting) return; // Quit started while the triage count was read
        _main.ShowAndActivate();
        if (afterWaiting && !_main.IsActive)
        {
            _main.Topmost = true;
            _main.Topmost = false;
            _main.Activate();
        }
    }

    private async void OpenScreen(Screen screen)
    {
        if (_quitting || _main is null) return;
        try
        {
            await _main.SwitchTo(screen);
            if (_quitting) return;
            _main.ShowAndActivate();
        }
        catch (OperationCanceledException) { } // quitting: not an error
        catch (Exception ex) { AppLog.Error($"open screen ({screen})", ex); }
    }

    private async void OpenCopilotAndPaste()
    {
        if (_quitting || _main is null) return;
        try
        {
            await _main.OpenCopilotAndPasteAsync();
            if (_quitting) return;
            _main.ShowAndActivate();
        }
        catch (OperationCanceledException) { } // quitting: not an error
        catch (Exception ex) { AppLog.Error("open copilot and paste", ex); }
    }

    /// <summary>Quiet tray balloon when a background scan adds newly extracted triage items (never on startup,
    /// never while active Triage is already shown, and never during TASK_DATA_DIR test runs).</summary>
    private async Task NotifyNewTriageAsync()
    {
        if (_quitting || _core is null) return;
        var ids = await _core.RunAsync(s => s.TriageQueue().Select(t => t.Id).ToList());
        var viewingActiveTriage = _main is { IsActive: true, Screen: Screen.Triage };
        if (_triageNotifier.Observe(ids, viewingActiveTriage) is { } message && !AppPaths.Current.IsOverridden)
            _tray?.ShowGentle("Task", message, () => Dispatcher.BeginInvoke(() => OpenScreen(Screen.Triage)));
    }

    /// <summary>Checked every minute. Each ritual is offered once a day by a quiet balloon; neither opens or focuses
    /// the window by itself. (Triage can also be offered by the first window open, which the owner started.)</summary>
    private async void OfferRituals()
    {
        if (_rituals is null || _core is null || _main is null) return;
        try
        {
            if (_rituals.TryClaimEndOfDay())
                _tray?.ShowGentle("End of day", "See what you got done and carry the rest to tomorrow.",
                    () => Dispatcher.BeginInvoke(() => OpenScreen(Screen.EndOfDay)));
            else if (!_main.IsVisible)
            {
                var waiting = await _core.RunAsync(s => s.TriageQueue().Count);
                if (_rituals.TryClaimTriageOffer(waiting))
                    _tray?.ShowGentle("Morning triage",
                        waiting == 1 ? "1 new thing to sort. Click when you're ready." : $"{waiting} new things to sort. Click when you're ready.",
                        () => Dispatcher.BeginInvoke(() => OpenScreen(Screen.Triage)));
            }
        }
        catch (Exception ex) { OnTimerError("Ritual reminders", _endOfDayTimer, ex); }
    }

    private RitualSettings RitualSettingsFrom(AppSettings settings, bool warn = true)
    {
        var result = new RitualSettings
        {
            OfferTriageOnFirstOpen = settings.OfferTriageOnFirstOpen,
            EndOfDayEnabled = settings.EndOfDayEnabled,
            Workdays = Workweek.Parse(settings.Workdays),
        };
        // A list with entries, none of them a day: triage and end of day would silently never come.
        if (warn && settings.Workdays.Count > 0 && result.Workdays.Count == 0)
            Warn("Workdays not understood",
                "settings.json lists workdays Task can't read (use Mon, Tue, Wed …). Triage and end of day won't be offered until you fix it in Settings.");
        if (RitualSettings.TryParseTime(settings.EndOfDayAt, out var at)) return result with { EndOfDayAt = at };
        if (warn)
            Warn("End-of-day time not understood",
                $"\"{settings.EndOfDayAt}\" isn't a time like 17:30. Using 17:30. Change it in Settings.");
        return result;
    }

    private void ShowQuickCapture() => _capture?.ShowForTyping();

    /// <summary>The shortcut only (the tray item always opens quick capture): while the meeting prompt is up and not
    /// focused it goes to the prompt, since that never takes focus by itself; pressed again, quick capture.</summary>
    private void OnQuickCaptureHotkey()
    {
        if (_meetingPrompt is { IsVisible: true, IsActive: false }) { _meetingPrompt.ActivateForTyping(); return; }
        ShowQuickCapture();
    }

    private void ShowClipboardCapture()
    {
        var origin = ForegroundWindow.DetectOrigin(); // before Task takes focus
        string text;
        try
        {
            text = Clipboard.ContainsText() ? Clipboard.GetText() : string.Empty;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Another app is holding the clipboard open; open the box empty instead.
            text = string.Empty;
        }
        _capture?.ShowForClipboard(text, origin);
    }

    private ContactsWindow? _contacts;
    private ContactsViewModel? _contactsVm;
    private ContactsPageViewModel? _contactsPage;
    private IMailOpener? _sentMailOpener;
    private AllTasksViewModel? _allTasks;
    private TaskDetailViewModel? _detailVm;

    /// <summary>Opens (or raises) Contacts. <paramref name="opener"/> becomes its owner, so closing it returns there; the
    /// main window is never one, because it hides to the tray and would take Contacts with it.</summary>
    private void ShowContacts(Window? opener = null)
    {
        if (_core is null || _store is null) return;
        if (_contacts is null)
        {
            var vm = new ContactsViewModel(_core, _store, new ContactEditor(_store, Clock, AppLog.Write));
            vm.UseMailOpener(_sentMailOpener);
            vm.OwnerSettingsRequested += () =>
            {
                // An owned window stays above its owner, so Contacts would cover the Settings it asks for.
                if (_contacts is { Owner: not null } owned) owned.Close();
                ShowSettings();
                _settings!.ShowYou();
            };
            // A merge, an undo or a delete moves or clears an All tasks filter on that contact.
            vm.FilterMoved += (from, to) => _ = _allTasks?.MoveFilterAsync(from, to);
            var window = new ContactsWindow(vm);
            if (opener is not null) window.Owner = opener;
            window.Closed += (_, _) => (_contacts, _contactsVm) = (null, null);
            window.Activated += (_, _) => _ = vm.RefreshAsync(); // new mail or a settings change since
            (_contacts, _contactsVm) = (window, vm);
            _ = vm.OpenListAsync();
            window.Show();
        }
        if (_contacts.WindowState == WindowState.Minimized) _contacts.WindowState = WindowState.Normal;
        _contacts.Activate();
    }

    private LocalAiBridgeServer? _localAi;

    private void ConfigureLocalAi(bool enabled)
    {
        bool shouldListen = enabled && !_quitting && !AppPaths.Current.IsOverridden;
        if (!shouldListen || _localAi is { IsListening: false })
        {
            _localAi?.Dispose();
            _localAi = null;
        }
        if (shouldListen && _localAi is null)
        {
            var busy = new BusyProcessGuard();
            _localAi = new LocalAiBridgeServer(() => _sync?.Session.Host?.Generator, log: AppLog.Write,
                canRun: () => _sync?.Session.Host?.CanRunModel == true && !busy.IsBusy());
        }
    }

    private SettingsWindow? _settings;
    private SettingsViewModel? _settingsVm;

    private void ShowSettings()
    {
        if (_settings is null)
        {
            // Start from the file as it is now (it may have been edited by hand since startup).
            if (ReadIfEditedByHand() is { } disk) ApplySettings(disk);
            var vm = _settingsVm = new SettingsViewModel(_appSettings, _settingsStore.Path, new HotkeyRegistrar(this),
                SaveSettings, OpenFolder, Clock, a => Dispatcher.BeginInvoke(a),
                readIfEdited: ReadIfEditedByHand, olderMail: _sync?.OlderMail,
                autostart: AppPaths.Current.IsOverridden
                    ? new FileAutostart(System.IO.Path.Combine(AppPaths.DataDir, "autostart-test.json")) // never the real Run key
                    : new TaskApp.App.Shell.RunKeyAutostart(),
                exePath: Environment.ProcessPath, openFile: OpenFile, resumeReading: () => _reading?.Resume(), modelInstall: _sync?.Status,
                subfolders: _sync is { } folders ? folders.SubfolderInfo : null,
                findOutlookAddress: _sync is { CanFindOutlookAddress: true } outlook ? outlook.FindOutlookAddressAsync : null,
                workspaceOpener: _focusOpener, core: _core, updates: _updates,
                memory: _store is { } memoryStore ? new MemoryStore(memoryStore, Clock, AppLog.Write) : null,
                workProfileDrafter: _store is not null
                    ? new WorkProfileDrafter(() => _sync?.Session.Host?.Generator, new BusyProcessGuard())
                    : null);
            vm.Applied += ApplySettings;
            // While a field records, Task's own shortcuts are released: Windows would otherwise swallow them (and
            // run them), so one Task already holds could never be picked for another action.
            foreach (var field in vm.Hotkeys)
                field.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(HotkeyField.IsRecording) && _hotkeys is not null)
                        _hotkeys.Suspended = vm.Hotkeys.Any(h => h.IsRecording);
                };
            var forgotten = false;
            void Forget()
            {
                if (forgotten) return;
                forgotten = true;
                _settings = null;
                _settingsVm = null;
                // Shortcuts first: they must come back even if the rest of the clean-up fails.
                try { if (_hotkeys is not null) _hotkeys.Suspended = false; }
                finally { vm.Dispose(); }
            }
            try
            {
                _settings = new SettingsWindow(vm, _settingsBroken);
                _settings.ContactsRequested += () => ShowContacts(_settings);
                _settings.MemoryRequested += ShowMemory;
                _settings.ExportRequested += () => ShowExport(opener: _settings);
                _settings.OnboardingRequested += () =>
                {
                    _settings?.Close();
                    OpenOnboarding();
                    _main?.ShowAndActivate();
                };
                _settings.CanExport = _core is not null && _store is not null;
                _settings.CanShowMemory = _core is not null && _store is not null;
                _settings.Closed += (_, _) =>
                {
                    Forget();
                    _now?.Preview.ClearSummaryCache();
                    _detailVm?.Preview.ClearSummaryCache();
                };
                _settings.Show();
            }
            catch (Exception)
            {
                // Don't keep a window that never opened: Settings would not open again this session.
                var broken = _settings;
                Forget();
                try { broken?.Close(); } catch (Exception) { }
                throw;
            }
        }
        if (_settings.WindowState == WindowState.Minimized) _settings.WindowState = WindowState.Normal;
        _settings.Activate();
    }

    private MemoryWindow? _memory;

    private void ShowMemory()
    {
        if (_core is null || _store is null) return;
        if (_memory is null)
        {
            var window = new MemoryWindow(new MemoryViewModel(
                _core, new MemoryStore(_store, Clock, AppLog.Write), new ContactStore(_store),
                () => _sync?.Session.Host?.InterruptLearning()));
            if (_settings is not null) window.Owner = _settings; // opened from Settings: closing returns there
            window.Closed += (_, _) =>
            {
                _memory = null;
                _ = _settingsVm?.LoadWorkMemoryAsync();
                _now?.Preview.ClearSummaryCache();
                _detailVm?.Preview.ClearSummaryCache();
            };
            window.Show();
            _memory = window;
        }
        else _ = _memory.ReloadAsync();
        if (_memory.WindowState == WindowState.Minimized) _memory.WindowState = WindowState.Normal;
        _memory.Activate();
    }

    private ExportWindow? _export;

    private ExportViewModel? _exportVm;

    /// <summary>
    /// Opens the export window, or brings it back. <paramref name="forCopilotDone"/> (Week's "Summarize for Copilot…")
    /// sets it to done tasks of the last month as a Copilot prompt, also when it was already open.
    /// </summary>
    private void ShowExport(bool forCopilotDone = false, Window? opener = null)
    {
        if (_core is null || _store is null) return;
        if (_export is null)
        {
            var files = new ExportFiles();
            var vm = new ExportViewModel(_core, files, copyToClipboard: TaskApp.App.Copilot.PrivateClipboard.SetText);
            if (forCopilotDone) vm.ApplyCopilotDonePreset();
            var window = new ExportWindow(vm, files);
            if (opener is not null) window.Owner = opener;
            window.Closed += (_, _) => { _export = null; _exportVm = null; };
            window.Show();
            _export = window;
            _exportVm = vm;
        }
        else if (forCopilotDone) _exportVm?.ApplyCopilotDonePreset();
        if (_export.WindowState == WindowState.Minimized) _export.WindowState = WindowState.Normal;
        _export.Activate();
    }

    /// <summary>Opens a file in whatever the PC uses for it (Settings > Open log); the folder if the file isn't there yet.</summary>
    private static void OpenFile(string path)
    {
        try
        {
            if (System.IO.File.Exists(path)) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            else OpenFolder(System.IO.Path.GetDirectoryName(path) ?? path);
        }
        catch (Exception ex) { AppLog.Error("settings: open file", ex); }
    }

    private static void OpenFolder(string path)
    {
        try
        {
            System.IO.Directory.CreateDirectory(path);
            System.Diagnostics.Process.Start("explorer.exe", $"\"{path}\"");
        }
        catch (Exception ex) { AppLog.Error("settings: open folder", ex); }
    }

    /// <summary>Quit started, or Windows is signing out: windows close for good, so none may hold its close.</summary>
    internal bool IsQuitting => _quitting || _sessionEnding;

    private bool _sessionEnding;
    private SessionEnd? _sessionEnd;

    /// <summary>The session really ends (not just asked): quit, within the shorter limits.</summary>
    internal void EndSession()
    {
        _sessionEnding = true;
        if (!_quitting) Quit();
    }

    /// <summary>How long an exit step may take now.</summary>
    internal TimeSpan ExitLimit(TimeSpan step) => ExitTimeouts.For(step, _sessionEnding);

    private void Quit()
    {
        // Stop answering launches first: OnExit runs only after the windows have closed, and an "open" handed over
        // in between would find no window to show (the launch then waits for this copy to close, see HandOver).
        _quitting = true;
        ConfigureLocalAi(false);
        _periodicUpdateCheck?.Stop();
        try { _instance?.StopListening(); }
        catch (Exception ex) { AppLog.Error("quit: stop listening", ex); }
        try { _focusServer?.Stop(); }
        catch (Exception ex) { AppLog.Error("quit: stop focus pipe", ex); }
        // Whatever fails on the way, the app still quits: a half-closed app would keep running with closed windows.
        try
        {
            _settings?.Close(); // saves pending changes
            _contacts?.Close(); // saves a name still being typed
            _memory?.Close();
            _export?.Close();
            if (_main is not null) { _main.AllowClose = true; _main.Close(); }
            if (_capture is not null) { _capture.AllowClose = true; _capture.Close(); }
            if (_meetingPrompt is not null) { _meetingPrompt.AllowClose = true; _meetingPrompt.Close(); }
        }
        catch (Exception ex) { AppLog.Error("quit: closing windows", ex); }
        finally { Shutdown(); }
    }

    /// <summary>Last-chance handler: log locally, then remove the tray icon so no ghost icon stays behind.
    /// The exception is left unhandled, so the process still ends.</summary>
    private void OnFatal(string source, Exception ex)
    {
        AppLog.Error($"unhandled ({source})", ex);
        try { ConfigureLocalAi(false); } catch (Exception) { }
        try { _tray?.Dispose(); } catch (Exception) { }
        try { _hotkeys?.Dispose(); } catch (Exception) { }
        try { _focusServer?.Dispose(); } catch (Exception) { }
        try { _instance?.Dispose(); } catch (Exception) { }
        // No window or tray to say it yet: without this a failed start looks like nothing happened. Once, as a
        // startup error reaches this twice (dispatcher, then appdomain).
        if (_started || Interlocked.Exchange(ref _startFailureShown, 1) != 0) return;
        // The notice runs a message loop: no timer may tick against a half-built app meanwhile.
        foreach (var timer in new[] { _endOfDayTimer, _refreshTimer, _meetingTimer, _settingsTimer, _readingTimer })
        {
            try { timer.Stop(); } catch (Exception) { }
        }
        try { ShowNotice("Task couldn't start", $"Details are in:\n{AppLog.Path}", MessageBoxImage.Error); }
        catch (Exception noticeError) { AppLog.Error("start failure message", noticeError); }
    }

    private int _startFailureShown;
    private INotice? _notice;

    /// <summary>
    /// A message that ends the start, in a panel; returns when it is closed. A stock MessageBox is the last resort: the
    /// theme or the window can't be made, or this isn't the UI thread (a fatal error can arrive on any).
    /// </summary>
    private void ShowNotice(string title, string message, MessageBoxImage icon)
    {
        void StockBox() => MessageBox.Show(message, title, MessageBoxButton.OK, icon);
        if (!Dispatcher.CheckAccess() || Dispatcher.HasShutdownStarted)
        {
            StockBox();
            return;
        }
        NoticeWindow.ShowOrFallBack(
            () =>
            {
                ThemeManager.Apply(Resources); // may run before ThemeManager.Start: without it the text has no colour
                var window = new NoticeWindow(title, message);
                _notice = window;
                return window;
            },
            StockBox, ex => AppLog.Error("start-up notice", ex));
        _notice = null;
    }

    /// <summary>
    /// One "usage:" line in app.log every 10 minutes (CPU idle vs busy, memory). Not on test runs (fake mail, fake model,
    /// TASK_NOW): their CPU says nothing about the real model. AppLog stays silent when logging is off.
    /// </summary>
    private void StartUsageLog()
    {
        if (_seams.Any) return;
        try
        {
            var meter = _usage = new UsageMeter(new CurrentProcessStats(), TimeProvider.System, AppLog.Write,
                () => _sync?.Session.Host?.ModelInMemory == true);
            meter.Start();
            BusyActivity.Meter = meter;
        }
        catch (Exception ex) { AppLog.Error("usage log", ex); }
    }

    /// <summary>Windows asks to sign out or shut down, which can still be cancelled: save the Settings window's pending
    /// changes, say yes and stay open. <see cref="SessionEnd"/> quits when the session does end.</summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        FlushSettings();
        base.OnSessionEnding(e);
        if (e.Cancel) return;
        // Cancel only stops WPF's own Shutdown() here: Windows already has the yes. If it couldn't be given (or Task is
        // still starting), WPF answers yes and quits now.
        if (_sessionEnd is not null && SessionEnd.AgreeAndStay()) e.Cancel = true;
        else _sessionEnding = true;
    }

    private void FlushSettings()
    {
        try { _settingsVm?.Flush(); }
        catch (Exception ex) { AppLog.Error("settings: flush on exit", ex); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Stop answering launches first: a Task started from now on knows this one is closing (and waits for it, or
        // says so) instead of handing "open" to a copy that will never show its window.
        try { _instance?.StopListening(); }
        catch (Exception ex) { AppLog.Error("exit: stop listening", ex); }
        _quitting = true;
        ConfigureLocalAi(false);
        _sharedBridgeWatcher?.Dispose();
        _sharedBridgeWatcher = null;
        var focusServer = _focusServer;
        _focusServer = null;
        if (focusServer is not null)
        {
            try
            {
                var pipeLimit = ExitLimit(FocusPipeServer.DefaultStopTimeout);
                if (!focusServer.StopAsync(pipeLimit).GetAwaiter().GetResult())
                    AppLog.Write($"exit: focus pipe server was still stopping after {pipeLimit.TotalSeconds} s; closing anyway");
            }
            catch (Exception ex) { AppLog.Error("exit: stop focus pipe", ex); }
            finally { focusServer.Dispose(); }
        }
        if (!_sessionEnding && _appSettings.OpenFocusOnStart && _focusOpener is { } focusOpener && _now is { Focus: not FocusState.Idle, TopId: { } focusedId })
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
                Task.Run(() => focusOpener.SendTaskStateAsync(new TaskStateUpdate(TaskStateKind.Idle, focusedId), cts.Token))
                    .Wait(TimeSpan.FromMilliseconds(250));
            }
            catch (Exception ex) { AppLog.Error("exit: focus idle state", ex); }
        }
        try
        {
            FlushSettings();
            // Stopping sync and the model can take several seconds. Take the icon away first, so Quit is seen to
            // work. The single-instance name is kept until the store is closed, so a second Task never runs a
            // second sync next to the one still finishing.
            _tray?.Dispose();
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.TimeChanged -= OnTimeChanged;
            _refreshTimer.Stop();
            ThemeManager.Stop();
            _endOfDayTimer.Stop();
            _meetingTimer.Stop();
            _settingsTimer.Stop();
            _readingTimer.Stop();
            _startupUpdateCheck?.Dispose();
            _startupUpdateCheck = null;
            _periodicUpdateCheck?.Stop();
            _periodicUpdateCheck = null;
            _updateClient?.Dispose();
            _updateClient = null;
            _hotkeys?.Dispose();
            try { _voice?.DisposeAsync().AsTask().Wait(ExitLimit(ExitTimeouts.Speech)); }
            catch (Exception ex) { AppLog.Error("exit: speech stop", ex); }
            // The partial window's usage line, while the model is still loaded.
            try { _usage?.Dispose(); }
            catch (Exception ex) { AppLog.Error("exit: usage log", ex); }
            BusyActivity.Meter = null;
            // Stop sync first (it writes tasks), then release the model, the queue and Outlook's COM objects.
            _now?.Preview.Dispose();
            _triage?.Dispose();
            _detailVm?.Preview.Dispose();
            _contactsPage?.Dispose();
            var syncStopped = true;
            try
            {
                var limit = ExitLimit(ExitTimeouts.Sync);
                if (_sync is not null && !_sync.StopAsync(ExitTimeouts.DrainFor(_sessionEnding)).AsTask().Wait(limit))
                {
                    syncStopped = false;
                    AppLog.Write($"exit: sync was still stopping after {limit.TotalSeconds} s; closing anyway");
                }
            }
            catch (Exception ex)
            {
                syncStopped = false;
                AppLog.Error("exit: sync stop", ex);
            }
            // Let a capture that is still being saved finish before the store closes.
            var writes = ExitLimit(ExitTimeouts.PendingWrites);
            if (_core?.WaitForPendingWork(writes) == false)
                AppLog.Write($"exit: a task write was still running after {writes.TotalSeconds} s; closing anyway");
            if (syncStopped)
                _store?.Dispose();
            else
                AppLog.Write("exit: skipping store dispose because background sync is still running");
        }
        catch (Exception ex) { AppLog.Error("exit", ex); }
        finally
        {
            // Whatever failed above, let go of the name: otherwise no Task starts again until this process is gone.
            try { _instance?.Dispose(); }
            catch (Exception ex) { AppLog.Error("exit: single instance", ex); }
            base.OnExit(e);
        }
    }
}
