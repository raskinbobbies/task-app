using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Ui.Memory;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Sync;
using TaskApp.Ui.Updates;

namespace TaskApp.Ui.Settings;

public enum HotkeySlot { QuickCapture, ClipboardCapture, ScreenCapture }

/// <summary>One confirmed SharePoint host in Settings, with its Remove button.</summary>
public sealed record TenantHostRow(string Host)
{
    public string SpokenRemove => "Remove " + Host;
    public string AutomationId => "Settings.CopilotHosts.Remove." + Host;
}

/// <summary>One custom task category row in Settings, supporting inline rename and delete.</summary>
public sealed class CategoryRow(Guid id, string name) : Observable
{
    private string _name = name;
    private bool _isRenaming;
    private string _editName = name;

    public Guid Id { get; } = id;
    public string Name => _name;
    internal void UpdateName(string name)
    {
        if (Set(ref _name, name, nameof(Name)))
        {
            Raise(nameof(SpokenRename));
            Raise(nameof(SpokenDelete));
        }
        if (!_isRenaming) EditName = name;
    }
    public bool IsRenaming { get => _isRenaming; set { if (Set(ref _isRenaming, value)) Raise(nameof(IsNotRenaming)); } }
    public bool IsNotRenaming => !_isRenaming;
    public string EditName { get => _editName; set => Set(ref _editName, value ?? string.Empty); }
    public string SpokenRename => $"Rename {Name}";
    public string SpokenDelete => $"Delete {Name}";
    public string DeleteAutomationId => $"Settings.Categories.Delete.{Id:N}";
    public string RenameAutomationId => $"Settings.Categories.Rename.{Id:N}";
}

/// <summary>One owner/pinned work-memory topic chip on Settings → You (Usually mine / Usually not mine).</summary>
public sealed record WorkTopicChip(Guid Id, string Topic, MemoryKind Kind)
{
    public string SpokenRemove => $"Remove {Topic}";
    public string RemoveAutomationId => $"Settings.WorkMemory.Remove.{Id:N}";
}

/// <summary>The Settings tabs, in the order of the left nav rail (<see cref="SettingsViewModel.SelectedTabIndex"/> is the
/// number).</summary>
public enum SettingsTab { General, Categories, Shortcuts, You, Mail, ModelAndData, UpdatesAndSetup }

/// <summary>Thrown by the save callback when settings.json no longer parses (a hand edit with a typo), so the window
/// doesn't write over it. The message is shown as is.</summary>
public sealed class SettingsFileBrokenException(string message) : IOException(message);

/// <summary>What happened to the old shortcut when a new one was refused.</summary>
public enum OldShortcut
{
    /// <summary>Still registered (or the slot was off and stays off).</summary>
    Kept,
    /// <summary>It was registered, and couldn't be registered again: the slot is off.</summary>
    Lost,
    /// <summary>It wasn't registered before either (another app holds it, or a hand edit broke the rules).</summary>
    NotHeld,
}

/// <summary>Why a new shortcut wasn't registered, and what became of the old one.</summary>
public sealed record HotkeyRefusal(string Reason, OldShortcut Old = OldShortcut.Kept);

/// <summary>Registers global shortcuts for the Settings window (the Windows half lives in the app).</summary>
public interface IHotkeyRegistrar
{
    /// <summary>Swaps <paramref name="slot"/> to <paramref name="hotkey"/> ("" turns it off). On failure the old
    /// shortcut is registered again if it can be, and the result says why; null means it worked.</summary>
    HotkeyRefusal? TryApply(HotkeySlot slot, string hotkey);

    /// <summary>Why the saved shortcut for <paramref name="slot"/> isn't working (refused at startup or after a hand
    /// edit of settings.json), or null.</summary>
    string? ProblemWith(HotkeySlot slot);
}

/// <summary>
/// The Settings window. Every change applies straight away (<see cref="Applied"/>) and is saved after a short pause
/// (<see cref="Flush"/> saves at once, e.g. when the window closes). Nothing here needs a restart.
/// </summary>
public sealed class SettingsViewModel : Observable, IDisposable
{
    public static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(600);

    private readonly Action<AppSettings> _save;
    private readonly TimeProvider _clock;
    private readonly Action<Action> _post;
    private readonly ModelSpec _model;
    private readonly Func<CancellationToken, Task<string?>> _findModel;
    private readonly object _gate = new();
    private ITimer? _saveTimer;
    private bool _dirty;
    private AppSettings _current, _baseline;
    private readonly Func<AppSettings?>? _readIfEdited;
    private string? _saveError, _outlookAddressNote;
    private readonly Action? _resumeReading;
    private IReadOnlyList<TimeChoice>? _endOfDayChoices;
    private readonly Func<CancellationToken, Task<string?>>? _findOutlookAddress;
    private SettingsTab _selectedTab;
    private string _modelStatus = "Checking…";
    private string _modelPath = "Checking…";
    private bool _modelInstalled;
    private readonly StatusViewModel? _install;
    private bool? _fileFound;
    private string? _foundPath;
    private readonly IWorkspaceOpener? _workspaceOpener;
    private readonly CoreGateway? _core;
    private readonly MemoryStore? _memory;
    private readonly IWorkProfileDrafter? _workProfileDrafter;
    private string _newCategoryName = string.Empty;
    private string? _categoryError;
    private Guid? _roleNoteId;
    private string _myRole = string.Empty;
    private string _savedRole = string.Empty;
    private string _newUsuallyMine = string.Empty;
    private string _newUsuallyNotMine = string.Empty;
    private string? _workMemoryError;
    private int _totalMemoryNotes;
    private int _workMemorySeq;
    private bool _isDraftingWorkProfile;
    private string? _draftedRole;
    private string? _workProfileDraftNote;
    private CancellationTokenSource? _draftCts;

