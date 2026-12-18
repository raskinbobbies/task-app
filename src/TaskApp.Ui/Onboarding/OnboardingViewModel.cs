using System.Windows.Input;
using TaskApp.Core;
using TaskApp.Ui.Memory;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Onboarding;

/// <summary>Underlying app screen that a spotlight tour stop highlights.</summary>
public enum OnboardingTourScreen { Now, Waiting, AllTasks }

/// <summary>Live UI element region highlighted by a spotlight tour stop.</summary>
public enum OnboardingSpotlightTarget
{
    None,
    NavTriage,
    HeroDecisions,
    TodayPlan,
    AllTasks,
    NavCopilot,
    NavContacts,
    NavAddTask,
}

/// <summary>
/// First-run onboarding guide (and re-openable from Settings):
/// a 7-stop live spotlight tour with real cutouts over the app screens, followed by 3 setup steps
/// (mail scan window with work-laptop time estimates, optional Focus pairing, and summary before starting the scan).
/// </summary>
public sealed class OnboardingViewModel : Observable
{
    public const int TotalTourStops = 7;
    public const int TotalSetupSteps = 3;
    public const int TotalSteps = TotalTourStops + TotalSetupSteps;
    public const int DefaultLookbackDays = 7;

    public const string LocalPrivacyNote =
        "Task reads Outlook locally on your PC using on-device AI — nothing leaves your machine.";

    public const string LookbackEstimateNote =
        "Estimates are for a typical work laptop running local AI on CPU. Task runs quietly in the background while plugged in — you can start using it right away as tasks appear.";

    public const string FocusIntro =
        "Focus is Task’s companion workspace with an inline task timer. Turning on the local bridge in either app syncs it to the other automatically.";

    public const string FocusDetectedText = "Focus detected on this PC";
    public const string FocusNotRunningText = "Focus not running yet";
    public const string MyRolePlaceholder = "e.g. Finance Ops lead — owns monthly close and vendor approvals";
    public const int MyRoleMaxLength = MemoryViewModel.RoleMaxLength;

    public static readonly Uri FocusDownloadUri = new("https://raskinbobbies.github.io/#focus");

    private readonly AppSettings _initial;
    private readonly IWorkspaceOpener? _workspaceOpener;
    private readonly Action<Uri>? _openUri;
    private readonly Action<AppSettings, bool> _onCompleted;
    private readonly MemoryStore? _memory;
    private readonly AsyncCommand _next;
    private readonly AsyncCommand _back;
    private readonly AsyncCommand _skipTour;
    private readonly AsyncCommand _skip;
    private readonly AsyncCommand _finish;
    private readonly AsyncCommand _downloadFocus;

    private int _step = 1;
    private OnboardingTourScreen _lastTourScreen = OnboardingTourScreen.Now;
    private int _lookbackDays;
    private string _myRole = string.Empty;
    private bool _markOutlookReadOnTriage;
    private bool _enableFocusBridge;
    private bool _finished;

    public OnboardingViewModel(
        AppSettings settings,
        IWorkspaceOpener? workspaceOpener,
        Action<Uri>? openUri,
        Action<AppSettings, bool> onCompleted,
        bool? sharedFocusEnabled = null,
        MemoryStore? memory = null)
    {
        _initial = settings ?? throw new ArgumentNullException(nameof(settings));
        _workspaceOpener = workspaceOpener;
        _openUri = openUri;
        _onCompleted = onCompleted ?? throw new ArgumentNullException(nameof(onCompleted));
        _memory = memory;

        _lookbackDays = settings.InitialLookbackDays is 3 or 7 or 14 or 30
            ? settings.InitialLookbackDays
            : DefaultLookbackDays;
        _markOutlookReadOnTriage = settings.MarkOutlookReadOnTriage;
        _enableFocusBridge = sharedFocusEnabled ??
            (settings.OpenFocusOnStart || (!settings.OnboardingCompleted && IsFocusDetected));

        _next = new AsyncCommand(() => { GoNext(); return Task.CompletedTask; }, () => CanGoNext && !_finished);
        _back = new AsyncCommand(() => { GoBack(); return Task.CompletedTask; }, () => CanGoBack && !_finished);
        _skipTour = new AsyncCommand(() => { SkipTour(); return Task.CompletedTask; }, () => IsTourActive && !_finished);
        _skip = new AsyncCommand(() => { Skip(); return Task.CompletedTask; }, () => !_finished);
        _finish = new AsyncCommand(() => { Finish(); return Task.CompletedTask; }, () => IsSetupStep3 && !_finished);
        _downloadFocus = new AsyncCommand(() => { DownloadFocus(); return Task.CompletedTask; });
    }

