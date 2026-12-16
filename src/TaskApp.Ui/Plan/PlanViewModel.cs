using System.Collections.ObjectModel;
using TaskApp.Core;
using TaskApp.Core.Copilot;
using TaskApp.Ui.Meetings;
using TaskApp.Ui.Rituals;

namespace TaskApp.Ui.Plan;

/// <summary>One line on the plan screen: the time, the title, and a few words of why (or what it needs).</summary>
public sealed record PlanRow(string AutomationId, string Time, string Title, string? Detail, bool IsMeeting,
    MeetingPrepBox? Prep = null, AsyncCommand? RecordActionsCommand = null,
    Guid? TaskId = null, bool CanMoveUp = false, bool CanMoveDown = false,
    TaskUrgency Urgency = TaskUrgency.None)
{
    public bool HasDetail => !string.IsNullOrEmpty(Detail);
    public bool HasPrep => Prep is not null;
    public bool HasActions => RecordActionsCommand is not null;
    public bool IsTask => !IsMeeting && TaskId is not null;
    public string TimeId => AutomationId + ".Time";
    public string TitleId => AutomationId + ".Title";
    public string DetailId => AutomationId + ".Detail";
    public string ActionsId => AutomationId + ".Actions";
    public string ActionsName => $"Record actions: {Title}";
    public string OpenId => AutomationId + ".Open";
    public string MoveUpId => AutomationId + ".MoveUp";
    public string MoveDownId => AutomationId + ".MoveDown";
    public string MoveUpName => $"Move up: {Title}";
    public string MoveDownName => $"Move down: {Title}";

    /// <summary>What a screen reader says for the line.</summary>
    public string SpokenName => (IsMeeting ? "Meeting " : "") + $"{Time}, {Title}" + (Detail is null ? "" : $", {Detail}");
}

/// <summary>
/// "Prep for Copilot" under a meeting row: the prompt read-only and a Copy button (<c>docs/COPILOT.md</c>, F12). Closed
/// until the row's icon opens it; copying is the owner's click, and Task never contacts Copilot.
/// </summary>
public sealed class MeetingPrepBox : Observable
{
    private readonly Func<string, bool> _copy;
    private readonly Action<MeetingPrepBox> _opened;
    private bool _open;
    private string? _notice;

    internal MeetingPrepBox(string key, string rowId, string subject, string prompt, Func<string, bool> copy, Action<MeetingPrepBox> opened)
    {
        (Key, Prompt, _copy, _opened) = (key, prompt, copy, opened);
        ToggleName = $"Prep for Copilot: {subject}";
        ToggleId = rowId + ".Prep";
        PromptId = rowId + ".Prep.Prompt";
        CopyId = rowId + ".Prep.Copy";
        NoticeId = rowId + ".Prep.Notice";
        ToggleCommand = new AsyncCommand(() => { IsOpen = !IsOpen; return Task.CompletedTask; });
        CopyCommand = new AsyncCommand(() =>
        {
            Notice = _copy(Prompt) ? PlanViewModel.CopilotCopiedText : PlanViewModel.CopyFailedText;
            return Task.CompletedTask;
        });
    }

    /// <summary>The meeting, so a plan made again can open the same box.</summary>
    internal string Key { get; }

    /// <summary>The exact text Copy puts on the clipboard.</summary>
    public string Prompt { get; }

    public string ToggleName { get; }
    public string ToggleId { get; }
    public string PromptId { get; }
    public string CopyId { get; }
    public string NoticeId { get; }
    public AsyncCommand ToggleCommand { get; }
    public AsyncCommand CopyCommand { get; }

    public bool IsOpen
    {
        get => _open;
        internal set
        {
            if (!Set(ref _open, value)) return;
            if (value) _opened(this);
            else Notice = null;
        }
    }

    public string? Notice { get => _notice; internal set { if (Set(ref _notice, value)) Raise(nameof(HasNotice)); } }
    public bool HasNotice => !string.IsNullOrEmpty(_notice);
}