    public SettingsViewModel(AppSettings settings, string settingsPath, IHotkeyRegistrar hotkeys,
        Action<AppSettings> save, Action<string> openFolder, TimeProvider clock, Action<Action>? post = null,
        ModelSpec? model = null, Func<CancellationToken, Task<string?>>? findModel = null,
        Func<AppSettings?>? readIfEdited = null, OlderMailReader.ReadBack? readOlderMail = null,
        IAutostartRegistry? autostart = null, string? exePath = null, Action<string>? openFile = null,
        string? logPath = null, Func<CancellationToken, Task<string?>>? findOutlookAddress = null,
        Action? resumeReading = null, StatusViewModel? modelInstall = null, Func<SubfolderView?>? subfolders = null,
        OlderMailReader? olderMail = null, bool? showTrackWaiting = null, IWorkspaceOpener? workspaceOpener = null,
        CoreGateway? core = null, UpdateViewModel? updates = null, MemoryStore? memory = null,
        IWorkProfileDrafter? workProfileDrafter = null)
    {
        _workspaceOpener = workspaceOpener;
        _core = core;
        _memory = memory;
        _workProfileDrafter = workProfileDrafter;
        Updates = updates ?? new UpdateViewModel(new NoOpUpdateClient(), _ => false, AppVersion.CurrentTag, post);
        Updates.PropertyChanged += OnUpdatesChanged;
        ShowTrackWaiting = showTrackWaiting ?? WaitingSwitch.Shown;
        // The app's reader outlives this window; without one (tests) the window has a reader of its own.
        ReadOlder = olderMail is not null ? new ReadOlderMailViewModel(olderMail) : new ReadOlderMailViewModel(readOlderMail, post);
        SignIn = new SignInStartViewModel(autostart, exePath ?? "", post);
        SignIn.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(SignIn.HasProblem)) Raise(nameof(GeneralHasProblem)); };
        _current = _baseline = settings;
        ReadOlder.Paused = settings.ReadingPausedUntil is not null;
        _readIfEdited = readIfEdited;
        _save = save;
        _clock = clock;
        _post = post ?? (a => a());
        _model = model ?? ModelCatalog.Default;
        _findModel = findModel ?? (ct => ModelInstaller.FindInstalledAsync(_model, cancellationToken: ct));
        _install = modelInstall;
        if (_install is not null) _install.PropertyChanged += OnInstallChanged;
        ModelButton = _install is null ? null : new ModelButtonCommand(_install, clock);
        SettingsPath = settingsPath;
        DataFolder = Path.GetDirectoryName(settingsPath) ?? settingsPath;
        ModelFolder = Path.GetDirectoryName(ModelInstaller.PathFor(_model)) ?? ModelInstaller.DefaultDirectory;
        Hotkeys =
        [
            new(this, hotkeys, HotkeySlot.QuickCapture, "Quick capture", settings.QuickCaptureHotkey),
            new(this, hotkeys, HotkeySlot.ClipboardCapture, "Clipboard capture", settings.ClipboardCaptureHotkey),
            new(this, hotkeys, HotkeySlot.ScreenCapture, "Screen capture", settings.ScreenCaptureHotkey),
        ];
        _resumeReading = resumeReading;
        Subfolders = new SubfoldersViewModel(this, subfolders);
        Workdays = Workweek.Days.Select(d => new WorkdayToggle(this, d)).ToList();
        ResumeReading = new AsyncCommand(() => { _resumeReading?.Invoke(); return Task.CompletedTask; });
        RemoveCopilotHost = new AsyncCommand(p => { if (p is TenantHostRow row) SetCopilotHosts(_current.CopilotTenantHosts.Where(h => h != row.Host).ToList()); return Task.CompletedTask; });
        RebuildCopilotHosts(settings.CopilotTenantHosts);
        _findOutlookAddress = findOutlookAddress;
        OwnAddresses = new ChipList(a => LooksLikeAddress(a) ? null : $"Not a mail address: {a}", clean: AddressInAngles);
        OtherNames = new ChipList(note: n => OwnerPreFilter.IsTooShort(n) ? OwnerPreFilter.TooShortNote : null);
        OwnAddresses.SetValues(settings.OwnerAddresses);
        OtherNames.SetValues(settings.OwnerAliases);
        OwnAddresses.ValuesChanged += () =>
        {
            if (!OwnAddresses.Values.SequenceEqual(_current.OwnerAddresses, StringComparer.OrdinalIgnoreCase))
            {
                // Without an address Task can't tell which sent mail is the owner's: the switch shows off and tracking stays off
                // (CanTrackWaiting) while none is left. The stored choice is kept, so it is on again when an address comes back.
                Change(_current with { OwnerAddresses = OwnAddresses.Values });
            }
            Raise(nameof(NoAddressNote));
            Raise(nameof(TrackWaiting));
            Raise(nameof(CanTrackWaiting));
            Raise(nameof(TrackWaitingNote));
        };
        OtherNames.ValuesChanged += () =>
        {
            if (!OtherNames.Values.SequenceEqual(_current.OwnerAliases, StringComparer.OrdinalIgnoreCase))
                Change(_current with { OwnerAliases = OtherNames.Values });
        };
        OwnAddresses.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ChipList.HasProblem)) Raise(nameof(YouHasProblem)); };
        UseOutlookAddress = new AsyncCommand(UseOutlookAddressAsync, () => _findOutlookAddress is not null);
        OpenDataFolder = new AsyncCommand(() => { openFolder(DataFolder); return Task.CompletedTask; });
        OpenModelFolder = new AsyncCommand(() => { openFolder(ModelFolder); return Task.CompletedTask; });
        LogPath = logPath ?? AppLogFile.DefaultPath;
        // Without a way to open a file, open the folder the log is in.
        OpenLog = new AsyncCommand(() =>
        {
            if (openFile is not null) openFile(LogPath);
            else openFolder(Path.GetDirectoryName(LogPath) ?? LogPath);
            return Task.CompletedTask;
        });
        AddCategoryCommand = new AsyncCommand(() => AddCategoryAsync(), () => _core is not null && !string.IsNullOrWhiteSpace(_newCategoryName));
        StartRenameCategoryCommand = new AsyncCommand(p => { StartRename(p as CategoryRow); return Task.CompletedTask; });
        SaveRenameCategoryCommand = new AsyncCommand(p => p is CategoryRow r ? RenameCategoryAsync(r.Id, r.EditName) : Task.CompletedTask);
        CancelRenameCategoryCommand = new AsyncCommand(p => { if (p is CategoryRow r) { r.EditName = r.Name; r.IsRenaming = false; CategoryError = null; } return Task.CompletedTask; });
        DeleteCategoryCommand = new AsyncCommand(p => p is CategoryRow r ? DeleteCategoryAsync(r.Id) : Task.CompletedTask);
        AddUsuallyMineCommand = new AsyncCommand(() => AddWorkTopicAsync(MemoryKind.Work), () => _memory is not null && !string.IsNullOrWhiteSpace(_newUsuallyMine));
        AddUsuallyNotMineCommand = new AsyncCommand(() => AddWorkTopicAsync(MemoryKind.NotMine), () => _memory is not null && !string.IsNullOrWhiteSpace(_newUsuallyNotMine));
        RemoveWorkTopicCommand = new AsyncCommand(p => p is WorkTopicChip chip ? RemoveWorkTopicAsync(chip.Id) : Task.CompletedTask);
        DraftWorkProfileCommand = new AsyncCommand(DraftWorkProfileAsync, () => CanDraftWorkProfile);
        ApplyWorkProfileDraftCommand = new AsyncCommand(ApplyWorkProfileDraftAsync, () => HasWorkProfileDraft && !IsDraftingWorkProfile);
        DismissWorkProfileDraftCommand = new AsyncCommand(() => { DismissWorkProfileDraft(); return Task.CompletedTask; }, () => HasWorkProfileDraft);
    }

    /// <summary>Why settings.json doesn't load, in the words the window shows above the tabs; null when it loaded.
    /// While it is set, Task won't save, so the "saves automatically" line is hidden.</summary>
    public string? LoadProblem { get; private set; }

    /// <summary>Why the file doesn't load (null if it does): set before the window shows, and again when that changes.</summary>
    public void SetLoadProblem(string? reason)
    {
        LoadProblem = reason is null ? null : $"{reason.Replace(" Using defaults.", "")} Task won't save over it until it's fixed.";
        Raise(nameof(LoadProblem));
        Raise(nameof(ShowAutoSaveNote));
    }

    /// <summary>False while the file didn't load or the last save failed: the line would say the opposite of the
    /// message above it.</summary>
    public bool ShowAutoSaveNote => LoadProblem is null && !HasSaveError;

    /// <summary>The line under the tabs: there is no Save button, so say that changes are kept.</summary>
    public const string AutoSaveNote = "Changes save automatically.";

    /// <summary>The save error. No file name: the Open data folder link next to it shows where the file is.</summary>
    public const string SaveFailedText = "Couldn't save your settings. Changes work until Task closes.";

    /// <summary>Under the model name: when the model runs. Mail never leaves the PC either way.</summary>
    public const string ModelNote = "Reads mail when the laptop is plugged in, or after a few idle minutes. Never goes online.";

    /// <summary>What the Data section says the folder holds.</summary>
    public const string DataNote = "Your tasks, mail queue and settings. Everything stays on this PC.";

    /// <summary>Raised on every accepted change with the new settings, so the app can apply them live.</summary>
    public event Action<AppSettings>? Applied;

    public AppSettings Current => _current;

    public IReadOnlyList<HotkeyField> Hotkeys { get; }

    /// <summary>The tab showing. Settings opens on General; the window keeps the choice while it is open.</summary>
    public SettingsTab SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (!Set(ref _selectedTab, value)) return;
            Raise(nameof(SelectedTabIndex));
            if (value == SettingsTab.Mail) Subfolders.Refresh(); // the listing may have come since the window opened
            if (value == SettingsTab.You) _ = LoadWorkMemoryAsync();
        }
    }

    /// <summary>The same, as the tab strip's index (bound two-way; a value out of range is ignored).</summary>
    public int SelectedTabIndex
    {
        get => (int)_selectedTab;
        set { if (Enum.IsDefined((SettingsTab)value)) SelectedTab = (SettingsTab)value; }
    }

    /// <summary>A field on the tab shows an error, which the owner can't see from another tab: the tab strip marks it.</summary>
    public bool GeneralHasProblem => EndOfDayError is not null || SignIn.HasProblem;
    public bool ShortcutsHasProblem => Hotkeys.Any(h => !string.IsNullOrEmpty(h.Error));
    public bool YouHasProblem => OwnAddresses.HasProblem;
    public string? UpdatesTabBadge => Updates.HasUpdate ? "Update" : null;

    internal void RaiseShortcutsProblem() => Raise(nameof(ShortcutsHasProblem));

    /// <summary>"Read older mail": queue the last N days of unseen mail (a one-off action, not a saved setting).</summary>
    public ReadOlderMailViewModel ReadOlder { get; }

    /// <summary>"Start Task in the tray when I sign in": reads and writes the Run value, not settings.json.</summary>
    public SignInStartViewModel SignIn { get; }

    /// <summary>In-app GitHub Releases updater state and actions.</summary>
    public UpdateViewModel Updates { get; }

    public bool LocalAiBridgeEnabled
    {
        get => _current.LocalAiBridgeEnabled;
        set
        {
            if (value == _current.LocalAiBridgeEnabled) return;
            Change(_current with { LocalAiBridgeEnabled = value });
            Raise();
        }
    }

    /// <summary>Quietly check GitHub Releases for updates after startup.</summary>
    public bool CheckForUpdates
    {
        get => _current.CheckForUpdates;
        set
        {
            if (value == _current.CheckForUpdates) return;
            Change(_current with { CheckForUpdates = value });
            Raise();
        }
    }

    /// <summary>The app lost a saved shortcut outside this window's own changes (another app took it while a
    /// field was recording): show why on its field.</summary>
    public void ShowHotkeyProblem(HotkeySlot slot) => Hotkeys.FirstOrDefault(h => h.Slot == slot)?.ShowRegistrationProblem();

    /// <summary>Match Windows, Light, or Dark. Windows high contrast always wins.</summary>
    public ThemeMode Theme
    {
        get => _current.Theme;
        set
        {
            if (value == _current.Theme || !Enum.IsDefined(value)) return;
            Change(_current with { Theme = value });
            RaiseTheme();
            if (_current.OpenFocusOnStart && _workspaceOpener is { } opener)
                PushTheme(opener, value);
        }
    }

    private static void PushTheme(IWorkspaceOpener opener, ThemeMode theme) =>
        _ = Task.Run(() => opener.SendThemeAsync(theme, CancellationToken.None)).ContinueWith(
            t => UiLog.Error("focus: set-theme", t.Exception!.GetBaseException()),
            TaskContinuationOptions.OnlyOnFaulted);

    public bool IsThemeSystem { get => Theme == ThemeMode.System; set { if (value) Theme = ThemeMode.System; } }
    public bool IsThemeLight { get => Theme == ThemeMode.Light; set { if (value) Theme = ThemeMode.Light; } }
    public bool IsThemeDark { get => Theme == ThemeMode.Dark; set { if (value) Theme = ThemeMode.Dark; } }

    private void RaiseTheme()
    {
        Raise(nameof(Theme));
        Raise(nameof(IsThemeSystem));
        Raise(nameof(IsThemeLight));
        Raise(nameof(IsThemeDark));
    }

    public bool OfferTriageOnFirstOpen
    {
        get => _current.OfferTriageOnFirstOpen;
        set
        {
            if (value == _current.OfferTriageOnFirstOpen) return;
            Change(_current with { OfferTriageOnFirstOpen = value });
            Raise();
        }
    }

    public bool MorningCopilotCheckIn
    {
        get => _current.MorningCopilotCheckIn;
        set
        {
            if (value == _current.MorningCopilotCheckIn) return;
            Change(_current with { MorningCopilotCheckIn = value });
            Raise();
        }
    }

    public const string MorningCopilotCheckInLabel = "Daily Copilot check-in";
    public const string MorningCopilotCheckInHelp = "Show a quiet once-a-day banner on Now to copy the daily Copilot prompt while Outlook scans.";

    /// <summary>"Offer Done when I reply to a task": reads only the subjects, times and threads of the owner's sent mail.</summary>
    public bool OfferDoneOnReply
    {
        get => _current.OfferDoneOnReply;
        set
        {
            if (value == _current.OfferDoneOnReply) return;
            Change(_current with { OfferDoneOnReply = value, OfferDoneOnReplySince = value ? _clock.GetUtcNow() : null });
            Raise();
        }
    }

    /// <summary>The switch is in Settings at all (<see cref="WaitingSwitch.Shown"/>).</summary>
    public bool ShowTrackWaiting { get; }

    /// <summary>"Track what I ask others": sent mail with an ask becomes a task waiting on that person. Can't go on
    /// without an address of the owner's; takes effect the next time Task starts.</summary>
    public bool TrackWaiting
    {
        get => _current.TrackWaiting && CanTrackWaiting;
        set
        {
            if (value == TrackWaiting) return;
            if (value && !CanTrackWaiting)
            {
                Raise(); // a click checked the switch itself: put it back
                return;
            }
            Change(_current with { TrackWaiting = value });
            Raise();
            Raise(nameof(TrackWaitingNote));
        }
    }

    public bool CanTrackWaiting => OwnAddresses.Values.Count > 0;

    public const string TrackWaitingLabel = "Track what I ask others";
    public const string TrackWaitingNeedsAddress = "Add your mail address on the You tab first, so Task knows which sent mail is yours.";
    public const string TrackWaitingHelp = "Reads your sent mail on this device to see who you asked for what. Turning it on or off takes effect the next time Task starts.";
    public string TrackWaitingNote => CanTrackWaiting ? TrackWaitingHelp : TrackWaitingNeedsAddress;

    public const string OfferDoneOnReplyLabel = "Offer Done when I reply to a task";
    public const string OfferDoneOnReplyHelp = "Reads only subjects, times and threads of your sent mail.";

    /// <summary>Opt-in: mark the source Outlook email as Read when the owner triages or acts on a task.</summary>
    public bool MarkOutlookReadOnTriage
    {
        get => _current.MarkOutlookReadOnTriage;
        set
        {
            if (value == _current.MarkOutlookReadOnTriage) return;
            Change(_current with { MarkOutlookReadOnTriage = value });
            Raise();
        }
    }

    public const string MarkOutlookReadOnTriageLabel = "Mark email as read in Outlook";
    public const string MarkOutlookReadOnTriageHelp = "When you Keep, Tomorrow, Done, Dismiss, or Not for me a task, also mark its Outlook email as read.";

    /// <summary>"Remind me to wrap up at": off means no end-of-day balloon (the time still tells Task what "by EOD" means).</summary>
    public bool EndOfDayEnabled
    {
        get => _current.EndOfDayEnabled;
        set
        {
            if (value == _current.EndOfDayEnabled) return;
            Change(_current with { EndOfDayEnabled = value });
            Raise();
        }
    }

    public const string EndOfDayLabel = "Remind me to wrap up at";
    public const string EndOfDayHelp = "The time also sets what “by EOD” in a mail means, even with the reminder off.";

    /// <summary>How times print in the drop-down; the PC's format unless a test says otherwise.</summary>
    public CultureInfo Culture { get; init; } = CultureInfo.CurrentCulture;

    /// <summary>The end-of-day times offered: every 15 minutes, in the PC's format. A saved time between two steps
    /// (a hand edit) is listed too, so the box never shows a time that isn't the saved one.</summary>
    public IReadOnlyList<TimeChoice> EndOfDayChoices => _endOfDayChoices ??= BuildEndOfDayChoices();

    private List<TimeChoice> BuildEndOfDayChoices()
    {
        var times = Enumerable.Range(0, 96).Select(i => new TimeOnly(i / 4, i % 4 * 15)).ToList();
        if (!times.Contains(EndOfDayTime)) times = [.. times.Append(EndOfDayTime).Order()];
        return times.Select(t => new TimeChoice(t, t.ToString("t", Culture))).ToList();
    }

    /// <summary>The saved end-of-day time; 17:30 while the file holds something that isn't a time (see
    /// <see cref="EndOfDayError"/>).</summary>
    public TimeOnly EndOfDayTime
    {
        get => RitualSettings.TryParseTime(_current.EndOfDayAt, out var at) ? at : new RitualSettings().EndOfDayAt;
        set
        {
            var text = value.ToString("HH:mm", CultureInfo.InvariantCulture);
            if (text == _current.EndOfDayAt) return;
            Change(_current with { EndOfDayAt = text });
            RaiseEndOfDay();
        }
    }

    /// <summary>Only for a settings.json that holds an end-of-day time that isn't one (a hand edit): picking a time
    /// replaces it.</summary>
    public string? EndOfDayError => RitualSettings.TryParseTime(_current.EndOfDayAt, out _) ? null
        : $"“{_current.EndOfDayAt}” isn't a time. Task uses {new RitualSettings().EndOfDayAt.ToString("t", Culture)} until you pick one.";

    private void RaiseEndOfDay()
    {
        // The list changes only when a time between two steps comes or goes; replacing it would clear the box's selection.
        if (_endOfDayChoices is not null)
        {
            var fresh = BuildEndOfDayChoices();
            if (!fresh.Select(c => c.Time).SequenceEqual(_endOfDayChoices.Select(c => c.Time)))
            {
                _endOfDayChoices = fresh;
                Raise(nameof(EndOfDayChoices));
            }
        }
        Raise(nameof(EndOfDayTime));
        Raise(nameof(EndOfDayError));
        Raise(nameof(GeneralHasProblem));
    }

    /// <summary>Monday to Sunday: the days morning triage and the end-of-day balloon come on.</summary>
    public IReadOnlyList<WorkdayToggle> Workdays { get; }

    public const string WorkdaysLabel = "Workdays";
    public const string WorkdaysHelp = "Morning triage and the end-of-day reminder come only on these days.";
    public const string NoWorkdaysText = "No day is on, so Task won't offer triage or the end-of-day reminder.";

    /// <summary>Shown while every day is off.</summary>
    public string? WorkdaysNote => Workdays.Any(d => d.IsOn) ? null : NoWorkdaysText;

    internal bool IsWorkday(DayOfWeek day) => Workweek.Parse(_current.Workdays).Contains(day);

    internal void SetWorkday(DayOfWeek day, bool on)
    {
        var days = Workweek.Parse(_current.Workdays).ToHashSet();
        if (!(on ? days.Add(day) : days.Remove(day))) return;
        Change(_current with { Workdays = Workweek.Names(days) });
        Raise(nameof(WorkdaysNote));
    }

    /// <summary>"Mail reading is paused until 14:00." while paused, else <see cref="NotPausedText"/>.</summary>
    public string PauseText => _current.ReadingPausedUntil is not { } until ? NotPausedText
        : until == ReadingViewModel.UntilResumed ? "Mail reading is paused until you resume it."
        : $"Mail reading is paused until {ReadingViewModel.PauseEnd(until, _clock.GetUtcNow(), _clock.LocalTimeZone, Culture)}.";

    public bool IsReadingPaused => _current.ReadingPausedUntil is not null;

    /// <summary>Shown while reading isn't paused: where the pause is.</summary>
    public const string NotPausedText = "Mail reading is on. To pause it, use the tray icon's menu or the … menu on Now.";

    public ICommand ResumeReading { get; }

    /// <summary>"Also read subfolders of my Inbox" and its skip list.</summary>
    public SubfoldersViewModel Subfolders { get; }

    public bool ReadSubfolders
    {
        get => _current.ReadSubfolders;
        set
        {
            if (value == _current.ReadSubfolders) return;
            Change(_current with { ReadSubfolders = value });
            Subfolders.RaiseNote();
            Raise();
        }
    }

    /// <summary>The SharePoint hosts the owner confirmed on the From Copilot page (<c>docs/COPILOT.md</c>, F11): links to them may be opened.</summary>
    public ObservableCollection<TenantHostRow> CopilotHosts { get; } = [];

    public bool HasCopilotHosts => CopilotHosts.Count > 0;

    public const string CopilotHostsHelp = "Task opens links from a Copilot answer only to these SharePoint sites and to Teams and Outlook. " +
        "Task asks on the Ask Copilot page before it adds one.";

    public const string NoCopilotHostsText = "No SharePoint site confirmed yet.";

    /// <summary>Parameter: a <see cref="TenantHostRow"/>. Removing one makes Task ask again the next time a link to it comes.</summary>
    public ICommand RemoveCopilotHost { get; }

    private void SetCopilotHosts(IReadOnlyList<string> hosts)
    {
        Change(_current with { CopilotTenantHosts = hosts });
        RebuildCopilotHosts(hosts);
        Flush(); // not on the save delay: until it is saved the From Copilot page would still open links to the removed host
    }

    private void RebuildCopilotHosts(IReadOnlyList<string> hosts)
    {
        CopilotHosts.Clear();
        foreach (var h in hosts) CopilotHosts.Add(new TenantHostRow(h));
        Raise(nameof(HasCopilotHosts));
    }

    /// <summary>Replaces the skip list as a whole (a skipped folder moved to the id its path has now).</summary>
    internal void ReplaceSkipped(IReadOnlyList<SkippedFolder> list) => Change(_current with { SkippedFolders = list });

    internal void SetFolderSkipped(SkippedFolder folder, bool skip)
    {
        var list = _current.SkippedFolders.Where(f => f.Id != folder.Id).ToList();
        if (skip) list.Add(folder);
        if (list.Count == _current.SkippedFolders.Count && !skip) return; // wasn't on the list
        Change(_current with { SkippedFolders = list.OrderBy(f => f.Path, StringComparer.Ordinal).ToList() });
    }

    /// <summary>"Any actions from …?" after a calendar meeting ends.</summary>
    public bool AskAfterMeetings
    {
        get => _current.MeetingPrompt;
        set
        {
            if (value == _current.MeetingPrompt) return;
            Change(_current with { MeetingPrompt = value });
            Raise();
        }
    }

    /// <summary>"Open the task's view in Focus when I press Start": asks Focus on this PC over a local pipe.</summary>
    public bool OpenFocusOnStart
    {
        get => _current.OpenFocusOnStart;
        set
        {
            if (value == _current.OpenFocusOnStart) return;
            Change(_current with { OpenFocusOnStart = value });
            Raise();
        }
    }

    public const string OpenFocusOnStartLabel = "Connect with Focus";
    public const string OpenFocusOnStartHelp = "This switch stays in sync with Focus on this PC. When connected, Focus can see the active task and timer, mark the task done, or snooze it.";

    public void ReloadFromSharedBridge(bool enabled)
    {
        bool changed;
        lock (_gate)
        {
            changed = _current.OpenFocusOnStart != enabled;
            _baseline = _baseline with { OpenFocusOnStart = enabled };
            _current = _current with { OpenFocusOnStart = enabled };
        }
        if (changed) Raise(nameof(OpenFocusOnStart));
    }

    public string OwnerName
    {
        get => _current.OwnerName;
        set
        {
            var name = value?.Trim() ?? "";
            if (CommitsUntouchedText(nameof(OwnerName), name)) { Raise(); return; }
            if (name == _current.OwnerName) return;
            Change(_current with { OwnerName = name });
            Raise();
        }
    }

    /// <summary>Other names people call you ("Lex"), one chip each. A name under three letters is kept, with a
    /// note: the CC rule can't use it safely.</summary>
    public ChipList OtherNames { get; }

    /// <summary>Your mail addresses, one chip each. A chip that isn't an address shows why and is left out of the
    /// saved list; the others still save.</summary>
    public ChipList OwnAddresses { get; }

    public const string OwnerNameLabel = "Your name";
    public const string OtherNamesLabel = "Other names people call you";
    public const string AddressesLabel = "Your mail addresses";

    /// <summary>What the rule is, in the You tab's help line.</summary>
    public const string YouHelp = "Task skips mail where you're only on CC, unless it mentions you by name.";

    /// <summary>The CC rule reads the list at the next mail check, which comes within this long.</summary>
    public const string YouHelpDelay = "Takes effect within 5 minutes.";

    /// <summary>Under an empty address list: the CC-only rule and tracking what the owner asks others are off until an address is added.</summary>
    public const string NoAddressText = "Add your address to skip CC-only mail and to track what you ask others.";

    /// <summary>The message on the close that puts an address that isn't one back into its box.</summary>
    public const string FixAddressFirstText = "Fix or clear this address first.";

    /// <summary>Empty list: <see cref="NoAddressText"/> (both are off), else null.</summary>
    public string? NoAddressNote => OwnAddresses.Values.Count == 0 ? NoAddressText : null;

    /// <summary>"Use my Outlook address" is offered only when the app can ask Outlook for it.</summary>
    public bool CanUseOutlookAddress => _findOutlookAddress is not null;

    /// <summary>Adds the address of the Outlook account (a chip like any other, which can be removed).</summary>
    public ICommand UseOutlookAddress { get; }

    /// <summary>Why "Use my Outlook address" added nothing, or null.</summary>
    public string? OutlookAddressNote { get => _outlookAddressNote; private set => Set(ref _outlookAddressNote, value); }

    private async Task UseOutlookAddressAsync()
    {
        string? address = null;
        try { address = await _findOutlookAddress!(CancellationToken.None); }
        catch (Exception ex) when (ex is not OperationCanceledException) { UiLog.Error("settings: outlook address", ex); }
        address = address?.Trim();
        OutlookAddressNote = string.IsNullOrEmpty(address) ? "Couldn't read your address from Outlook. Type it instead."
            : !OwnAddresses.Add(address) ? "That address is in the list already." : null;
    }

    /// <summary>
    /// Esc in the name box: the text to put back when it holds something not yet saved (null when there is nothing to
    /// undo, so Esc closes the window). The other boxes undo through <see cref="ChipList.RestoreDraft"/>.
    /// </summary>
    public string? RestoreOwnerName(string boxText) => boxText.Trim() == _current.OwnerName ? null : _current.OwnerName;

    /// <summary>
    /// The window is closing: typed text becomes chips, and an address that isn't one goes back into its box (once;
    /// closing again goes ahead and leaves it out). True means keep the window open, on the You tab.
    /// </summary>
    /// <param name="quitting">Task is closing: what was typed is kept where it can be used, and nothing holds the window.</param>
    public bool HoldCloseForAddress(bool quitting = false)
    {
        OwnAddresses.CommitDraft();
        OtherNames.CommitDraft();
        if (quitting) return false;
        if (!OwnAddresses.HoldCloseForProblem(FixAddressFirstText)) return false;
        SelectedTab = SettingsTab.You;
        return true;
    }

    public string ModelName => Path.GetFileNameWithoutExtension(_model.FileName);
    public string ModelSize => FormatSize(_model.SizeBytes);
    public string ModelStatus { get => _modelStatus; private set { if (Set(ref _modelStatus, value)) Raise(nameof(ModelSummary)); } }

    /// <summary>"Installed · 2.5 GB", or the status alone ("Not installed", "Downloading the model · 42%", "Couldn't check").</summary>
    public string ModelSummary => ModelInstalled ? $"{ModelStatus} · {ModelSize}" : ModelStatus;
    public bool ModelInstalled { get => _modelInstalled; private set { if (Set(ref _modelInstalled, value)) Raise(nameof(ModelSummary)); } }

    /// <summary>The model is downloading or being copied in (from here or from the status line).</summary>
    public bool ModelInstalling => _install?.Model == StatusViewModel.ModelState.Installing;

    /// <summary>Share of the download done, 0 to 1, for the progress bar.</summary>
    public double ModelFraction => _install?.ModelProgress ?? 0;
    private int ModelPercent => (int)(ModelFraction * 100);

    /// <summary>The Download button, or Pause while it downloads; hidden once the model is installed.</summary>
    public bool ModelButtonVisible => _install is { Model: not StatusViewModel.ModelState.Checking } && !ModelInstalled && !ModelOfferHidden;
    public string ModelButtonText => ModelInstalling ? "Pause" : _install?.ModelPaused == true ? $"Resume download ({ModelSize})" : $"Download ({ModelSize})";

    /// <summary>The status line shows no model offer when the task list or mail sync is off, so Settings doesn't either.</summary>
    private bool ModelOfferHidden => _install is { StoreFailed: true } or { SyncOff: true };
    /// <summary>
    /// The status line's own download command (no second download path), or its Pause while it downloads (the
    /// partial file is kept). One command for both, so a double-click can't start and then pause (see <see cref="ModelButtonCommand"/>).
    /// </summary>
    public ModelButtonCommand? ModelButton { get; }

    /// <summary>A quiet line under the model: a paused download, or why the model isn't ready. Null when there's nothing to say.</summary>
    public string? ModelError => _install is { Model: StatusViewModel.ModelState.Failed or StatusViewModel.ModelState.Missing } && !ModelOfferHidden
        ? _install.ModelNote?.Replace(StatusViewModel.ImportHint, "", StringComparison.Ordinal) : null;
    public bool HasModelError => !string.IsNullOrEmpty(ModelError);

    /// <summary>The model failed to install or start: the Model &amp; data tab shows the problem dot.</summary>
    public bool ModelAndDataHasProblem => _install?.Model == StatusViewModel.ModelState.Failed;

    private void OnInstallChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(StatusViewModel.Model) or nameof(StatusViewModel.ModelProgress) or nameof(StatusViewModel.ModelNote)) RefreshModel();
    }

    /// <summary>Works out the model section from the file lookup and, once the status line has settled, its state.</summary>
    private void RefreshModel()
    {
        var state = _install?.Model;
        var installed = state switch
        {
            StatusViewModel.ModelState.Loading or StatusViewModel.ModelState.Ready => true,
            StatusViewModel.ModelState.Failed => _install!.ModelLoadFailed,
            StatusViewModel.ModelState.Missing or StatusViewModel.ModelState.Installing => false,
            _ => _fileFound == true,
        };
        ModelInstalled = installed;
        ReadOlder.ModelMissing = !installed && (state is StatusViewModel.ModelState.Missing or StatusViewModel.ModelState.Failed
            or StatusViewModel.ModelState.Installing || (state is null or StatusViewModel.ModelState.Checking && _fileFound == false));
        if (state == StatusViewModel.ModelState.Installing)
            ModelStatus = $"{_install!.ModelNote ?? "Downloading the model"} · {ModelPercent}%";
        else if (installed) ModelStatus = "Installed";
        else if (state is StatusViewModel.ModelState.Missing or StatusViewModel.ModelState.Failed || _fileFound == false) ModelStatus = "Not installed";
        if (installed) ModelPath = _foundPath ?? ModelInstaller.PathFor(_model);
        Raise(nameof(ModelInstalling));
        Raise(nameof(ModelFraction));
        Raise(nameof(ModelButtonVisible));
        Raise(nameof(ModelButtonText));
        ModelButton?.RaiseCanExecuteChanged();
        Raise(nameof(ModelError));
        Raise(nameof(HasModelError));
        Raise(nameof(ModelAndDataHasProblem));
    }

    /// <summary>The model file, or "Checking…" until <see cref="LoadAsync"/> has looked.</summary>
    public string ModelPath { get => _modelPath; private set => Set(ref _modelPath, value); }
    public string ModelFolder { get; }
    public ICommand OpenModelFolder { get; }

    public string DataFolder { get; }
    public string SettingsPath { get; }
    public ICommand OpenDataFolder { get; }

    /// <summary>The app log (what Task did and why it failed), for the owner to read or send.</summary>
    public string LogPath { get; }
    public ICommand OpenLog { get; }

    /// <summary>The save error while <see cref="LoadProblem"/> shows.</summary>
    public const string NotSavedText = "Changes here work until Task closes.";

    /// <summary>Set when settings.json couldn't be written; the change still applies for this session.</summary>
    public string? SaveError { get => _saveError; private set { if (Set(ref _saveError, value)) { Raise(nameof(HasSaveError)); Raise(nameof(ShowAutoSaveNote)); } } }

    /// <summary>True while the last save failed: the window then offers Open data folder next to the error.</summary>
    public bool HasSaveError => !string.IsNullOrEmpty(SaveError);

    // ---- Custom task categories ----

    public bool ShowCategories => _core is not null;
    public ObservableCollection<CategoryRow> Categories { get; } = [];
    public bool HasCategories => Categories.Count > 0;
    public bool HasNoCategories => Categories.Count == 0;
    public const string CategoriesHelp = "Group and filter tasks in All tasks. Deleting a category keeps its tasks.";
    public const string CategoriesAutoNote = "Once you tag a few tasks per category, local AI auto-categorises new asks.";
    public const string NoCategoriesText = "No categories yet.";

    public string NewCategoryName
    {
        get => _newCategoryName;
        set { if (!Set(ref _newCategoryName, value ?? string.Empty)) return; CategoryError = null; AddCategoryCommand.RaiseCanExecuteChanged(); }
    }

    public string? CategoryError { get => _categoryError; private set { if (Set(ref _categoryError, value)) Raise(nameof(HasCategoryError)); } }
    public bool HasCategoryError => !string.IsNullOrEmpty(_categoryError);

    public AsyncCommand AddCategoryCommand { get; }
    public AsyncCommand StartRenameCategoryCommand { get; }
    public AsyncCommand SaveRenameCategoryCommand { get; }
    public AsyncCommand CancelRenameCategoryCommand { get; }
    public AsyncCommand DeleteCategoryCommand { get; }

    private void StartRename(CategoryRow? row)
    {
        if (row is null) return;
        foreach (var c in Categories) { c.EditName = c.Name; c.IsRenaming = ReferenceEquals(c, row); }
        CategoryError = null;
    }

    private int _categoriesSeq;

    public async Task LoadCategoriesAsync()
    {
        if (_core is null) return;
        var seq = Interlocked.Increment(ref _categoriesSeq);
        try
        {
            var items = await _core.RunAsync(s => s.ListCategories());
            if (seq != _categoriesSeq) return;
            var keep = items.Select(i => i.Id).ToHashSet();
            for (var i = Categories.Count - 1; i >= 0; i--)
                if (!keep.Contains(Categories[i].Id)) Categories.RemoveAt(i);
            for (var i = 0; i < items.Count; i++)
            {
                var c = items[i];
                var existing = -1;
                for (var j = i; j < Categories.Count; j++)
                    if (Categories[j].Id == c.Id) { existing = j; break; }
                if (existing >= 0)
                {
                    if (existing != i) Categories.Move(existing, i);
                    Categories[i].UpdateName(c.Name);
                }
                else Categories.Insert(i, new CategoryRow(c.Id, c.Name));
            }
            Raise(nameof(HasCategories));
            Raise(nameof(HasNoCategories));
        }
        catch (Exception ex) { UiLog.Error("settings: load categories", ex); }
    }

    public Task<bool> AddCategoryAsync(string? name = null) => RunCategoryOp("add", async core =>
    {
        await core.ActAsync(s => s.AddCategory(name ?? _newCategoryName));
        if (name is null) NewCategoryName = string.Empty;
    });

    public Task<bool> RenameCategoryAsync(Guid id, string newName) => RunCategoryOp("rename", async core =>
    {
        await core.ActAsync(s => s.RenameCategory(id, newName));
        if (Categories.FirstOrDefault(c => c.Id == id) is { } row) row.IsRenaming = false;
    });
    public Task<bool> DeleteCategoryAsync(Guid id) => RunCategoryOp("delete", core => core.ActAsync(s => s.DeleteCategory(id)));

    private async Task<bool> RunCategoryOp(string op, Func<CoreGateway, Task> work)
    {
        if (_core is null) return false;
        CategoryError = null;
        try { await work(_core); await LoadCategoriesAsync(); return true; }
        catch (InvalidOperationException ex) { CategoryError = ex.Message; return false; }
        catch (Exception ex) { UiLog.Error($"settings: {op} category", ex); CategoryError = $"Couldn't {op} that category."; return false; }
    }

    public const string WorkMemoryHelp = "Used locally by Qwen3-4B when scanning Outlook mail and writing summaries — never sent off your PC or used in outbound drafts.";
    public const string MyRoleLabel = "My role";
    public const string MyRolePlaceholder = "e.g. Finance Ops lead — owns monthly close and vendor approvals";
    public const string UsuallyMineLabel = "Usually mine";
    public const string UsuallyNotMineLabel = "Usually not mine";
    public const string AddTopicPlaceholder = "+ Add topic…";
    public const string LearnFromTasksLabel = "Learn recurring work from completed tasks";
    public const string LearnFromTasksHelp = "Quietly learns recurring work topics and effort estimates from tasks you finish. Never auto-adds exclusions without your confirmation.";
    public const int MyRoleMaxLength = MemoryViewModel.RoleMaxLength;
    public const int WorkTopicMaxLength = MemoryViewModel.FieldMaxLength;

    public bool HasWorkMemory => _memory is not null;

    /// <summary>Opt-in background learning from completed tasks (gates <c>ReflectScheduler</c>).</summary>
    public bool LearnFromTasks
    {
        get => _current.LearnFromTasks;
        set
        {
            if (value == _current.LearnFromTasks) return;
            Change(_current with { LearnFromTasks = value });
            Raise();
        }
    }

    public bool CanShowDraftWorkProfile => _memory is not null && _core is not null && _workProfileDrafter is not null;
    private bool CanDraftWorkProfile => CanShowDraftWorkProfile && !IsDraftingWorkProfile;

    public bool IsDraftingWorkProfile
    {
        get => _isDraftingWorkProfile;
        private set
        {
            if (!Set(ref _isDraftingWorkProfile, value)) return;
            Raise(nameof(DraftWorkProfileButtonText));
            DraftWorkProfileCommand.RaiseCanExecuteChanged();
            ApplyWorkProfileDraftCommand.RaiseCanExecuteChanged();
        }
    }

    public string DraftWorkProfileButtonText => IsDraftingWorkProfile ? "Drafting…" : "Draft from my recent emails";

    public string? DraftedRole
    {
        get => _draftedRole;
        private set
        {
            if (!Set(ref _draftedRole, value)) return;
            Raise(nameof(HasDraftedRole));
            Raise(nameof(HasWorkProfileDraft));
            ApplyWorkProfileDraftCommand.RaiseCanExecuteChanged();
            DismissWorkProfileDraftCommand.RaiseCanExecuteChanged();
        }
    }

    public bool HasDraftedRole => !string.IsNullOrEmpty(_draftedRole);
    public ObservableCollection<string> DraftedTopics { get; } = [];
    public bool HasDraftedTopics => DraftedTopics.Count > 0;
    public bool HasWorkProfileDraft => HasDraftedRole || HasDraftedTopics;

    public string? WorkProfileDraftNote
    {
        get => _workProfileDraftNote;
        private set
        {
            if (Set(ref _workProfileDraftNote, value)) Raise(nameof(HasWorkProfileDraftNote));
        }
    }

    public bool HasWorkProfileDraftNote => !string.IsNullOrEmpty(_workProfileDraftNote);

    public AsyncCommand DraftWorkProfileCommand { get; }
    public AsyncCommand ApplyWorkProfileDraftCommand { get; }
    public AsyncCommand DismissWorkProfileDraftCommand { get; }

    public string MyRole
    {
        get => _myRole;
        set
        {
            var text = value?.Trim() ?? string.Empty;
            if (!Set(ref _myRole, text)) return;
            if (_memory is not null && text != _savedRole) _ = SaveMyRoleAsync(text);
        }
    }

    public string? RestoreMyRole(string boxText) => boxText.Trim() == _savedRole ? null : _savedRole;

    public ObservableCollection<WorkTopicChip> UsuallyMine { get; } = [];
    public ObservableCollection<WorkTopicChip> UsuallyNotMine { get; } = [];

    public string NewUsuallyMine
    {
        get => _newUsuallyMine;
        set { if (!Set(ref _newUsuallyMine, value ?? string.Empty)) return; WorkMemoryError = null; AddUsuallyMineCommand.RaiseCanExecuteChanged(); }
    }

    public string NewUsuallyNotMine
    {
        get => _newUsuallyNotMine;
        set { if (!Set(ref _newUsuallyNotMine, value ?? string.Empty)) return; WorkMemoryError = null; AddUsuallyNotMineCommand.RaiseCanExecuteChanged(); }
    }

    public string? WorkMemoryError { get => _workMemoryError; private set { if (Set(ref _workMemoryError, value)) Raise(nameof(HasWorkMemoryError)); } }
    public bool HasWorkMemoryError => !string.IsNullOrEmpty(_workMemoryError);

    public int TotalMemoryNotes
    {
        get => _totalMemoryNotes;
        private set { if (Set(ref _totalMemoryNotes, value)) Raise(nameof(ManageAllNotesLabel)); }
    }

    public string ManageAllNotesLabel => $"Manage all notes ({TotalMemoryNotes})…";

    public AsyncCommand AddUsuallyMineCommand { get; }
    public AsyncCommand AddUsuallyNotMineCommand { get; }
    public AsyncCommand RemoveWorkTopicCommand { get; }

    private Task<T> RunMemoryAsync<T>(Func<MemoryStore, T> work) =>
        _core is not null ? _core.RunAsync(_ => work(_memory!)) : Task.FromResult(work(_memory!));

    public async Task LoadWorkMemoryAsync()
    {
        if (_memory is null) return;
        var seq = Interlocked.Increment(ref _workMemorySeq);
        try
        {
            var entries = await RunMemoryAsync(m => m.List());
            if (seq != _workMemorySeq) return;
            TotalMemoryNotes = entries.Count;
            var role = entries.FirstOrDefault(e => e.Note.Fields.Kind == MemoryKind.Role);
            _roleNoteId = role?.Note.Id;
            _savedRole = role?.Note.Fields.Text?.Trim() ?? string.Empty;
            if (!_editing.Contains(nameof(MyRole)) && _myRole != _savedRole)
            {
                _myRole = _savedRole;
                Raise(nameof(MyRole));
            }
            SyncChips(UsuallyMine, entries
                .Where(e => e.Note.Fields.Kind == MemoryKind.Work
                    && (e.Note.Origin == MemoryOrigin.Owner || e.Note.Pinned)
                    && !string.IsNullOrWhiteSpace(e.Note.Fields.Topic))
                .Select(e => new WorkTopicChip(e.Note.Id, e.Note.Fields.Topic!.Trim(), MemoryKind.Work))
                .ToList());
            SyncChips(UsuallyNotMine, entries
                .Where(e => e.Note.Fields.Kind == MemoryKind.NotMine
                    && (e.Note.Origin == MemoryOrigin.Owner || e.Note.Pinned)
                    && !string.IsNullOrWhiteSpace(e.Note.Fields.Topic))
                .Select(e => new WorkTopicChip(e.Note.Id, e.Note.Fields.Topic!.Trim(), MemoryKind.NotMine))
                .ToList());
        }
        catch (Exception ex) { UiLog.Error("settings: load work memory", ex); }
    }

    private static void SyncChips(ObservableCollection<WorkTopicChip> target, List<WorkTopicChip> next)
    {
        if (target.SequenceEqual(next)) return;
        target.Clear();
        foreach (var item in next) target.Add(item);
    }

    public async Task<bool> SaveMyRoleAsync(string? value = null)
    {
        if (_memory is null) return false;
        var text = (value ?? _myRole).Trim();
        WorkMemoryError = null;
        if (text.Length > MyRoleMaxLength)
        {
            WorkMemoryError = $"Keep your role to {MyRoleMaxLength} characters or fewer.";
            return false;
        }
        if (text == _savedRole) return true;
        try
        {
            if (text.Length == 0)
            {
                if (_roleNoteId is { } id) await RunMemoryAsync(m => m.Delete(id));
                _roleNoteId = null;
                _savedRole = string.Empty;
                if (_myRole != string.Empty) { _myRole = string.Empty; Raise(nameof(MyRole)); }
            }
            else
            {
                var existingId = _roleNoteId;
                var fields = new NoteFields(MemoryKind.Role, Text: text);
                var result = await RunMemoryAsync(m =>
                {
                    if (existingId is { } id)
                    {
                        var edited = m.Edit(id, fields);
                        if (edited.Outcome != MemoryWrite.Missing) return edited;
                    }
                    return m.Add(fields, MemoryOrigin.Owner);
                });
                if (result.Outcome is not (MemoryWrite.Added or MemoryWrite.Merged))
                {
                    WorkMemoryError = MemoryViewModel.Describe(result.Outcome, adding: existingId is null).Error;
                    return false;
                }
                _roleNoteId = result.Id;
                _savedRole = text;
                if (_myRole != text) { _myRole = text; Raise(nameof(MyRole)); }
            }
            await LoadWorkMemoryAsync();
            return true;
        }
        catch (Exception ex)
        {
            UiLog.Error("settings: save role", ex);
            WorkMemoryError = "Couldn't save your role.";
            return false;
        }
    }

    public async Task<bool> AddWorkTopicAsync(MemoryKind kind, string? topic = null)
    {
        if (_memory is null) return false;
        var raw = topic ?? (kind == MemoryKind.Work ? _newUsuallyMine : _newUsuallyNotMine);
        var text = raw.Trim();
        WorkMemoryError = null;
        if (text.Length == 0) return false;
        if (text.Length > WorkTopicMaxLength)
        {
            WorkMemoryError = $"Keep topics to {WorkTopicMaxLength} characters or fewer.";
            return false;
        }
        var fields = new NoteFields(kind, Topic: text);
        if (MemoryText.Key(fields) is null)
        {
            WorkMemoryError = "Use a word that says what it's about.";
            return false;
        }
        try
        {
            var result = await RunMemoryAsync(m => m.Add(fields, MemoryOrigin.Owner));
            if (result.Outcome is MemoryWrite.Added or MemoryWrite.Merged)
            {
                if (topic is null)
                {
                    if (kind == MemoryKind.Work) NewUsuallyMine = string.Empty;
                    else NewUsuallyNotMine = string.Empty;
                }
                await LoadWorkMemoryAsync();
                return true;
            }
            WorkMemoryError = MemoryViewModel.Describe(result.Outcome, adding: true).Error;
            return false;
        }
        catch (Exception ex)
        {
            UiLog.Error("settings: add work topic", ex);
            WorkMemoryError = "Couldn't add that topic.";
            return false;
        }
    }

    public async Task<bool> RemoveWorkTopicAsync(Guid id)
    {
        if (_memory is null) return false;
        WorkMemoryError = null;
        try
        {
            await RunMemoryAsync(m => m.Delete(id));
            await LoadWorkMemoryAsync();
            return true;
        }
        catch (Exception ex)
        {
            UiLog.Error("settings: remove work topic", ex);
            WorkMemoryError = "Couldn't remove that topic.";
            return false;
        }
    }

    /// <summary>Longest one work-profile draft may take.</summary>
    public static readonly TimeSpan WorkProfileDraftTimeout = TimeSpan.FromSeconds(45);

    internal TimeSpan? DraftTimeoutOverride { get; set; } // tests only

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public async Task DraftWorkProfileAsync()
    {
        if (!CanDraftWorkProfile) return;
        IsDraftingWorkProfile = true;
        WorkProfileDraftNote = null;
        WorkMemoryError = null;
        var cts = new CancellationTokenSource(DraftTimeoutOverride ?? WorkProfileDraftTimeout);
        var token = cts.Token;
        // A newer draft cancels the older one; each call's finally disposes only its own CTS.
        CancelQuietly(Interlocked.Exchange(ref _draftCts, cts));
        try
        {
            var (ownerContact, summaries) = await _core!.RunAsync(s =>
            {
                var owner = s.ContactsWithKeys().FirstOrDefault(c => c.Contact.IsOwner)?.Contact;
                var recent = s.AllTasks()
                    .Where(t => !t.NotMine && !string.IsNullOrWhiteSpace(t.Summary))
                    .OrderByDescending(t => t.AskedAt)
                    .Take(WorkProfileDrafter.MaxRecentTasks)
                    .Select(t => t.Summary.Trim())
                    .ToList();
                return (owner, recent);
            });
            var existingTopics = UsuallyMine.Select(c => c.Topic).ToList();
            var input = new WorkProfileDraftInput(
                _current.OwnerName,
                ownerContact?.JobTitle,
                ownerContact?.Department,
                summaries,
                existingTopics);
            var result = await Task.Run(() => _workProfileDrafter!.DraftAsync(input, token), token);
            if (token.IsCancellationRequested) return;

            if (result.Status == WorkProfileDraftStatus.Ok && result.HasContent)
            {
                DraftedRole = result.Role;
                DraftedTopics.Clear();
                if (result.Topics is not null)
                {
                    foreach (var topic in result.Topics) DraftedTopics.Add(topic);
                }
                Raise(nameof(HasDraftedTopics));
                Raise(nameof(HasWorkProfileDraft));
                ApplyWorkProfileDraftCommand.RaiseCanExecuteChanged();
                DismissWorkProfileDraftCommand.RaiseCanExecuteChanged();
                WorkProfileDraftNote = null;
            }
            else
            {
                ClearWorkProfileDraft();
                WorkProfileDraftNote = result.Message ?? WorkProfileDrafter.FailedMessage;
            }
        }
        catch (OperationCanceledException)
        {
            // Still the current draft and not closed: only the timeout can have cancelled it.
            if (ReferenceEquals(_draftCts, cts))
            {
                ClearWorkProfileDraft();
                WorkProfileDraftNote = WorkProfileDrafter.FailedMessage;
            }
        }
        catch (Exception ex)
        {
            UiLog.Error("settings: draft work profile", ex);
            ClearWorkProfileDraft();
            WorkProfileDraftNote = WorkProfileDrafter.FailedMessage;
        }
        finally
        {
            var current = ReferenceEquals(Interlocked.CompareExchange(ref _draftCts, null, cts), cts);
            cts.Dispose();
            // A newer draft owns the spinner; a closed Settings has nothing left to update.
            if (current) IsDraftingWorkProfile = false;
        }
    }

    public async Task ApplyWorkProfileDraftAsync()
    {
        if (_memory is null || !HasWorkProfileDraft) return;
        var role = DraftedRole;
        var topics = DraftedTopics.ToList();
        var existingKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chip in UsuallyMine)
        {
            if (MemoryText.Key(new NoteFields(MemoryKind.Work, Topic: chip.Topic)) is { } key)
                existingKeys.Add(key);
        }

        if (!string.IsNullOrWhiteSpace(role))
            await SaveMyRoleAsync(role);

        foreach (var topic in topics)
        {
            var key = MemoryText.Key(new NoteFields(MemoryKind.Work, Topic: topic));
            if (key is null || !existingKeys.Add(key)) continue;
            await AddWorkTopicAsync(MemoryKind.Work, topic);
        }

        DismissWorkProfileDraft();
    }

    public void DismissWorkProfileDraft()
    {
        ClearWorkProfileDraft();
        WorkProfileDraftNote = null;
    }

    private void ClearWorkProfileDraft()
    {
        DraftedRole = null;
        if (DraftedTopics.Count > 0) DraftedTopics.Clear();
        Raise(nameof(HasDraftedTopics));
        Raise(nameof(HasWorkProfileDraft));
        ApplyWorkProfileDraftCommand.RaiseCanExecuteChanged();
        DismissWorkProfileDraftCommand.RaiseCanExecuteChanged();
    }

    /// <summary>Looks up the model file (off the UI thread; it may hash the file once).</summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await LoadCategoriesAsync();
        await LoadWorkMemoryAsync();
        try
        {
            var path = await Task.Run(() => _findModel(cancellationToken), cancellationToken);
            _fileFound = path is not null;
            _foundPath = path;
            ModelPath = path ?? ModelInstaller.PathFor(_model);
            ModelInstalled = path is not null;
            ModelStatus = path is not null ? "Installed" : "Not installed";
            RefreshModel(); // the status line may know better by now (it is downloading, or already installed it)
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Error("settings: model lookup", ex);
            ModelPath = ModelInstaller.PathFor(_model);
            ModelStatus = "Couldn't check";
            RefreshModel();
        }
    }

    /// <summary>Writes pending changes now (the window is closing, or the save timer fired).</summary>
    public void Flush()
    {
        // Merge onto the latest file first, so a hand edit made while the window is open isn't overwritten.
        try { if (_readIfEdited?.Invoke() is { } disk) Reload(disk); }
        catch (Exception ex) { UiLog.Error("settings: re-read before save", ex); }
        AppSettings snapshot;
        lock (_gate)
        {
            if (!_dirty) return;
            _dirty = false;
            snapshot = _current;
        }
        try
        {
            _save(snapshot);
            _baseline = snapshot;
            SaveError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            UiLog.Error("settings: save", ex);
            lock (_gate) _dirty = true;
            // The line above the tabs already says why, when it shows.
            SaveError = ex is not SettingsFileBrokenException ? SaveFailedText : LoadProblem is null ? ex.Message : NotSavedText;
        }
    }

    /// <summary>
    /// The view says a text box has keyboard focus (<paramref name="property"/> is the bound property). While it
    /// does, <see cref="Reload"/> doesn't push the file's value into it, so text being typed isn't wiped.
    /// Call it with false after the box has committed (the view posts it), so a box that skipped a reload and
    /// wasn't changed shows the file's value.
    /// </summary>
    public void SetEditing(string property, bool editing)
    {
        if (editing) { _editing.Add(property); return; }
        _editing.Remove(property);
        if (!_skipped.Remove(property)) return;
        Raise(property);
    }

    private readonly HashSet<string> _editing = [];

    /// <summary>Box text when a reload skipped a focused box. Committing that same text means the owner didn't
    /// change it, so the file's value stays and the box is refreshed to it.</summary>
    private readonly Dictionary<string, string> _skipped = [];

    private bool CommitsUntouchedText(string property, string value) =>
        _skipped.Remove(property, out var before) && value == before;

    /// <summary>
    /// settings.json changed outside the window (a hand edit). Fields changed here and not yet saved keep the
    /// window's value; every other field takes the file's. Raises <see cref="Applied"/> and the changed properties
    /// only when the result differs in effect.
    /// </summary>
    public void Reload(AppSettings disk)
    {
        AppSettings merged, was;
        lock (_gate)
        {
            merged = Merge(_baseline, _current, disk);
            _baseline = disk;
            was = _current;
            _current = merged; // keeps the file's unknown fields (Extra) even when nothing else changed
        }
        if (SameEffect(was, merged)) return;
        ReadOlder.Paused = merged.ReadingPausedUntil is not null; // "Read now" waits for Resume
        if (was.ReadingPausedUntil != merged.ReadingPausedUntil)
        {
            Raise(nameof(IsReadingPaused));
            Raise(nameof(PauseText));
        }
        var synced = Hotkeys.Where(h => h.Sync(WithHotkeyText(merged, h.Slot))).ToList();
        if (was.Theme != merged.Theme) RaiseTheme();
        if (was.OfferTriageOnFirstOpen != merged.OfferTriageOnFirstOpen) Raise(nameof(OfferTriageOnFirstOpen));
        if (was.MorningCopilotCheckIn != merged.MorningCopilotCheckIn) Raise(nameof(MorningCopilotCheckIn));
        if (was.MeetingPrompt != merged.MeetingPrompt) Raise(nameof(AskAfterMeetings));
        if (was.OpenFocusOnStart != merged.OpenFocusOnStart) Raise(nameof(OpenFocusOnStart));
        if (was.LocalAiBridgeEnabled != merged.LocalAiBridgeEnabled) Raise(nameof(LocalAiBridgeEnabled));
        if (was.CheckForUpdates != merged.CheckForUpdates) Raise(nameof(CheckForUpdates));
        if (was.OfferDoneOnReply != merged.OfferDoneOnReply) Raise(nameof(OfferDoneOnReply));
        if (was.MarkOutlookReadOnTriage != merged.MarkOutlookReadOnTriage) Raise(nameof(MarkOutlookReadOnTriage));
        if (was.LearnFromTasks != merged.LearnFromTasks) Raise(nameof(LearnFromTasks));
        if (was.TrackWaiting != merged.TrackWaiting) { Raise(nameof(TrackWaiting)); Raise(nameof(TrackWaitingNote)); }
        if (was.ReadSubfolders != merged.ReadSubfolders) { Raise(nameof(ReadSubfolders)); Subfolders.RaiseNote(); }
        if (!was.SkippedFolders.SequenceEqual(merged.SkippedFolders)) Subfolders.Rebuild();
        if (!was.CopilotTenantHosts.SequenceEqual(merged.CopilotTenantHosts)) RebuildCopilotHosts(merged.CopilotTenantHosts);
        if (was.EndOfDayEnabled != merged.EndOfDayEnabled) Raise(nameof(EndOfDayEnabled));
        if (was.EndOfDayAt != merged.EndOfDayAt) RaiseEndOfDay();
        if (!Workweek.Same(was.Workdays, merged.Workdays))
        {
            foreach (var day in Workdays) day.Refresh();
            Raise(nameof(WorkdaysNote));
        }
        if (was.OwnerName != merged.OwnerName)
        {
            if (_editing.Contains(nameof(OwnerName))) _skipped.TryAdd(nameof(OwnerName), was.OwnerName);
            else Raise(nameof(OwnerName));
        }
        var hadNote = NoAddressNote;
        OwnAddresses.SetValues(merged.OwnerAddresses);
        OtherNames.SetValues(merged.OwnerAliases);
        if (NoAddressNote != hadNote) Raise(nameof(NoAddressNote));
        Applied?.Invoke(merged);
        foreach (var h in synced) h.ShowRegistrationProblem(); // the app has now tried to register the file's value
    }

    /// <summary>Equal in every setting that does something (lists by content; <see cref="AppSettings.Extra"/> ignored, and
    /// <see cref="AppSettings.MainWindow"/>, which changes with every drag and is only read at start).</summary>
    internal static bool SameEffect(AppSettings a, AppSettings b) =>
        a.OwnerAliases.SequenceEqual(b.OwnerAliases) && a.OwnerAddresses.SequenceEqual(b.OwnerAddresses)
        && a.SkippedFolders.SequenceEqual(b.SkippedFolders) && a.CopilotTenantHosts.SequenceEqual(b.CopilotTenantHosts) && Workweek.Same(a.Workdays, b.Workdays)
        && a with { OwnerAliases = b.OwnerAliases, OwnerAddresses = b.OwnerAddresses, SkippedFolders = b.SkippedFolders, CopilotTenantHosts = b.CopilotTenantHosts, Workdays = b.Workdays, MainWindow = b.MainWindow, Extra = b.Extra } == b;

    private void OnUpdatesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UpdateViewModel.HasUpdate)) Raise(nameof(UpdatesTabBadge));
    }

    /// <summary>Stops the save timer. Call <see cref="Flush"/> first to keep pending changes.</summary>
    public void Dispose()
    {
        // Cancel only: the running DraftWorkProfileAsync owns its CTS and disposes it in its finally.
        CancelQuietly(Interlocked.Exchange(ref _draftCts, null));
        ReadOlder.Dispose();
        ModelButton?.Dispose();
        Updates.PropertyChanged -= OnUpdatesChanged;
        if (_install is not null) _install.PropertyChanged -= OnInstallChanged;
        lock (_gate)
        {
            _saveTimer?.Dispose();
            _saveTimer = null;
        }
    }

    /// <summary>Three-way merge per field: <paramref name="mine"/> wins where it differs from <paramref name="baseline"/>.</summary>
    internal static AppSettings Merge(AppSettings baseline, AppSettings mine, AppSettings disk) => disk with
    {
        Theme = Pick(baseline.Theme, mine.Theme, disk.Theme),
        QuickCaptureHotkey = Pick(baseline.QuickCaptureHotkey, mine.QuickCaptureHotkey, disk.QuickCaptureHotkey),
        ClipboardCaptureHotkey = Pick(baseline.ClipboardCaptureHotkey, mine.ClipboardCaptureHotkey, disk.ClipboardCaptureHotkey),
        ScreenCaptureHotkey = Pick(baseline.ScreenCaptureHotkey, mine.ScreenCaptureHotkey, disk.ScreenCaptureHotkey),
        OfferTriageOnFirstOpen = Pick(baseline.OfferTriageOnFirstOpen, mine.OfferTriageOnFirstOpen, disk.OfferTriageOnFirstOpen),
        MorningCopilotCheckIn = Pick(baseline.MorningCopilotCheckIn, mine.MorningCopilotCheckIn, disk.MorningCopilotCheckIn),
        MorningCopilotDismissedOn = Pick(baseline.MorningCopilotDismissedOn, mine.MorningCopilotDismissedOn, disk.MorningCopilotDismissedOn),
        EndOfDayAt = Pick(baseline.EndOfDayAt, mine.EndOfDayAt, disk.EndOfDayAt),
        EndOfDayEnabled = Pick(baseline.EndOfDayEnabled, mine.EndOfDayEnabled, disk.EndOfDayEnabled),
        Workdays = Workweek.Same(mine.Workdays, baseline.Workdays) ? disk.Workdays : mine.Workdays,
        MeetingPrompt = Pick(baseline.MeetingPrompt, mine.MeetingPrompt, disk.MeetingPrompt),
        OpenFocusOnStart = Pick(baseline.OpenFocusOnStart, mine.OpenFocusOnStart, disk.OpenFocusOnStart),
        LocalAiBridgeEnabled = Pick(baseline.LocalAiBridgeEnabled, mine.LocalAiBridgeEnabled, disk.LocalAiBridgeEnabled),
        CheckForUpdates = Pick(baseline.CheckForUpdates, mine.CheckForUpdates, disk.CheckForUpdates),
        OfferDoneOnReply = Pick(baseline.OfferDoneOnReply, mine.OfferDoneOnReply, disk.OfferDoneOnReply),
        MarkOutlookReadOnTriage = Pick(baseline.MarkOutlookReadOnTriage, mine.MarkOutlookReadOnTriage, disk.MarkOutlookReadOnTriage),
        LearnFromTasks = Pick(baseline.LearnFromTasks, mine.LearnFromTasks, disk.LearnFromTasks),
        TrackWaiting = Pick(baseline.TrackWaiting, mine.TrackWaiting, disk.TrackWaiting),
        OfferDoneOnReplySince = Pick(baseline.OfferDoneOnReplySince, mine.OfferDoneOnReplySince, disk.OfferDoneOnReplySince),
        ReadSubfolders = Pick(baseline.ReadSubfolders, mine.ReadSubfolders, disk.ReadSubfolders),
        SkippedFolders = mine.SkippedFolders.SequenceEqual(baseline.SkippedFolders) ? disk.SkippedFolders : mine.SkippedFolders,
        CopilotTenantHosts = mine.CopilotTenantHosts.SequenceEqual(baseline.CopilotTenantHosts) ? disk.CopilotTenantHosts : mine.CopilotTenantHosts,
        OwnerName = Pick(baseline.OwnerName, mine.OwnerName, disk.OwnerName),
        OwnerAliases = mine.OwnerAliases.SequenceEqual(baseline.OwnerAliases) ? disk.OwnerAliases : mine.OwnerAliases,
        OwnerAddresses = mine.OwnerAddresses.SequenceEqual(baseline.OwnerAddresses) ? disk.OwnerAddresses : mine.OwnerAddresses,
    };

    private static T Pick<T>(T baseline, T mine, T disk) => EqualityComparer<T>.Default.Equals(mine, baseline) ? disk : mine;

    private static readonly AppSettings Defaults = new();

    /// <summary>The shortcut Task ships with for <paramref name="slot"/>.</summary>
    public static string DefaultHotkey(HotkeySlot slot) => WithHotkeyText(Defaults, slot);

    private static string WithHotkeyText(AppSettings s, HotkeySlot slot) => slot switch
    {
        HotkeySlot.QuickCapture => s.QuickCaptureHotkey,
        HotkeySlot.ClipboardCapture => s.ClipboardCaptureHotkey,
        _ => s.ScreenCaptureHotkey,
    };

    internal void Change(AppSettings next)
    {
        lock (_gate)
        {
            _current = next;
            _dirty = true;
            _saveTimer ??= _clock.CreateTimer(_ => _post(Flush), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan);
        }
        Applied?.Invoke(next);
    }

    internal AppSettings WithHotkey(HotkeySlot slot, string text) => slot switch
    {
        HotkeySlot.QuickCapture => _current with { QuickCaptureHotkey = text },
        HotkeySlot.ClipboardCapture => _current with { ClipboardCaptureHotkey = text },
        _ => _current with { ScreenCaptureHotkey = text },
    };

    /// <summary>The other field that already uses <paramref name="gesture"/>, if any.</summary>
    internal HotkeyField? ConflictWith(HotkeySlot slot, HotkeyGesture gesture) =>
        Hotkeys.FirstOrDefault(h => h.Slot != slot && HotkeyGesture.TryParse(h.Text, out var other) && other == gesture);

    /// <summary>"Alex Rivera &lt;alex@example.test&gt;" (pasted from a mail header) is the address inside the brackets.</summary>
    internal static string AddressInAngles(string text)
    {
        var open = text.LastIndexOf('<');
        var close = open < 0 ? -1 : text.IndexOf('>', open);
        return close > open ? text[(open + 1)..close].Trim() : text;
    }

    private static bool LooksLikeAddress(string a)
    {
        var at = a.IndexOf('@');
        return at > 0 && at == a.LastIndexOf('@') && at < a.Length - 1 && !a.Any(char.IsWhiteSpace);
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes / (double)(1L << 20):0} MB";
}