    /// <summary>Raised when stepping through the tour or entering setup needs a different underlying screen shown.</summary>
    public event Action<OnboardingTourScreen>? TourScreenRequested;

    /// <summary>Returns true only for a brand-new install that has not completed onboarding and has no existing tasks.</summary>
    public static bool ShouldShowOnStartup(AppSettings settings, bool hasExistingTasks) =>
        !settings.OnboardingCompleted && !hasExistingTasks;

    /// <summary>Validates that an external URI is an absolute HTTPS URL before handing it to the shell.</summary>
    public static bool IsSafeHttpsUri(Uri? uri) =>
        uri is { IsAbsoluteUri: true } && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    /// <summary>Typical work-laptop CPU scan-time estimate for an initial mail lookback window.</summary>
    public static string LookbackTimeEstimateFor(int days) => days switch
    {
        <= 3 => "~3–6 min",
        <= 7 => "~8–15 min",
        <= 14 => "~15–30 min",
        _ => "~30–60+ min",
    };

    /// <summary>Short guidance subtitle for an initial mail lookback window.</summary>
    public static string LookbackHintFor(int days) => days switch
    {
        <= 3 => "Fastest start",
        <= 7 => "Good balance",
        <= 14 => "Runs quietly in background",
        _ => "Best while plugged in",
    };

    public int Step => _step;
    public bool IsTourActive => _step <= TotalTourStops;
    public bool IsSetupActive => _step > TotalTourStops;
    public int TourStop => IsTourActive ? _step : 0;
    public int SetupStep => IsSetupActive ? _step - TotalTourStops : 0;

    public string StepIndicator => IsTourActive
        ? $"Tour {_step} of {TotalTourStops}"
        : $"Setup {_step - TotalTourStops} of {TotalSetupSteps}";

    public bool IsTourStop2OrLater => _step >= 2;
    public bool IsTourStop3OrLater => _step >= 3;
    public bool IsTourStop4OrLater => _step >= 4;
    public bool IsTourStop5OrLater => _step >= 5;
    public bool IsTourStop6OrLater => _step >= 6;
    public bool IsTourStop7OrLater => _step >= 7;

    public bool IsSetupStep1 => _step == TotalTourStops + 1;
    public bool IsSetupStep2 => _step == TotalTourStops + 2;
    public bool IsSetupStep3 => _step == TotalTourStops + 3;
    public bool IsSetupStep2OrLater => _step >= TotalTourStops + 2;
    public bool IsSetupStep3OrLater => _step >= TotalTourStops + 3;

    public bool CanGoBack => _step > 1;
    public bool CanGoNext => _step < TotalSteps;

    public OnboardingTourScreen CurrentTourScreen => _step switch
    {
        4 => OnboardingTourScreen.AllTasks,
        _ => OnboardingTourScreen.Now,
    };

    public OnboardingSpotlightTarget CurrentSpotlightTarget => _step switch
    {
        1 => OnboardingSpotlightTarget.NavTriage,
        2 => OnboardingSpotlightTarget.HeroDecisions,
        3 => OnboardingSpotlightTarget.TodayPlan,
        4 => OnboardingSpotlightTarget.AllTasks,
        5 => OnboardingSpotlightTarget.NavCopilot,
        6 => OnboardingSpotlightTarget.NavContacts,
        7 => OnboardingSpotlightTarget.NavAddTask,
        _ => OnboardingSpotlightTarget.None,
    };