/// <summary>
/// Plan my day: today from now to the end of the working day, with the meetings Task knows of and the ranked tasks
/// suggested for the gaps between them (<see cref="DayPlanner"/>). A suggestion only: opening or reloading the
/// screen writes nothing to the calendar and changes no task, except that reading the ranking wakes snoozes that
/// have run out, as the Now screen does. If the calendar can't be read the plan is made
/// against an empty calendar and says so. Solo blocks (focus time, lunch) are busy like any meeting.
/// </summary>
public sealed class PlanViewModel : Observable
{
    /// <summary>A calendar read that takes longer than this is given up on (Outlook may be stalled or asking).</summary>
    public static readonly TimeSpan CalendarTimeout = TimeSpan.FromSeconds(10);

    public const string NoCalendarText =
        "Task can't see your calendar right now, so this plans as if you had no meetings. Open Outlook, then come back.";

    /// <summary>How many "Won't fit today" rows show before "and N more" (no big lists).</summary>
    public const int WontFitShown = 5;

    public const string SuggestionText = "A suggestion only. Nothing is added to your calendar.";

    public const string CopilotCopiedText = "Copied. Paste it into Copilot.";
    public const string CopyFailedText = "Couldn't copy. Select the prompt and press Ctrl+C.";
    public const string CopilotHintText = "Copilot sees your meetings; Task doesn't. Copy this, then paste it into Copilot.";

    private readonly CoreGateway _core;
    private readonly Func<CancellationToken, Task<IReadOnlyList<CalendarMeeting>>>? _calendar;
    private readonly Func<TimeOnly> _dayEnd;
    private readonly Func<bool> _energyLow;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _calendarTimeout;
    private readonly Func<string, bool>? _copy;
    private readonly Func<CalendarMeeting, Task>? _recordMeetingActions;
    private List<MeetingPrepBox> _boxes = [];
    private Dictionary<(string RowId, CalendarMeeting Meeting), AsyncCommand> _actionCommands = [];
    private string? _copilotPrompt, _copilotNotice;
    private bool _promptPreviewOpen;
    private bool _openedForWrapUp;
    private bool _resetWrapUp;
    private int _wontFitCount;
    private bool _dayIsOver;
    private string _summary = "";
    private string _dayEndText = "";
    private string? _calendarNote;
    private string? _status;
    private bool _loaded;
    private Task? _running;
    private bool _again;
    private DateOnly? _preferredOrderDate;
    private List<Guid>? _preferredOrder;
    private (DateTimeOffset Now, IReadOnlyList<RankedTask> Ranked, string? Note,
        Dictionary<BusyInterval, CalendarMeeting> Busy, List<Guid> TaskOrder)? _lastPlan;