/// <summary>
/// One shortcut field with a key recorder: click (<see cref="StartRecording"/>), press the combo. Esc cancels,
/// Backspace turns the shortcut off. A new combo is checked, then registered; if Windows refuses it (another app has
/// it) the old shortcut stays and <see cref="Error"/> says why.
/// </summary>
public sealed class HotkeyField : Observable
{
    private readonly SettingsViewModel _owner;
    private readonly IHotkeyRegistrar _registrar;
    private string _text;
    private string? _error, _warning, _pending;
    private bool _recording;

    internal HotkeyField(SettingsViewModel owner, IHotkeyRegistrar registrar, HotkeySlot slot, string label, string text)
    {
        _owner = owner;
        _registrar = registrar;
        Slot = slot;
        Label = label;
        _text = text;
        _error = registrar.ProblemWith(slot);
        _warning = WarningFor(slot, text);
    }

    /// <summary>The AltGr note, for a shortcut the owner picked (not the slot's shipped default, e.g. Ctrl+Alt+V).</summary>
    private static string? WarningFor(HotkeySlot slot, string text) =>
        text != SettingsViewModel.DefaultHotkey(slot) && HotkeyGesture.TryParse(text, out var g) && g.MayBlockAltGr
            ? AltGrWarning : null;

    public HotkeySlot Slot { get; }
    public string Label { get; }