    public string TourTitle => _step switch
    {
        1 => "Triage & Refresh",
        2 => "Now actions & Done ▾",
        3 => "Today’s plan & Meetings",
        4 => "All tasks, Merge & Categories",
        5 => "Ask Copilot (Teams & transcripts)",
        6 => "Contacts, Priority & Org Chart",
        7 => "Capture from anywhere",
        _ => string.Empty,
    };

    public string TourBody => _step switch
    {
        1 => "New Outlook asks land in Triage. Use K (Keep), S (Tomorrow), D (Done), N (Dismiss), or O (Open in Outlook). Click ↻ or press F5 anytime to sync right away.",
        2 => "Click Start (or Launch in Focus), Done, or Dismiss. Done never ignores future emails on the thread. Click the ▾ next to Done to pause with a progress note or move to Tomorrow. Use ⋯ for Draft a reply, Effort, or Status.",
        3 => "Drag tasks (or Alt+Up/Down) around indigo meetings to reshape your day. After meetings, Task pops up a quick capture card with hold-Space voice-to-text (local Whisper), or click Prep / Actions on any meeting.",
        4 => "Search with / or Ctrl+F, and check Waiting on for asks auto-tracked from Sent Items. Inside a task: click the top Category pill (local AI learns to auto-tag), use ⋯ → Fold into… to merge duplicate tasks, or click the thread icon for the latest reply.",
        5 => "Local Outlook can't read Teams chats or meeting transcripts. Ask Copilot is an optional manual copy/paste bridge (Task never calls Copilot) that pulls proposed tasks and contact emails back into Task.",
        6 => "Switch between List and a zoomable Org Chart Map, add searchable personal memos, and set a person's priority (Top, High, Normal, Low) to boost their tasks on Now.",
        7 => "Global hotkeys work in any app (rebindable in Settings → Shortcuts): Ctrl+Alt+Space for a quick note, Ctrl+Alt+V from clipboard, and Win+Shift+A to OCR a screen region.",
        _ => string.Empty,
    };

    public int LookbackDays
    {
        get => _lookbackDays;
        set
        {
            var clamped = Math.Clamp(value, 1, 30);
            if (!Set(ref _lookbackDays, clamped)) return;
            Raise(nameof(IsLookback3));
            Raise(nameof(IsLookback7));
            Raise(nameof(IsLookback14));
            Raise(nameof(IsLookback30));
            Raise(nameof(LookbackTimeEstimate));
            Raise(nameof(LookbackSummary));
        }
    }

    public bool IsLookback3 { get => _lookbackDays == 3; set { if (value) LookbackDays = 3; } }
    public bool IsLookback7 { get => _lookbackDays == 7; set { if (value) LookbackDays = 7; } }
    public bool IsLookback14 { get => _lookbackDays == 14; set { if (value) LookbackDays = 14; } }
    public bool IsLookback30 { get => _lookbackDays == 30; set { if (value) LookbackDays = 30; } }

    public string LookbackTimeEstimate => LookbackTimeEstimateFor(_lookbackDays);

    public string MyRole
    {
        get => _myRole;
        set => Set(ref _myRole, value ?? string.Empty);
    }

    public bool IsFocusDetected => _workspaceOpener?.IsAvailable == true;
    public string FocusStatusText => IsFocusDetected ? FocusDetectedText : FocusNotRunningText;

    public bool EnableFocusBridge
    {
        get => _enableFocusBridge;
        set
        {
            if (!Set(ref _enableFocusBridge, value)) return;
            Raise(nameof(FocusSummary));
        }
    }

    public bool MarkOutlookReadOnTriage
    {
        get => _markOutlookReadOnTriage;
        set
        {
            if (!Set(ref _markOutlookReadOnTriage, value)) return;
            Raise(nameof(OutlookReadSummary));
        }
    }

    public string LookbackSummary =>
        $"Scanning last {_lookbackDays} {(_lookbackDays == 1 ? "day" : "days")} of Outlook mail ({LookbackTimeEstimate})";

    public string OutlookReadSummary =>
        _markOutlookReadOnTriage
            ? "Outlook read status: Mark read on triage"
            : "Outlook read status: Leave unchanged (read-only)";

    public string FocusSummary =>
        _enableFocusBridge ? "Focus bridge: On" : "Focus bridge: Off";

