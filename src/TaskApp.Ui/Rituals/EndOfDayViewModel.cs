using System.Collections.ObjectModel;
using TaskApp.Core;

namespace TaskApp.Ui.Rituals;

/// <summary>One finished task in today's done list, clickable to open its detail page.</summary>
public sealed record DoneTaskRow(Guid Id, string Summary, string AutomationId);

/// <summary>
/// End of day: a summary, not a to-do list. Opening it only reads: it says what got done and what is still open.
/// The owner moves the open tasks to tomorrow morning with one button ("Carry over 2 to tomorrow"), and can Undo
/// that for <see cref="UndoWindow"/> on the same day, while the screen stays open (then the Undo link goes away). Undo only puts back tasks the
/// carry-over still holds: one marked Done (or moved) since stays as it is.
/// </summary>
public sealed class EndOfDayViewModel : Observable
{
    /// <summary>How many done items the faint list shows before "and N more".</summary>
    public const int DoneShown = 5;

    private readonly CoreGateway _core;
    private readonly TimeProvider _clock;
    /// <summary>How long after a carry-over its Undo is offered.</summary>
    public static readonly TimeSpan UndoWindow = TimeSpan.FromMinutes(10);

    private List<TaskItem> _carried = [];
    private DateTimeOffset _carriedAt;

    private bool _morningIsToday;
    private int _doneCount;
    private int _openCount;
    private int _waitingCount;
    private bool _loaded;
    private bool _busy;
    private string? _status;
    private Func<Task>? _retry;

    public EndOfDayViewModel(CoreGateway core, TimeProvider? clock = null)
    {
        _core = core;
        _clock = clock ?? TimeProvider.System;
        CarryOverCommand = new AsyncCommand(() => Gated(CarryOver), () => !_busy && CanCarryOver);
        UndoCommand = new AsyncCommand(() => Gated(Undo), () => !_busy && CanUndo);
        RetryCommand = new AsyncCommand(() => Gated(() => { Trying(); return _retry?.Invoke() ?? Task.CompletedTask; }), () => !_busy && _retry is not null);
        CloseCommand = new AsyncCommand(() => { Closed?.Invoke(); return Task.CompletedTask; });
    }

    public event Action? Closed;
    /// <summary>Raised after Carry over or Undo updates tasks, so a hosting view can refresh its schedule.</summary>
    public event Action? Changed;

    public AsyncCommand CarryOverCommand { get; }
    public AsyncCommand UndoCommand { get; }
    public AsyncCommand RetryCommand { get; }
    public AsyncCommand CloseCommand { get; }

    /// <summary>Up to <see cref="DoneShown"/> of today's done items, most recent first.</summary>
    public ObservableCollection<string> Done { get; } = [];

    /// <summary>Today's done items with task IDs, so the Today view can open a task's detail page.</summary>
    public ObservableCollection<DoneTaskRow> DoneItems { get; } = [];

    public int DoneCount => _doneCount;
    public int OpenCount => _openCount;
    public bool HasDone => Done.Count > 0;
    public string DoneTodaySummary => _doneCount == 0 ? "Nothing finished yet today." : _doneCount == 1 ? "1 finished today." : $"{_doneCount} finished today.";

    /// <summary>"and 3 more", or empty.</summary>
    public string MoreDoneText => _doneCount > DoneShown ? $"and {_doneCount - DoneShown} more" : string.Empty;

    public bool HasMoreDone => _doneCount > DoneShown;

    /// <summary>
    /// Before carrying over: "3 done today. 2 still open." After (or with nothing open): "3 done today. 2 carry over
    /// to tomorrow at 9." (after midnight, "this morning at 9"). Never a scold when nothing got done.
    /// </summary>
    public string Summary
    {
        get
        {
            var hour = _core.Service.Options.MorningHour;
            var rest = (_openCount, _waitingCount) switch
            {
                (> 0, _) => $"{_openCount} still open",
                (_, 0) => "nothing carries over",
                (_, 1) => $"1 carries over to {MorningWord} at {hour}",
                var (_, n) => $"{n} carry over to {MorningWord} at {hour}",
            };
            return _doneCount == 0
                ? $"Nothing ticked off today — {rest}."
                : $"{_doneCount} done today. {char.ToUpperInvariant(rest[0])}{rest[1..]}.";
        }
    }

    /// <summary>The summary is ready to show (loaded, and the last load didn't fail).</summary>
    public bool HasSummary => _loaded && !HasStatus;

    /// <summary>Open tasks wait to be carried over: the primary button is "Carry over N to tomorrow".</summary>
    public bool CanCarryOver => HasSummary && _openCount > 0;

    public string CarryOverText => $"Carry over {_openCount} to {MorningWord}";

    /// <summary>"tomorrow", or "this morning" between midnight and the morning hour.</summary>
    private string MorningWord => _morningIsToday ? "this morning" : "tomorrow";

    /// <summary>Nothing left to carry over: Close is the main button.</summary>
    public bool CloseIsMain => !CanCarryOver;