    /// <summary>What the shortcut does, under its name.</summary>
    public string Hint => Slot switch
    {
        HotkeySlot.QuickCapture => "Opens the add box",
        HotkeySlot.ClipboardCapture => "Opens the add box with what you copied",
        _ => "Select part of the screen to make a task",
    };

    /// <summary>The shipped shortcut.</summary>
    public string DefaultText => SettingsViewModel.DefaultHotkey(Slot);

    /// <summary>True when the shortcut isn't the shipped one (changed, or turned off with Backspace): "Reset" shows.</summary>
    public bool CanReset => Text != DefaultText;

    public string ResetName => $"Reset {Label.ToLowerInvariant()} to {DefaultText}";

    /// <summary>Puts the shipped shortcut back. It is checked and registered like a recorded one, so a clash or a
    /// refusal shows as the field's error and the current shortcut stays.</summary>
    public ICommand Reset => _reset ??= new AsyncCommand(() => { CancelRecording(); Apply(DefaultText); return Task.CompletedTask; });
    private AsyncCommand? _reset;

    /// <summary>The saved shortcut ("" when off).</summary>
    public string Text { get => _text; private set { if (Set(ref _text, value)) { Raise(nameof(Display)); Raise(nameof(CanReset)); } } }

    public bool IsRecording
    {
        get => _recording;
        private set { if (Set(ref _recording, value)) Raise(nameof(Display)); }
    }