    public ICommand NextCommand => _next;
    public ICommand BackCommand => _back;
    public ICommand SkipTourCommand => _skipTour;
    public ICommand SkipCommand => _skip;
    public ICommand FinishCommand => _finish;
    public ICommand DownloadFocusCommand => _downloadFocus;

    /// <summary>Re-queries Focus availability (for example when entering Setup Step 2).</summary>
    public void RefreshFocusStatus()
    {
        Raise(nameof(IsFocusDetected));
        Raise(nameof(FocusStatusText));
    }

    public void GoNext()
    {
        if (!CanGoNext || _finished) return;
        SetStep(_step + 1);
    }

    public void GoBack()
    {
        if (!CanGoBack || _finished) return;
        SetStep(_step - 1);
    }

    public void SkipTour()
    {
        if (!IsTourActive || _finished) return;
        SetStep(TotalTourStops + 1);
    }

    public void Skip()
    {
        if (_finished) return;
        _finished = true;
        RaiseCommandStates();
        _onCompleted(_initial with { OnboardingCompleted = true }, true);
    }

    public void Finish()
    {
        if (_finished || !IsSetupStep3) return;
        _finished = true;
        RaiseCommandStates();
        SaveOptionalRole();
        var updated = _initial with
        {
            OnboardingCompleted = true,
            InitialLookbackDays = _lookbackDays,
            MarkOutlookReadOnTriage = _markOutlookReadOnTriage,
            OpenFocusOnStart = _enableFocusBridge,
        };
        _onCompleted(updated, false);
    }

    private void SaveOptionalRole()
    {
        if (_memory is null) return;
        var text = _myRole.Trim();
        if (text.Length == 0) return;
        if (text.Length > MyRoleMaxLength) text = text[..MyRoleMaxLength];
        try
        {
            var existing = _memory.List().FirstOrDefault(e => e.Note.Fields.Kind == MemoryKind.Role);
            var fields = new NoteFields(MemoryKind.Role, Text: text);
            if (existing is not null) _memory.Edit(existing.Note.Id, fields);
            else _memory.Add(fields, MemoryOrigin.Owner);
        }
        catch (Exception ex) { UiLog.Error("onboarding: save role", ex); }
    }

    public void DownloadFocus()
    {
        if (IsSafeHttpsUri(FocusDownloadUri))
            _openUri?.Invoke(FocusDownloadUri);
    }

    private void SetStep(int step)
    {
        _step = Math.Clamp(step, 1, TotalSteps);
        Raise(nameof(Step));
        Raise(nameof(IsTourActive));
        Raise(nameof(IsSetupActive));
        Raise(nameof(TourStop));
        Raise(nameof(SetupStep));
        Raise(nameof(StepIndicator));
        Raise(nameof(IsTourStop2OrLater));
        Raise(nameof(IsTourStop3OrLater));
        Raise(nameof(IsTourStop4OrLater));
        Raise(nameof(IsTourStop5OrLater));
        Raise(nameof(IsTourStop6OrLater));
        Raise(nameof(IsTourStop7OrLater));
        Raise(nameof(IsSetupStep1));
        Raise(nameof(IsSetupStep2));
        Raise(nameof(IsSetupStep3));
        Raise(nameof(IsSetupStep2OrLater));
        Raise(nameof(IsSetupStep3OrLater));
        Raise(nameof(CanGoBack));
        Raise(nameof(CanGoNext));
        Raise(nameof(CurrentTourScreen));
        Raise(nameof(CurrentSpotlightTarget));
        Raise(nameof(TourTitle));
        Raise(nameof(TourBody));
        if (IsSetupStep2) RefreshFocusStatus();
        RaiseCommandStates();

        var screen = CurrentTourScreen;
        if (screen != _lastTourScreen)
        {
            _lastTourScreen = screen;
            TourScreenRequested?.Invoke(screen);
        }
    }

    private void RaiseCommandStates()
    {
        _next.RaiseCanExecuteChanged();
        _back.RaiseCanExecuteChanged();
        _skipTour.RaiseCanExecuteChanged();
        _skip.RaiseCanExecuteChanged();
        _finish.RaiseCanExecuteChanged();
    }
}