    /// <summary>The carry-over made on this screen can still be undone: within <see cref="UndoWindow"/>, on the
    /// same local day, and the screen hasn't been reopened.</summary>
    public bool CanUndo => _carried.Count > 0 && !UndoExpired;

    /// <summary>The view calls this on a timer while it is shown: once the Undo has expired the snapshot is dropped
    /// and the Undo link goes away, instead of staying drawn and doing nothing.</summary>
    public void ExpireUndo()
    {
        if (_carried.Count == 0 || !UndoExpired) return;
        _carried = [];
        Raise(nameof(CanUndo));
        RaiseCommands();
    }

    private bool UndoExpired
    {
        get
        {
            var now = _clock.GetUtcNow();
            return now - _carriedAt > UndoWindow || LocalDate(now) != LocalDate(_carriedAt);
        }
    }

    public string? Status { get => _status; private set { if (Set(ref _status, value)) Raise(nameof(HasStatus)); } }
    public bool HasStatus => _status is not null;

    /// <summary>Loads the summary when the screen opens. Reads only; never changes a task.</summary>
    public Task LoadAsync()
    {
        _carried = [];
        return ReadAsync();
    }

    /// <summary>Reloads counts and done items without dropping an active Undo snapshot.</summary>
    public Task RefreshAsync() => ReadAsync();

    private async Task ReadAsync()
    {
        try
        {
            // Core stores which tasks a carry-over moved, so this survives a restart and leaves out tasks the owner
            // snoozed to the same morning themselves.
            var (done, open, carried, morning) = await _core.RunAsync(s =>
                (s.DoneToday(), s.EndOfDay().Count, s.CarriedOverToMorning().Count, s.NextMorning()));
            _morningIsToday = LocalDate(morning) == LocalDate(_clock.GetUtcNow());
            Done.Clear();
            DoneItems.Clear();
            foreach (var t in done.Take(DoneShown))
            {
                Done.Add(t.Summary);
                DoneItems.Add(new DoneTaskRow(t.Id, t.Summary, $"EndOfDay.Done.{DoneItems.Count + 1}"));
            }
            (_doneCount, _openCount, _waitingCount, _loaded) = (done.Count, open, carried, true);
            Fail(null, null);
        }
        catch (Exception ex)
        {
            UiLog.Error("end of day", ex);
            Fail("Couldn't load your day.", ReadAsync);
        }
        Show();
    }

    private async Task CarryOver()
    {
        Trying();
        try
        {
            _carried = [.. await _core.ActAsync(s => s.CarryOverToTomorrow())];
            _carriedAt = _clock.GetUtcNow();
            Fail(null, null);
        }
        catch (Exception ex)
        {
            UiLog.Error("end of day carry over", ex);
            Fail("Couldn't move them to tomorrow.", CarryOver);
            Show();
            return;
        }
        await ReadAsync();
        Changed?.Invoke();
    }

    private async Task Undo()
    {
        try
        {
            ExpireUndo(); // the key can arrive before the view's timer has hidden a stale Undo
            var carried = _carried;
            if (carried.Count == 0)
            {
                if (HasStatus) await ReadAsync(); // "Try again" after the Undo ran out: nothing left to undo, so show the day
                return;
            }
            Trying();
            await _core.ActAsync(s => s.UndoCarryOver(carried));
            _carried = [];
            Fail(null, null);
        }
        catch (Exception ex)
        {
            UiLog.Error("end of day undo", ex);
            Fail("Couldn't undo.", Undo);
            Show();
            return;
        }
        await ReadAsync();
        Changed?.Invoke();
    }

    /// <summary>Empties the error line while an action runs, so that the same failure again is a change a screen reader
    /// hears. The line and "Try again" stay.</summary>
    private void Trying()
    {
        if (HasStatus) Status = "";
    }

    /// <summary>One action at a time: a second click (or Enter then U) waits for nothing and does nothing.</summary>
    private async Task Gated(Func<Task> run)
    {
        if (_busy) return;
        _busy = true;
        RaiseCommands();
        try { await run(); }
        finally
        {
            _busy = false;
            RaiseCommands();
        }
    }

    private DateOnly LocalDate(DateTimeOffset at) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, _clock.LocalTimeZone).DateTime);

    private void Fail(string? message, Func<Task>? retry)
    {
        Status = message;
        _retry = retry;
    }

    private void Show()
    {
        foreach (var name in new[] { nameof(Summary), nameof(DoneTodaySummary), nameof(DoneCount), nameof(OpenCount), nameof(HasDone), nameof(MoreDoneText),
                     nameof(HasMoreDone), nameof(HasSummary), nameof(CanCarryOver), nameof(CarryOverText), nameof(CloseIsMain), nameof(CanUndo) })
            Raise(name);
        RaiseCommands();
    }

    private void RaiseCommands()
    {
        foreach (var c in new[] { CarryOverCommand, UndoCommand, RetryCommand }) c.RaiseCanExecuteChanged();
    }
}