    /// <summary>What the field shows: the shortcut, "Off", or while recording the keys held so far.</summary>
    public string Display => IsRecording ? (_pending is null ? "Press a shortcut…" : _pending + "+…")
        : Text.Length == 0 ? "Off" : Text;

    public string? Error
    {
        get => _error;
        private set { if (Set(ref _error, value)) _owner.RaiseShortcutsProblem(); }
    }

    /// <summary>A note about a saved shortcut that still works (e.g. it may clash with AltGr).</summary>
    public string? Warning { get => _warning; private set => Set(ref _warning, value); }

    /// <summary>Takes a value read from settings.json (a hand edit), without registering it here. True if it
    /// changed.</summary>
    internal bool Sync(string text)
    {
        if (text == Text) return false;
        CancelRecording();
        Error = null;
        Warning = WarningFor(Slot, text);
        Text = text;
        return true;
    }

    /// <summary>Shows why the saved shortcut isn't registered (e.g. a hand edit to "Shift+A"), if it isn't.</summary>
    internal void ShowRegistrationProblem() => Error = _registrar.ProblemWith(Slot);

    private const string AltGrWarning = "This may block a character on some keyboards (AltGr).";

    public void StartRecording()
    {
        _pending = null;
        Error = null;
        IsRecording = true;
    }

