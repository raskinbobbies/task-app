using System.Windows.Input;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Onboarding;

/// <summary>
/// 4-step first-run onboarding guide (and re-openable from Settings):
/// Step 1 gives a quick tour of Task, Step 2 chooses how far back to scan Outlook mail,
/// Step 3 pairs with Focus (optional), and Step 4 summarizes choices before saving and starting the scan.
/// </summary>
public sealed class OnboardingViewModel : Observable
{
    public const int TotalSteps = 4;
    public const int DefaultLookbackDays = 7;

    public const string LocalPrivacyNote =
        "Task reads Outlook locally on your PC using on-device AI — nothing leaves your machine.";

    public const string FocusIntro =
        "Focus is Task’s companion distraction-free workspace with a live task timer. Everything stays local on your PC.";

    public const string FocusDetectedText = "Focus detected on this PC";
    public const string FocusNotRunningText = "Focus not running yet";

    public static readonly Uri FocusDownloadUri = new("https://raskinbobbies.github.io/#focus");

    private readonly AppSettings _initial;
    private readonly IWorkspaceOpener? _workspaceOpener;
    private readonly Action<Uri>? _openUri;
    private readonly Action<AppSettings, bool> _onCompleted;
    private readonly AsyncCommand _next;
    private readonly AsyncCommand _back;
    private readonly AsyncCommand _skip;
    private readonly AsyncCommand _finish;
    private readonly AsyncCommand _downloadFocus;

    private int _step = 1;
    private int _lookbackDays;
    private bool _enableFocusBridge;
    private bool _finished;

    public OnboardingViewModel(
        AppSettings settings,
        IWorkspaceOpener? workspaceOpener,
        Action<Uri>? openUri,
        Action<AppSettings, bool> onCompleted)
    {
        _initial = settings ?? throw new ArgumentNullException(nameof(settings));
        _workspaceOpener = workspaceOpener;
        _openUri = openUri;
        _onCompleted = onCompleted ?? throw new ArgumentNullException(nameof(onCompleted));

        _lookbackDays = settings.InitialLookbackDays is 3 or 7 or 14 or 30
            ? settings.InitialLookbackDays
            : DefaultLookbackDays;
        _enableFocusBridge = !settings.OnboardingCompleted
            ? settings.OpenFocusOnStart || IsFocusDetected
            : settings.OpenFocusOnStart;

        _next = new AsyncCommand(() => { GoNext(); return Task.CompletedTask; }, () => CanGoNext && !_finished);
        _back = new AsyncCommand(() => { GoBack(); return Task.CompletedTask; }, () => CanGoBack && !_finished);
        _skip = new AsyncCommand(() => { Skip(); return Task.CompletedTask; }, () => !_finished);
        _finish = new AsyncCommand(() => { Finish(); return Task.CompletedTask; }, () => IsStep4 && !_finished);
        _downloadFocus = new AsyncCommand(() => { DownloadFocus(); return Task.CompletedTask; });
    }

    /// <summary>Returns true only for a brand-new install that has not completed onboarding and has no existing tasks.</summary>
    public static bool ShouldShowOnStartup(AppSettings settings, bool hasExistingTasks) =>
        !settings.OnboardingCompleted && !hasExistingTasks;

    /// <summary>Validates that an external URI is an absolute HTTPS URL before handing it to the shell.</summary>
    public static bool IsSafeHttpsUri(Uri? uri) =>
        uri is { IsAbsoluteUri: true } && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    public int Step => _step;
    public string StepIndicator => $"Step {_step} of {TotalSteps}";
    public bool IsStep1 => _step == 1;
    public bool IsStep2 => _step == 2;
    public bool IsStep3 => _step == 3;
    public bool IsStep4 => _step == 4;
    public bool IsStep2OrLater => _step >= 2;
    public bool IsStep3OrLater => _step >= 3;
    public bool IsStep4OrLater => _step >= 4;
    public bool CanGoBack => _step > 1;
    public bool CanGoNext => _step < TotalSteps;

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
            Raise(nameof(LookbackSummary));
        }
    }

    public bool IsLookback3 { get => _lookbackDays == 3; set { if (value) LookbackDays = 3; } }
    public bool IsLookback7 { get => _lookbackDays == 7; set { if (value) LookbackDays = 7; } }
    public bool IsLookback14 { get => _lookbackDays == 14; set { if (value) LookbackDays = 14; } }
    public bool IsLookback30 { get => _lookbackDays == 30; set { if (value) LookbackDays = 30; } }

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

    public string LookbackSummary =>
        $"Scanning last {_lookbackDays} {(_lookbackDays == 1 ? "day" : "days")} of Outlook mail";

    public string FocusSummary =>
        _enableFocusBridge ? "Focus bridge: On" : "Focus bridge: Off";

    public ICommand NextCommand => _next;
    public ICommand BackCommand => _back;
    public ICommand SkipCommand => _skip;
    public ICommand FinishCommand => _finish;
    public ICommand DownloadFocusCommand => _downloadFocus;

    /// <summary>Re-queries Focus availability (for example when entering Step 3).</summary>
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

    public void Skip()
    {
        if (_finished) return;
        _finished = true;
        RaiseCommandStates();
        _onCompleted(_initial with { OnboardingCompleted = true }, true);
    }

    public void Finish()
    {
        if (_finished || !IsStep4) return;
        _finished = true;
        RaiseCommandStates();
        var updated = _initial with
        {
            OnboardingCompleted = true,
            InitialLookbackDays = _lookbackDays,
            OpenFocusOnStart = _enableFocusBridge,
        };
        _onCompleted(updated, false);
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
        Raise(nameof(StepIndicator));
        Raise(nameof(IsStep1));
        Raise(nameof(IsStep2));
        Raise(nameof(IsStep3));
        Raise(nameof(IsStep4));
        Raise(nameof(IsStep2OrLater));
        Raise(nameof(IsStep3OrLater));
        Raise(nameof(IsStep4OrLater));
        Raise(nameof(CanGoBack));
        Raise(nameof(CanGoNext));
        if (_step == 3) RefreshFocusStatus();
        RaiseCommandStates();
    }

    private void RaiseCommandStates()
    {
        _next.RaiseCanExecuteChanged();
        _back.RaiseCanExecuteChanged();
        _skip.RaiseCanExecuteChanged();
        _finish.RaiseCanExecuteChanged();
    }
}
