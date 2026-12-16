using TaskApp.Core;

namespace TaskApp.Ui.Now;

/// <summary>When a task shifted with "Done for now" should come back.</summary>
public enum DoneForNowWhen { LaterToday, Tomorrow, NextWeek }

/// <summary>Values submitted from the inline "Done for now" strip.</summary>
public sealed record DoneForNowRequest(string Note, TaskProgress Progress, DoneForNowWhen When);

/// <summary>
/// Inline "Done for now" strip shared by Now and TaskDetailView: optional one-line note,
/// status (In progress / Waiting on someone), and come-back time (Later today / Tomorrow / Next week).
/// </summary>
public sealed class DoneForNowViewModel : Observable
{
    private readonly string _scope;
    private readonly Func<DoneForNowRequest, Task> _onConfirm;
    private readonly Func<bool> _canOpen;
    private bool _isOpen;
    private string _note = string.Empty;
    private TaskProgress _progress = TaskProgress.InProgress;
    private DoneForNowWhen _when = DoneForNowWhen.Tomorrow;

    public DoneForNowViewModel(string scope, Func<DoneForNowRequest, Task> onConfirm, Func<bool> canOpen)
    {
        (_scope, _onConfirm, _canOpen) = (scope, onConfirm, canOpen);
        ToggleCommand = new AsyncCommand(() => { if (_isOpen) Close(); else Open(); return Task.CompletedTask; }, () => _isOpen || _canOpen());
        ConfirmCommand = new AsyncCommand(ConfirmAsync, () => _isOpen && _canOpen());
        CancelCommand = new AsyncCommand(() => { Close(); return Task.CompletedTask; });
    }

    public string StatusGroupName => $"DoneForNowStatus.{_scope}";
    public string WhenGroupName => $"DoneForNowWhen.{_scope}";

    public AsyncCommand ToggleCommand { get; }
    public AsyncCommand ConfirmCommand { get; }
    public AsyncCommand CancelCommand { get; }

    public bool IsOpen
    {
        get => _isOpen;
        private set { if (Set(ref _isOpen, value)) RaiseCanExecuteChanged(); }
    }

    public string Note { get => _note; set => Set(ref _note, value ?? string.Empty); }

    public TaskProgress Progress
    {
        get => _progress;
        set
        {
            if (value is not (TaskProgress.InProgress or TaskProgress.Waiting) || !Set(ref _progress, value)) return;
            Raise(nameof(IsInProgress));
            Raise(nameof(IsWaiting));
        }
    }

    public bool IsInProgress { get => _progress == TaskProgress.InProgress; set { if (value) Progress = TaskProgress.InProgress; } }
    public bool IsWaiting { get => _progress == TaskProgress.Waiting; set { if (value) Progress = TaskProgress.Waiting; } }

    public DoneForNowWhen When
    {
        get => _when;
        set
        {
            if (!Set(ref _when, value)) return;
            Raise(nameof(IsLaterToday));
            Raise(nameof(IsTomorrow));
            Raise(nameof(IsNextWeek));
        }
    }

    public bool IsLaterToday { get => _when == DoneForNowWhen.LaterToday; set { if (value) When = DoneForNowWhen.LaterToday; } }
    public bool IsTomorrow { get => _when == DoneForNowWhen.Tomorrow; set { if (value) When = DoneForNowWhen.Tomorrow; } }
    public bool IsNextWeek { get => _when == DoneForNowWhen.NextWeek; set { if (value) When = DoneForNowWhen.NextWeek; } }

    public void Open()
    {
        if (!_canOpen()) return;
        Note = string.Empty;
        Progress = TaskProgress.InProgress;
        When = DoneForNowWhen.Tomorrow;
        IsOpen = true;
    }

    public void Close()
    {
        if (!_isOpen && _note.Length == 0) return;
        Note = string.Empty;
        IsOpen = false;
    }

    public void RaiseCanExecuteChanged()
    {
        ToggleCommand.RaiseCanExecuteChanged();
        ConfirmCommand.RaiseCanExecuteChanged();
    }

    public static DateTimeOffset ResolveUntil(DateTimeOffset utcNow, int morningHour, TimeZoneInfo zone, DoneForNowWhen when) => when switch
    {
        DoneForNowWhen.LaterToday => SnoozeTimes.LaterToday(utcNow, zone) ?? utcNow + SnoozeTimes.LaterTodayGap,
        DoneForNowWhen.NextWeek => SnoozeTimes.NextWeekMorning(utcNow, morningHour, zone),
        _ => SnoozeTimes.NextWorkdayMorning(utcNow, morningHour, zone),
    };

    private Task ConfirmAsync()
    {
        if (!_isOpen || !_canOpen()) return Task.CompletedTask;
        var request = new DoneForNowRequest(_note, _progress, _when);
        Close();
        return _onConfirm(request);
    }
}