    /// <summary>Ends the recording (Esc, or the field lost the focus). Starting it cleared the error, so a shortcut that
    /// still isn't registered says so again. Does nothing when not recording: the field may show a newer error.</summary>
    public void CancelRecording()
    {
        if (!IsRecording) return;
        _pending = null;
        IsRecording = false;
        ShowRegistrationProblem();
    }

    /// <summary>A key went down while recording. <paramref name="key"/> is the WPF key name. Returns true when the
    /// key was used (the view marks the event handled).</summary>
    public bool OnKeyDown(bool ctrl, bool alt, bool shift, bool win, string key)
    {
        if (!IsRecording) return false;
        var anyModifier = ctrl || alt || shift || win;
        if (!anyModifier && key == "Escape")
        {
            CancelRecording();
            return true;
        }
        if (!anyModifier && key == "Back")
        {
            CancelRecording();
            Apply("");
            return true;
        }
        if (HotkeyGesture.IsModifierKey(key))
        {
            _pending = anyModifier ? HotkeyGesture.TextFor(ctrl, alt, shift, win, "A")![..^2] : null;
            Raise(nameof(Display));
            return true;
        }
        if (!anyModifier)
        {
            Error = "Hold Ctrl, Alt, Shift or Win with the key.";
            return true;
        }
        var text = HotkeyGesture.TextFor(ctrl, alt, shift, win, key);
        CancelRecording();
        if (text is null)
        {
            Error = "That key can't be a shortcut. Try a letter, a number, F1–F24 or Space.";
            return true;
        }
        Apply(text);
        return true;
    }