    /// <param name="calendar">Today's meetings; null, or throwing, means "no calendar".</param>
    /// <param name="dayEnd">The local time the working day ends (the end-of-day setting).</param>
    /// <param name="energyLow">The Now screen's energy switch, so the order matches the Now card.</param>
    /// <param name="copyToClipboard">Puts text on the clipboard out of history and cloud sync (false: it failed). Null: no
    /// "Copy for Copilot" shows.</param>
    /// <param name="recordMeetingActions">Opens the meeting actions prompt immediately for a meeting row. Null: no
    /// "Actions" button shows.</param>
    /// <param name="wrapUp">Shared end-of-day state (done today, carry over, undo). When null, one is created.</param>
    public PlanViewModel(CoreGateway core, Func<CancellationToken, Task<IReadOnlyList<CalendarMeeting>>>? calendar,
        Func<TimeOnly> dayEnd, TimeProvider? clock = null, Func<bool>? energyLow = null, TimeSpan? calendarTimeout = null,
        Func<string, bool>? copyToClipboard = null, Func<CalendarMeeting, Task>? recordMeetingActions = null,
        EndOfDayViewModel? wrapUp = null)
    {
        _copy = copyToClipboard;
        _recordMeetingActions = recordMeetingActions;
        _calendarTimeout = calendarTimeout ?? CalendarTimeout;
        (_core, _calendar, _dayEnd) = (core, calendar, dayEnd);
        _clock = clock ?? TimeProvider.System;
        _energyLow = energyLow ?? (() => false);
        WrapUp = wrapUp ?? new EndOfDayViewModel(core, _clock);
        WrapUp.Changed += () => _ = RefreshAsync();
        WrapUp.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(EndOfDayViewModel.DoneCount) or nameof(EndOfDayViewModel.OpenCount) or "" or null)
            {
                Raise(nameof(DoneStatText));
                Raise(nameof(OpenStatText));
                Raise(nameof(StatsSpoken));
            }
            if (e.PropertyName is nameof(EndOfDayViewModel.CanCarryOver) or "" or null)
            {
                Raise(nameof(CarryIsDefault));
                Raise(nameof(BackIsDefault));
            }
        };
        CloseCommand = new AsyncCommand(() => { Closed?.Invoke(); return Task.CompletedTask; });
        RetryCommand = new AsyncCommand(RunAsync);
        CopyPlanCommand = new AsyncCommand(() =>
        {
            if (_copilotPrompt is { } prompt && _copy is not null)
                CopilotNotice = _copy(prompt) ? CopilotCopiedText : CopyFailedText;
            return Task.CompletedTask;
        });
        OpenDoneTaskCommand = new AsyncCommand(p =>
        {
            if (p is DoneTaskRow row) DetailRequested?.Invoke(row.Id);
            return Task.CompletedTask;
        });
        OpenTaskCommand = new AsyncCommand(p =>
        {
            if (p is PlanRow { IsTask: true, TaskId: { } id }) DetailRequested?.Invoke(id);
            return Task.CompletedTask;
        });
        MoveTaskUpCommand = new AsyncCommand(p =>
        {
            if (p is PlanRow { IsTask: true, TaskId: { } id }) MoveTask(id, -1);
            return Task.CompletedTask;
        });
        MoveTaskDownCommand = new AsyncCommand(p =>
        {
            if (p is PlanRow { IsTask: true, TaskId: { } id }) MoveTask(id, 1);
            return Task.CompletedTask;
        });
    }

    public event Action? Closed;
    public event Action<Guid>? DetailRequested;

    public EndOfDayViewModel WrapUp { get; }
    public AsyncCommand CloseCommand { get; }
    public AsyncCommand RetryCommand { get; }
    public AsyncCommand CopyPlanCommand { get; }
    public AsyncCommand OpenDoneTaskCommand { get; }
    public AsyncCommand OpenTaskCommand { get; }
    public AsyncCommand MoveTaskUpCommand { get; }
    public AsyncCommand MoveTaskDownCommand { get; }

    /// <summary>The exact text "Copy day plan for Copilot" puts on the clipboard (top 8 tasks); null when there is nothing
    /// to plan (no open tasks, or the working day is over) or no clipboard.</summary>
    public string? CopilotPrompt => _copilotPrompt;
    public bool HasCopilot => _copilotPrompt is not null;
    public bool IsPromptPreviewOpen { get => _promptPreviewOpen; set => Set(ref _promptPreviewOpen, value); }
    public string? CopilotNotice { get => _copilotNotice; private set { if (Set(ref _copilotNotice, value)) Raise(nameof(HasCopilotNotice)); } }
    public bool HasCopilotNotice => !string.IsNullOrEmpty(_copilotNotice);

    /// <summary>True after the working day ends or when opened from the end-of-day reminder: puts Wrap up first.</summary>
    public bool WrapUpFirst => _dayIsOver || _openedForWrapUp;
    public bool CarryIsDefault => WrapUpFirst && WrapUp.CanCarryOver;
    public bool BackIsDefault => !CarryIsDefault;

    public string DoneStatText => $"{WrapUp.DoneCount} done";
    public string OpenStatText => $"{WrapUp.OpenCount} open";
    public string EndsStatText => string.IsNullOrEmpty(_dayEndText) ? "" : $"ends {_dayEndText}";
    public string StatsSpoken => $"{DoneStatText}, {OpenStatText}, {EndsStatText}";

    /// <summary>The meetings and the suggested tasks, in time order.</summary>
    public ObservableCollection<PlanRow> Lines { get; } = [];

    /// <summary>Tasks that fit in no gap before the end of the day.</summary>
    public ObservableCollection<PlanRow> WontFit { get; } = [];

    public bool HasWontFit => WontFit.Count > 0;

    /// <summary>"and 3 more": the tasks that didn't fit beyond the first <see cref="WontFitShown"/>.</summary>
    public bool HasMoreWontFit => _wontFitCount > WontFitShown;
    public string MoreWontFitText => $"and {_wontFitCount - WontFitShown} more";

    /// <summary>"A suggestion only…" shows unless the day is over (then nothing is suggested).</summary>
    public bool ShowSuggestion => !_dayIsOver;
    public bool HasLines => Lines.Count > 0;

    /// <summary>"3 tasks fit before 17:30."</summary>
    public string Summary { get => _summary; private set => Set(ref _summary, value); }

    /// <summary>Set when the calendar couldn't be read; null otherwise.</summary>
    public string? CalendarNote { get => _calendarNote; private set { if (Set(ref _calendarNote, value)) Raise(nameof(HasCalendarNote)); } }
    public bool HasCalendarNote => !string.IsNullOrEmpty(_calendarNote);

    public string? Status { get => _status; private set { if (Set(ref _status, value)) { Raise(nameof(HasStatus)); Raise(nameof(HasPlan)); } } }
    public bool HasStatus => !string.IsNullOrEmpty(_status);
    public bool HasPlan => _loaded && !HasStatus;

    /// <summary>What a screen reader is told when a plan loads or fails; null while loading (so the next result is
    /// news even when it reads the same).</summary>
    public string? Spoken => HasStatus ? Status : !_loaded ? null : HasCalendarNote ? $"{Summary} {CalendarNote}" : Summary;

    /// <summary>Opening the screen: drops the old plan (the time has moved on) and makes a new one. Reads only.</summary>
    public Task LoadAsync() => LoadAsync(focusWrapUp: false);

    /// <summary>Opening the screen, optionally emphasising the Wrap up card (e.g. from the end-of-day reminder).</summary>
    public Task LoadAsync(bool focusWrapUp)
    {
        _openedForWrapUp = focusWrapUp;
        _resetWrapUp = true;
        IsPromptPreviewOpen = false;
        _loaded = false;
        Raise(nameof(HasPlan));
        Raise(nameof(WrapUpFirst));
        Raise(nameof(CarryIsDefault));
        Raise(nameof(BackIsDefault));
        Raise(nameof(Spoken));
        return RunAsync();
    }

    /// <summary>The window came forward: remake the plan from the new now, without blanking it. Does nothing before
    /// the screen has opened once.</summary>
    public Task RefreshAsync() => _loaded || HasStatus ? RunAsync() : Task.CompletedTask;

    /// <summary>One read at a time: a request while one is running makes it run once more when it ends, however many
    /// came (activations, retries), so the task store isn't read in a pile.</summary>
    private Task RunAsync()
    {
        if (_running is not null)
        {
            _again = true;
            return _running;
        }
        var run = ReadLoop();
        if (!run.IsCompleted) _running = run; // one that finished at once has already cleared it
        return run;
    }

    private async Task ReadLoop()
    {
        try
        {
            do
            {
                _again = false;
                await ReadOnceAsync();
            } while (_again);
        }
        finally { _running = null; }
    }

    private async Task ReadOnceAsync()
    {
        try
        {
            var now = _clock.GetUtcNow();
            var resetWrapUp = _resetWrapUp;
            _resetWrapUp = false;
            var wrapUpTask = resetWrapUp ? WrapUp.LoadAsync() : WrapUp.RefreshAsync();
            var energyLow = _energyLow();
            var ranked = await _core.RunAsync(s => s.RankActive(energyLow));
            var (meetings, note) = await ReadCalendarAsync();
            await wrapUpTask;
            // The planner keeps these very objects in its lines, so a line's meeting is found by reference (two meetings
            // with the same subject and time stay apart). Insertion order is the calendar's.
            var busy = new Dictionary<BusyInterval, CalendarMeeting>(ReferenceEqualityComparer.Instance);
            foreach (var meeting in meetings)
                if (PlanCalendar.Busy(meeting) is { } interval) busy[interval] = meeting;
            var zone = _clock.LocalTimeZone;
            var plan = DayPlanner.Plan(now, DayPlanner.LocalTime(now, zone, _dayEnd()),
                DayPlanner.LocalTime(now, zone, TimeOnly.MaxValue), busy.Keys, ranked, PreferredOrderFor(now));
            Show(plan, now, ranked, note, busy);
        }
        catch (Exception ex)
        {
            UiLog.Error("plan my day", ex);
            Status = "Couldn't plan your day.";
            Raise(nameof(Spoken));
        }
    }

    private async Task<(IReadOnlyList<CalendarMeeting>, string?)> ReadCalendarAsync()
    {
        if (_calendar is null) return ([], NoCalendarText);
        try
        {
            using var timeout = new CancellationTokenSource(_calendarTimeout);
            // The read runs on Outlook's own thread; a stalled one is abandoned, not waited for. If it fails later
            // nobody awaits it, so its error is observed here rather than reaching the app's unobserved-task log.
            var read = _calendar(timeout.Token);
            _ = read.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            if (await Task.WhenAny(read, Task.Delay(_calendarTimeout, timeout.Token)) != read) return ([], NoCalendarText);
            return (await read, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Not connected yet, or Outlook refused: expected, so no error line, only a count-free note.
            UiLog.Info("plan my day: calendar not available");
            return ([], NoCalendarText);
        }
    }

    private void Show(DayPlan plan, DateTimeOffset now, IReadOnlyList<RankedTask> ranked, string? note,
        Dictionary<BusyInterval, CalendarMeeting> meetings)
    {
        var taskCount = ranked.Count;
        var end = Clock(plan.DayEnd);
        var oldBoxes = _boxes;
        _boxes = [];
        var oldActions = _actionCommands;
        _actionCommands = [];
        var nextLines = new List<PlanRow>(plan.Lines.Count);
        var nextWontFit = new List<PlanRow>(Math.Min(plan.WontFit.Count, WontFitShown));
        var taskOrder = plan.Lines.Where(l => l.Task is not null).Select(l => l.Task!.Item.Id)
            .Concat(plan.WontFit.Select(t => t.Item.Id)).ToList();
        var totalTasks = taskOrder.Count;
        var taskIndex = 0;
        foreach (var line in plan.Lines)
        {
            var time = $"{Clock(line.Start)}–{Clock(line.End)}";
            var id = $"Plan.Line.{nextLines.Count + 1}";
            if (line.Meeting is { } m)
                nextLines.Add(new PlanRow(id, time, m.Title, m.Start <= now ? "Under way now" : null, true,
                    PrepFor(id, m, ranked, meetings, oldBoxes), ActionsFor(id, m, meetings, oldActions)));
            else
            {
                var idx = taskIndex++;
                nextLines.Add(new PlanRow(id, time, line.Task!.Item.Summary, WhyText(line.Task), false,
                    TaskId: line.Task.Item.Id, CanMoveUp: idx > 0, CanMoveDown: idx < totalTasks - 1,
                    Urgency: TaskUrgencyClassifier.Of(line.Task.Item, _clock)));
            }
        }
        foreach (var task in plan.WontFit.Take(WontFitShown))
        {
            var idx = taskIndex++;
            nextWontFit.Add(new PlanRow($"Plan.WontFit.{nextWontFit.Count + 1}", Length(DayPlanner.LengthOf(task.Item.Effort)),
                task.Item.Summary, WhyText(task), false,
                TaskId: task.Item.Id, CanMoveUp: idx > 0, CanMoveDown: idx < totalTasks - 1,
                Urgency: TaskUrgencyClassifier.Of(task.Item, _clock)));
        }
        SyncRows(Lines, nextLines);
        SyncRows(WontFit, nextWontFit);
        _lastPlan = (now, ranked, note, meetings, taskOrder);

        var placed = plan.Lines.Count(l => l.Task is not null);
        Summary = (plan.DayIsOver, taskCount, placed) switch
        {
            (true, _, _) => $"The working day ended at {end}.",
            (_, 0, _) => "No open tasks to plan.",
            (_, _, 0) => $"Nothing fits before {end}.",
            (_, _, 1) => $"1 task fits before {end}.",
            _ => $"{placed} tasks fit before {end}.",
        };
        (_wontFitCount, _dayIsOver, _dayEndText) = (plan.WontFit.Count, plan.DayIsOver, end);
        var prompt = _copy is null || plan.DayIsOver ? null
            : CopilotPrompts.PlanMyDay(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _clock.LocalTimeZone).DateTime),
                ranked.Select(r => r.Item), _clock.LocalTimeZone);
        if (prompt != _copilotPrompt) CopilotNotice = null; // a copy of other text is no longer what is shown
        _copilotPrompt = prompt;
        if (_copilotPrompt is null) IsPromptPreviewOpen = false;
        Raise(nameof(CopilotPrompt));
        Raise(nameof(HasCopilot));
        CalendarNote = note;
        Status = null;
        _loaded = true;
        foreach (var name in new[] { nameof(HasLines), nameof(HasWontFit), nameof(HasMoreWontFit), nameof(MoreWontFitText),
                     nameof(ShowSuggestion), nameof(WrapUpFirst), nameof(CarryIsDefault), nameof(BackIsDefault),
                     nameof(DoneStatText), nameof(OpenStatText), nameof(EndsStatText),
                     nameof(StatsSpoken), nameof(HasPlan), nameof(Spoken) }) Raise(name);
    }

    /// <summary>Esc's first job: closes the open prep box. False when none is open.</summary>
    public bool ClosePrep()
    {
        if (_boxes.FirstOrDefault(b => b.IsOpen) is not { } open) return false;
        open.IsOpen = false;
        return true;
    }

    /// <summary>The prep box for a meeting row, or null: no clipboard, or nobody else invited (lunch, focus time). A box the
    /// owner had open stays open (with its notice) when the plan is made again and the prompt reads the same.</summary>
    private MeetingPrepBox? PrepFor(string rowId, BusyInterval busy, IReadOnlyList<RankedTask> ranked,
        Dictionary<BusyInterval, CalendarMeeting> meetings, List<MeetingPrepBox> old)
    {
        if (_copy is null) return null;
        if (!meetings.TryGetValue(busy, out var source) || !source.HasAttendees) return null;
        var zone = _clock.LocalTimeZone;
        var organiser = string.IsNullOrWhiteSpace(source.Organizer) ? null : source.Organizer;
        var prompt = CopilotPrompts.MeetingPrep(busy.Title, TimeZoneInfo.ConvertTime(busy.Start, zone), organiser,
            ranked.Select(r => r.Item), // the owner organising is not "someone else in the meeting": their own tasks aren't "from" them
            organiser is null || source.Attendance == MeetingAttendance.Organizer ? [] : [organiser]);
        var key = $"{busy.Title}|{busy.Start:O}";
        if (old.FirstOrDefault(b => b.Key == key && b.ToggleId == rowId + ".Prep" && b.ToggleName == $"Prep for Copilot: {busy.Title}" && b.Prompt == prompt) is { } same)
        {
            old.Remove(same);
            _boxes.Add(same);
            return same;
        }
        var box = new MeetingPrepBox(key, rowId, busy.Title, prompt, _copy, opened =>
        {
            foreach (var other in _boxes.Where(b => b != opened && b.IsOpen)) other.IsOpen = false; // one open at a time
        });
        if (old.FirstOrDefault(b => b.Key == key && b.IsOpen && b.Prompt == prompt) is { } was)
        {
            old.Remove(was);
            box.IsOpen = true;
            box.Notice = was.Notice;
        }
        _boxes.Add(box);
        return box;
    }

    /// <summary>The "Actions" command for a non-skipped meeting row, or null when no callback is wired or the meeting is
    /// skipped (solo block, shorter than 10 min, etc.).</summary>
    private AsyncCommand? ActionsFor(string rowId, BusyInterval busy, Dictionary<BusyInterval, CalendarMeeting> meetings,
        Dictionary<(string RowId, CalendarMeeting Meeting), AsyncCommand> oldActions)
    {
        if (_recordMeetingActions is null) return null;
        if (!meetings.TryGetValue(busy, out var source) || MeetingEndScheduler.SkipReason(source) is not null) return null;
        var key = (rowId, source);
        var command = oldActions.TryGetValue(key, out var existing)
            ? existing
            : new AsyncCommand(async () =>
            {
                try { await _recordMeetingActions(source); }
                catch (Exception ex) { UiLog.Error("plan meeting actions", ex); }
            });
        _actionCommands[key] = command;
        return command;
    }

    private static void SyncRows(ObservableCollection<PlanRow> target, List<PlanRow> next)
    {
        // Update in place so an unchanged refresh (e.g. the window coming forward) keeps every row's control and focus.
        for (var i = 0; i < next.Count; i++)
        {
            if (i < target.Count)
            {
                if (target[i] != next[i]) target[i] = next[i];
            }
            else target.Add(next[i]);
        }
        while (target.Count > next.Count) target.RemoveAt(target.Count - 1);
    }

    private DateOnly LocalDate(DateTimeOffset at) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, _clock.LocalTimeZone).DateTime);

    private IReadOnlyList<Guid>? PreferredOrderFor(DateTimeOffset now)
    {
        var today = LocalDate(now);
        if (_preferredOrderDate != today)
        {
            _preferredOrderDate = today;
            _preferredOrder = null;
        }
        return _preferredOrder;
    }

    /// <summary>Moves <paramref name="taskId"/> immediately before or after <paramref name="targetTaskId"/> in today's
    /// task order, recalculating slots around fixed meetings and keeping the order for the rest of the day.</summary>
    public Task MoveTaskToAsync(Guid taskId, Guid targetTaskId, bool insertAfter)
    {
        if (!TryBuildReordered(taskId, targetTaskId, insertAfter, out var order)) return Task.CompletedTask;
        ApplyTaskOrder(order);
        return Task.CompletedTask;
    }

    /// <summary>True when dropping <paramref name="taskId"/> before or after <paramref name="targetTaskId"/> would
    /// change today's task order.</summary>
    public bool CanMoveTaskTo(Guid taskId, Guid targetTaskId, bool insertAfter) =>
        TryBuildReordered(taskId, targetTaskId, insertAfter, out _);

    private bool TryBuildReordered(Guid taskId, Guid targetTaskId, bool insertAfter, out List<Guid> order)
    {
        order = [];
        if (_lastPlan is not { } last || taskId == targetTaskId) return false;
        var next = new List<Guid>(last.TaskOrder);
        var from = next.IndexOf(taskId);
        if (from < 0 || !next.Contains(targetTaskId)) return false;
        next.RemoveAt(from);
        var insertAt = next.IndexOf(targetTaskId) + (insertAfter ? 1 : 0);
        if (insertAt == from) return false;
        next.Insert(insertAt, taskId);
        order = next;
        return true;
    }

    private void MoveTask(Guid taskId, int delta)
    {
        if (_lastPlan is not { } last) return;
        var order = new List<Guid>(last.TaskOrder);
        var from = order.IndexOf(taskId);
        var to = from + delta;
        if (from < 0 || to < 0 || to >= order.Count) return;
        (order[from], order[to]) = (order[to], order[from]);
        ApplyTaskOrder(order);
    }

    private void ApplyTaskOrder(List<Guid> order)
    {
        if (_lastPlan is not { } last) return;
        _preferredOrderDate = LocalDate(last.Now);
        _preferredOrder = order;
        var zone = _clock.LocalTimeZone;
        var plan = DayPlanner.Plan(last.Now, DayPlanner.LocalTime(last.Now, zone, _dayEnd()),
            DayPlanner.LocalTime(last.Now, zone, TimeOnly.MaxValue), last.Busy.Keys, last.Ranked, _preferredOrder);
        Show(plan, last.Now, last.Ranked, last.Note, last.Busy);
    }

    /// <summary>The ranking's own line ("Due today · from Sam Rivers"), plus a short note when the effort was a guess.</summary>
    private static string WhyText(RankedTask task) => task.Item.Effort == Effort.Unknown
        ? $"{task.Explanation} · ~{DayPlanner.MediumMinutes} min"
        : task.Explanation;

    private string Clock(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, _clock.LocalTimeZone).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    private static string Length(TimeSpan span) => span.TotalMinutes < 60 ? $"{span.TotalMinutes:0} min"
        : span.Minutes == 0 ? $"{span.Hours} h" : $"{span.Hours} h {span.Minutes} min";
}