    /// <summary>Validates, checks the other two shortcuts, registers, then saves.</summary>
    internal void Apply(string text)
    {
        // The same shortcut again is a no-op, unless it isn't registered (then this retries it).
        if (text == Text && _registrar.ProblemWith(Slot) is null) { Error = null; return; }
        if (text.Length > 0)
        {
            if (!HotkeyGesture.TryParse(text, out var gesture))
            {
                Error = $"{text} isn't a shortcut Task understands.";
                return;
            }
            if (gesture.Problem() is { } why)
            {
                Error = why;
                return;
            }
            if (_owner.ConflictWith(Slot, gesture) is { } other)
            {
                Error = $"{text} is already used for {other.Label.ToLowerInvariant()}.";
                return;
            }
        }
        var refusal = _registrar.TryApply(Slot, text);
        if (refusal is not null)
        {
            Error = text == Text ? refusal.Reason // a retry of the saved shortcut: nothing else to keep
                : refusal.Old switch
                {
                    OldShortcut.Lost => $"{refusal.Reason} The old shortcut couldn't be restored; it's off.",
                    OldShortcut.NotHeld => refusal.Reason,
                    _ => $"{refusal.Reason} Kept {(Text.Length == 0 ? "it off" : Text)}.",
                };
            return;
        }
        Error = null;
        Warning = WarningFor(Slot, text);
        if (text == Text) return;
        Text = text;
        _owner.Change(_owner.WithHotkey(Slot, text));
    }
}

/// <summary>One choice in the end-of-day time drop-down.</summary>
public sealed record TimeChoice(TimeOnly Time, string Text)
{
    /// <summary>What a screen reader says for the item (it names a list item by its text).</summary>
    public override string ToString() => Text;
}

/// <summary>One day's switch in "Workdays".</summary>
public sealed class WorkdayToggle(SettingsViewModel owner, DayOfWeek day) : Observable
{
    public DayOfWeek Day { get; } = day;

    /// <summary>"Mon", on the chip.</summary>
    public string Label { get; } = Workweek.ShortName(day);

    /// <summary>"Monday", for a screen reader.</summary>
    public string Name { get; } = day.ToString();

    public bool IsOn
    {
        get => owner.IsWorkday(Day);
        set
        {
            if (value == IsOn) return;
            owner.SetWorkday(Day, value);
            Raise();
        }
    }

    internal void Refresh() => Raise(nameof(IsOn));
}

/// <summary>
/// Download, then Pause, on one button. The status line's <see cref="StatusViewModel.DownloadCommand"/> starts it and
/// turns the state to Installing at once, so the second click of a double-click would pause what it just started:
/// a Pause within <see cref="PauseGuard"/> of this button's own start is ignored.
/// </summary>
public sealed class ModelButtonCommand : ICommand, IDisposable
{
    public static readonly TimeSpan PauseGuard = TimeSpan.FromMilliseconds(500);

    private readonly StatusViewModel _status;
    private readonly TimeProvider _clock;
    private DateTimeOffset _started = DateTimeOffset.MinValue;

    public ModelButtonCommand(StatusViewModel status, TimeProvider clock)
    {
        _status = status;
        _clock = clock;
        _status.DownloadCommand.CanExecuteChanged += OnStatusCommandChanged;
        _status.PauseCommand.CanExecuteChanged += OnStatusCommandChanged;
    }

    private void OnStatusCommandChanged(object? sender, EventArgs e) => RaiseCanExecuteChanged();

    /// <summary>Detaches from the status line's commands, which outlive the Settings window.</summary>
    public void Dispose()
    {
        _status.DownloadCommand.CanExecuteChanged -= OnStatusCommandChanged;
        _status.PauseCommand.CanExecuteChanged -= OnStatusCommandChanged;
    }

    public event EventHandler? CanExecuteChanged;

    private bool Installing => _status.Model == StatusViewModel.ModelState.Installing;

    public bool CanExecute(object? parameter) =>
        Installing ? _status.PauseCommand.CanExecute(null) : _status.DownloadCommand.CanExecute(null);

    public void Execute(object? parameter) => _ = ExecuteAsync(parameter);

    /// <summary>Runs the download until it ends, or the pause.</summary>
    public Task ExecuteAsync(object? parameter = null)
    {
        if (Installing)
            return _clock.GetUtcNow() - _started < PauseGuard ? Task.CompletedTask : _status.PauseCommand.ExecuteAsync();
        _started = _clock.GetUtcNow();
        return _status.DownloadCommand.ExecuteAsync();
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
