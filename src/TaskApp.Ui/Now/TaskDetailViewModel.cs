using System.Collections.ObjectModel;
using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Ui.Copilot;

namespace TaskApp.Ui.Now;

/// <summary>One category option in the task detail picker ("None" has null Id).</summary>
public sealed record CategoryChoice(Guid? Id, string Label, bool IsCurrent)
{
    public string AutomationId => Id is { } id ? $"Category.{id:N}" : "Category.None";
}

/// <summary>One open task the shown task can be folded into.</summary>
public sealed record FoldCandidate(Guid Id, string Summary, string Meta)
{
    public bool HasMeta => Meta.Length > 0;
    public string FoldName => $"Fold into “{Summary}”";
}

/// <summary>
/// One task's page: its status, a comment box and the timeline of everything that happened to it
/// (<c>TaskService.History</c>, newest first). Opened from an All tasks row and the Now card's menu.
/// </summary>
public sealed class TaskDetailViewModel : Observable
{
    public const string CommentErrorText = "Couldn't save that comment. Try again.";
    public const string GoneText = "That task no longer exists.";
    public const string CommentGoneText = "That comment was already gone.";

    private readonly CoreGateway _core;
    private readonly TimeProvider _clock;
    private IMailOpener? _opener;
    private IMeetingScheduler? _scheduler;
    private IMailReadMarker? _readMarker;
    private Func<bool>? _markReadEnabled;
    private IWorkspaceOpener? _workspaceOpener;
    private bool _focusAvailable;
    private TaskItem? _task;
    private AllTasksViewModel? _list;
    private bool _beside;
    private TaskRow? _row; // the list's row for the task last shown
    private readonly List<(Func<AllTasksViewModel, AsyncCommand> Theirs, AsyncCommand Ours)> _onRow = [];
    private string _comment = string.Empty;
    private readonly Dictionary<Guid, string> _drafts = []; // updates not added yet, per task; gone when Task closes
    private string? _error;
    private string? _note;
    private Guid? _openId;
    private bool _loaded;
    private bool _acting;
    private int _refresh;
    private (TaskItem Before, TaskItem After, string Label, TaskEvent? Comment)? _undo;
    private FoldUndo? _foldUndo;
    private bool _foldPickerOpen;
    private string _foldQuery = string.Empty;
    private List<(FoldCandidate Candidate, string Searchable)> _foldPool = [];
    private int _foldLoad;
    private TaskEvent? _deleted; // the comment just deleted, kept in memory only while its Undo shows
    private long? _editingSeq; // the one comment row in edit mode, if any
    private string _editingText = string.Empty;
    private TaskItem? _earlier; // the done task this one follows (TaskItem.FollowsTaskId)
    private string? _requester;
    private bool _earlierExpanded;
    private IReadOnlyList<TaskCategory> _categories = [];
    private bool _isAddingCategory;
    private string _newCategoryName = string.Empty;
    private string? _categoryError;
    private readonly Stack<Guid> _backStack = new();
    private IReadOnlyList<TaskEvent> _events = []; // the shown task's history, for putting thread mails in without a reload
    private IReadOnlyList<ThreadEmail> _threadEmails = []; // live from Outlook, in memory only
    private (Guid Task, string MailId)? _threadKey; // which task and mail _threadEmails (or the read under way) is for
    private CancellationTokenSource? _threadCts;

    /// <summary>How long the thread read may take before the timeline stays without it.</summary>
    internal static TimeSpan ThreadReadLimit { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The thread read under way or last finished (tests await it).</summary>
    internal Task ThreadMailsTask { get; private set; } = Task.CompletedTask;

    public TaskDetailViewModel(CoreGateway core, TimeProvider clock)
    {
        _core = core;
        _clock = clock;
        Preview = new MailPreviewViewModel("detail", clock, OnMailSummarized, new CoreMailSummaryCache(_core));
        DoneForNow = new DoneForNowViewModel("detail", SubmitDoneForNowAsync, () => !_acting && CanDoneForNow);
        AddCommentCommand = new AsyncCommand(AddComment, () => !_acting && HasComment);
        DeleteCommentCommand = new AsyncCommand(p => DeleteComment(p as TimelineLine), () => !_acting);
        BeginEditCommentCommand = new AsyncCommand(p => { BeginEditComment(p as TimelineLine); return Task.CompletedTask; }, () => !_acting);
        SaveEditCommentCommand = new AsyncCommand(SaveEditComment, () => !_acting && CanSaveEditComment);
        CancelEditCommentCommand = new AsyncCommand(() => { CancelEditComment(); return Task.CompletedTask; });
        SetStatusCommand = new AsyncCommand(p => SetStatus(p as StatusChoice), () => !_acting && CanSetStatus);
        SetCategoryCommand = new AsyncCommand(p => SetCategoryAsync(p switch { CategoryChoice c => c.Id, TaskCategory cat => cat.Id, Guid g => g, _ => null }), () => !_acting && HasTask);
        AddCategoryCommand = new AsyncCommand(AddCategoryAsync, () => !_acting && HasTask && !string.IsNullOrWhiteSpace(_newCategoryName));
        CancelAddCategoryCommand = new AsyncCommand(() => { IsAddingCategory = false; return Task.CompletedTask; });
        ManageCategoriesCommand = new AsyncCommand(() => { ManageCategoriesRequested?.Invoke(); return Task.CompletedTask; });
        OpenInOutlookCommand = new AsyncCommand(p => OpenInOutlook((p as TimelineLine)?.MailId));
        OpenThreadEmailCommand = new AsyncCommand(p => OpenThreadEmail(p as TimelineLine));
        OpenTaskMailCommand = new AsyncCommand(() => OpenInOutlook(_task is null ? null : TaskMail.IdOf(_task)));
        OpenLatestInThreadCommand = new AsyncCommand(OpenLatestInThread, () => CanOpenInOutlook);
        StartCommand = new AsyncCommand(Start, () => !_acting && CanStart);
        DoneCommand = new AsyncCommand(Done, () => !_acting && CanDone);
        DismissCommand = new AsyncCommand(Dismiss, () => !_acting && CanDismiss);
        NotForMeCommand = new AsyncCommand(NotForMe, () => !_acting && CanNotForMe);
        SnoozeCommand = new AsyncCommand(p => Snooze(p as SnoozeChoice), () => !_acting && CanSnooze);
        OpenFoldPickerCommand = new AsyncCommand(OpenFoldPickerAsync, () => !_acting && CanFold);
        CancelFoldPickerCommand = new AsyncCommand(() => { CloseFoldPicker(); return Task.CompletedTask; }, () => _foldPickerOpen);
        FoldIntoCommand = new AsyncCommand(FoldIntoAsync, () => !_acting && CanFold);
        UndoCommand = new AsyncCommand(Undo, () => !_acting && HasUndo);
        RestoreCommentCommand = new AsyncCommand(RestoreComment, () => !_acting && _deleted is not null);
        OpenEarlierCommand = new AsyncCommand(OpenEarlier, () => _earlier is not null);
        ChaseCommand = OnRow(list => list.ChaseCommand);
        OpenLatestWaitingCommand = OnRow(list => list.OpenLatestWaitingCommand);
        StillWaitingCommand = OnRow(list => list.StillWaitingCommand);
        ShowReplyCommand = OnRow(list => list.ShowReplyCommand);
        NotYetCommand = OnRow(list => list.NotYetCommand, after: async (done, _) => { await done; await RefreshAsync(); });
        DropCommand = OnRow(list => list.DropWaitingCommand, closes: true);
        CloseCommand = new AsyncCommand(GoBack);
        RetryCommand = new AsyncCommand(() => RefreshAsync(), () => CanRetry);
        AskCopilotCommand = new AsyncCommand(CopyTaskHelpPrompt, () => HasAsk);
        ScheduleMeetingCommand = new AsyncCommand(ScheduleMeeting, () => CanScheduleMeeting);
    }

    /// <summary>"Back": the view returns to where it came from.</summary>
    public event Action? Closed;

    /// <summary>"Launch in Focus": pins this task on Now, starts the focus timer, and switches to Now.</summary>
    public event Action<Guid>? StartRequested;

    /// <summary>The Category menu's way to Settings &gt; Categories.</summary>
    public event Action? ManageCategoriesRequested;

    /// <summary>Wires "Open in Outlook" on mail lines (null: no buttons). Set before <see cref="OpenAsync"/>.</summary>
    public void UseMailOpener(IMailOpener? opener) => _opener = opener;

    /// <summary>Wires "Schedule meeting…" in the ⋯ menu (null: no item). Set before <see cref="OpenAsync"/>.</summary>
    public void UseMeetingScheduler(IMeetingScheduler? scheduler) => _scheduler = scheduler;

    public const string MeetingOpenedText = "Meeting invite opened in Outlook.";

    /// <summary>
    /// "Schedule meeting…": an unsent Outlook invite with the task's summary as subject, the task mail's people (else the
    /// requester) as attendees and the owner's own comments as notes. Task never sends it; nothing is written to the
    /// timeline, since the owner may close the invite unsent.
    /// </summary>
    public AsyncCommand ScheduleMeetingCommand { get; }
    public bool CanScheduleMeeting => HasTask && _scheduler is not null;

    /// <summary>Wires the opt-in Outlook mark-as-read action fired after a task action succeeds.</summary>
    public void UseMailReadMarker(IMailReadMarker? marker, Func<bool>? isEnabled = null)
    {
        _readMarker = marker;
        _markReadEnabled = isEnabled ?? (() => true);
    }

    /// <summary>Wires Focus so the Start button label reflects whether Focus is currently running.</summary>
    public void UseWorkspaceOpener(IWorkspaceOpener? opener)
    {
        _workspaceOpener = opener;
        RefreshFocusAvailability();
    }

    /// <summary>Primary Start button label: "Launch in Focus" when Focus is available, "Start" otherwise.</summary>
    public string StartButtonText => _focusAvailable ? "Launch in Focus" : "Start";

    /// <summary>Primary Start button tooltip on Task detail.</summary>
    public string StartButtonToolTip => _focusAvailable ? "Launch in Focus" : "Start working";

    private void RefreshFocusAvailability()
    {
        var available = _workspaceOpener?.IsAvailable == true;
        if (_focusAvailable == available) return;
        _focusAvailable = available;
        Raise(nameof(StartButtonText));
        Raise(nameof(StartButtonToolTip));
    }

    /// <summary>Wires the live mail preview (the task's mail, or the ask a waiting task sent). Null (a fake-mail run) shows none.
    /// Set before <see cref="OpenAsync"/>.</summary>
    public void UsePreview(IMailPreview? previewer) => Preview.UsePreview(previewer);

    /// <summary>The model summarised the task's original mail: keep it as the task's gist and show it under
    /// "Created from mail" at once (the next load reads it back from the store).</summary>
    private void OnMailSummarized(Guid taskId, string summary)
    {
        MailGists.Keep(_core, taskId, summary, "detail");
        if (_task?.Id != taskId || TaskTimeline.GistOf(summary) is not { } gist) return;
        _task = _task with { MailGist = gist };
        for (var i = 0; i < Lines.Count; i++)
            if (Lines[i] is { IsCreatedFromMail: true } line && line.Detail != gist) Lines[i] = line with { Detail = gist };
    }

    /// <summary>Wires the optional local AI summarizer for the task page's live mail preview.</summary>
    public void UseSummarizer(IMailSummarizer? summarizer, Func<string, string?>? subjectOf = null) =>
        Preview.UseSummarizer(summarizer, subjectOf);

    /// <summary>The shown task's mail preview, held in memory while that task shows: another task, Back or Clear drops it.</summary>
    public MailPreviewViewModel Preview { get; }

    /// <summary>Wires "Ask Copilot about this" (null: no button): one click copies <see cref="TaskHelpPrompt"/> for the
    /// shown task and says so in the page's quiet line. Task never contacts Copilot.</summary>
    public void UseCopilot(ICopilotHost? host)
    {
        _copilotHost = host;
        Raise(nameof(HasAsk));
        AskCopilotCommand.RaiseCanExecuteChanged();
    }

    private ICopilotHost? _copilotHost;

    /// <summary>The header's "Ask Copilot about this": copies the task-help prompt; opens nothing.</summary>
    public AsyncCommand AskCopilotCommand { get; }

    public bool HasAsk => _copilotHost is not null && _task is not null;

    public AsyncCommand AddCommentCommand { get; }

    /// <summary>Parameter: a comment's <see cref="TimelineLine"/>.</summary>
    public AsyncCommand DeleteCommentCommand { get; }

    /// <summary>Puts one of the owner's own comments (parameter: its <see cref="TimelineLine"/>) in inline edit mode. One row
    /// at a time: another row's Edit moves the box there. System lines and mail-sourced comments never edit.</summary>
    public AsyncCommand BeginEditCommentCommand { get; }

    /// <summary>Saves the edited comment through <c>TaskService.EditComment</c> and leaves edit mode.</summary>
    public AsyncCommand SaveEditCommentCommand { get; }

    /// <summary>Leaves edit mode without saving (Esc, Cancel, another task opening).</summary>
    public AsyncCommand CancelEditCommentCommand { get; }

    /// <summary>The seq of the comment being edited; null when none is.</summary>
    public long? EditingCommentSeq => _editingSeq;

    public bool IsEditingComment => _editingSeq is not null;

    /// <summary>The inline edit box's text.</summary>
    public string EditingCommentText
    {
        get => _editingText;
        set
        {
            if (!Set(ref _editingText, value ?? string.Empty)) return;
            Raise(nameof(CanSaveEditComment));
            SaveEditCommentCommand.RaiseCanExecuteChanged();
        }
    }

    public bool CanSaveEditComment => _editingSeq is not null && !string.IsNullOrWhiteSpace(_editingText);

    /// <summary>Parameter: a <see cref="StatusChoice"/> from <see cref="StatusChoices"/>. The current one does nothing; "No status" clears.</summary>
    public AsyncCommand SetStatusCommand { get; }

    /// <summary>Sets or clears the task's category (parameter: <see cref="CategoryChoice"/>, <see cref="TaskCategory"/>, <see cref="Guid"/>, or null).</summary>
    public AsyncCommand SetCategoryCommand { get; }

    /// <summary>Creates a new category inline and immediately assigns it to the shown task.</summary>
    public AsyncCommand AddCategoryCommand { get; }

    /// <summary>Closes the inline new-category strip without creating a category.</summary>
    public AsyncCommand CancelAddCategoryCommand { get; }

    public AsyncCommand ManageCategoriesCommand { get; }

    /// <summary>Parameter: a mail <see cref="TimelineLine"/>.</summary>
    public AsyncCommand OpenInOutlookCommand { get; }

    /// <summary>Starts a 10-minute focus session on this task (open owed tasks only).</summary>
    public AsyncCommand StartCommand { get; }

    /// <summary>Done, as on Now and in All tasks: the same <c>TaskService.Done</c> (so the timeline gets its "Done" line) and
    /// the same Undo. The page stays on the closed task.</summary>
    public AsyncCommand DoneCommand { get; }

    /// <summary>Inline "Done for now" progress/shift strip for open owed tasks.</summary>
    public DoneForNowViewModel DoneForNow { get; }

    /// <summary>"Dismiss": drops this open owed task without changing what Task learns, with Undo.</summary>
    public AsyncCommand DismissCommand { get; }

    /// <summary>"Not for me": drops an open owed task and marks it not-mine so Task learns to skip similar asks, with Undo.</summary>
    public AsyncCommand NotForMeCommand { get; }

    /// <summary>Snoozes an open owed task until the chosen <see cref="SnoozeChoice"/>, with Undo.</summary>
    public AsyncCommand SnoozeCommand { get; }

    public DateOnly FirstPickableDay =>
        DateOnly.FromDateTime(_clock.GetLocalNow().DateTime).AddDays(1);

    public Task SnoozeToDay(DateOnly day) =>
        Snooze(new SnoozeChoice(day.ToString("D"),
            SnoozeTimes.MorningOf(day, _core.Service.Options.MorningHour, _clock.LocalTimeZone)));

    /// <summary>Snooze menu choices for the Done menu (Later today, Tomorrow, Next week).</summary>
    public IReadOnlyList<SnoozeChoice> SnoozeChoices
    {
        get
        {
            var now = _clock.GetUtcNow();
            var tz = _clock.LocalTimeZone;
            var hour = _core.Service.Options.MorningHour;
            var list = new List<SnoozeChoice>(3);
            if (SnoozeTimes.LaterToday(now, tz) is { } later) list.Add(new SnoozeChoice("Later today", later));
            var nextWorkday = SnoozeTimes.NextWorkdayMorning(now, hour, tz);
            var nextWeek = SnoozeTimes.NextWeekMorning(now, hour, tz);
            list.Add(new SnoozeChoice("Tomorrow", nextWorkday));
            if (nextWeek != nextWorkday) list.Add(new SnoozeChoice("Next week", nextWeek));
            return list;
        }
    }

    /// <summary>Opens the inline picker to fold this open task into another open task.</summary>
    public AsyncCommand OpenFoldPickerCommand { get; }

    /// <summary>Closes the inline fold picker without folding.</summary>
    public AsyncCommand CancelFoldPickerCommand { get; }

    /// <summary>Folds the shown task into the chosen <see cref="FoldCandidate"/> (or target <see cref="Guid"/>).</summary>
    public AsyncCommand FoldIntoCommand { get; }

    /// <summary>"Done · Undo", "Shifted · Undo", "Dismissed · Undo", "Not for me · Undo", or "Folded into … · Undo": puts the task back as it was.</summary>
    public AsyncCommand UndoCommand { get; }

    public bool CanStart => _task is { IsOpen: true, Direction: TaskDirection.Owed };
    public bool CanDone => _task is { IsOpen: true };
    public bool CanDoneForNow => _task is { IsOpen: true, Direction: TaskDirection.Owed };
    public bool CanDismiss => _task is { IsOpen: true, Direction: TaskDirection.Owed };
    public bool CanNotForMe => _task is { IsOpen: true, Direction: TaskDirection.Owed };
    public bool CanSnooze => _task is { IsOpen: true, Direction: TaskDirection.Owed };
    public bool CanFold => _task is { IsOpen: true, Direction: TaskDirection.Owed };
    public bool CanMore => CanFold || CanScheduleMeeting;
    public bool FoldPickerOpen => _foldPickerOpen;
    public ObservableCollection<FoldCandidate> FoldCandidates { get; } = [];
    public bool HasFoldCandidates => FoldCandidates.Count > 0;
    public bool HasFoldEmpty => _foldPickerOpen && FoldCandidates.Count == 0;
    public string FoldEmptyText => string.IsNullOrWhiteSpace(_foldQuery) ? "No other open tasks." : "No matching open tasks.";

    public string FoldQuery
    {
        get => _foldQuery;
        set
        {
            if (!Set(ref _foldQuery, value ?? string.Empty)) return;
            ApplyFoldFilter();
        }
    }

    public bool HasUndo => _undo is not null || _foldUndo is not null;
    public string UndoText => _foldUndo is { } f
        ? $"Folded into {Short(f.TargetBefore.Summary)} · "
        : _undo is { } u ? $"{u.Label} · " : string.Empty;
    public string UndoName => _foldUndo is { } f
        ? $"Undo folding into {Short(f.TargetBefore.Summary)}"
        : _undo is { } u
            ? (u.Label == "Done" ? "Undo marking this task done" : $"Undo {u.Label.ToLowerInvariant()}")
            : "Undo";

    /// <summary>"Comment deleted · Undo": puts the comment back with its text, date and place. Like Done's Undo it has no
    /// timer; it ends with another delete, an added update, Back or another task opening. Separate from Done's Undo.</summary>
    public AsyncCommand RestoreCommentCommand { get; }

    public bool HasDeletedComment => _deleted is not null;

    public AsyncCommand CloseCommand { get; }

    /// <summary>"Try again" after the first load failed.</summary>
    public AsyncCommand RetryCommand { get; }

    public bool CanRetry => _task is null && _openId is not null && _error == NowViewModel.LoadErrorText;

    public ObservableCollection<TimelineLine> Lines { get; } = [];

    /// <summary>Read-only timeline of the earlier Done task this task follows (empty when there is none).</summary>
    public ObservableCollection<TimelineLine> EarlierLines { get; } = [];

    /// <summary>Opens the earlier Done task this task follows; Back returns here.</summary>
    public AsyncCommand OpenEarlierCommand { get; }

    public bool HasEarlier => _earlier is not null;
    public string EarlierTitle => _earlier is null ? string.Empty : TaskTimeline.EarlierTitle(_earlier, _clock);
    public string EarlierSummary => _earlier?.Summary ?? string.Empty;
    public string EarlierToggleName => _earlier is null ? string.Empty : $"{EarlierTitle}, earlier task history";
    public string OpenEarlierName => _earlier is null ? string.Empty : $"Open earlier task “{_earlier.Summary}”";

    public bool EarlierExpanded
    {
        get => _earlierExpanded;
        set => Set(ref _earlierExpanded, value);
    }

    /// <summary>True while viewing an earlier task opened from another task's timeline: Back returns to that task.</summary>
    public bool CanGoBack => _backStack.Count > 0;

    public Guid? TaskId => _task?.Id;

    /// <summary>The task this page is for, also while it loads.</summary>
    public Guid? OpenId => _openId;
    public string Summary => _task?.Summary ?? string.Empty;
    public bool HasTask => _task is not null;

    /// <summary>Visual urgency of the shown task based on due date or time elapsed since the ask.</summary>
    public TaskUrgency Urgency => _task is { } task ? TaskUrgencyClassifier.Of(task, _clock) : TaskUrgency.None;

    /// <summary>True when the shown open task was chased since the owner last acted: shows the amber "Asked again" pill.</summary>
    public bool ShowAskedAgain => _task is { IsOpen: true, AskedAgain: true };

    /// <summary>Single signal pill text ("Asked again · today"), never repeating the requester name.</summary>
    public string AskedAgainPillText => ShowAskedAgain ? TaskText.AskedAgainPill(_task!, _clock) : string.Empty;

    /// <summary>What a screen reader hears for the pill ("Asked again by Sam, today").</summary>
    public string AskedAgainSpoken => ShowAskedAgain
        ? TaskText.AskedAgainSpoken(_task!, _requester ?? _task!.Requester, _clock)
        : string.Empty;

    /// <summary>Quiet detail beside the pill ("Sam · today").</summary>
    public string AskedAgainDetail => ShowAskedAgain
        ? TaskText.AskedAgainDetail(_task!, _requester ?? _task!.Requester, _clock)
        : string.Empty;

    /// <summary>True for an open waiting task: shows the [Waiting] or [Answered] signal pill in the top strip.</summary>
    public bool ShowWaitingPill => _task is { IsOpen: true, Direction: TaskDirection.Waiting };
    public bool IsAnswered => _task is { IsOpen: true, Direction: TaskDirection.Waiting } t && Ranker.Answered(t);
    public string WaitingPillLabel => IsAnswered ? "Answered" : "Waiting";
    public string WaitingPillKind => IsAnswered ? "Answered" : "Waiting";

    /// <summary>Unified header metadata: &lt;Due&gt; · &lt;Person&gt; · asked &lt;age&gt; (or Waiting on &lt;Person&gt; · asked &lt;age&gt;).</summary>
    public string Meta => _task is null ? string.Empty : TaskText.DetailMeta(_task, _requester, _clock);

    /// <summary>The status control. Hidden for a closed task (closing reset it; comments still work) and for asks you sent.</summary>
    public bool CanSetStatus => _task is { IsOpen: true, Direction: not TaskDirection.Waiting };

    public IReadOnlyList<StatusChoice> StatusChoices => TaskText.StatusChoices(_task?.Progress ?? TaskProgress.None);

    public IReadOnlyList<TaskCategory> Categories => _categories;
    public Guid? CategoryId => _task?.CategoryId;
    public string CategoryLabel => _categories.FirstOrDefault(c => c.Id == _task?.CategoryId)?.Name ?? "None";
    public bool HasCategory => _task?.CategoryId is { } cid && _categories.Any(c => c.Id == cid);
    /// <summary>"Outlook", "Teams", "Meeting", "Note", "Voice" or "Screen": where this task came from.</summary>
    public string SourceLabel => _task is null ? string.Empty : TaskText.SourceLabel(_task.SourceKind);
    public bool HasSource => SourceLabel.Length > 0;

    public string CategoryPillText => HasCategory ? CategoryLabel : "+ Category";
    public IReadOnlyList<CategoryChoice> CategoryChoices =>
        [new CategoryChoice(null, "None", !HasCategory), .. _categories.Select(c => new CategoryChoice(c.Id, c.Name, _task?.CategoryId == c.Id))];

    public bool IsAddingCategory
    {
        get => _isAddingCategory;
        set
        {
            if (!Set(ref _isAddingCategory, value)) return;
            if (!value)
            {
                _newCategoryName = string.Empty;
                SetCategoryError(null);
                Raise(nameof(NewCategoryName));
            }
            AddCategoryCommand.RaiseCanExecuteChanged();
        }
    }

    public string NewCategoryName
    {
        get => _newCategoryName;
        set
        {
            if (!Set(ref _newCategoryName, value ?? string.Empty)) return;
            SetCategoryError(null);
            AddCategoryCommand.RaiseCanExecuteChanged();
        }
    }

    public string? CategoryError => _categoryError;
    public bool HasCategoryError => _categoryError is not null;
    private void SetCategoryError(string? err)
    {
        if (Set(ref _categoryError, err, nameof(CategoryError))) Raise(nameof(HasCategoryError));
    }

    public bool IsEmpty => _loaded && _task is not null && Lines.Count == 0 && !HasEarlier;
    public string EmptyText => "No updates yet. Add one above.";

    /// <summary>The comment box. Add is enabled once it holds something other than spaces. What isn't added yet is kept for
    /// its own task while Task runs (Back, another task, a closed window), until it is added or emptied.</summary>
    public string CommentText
    {
        get => _comment;
        set
        {
            if (!Set(ref _comment, value ?? string.Empty)) return;
            if (_openId is { } id)
            {
                if (HasComment) _drafts[id] = _comment;
                else _drafts.Remove(id);
            }
            Raise(nameof(HasComment));
            AddCommentCommand.RaiseCanExecuteChanged();
        }
    }

    public bool HasComment => !string.IsNullOrWhiteSpace(_comment);

    /// <summary>A quiet line when something failed (a load, a save, a mail that wouldn't open); empty otherwise.</summary>
    public string? Status => _error ?? _note;
    public bool HasStatus => Status is not null;

    /// <summary>The failure part of <see cref="Status"/> (drawn as an error), and the plain notice (drawn quietly).</summary>
    public string? Error => _error;
    public bool HasError => _error is not null;
    public string? Note => _error is null ? _note : null;
    public bool HasNote => Note is not null;

    /// <summary>The shown task is closed: its header carries a green "Done" or muted rose "Dropped" / "Not for me" pill.</summary>
    public bool IsDone => _task is { } t && ClosedMark.Of(t).IsDone;
    public bool IsDropped => _task is { } t && ClosedMark.Of(t).IsDropped;
    public bool IsClosedTask => IsDone || IsDropped;

    /// <summary>What the pill's style reads: "Done", "Dropped" or "" (open task).</summary>
    public string ClosedKind => IsDone ? "Done" : IsDropped ? "Dropped" : string.Empty;

    /// <summary>The header pill's text: "Done", "Dropped" or "Not for me"; null for an open task.</summary>
    public string? ClosedLabel => _task is { } t ? ClosedMark.Of(t).Label : null;

    /// <summary>Shows a task's page, with the update left unsaved on it and no error left from another task.</summary>
    public Task OpenAsync(Guid id)
    {
        _backStack.Clear();
        return OpenInternalAsync(id);
    }

    private Task OpenInternalAsync(Guid id, FoldUndo? foldUndo = null)
    {
        (_task, _earlier, _requester, _earlierExpanded, _loaded, _error, _note, _openId) = (null, null, null, false, false, null, null, id);
        _undo = null;
        _foldUndo = foldUndo;
        CloseFoldPicker();
        IsAddingCategory = false;
        DoneForNow.Close();
        Preview.Clear();
        SetDeleted(null);
        EndEditComment();
        CommentText = _drafts.GetValueOrDefault(id, string.Empty); // _openId is this task by now
        ResetThread();
        Lines.Clear();
        EarlierLines.Clear();
        return ShowLoadingAsync(RefreshAsync(id), id);
    }

    private Task OpenEarlier()
    {
        if (_task is not { } current || _earlier is not { } earlier) return Task.CompletedTask;
        _backStack.Push(current.Id);
        return OpenInternalAsync(earlier.Id);
    }

    private Task GoBack()
    {
        SetDeleted(null);
        EndEditComment();
        if (_backStack.TryPop(out var previous)) return OpenInternalAsync(previous);
        Preview.Clear();
        Closed?.Invoke();
        return Task.CompletedTask;
    }

    /// <summary>Beside the wide list the page is on screen while it loads. A quick load swaps it in one go; a slow one empties it
    /// first, so the last task never stands there as if it were this one.</summary>
    private async Task ShowLoadingAsync(Task load, Guid id)
    {
        if (await Task.WhenAny(load, Task.Delay(100)) != load && _openId == id && _task is null) RaiseAll();
        await load;
    }

    /// <summary>Shows no task (the wide list has none). Drafts are kept.</summary>
    public void Clear()
    {
        _refresh++; // a load still running is for nothing now
        _backStack.Clear();
        (_task, _earlier, _requester, _earlierExpanded, _loaded, _error, _note, _openId, _undo, _foldUndo) = (null, null, null, false, false, null, null, null, null, null);
        CloseFoldPicker();
        IsAddingCategory = false;
        DoneForNow.Close();
        SetDeleted(null);
        EndEditComment();
        Preview.Clear();
        CommentText = string.Empty;
        ResetThread();
        Lines.Clear();
        EarlierLines.Clear();
        RaiseAll();
    }

    /// <summary>Takes Done over while the page stands beside the wide list, whose own Done also moves to the next row and offers
    /// the Undo. Returns null when the page should do it itself.</summary>
    public Func<Guid, Task?>? DoneInList { get; set; }

    /// <summary>What to do once Drop has run beside the list, as after <see cref="DoneInList"/>.</summary>
    public Func<Task, Task>? AfterDrop { get; set; }

    /// <summary>The page stands beside the wide list, so it has what a row's buttons do below the breakpoint.</summary>
    public bool Beside
    {
        get => _beside;
        set
        {
            if (_beside == value) return;
            (_beside, _row) = (value, null);
            FindRow();
            RaiseAll();
        }
    }

    /// <summary>The list the page stands beside. Its rows say what the task offers, and its commands do it.</summary>
    public void UseList(AllTasksViewModel list)
    {
        _list = list;
        list.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == string.Empty && _task is not null && FindRow()) RaiseAll();
        };
        foreach (var (theirs, ours) in _onRow) theirs(list).CanExecuteChanged += (_, _) => ours.RaiseCanExecuteChanged();
    }

    /// <summary>The shown task's open row; null on a page of its own, for a closed task and while a task loads, so that no action
    /// reaches the task before or after it.</summary>
    public TaskRow? Row => _task is { IsOpen: true } task && _row?.Id == task.Id ? _row : null;

    /// <summary>An ask you sent, beside the list: it waits on someone, so "from" and the status chips don't fit it.</summary>
    public bool IsAsk => _beside && _task is { Direction: TaskDirection.Waiting };
    public bool IsOpenAsk => Row is { IsWaiting: true };
    public bool HasChase => Row is { HasChase: true };
    public bool HasReply => Row is { HasReply: true };
    public bool HasReplyMail => Row is { HasReplyMail: true };
    public string ShowReplyLabel => Row?.ShowReplyLabel ?? "Show my reply";
    public string DoneName => Row is { IsWaiting: true } row ? row.DoneName : "Mark this task done";

    /// <summary>The row's own actions, on the task shown: the list's commands, so the Undo, the errors and the next row are the list's.</summary>
    public AsyncCommand ChaseCommand { get; }
    public AsyncCommand OpenLatestWaitingCommand { get; }
    public AsyncCommand StillWaitingCommand { get; }
    public AsyncCommand DropCommand { get; }
    public AsyncCommand ShowReplyCommand { get; }
    public AsyncCommand NotYetCommand { get; }

    private AsyncCommand OnRow(Func<AllTasksViewModel, AsyncCommand> theirs, bool closes = false, Func<Task, Guid, Task>? after = null)
    {
        var ours = new AsyncCommand(() =>
        {
            if (_list is not { } list || Row is not { } row) return Task.CompletedTask;
            var done = theirs(list).ExecuteAsync(row);
            if (after is not null) return after(done, row.Id);
            return closes && AfterDrop is { } drop ? drop(done) : done;
        }, () => _list is { } list && Row is not null && theirs(list).CanExecute(null));
        _onRow.Add((theirs, ours));
        return ours;
    }

    /// <summary>Reads the shown task's row again; whether it changed. A row the list lost (another search) stays while its task is open.</summary>
    private bool FindRow()
    {
        var was = _row;
        if (_beside && _task is { } task) _row = _list?.OpenRow(task.Id) ?? (was?.Id == task.Id ? was : null);
        return _row != was;
    }

    /// <summary>The task's own mail, for "Open in Outlook" beside Done (wide only; narrow has it on the row).</summary>
    public AsyncCommand OpenTaskMailCommand { get; }
    public AsyncCommand OpenLatestInThreadCommand { get; }

    /// <summary>Opens one mail of the thread (parameter: its email <see cref="TimelineLine"/>) in Outlook.</summary>
    public AsyncCommand OpenThreadEmailCommand { get; }
    public bool HasMail => _opener is not null && _task is not null && TaskMail.IdOf(_task) is not null;
    public bool CanOpenInOutlook => HasMail;
    public bool ShowOwedMailIcons => !IsAsk && HasMail;

    /// <summary>Reloads the page (the task or its history changed elsewhere). The latest call wins.</summary>
    public Task RefreshAsync()
    {
        RefreshFocusAvailability();
        return _openId is { } id ? RefreshAsync(id) : Task.CompletedTask;
    }

    private async Task RefreshAsync(Guid id)
    {
        RefreshFocusAvailability();
        var seq = ++_refresh;
        try
        {
            var (task, events, offered, earlier, earlierEvents, requester, categories) = await _core.RunAsync(s =>
            {
                var t = s.Get(id);
                var prev = t?.FollowsTaskId is { } fid ? s.Get(fid) : null;
                var prevEvents = prev is not null ? s.History(prev.Id) : [];
                var from = t is not null ? TaskText.RequesterOf(s, t) : null;
                return (t, s.History(id), t is not null && ReplyOffer.For(s, t, _clock) is not null, prev, prevEvents, from, s.ListCategories());
            });
            if (seq != _refresh) return;
            _categories = categories;
            if (task is null)
            {
                (_task, _earlier, _requester, _earlierExpanded, _note) = (null, null, null, false, GoneText); // a quiet, polite line (not an error): the task was deleted or never existed
                ResetThread();
                Preview.Clear();
                Lines.Clear();
                EarlierLines.Clear();
            }
            else
            {
                var threadId = _opener is not null ? TaskMail.ThreadIdOf(task) : null;
                var threadKnown = threadId is not null && _threadKey == (task.Id, threadId);
                var lines = TaskTimeline.Build(task, events, _clock, _opener is not null,
                    threadEmails: threadKnown ? _threadEmails : null); // can throw: before anything is set
                // The comment being edited went (deleted elsewhere): edit mode ends with it.
                if (_editingSeq is { } editing && !lines.Any(l => l.Seq == editing && l.CanEdit)) EndEditComment();
                lines = lines.Select(WithEditing).ToList();
                var earlierLines = earlier is not null
                    ? TaskTimeline.Build(earlier, earlierEvents, _clock, _opener is not null, readOnly: true)
                    : [];
                // A good load ends the load errors; a save error stays until the next action.
                (_task, _earlier, _requester, _error) = (task, earlier, requester, _error is NowViewModel.LoadErrorText ? null : _error);
                _events = events;
                if (earlier is null) _earlierExpanded = false;
                if (_note == GoneText) _note = null;
                FindRow();
                // A row a search has dropped is only remembered here, so nothing else ends its reply offer.
                if (!offered && _row is { HasReply: true } row && row.Id == id && _list?.OpenRow(id) is null)
                    _row = row with { ReplyLine = null, ReplyId = null };
                Preview.Load(task.Id, TaskMail.PreviewIdOf(task), task.Summary, requester,
                    isLatest: task.SourceIds.Count > 1, isSent: task.Direction == TaskDirection.Waiting);
                if (!lines.SequenceEqual(Lines))
                {
                    Lines.Clear();
                    foreach (var line in lines) Lines.Add(line);
                }
                if (!earlierLines.SequenceEqual(EarlierLines))
                {
                    EarlierLines.Clear();
                    foreach (var line in earlierLines) EarlierLines.Add(line);
                }
                if (!CanDoneForNow) DoneForNow.Close();
                if (!CanFold) CloseFoldPicker();
                // The thread comes after the page is shown, so a slow or closed Outlook never holds it up.
                if (threadId is null) ResetThread();
                else if (!threadKnown) StartThreadRead(task.Id, threadId);
            }
            _loaded = true;
        }
        catch (Exception ex)
        {
            UiLog.Error("task detail refresh", ex);
            if (seq != _refresh) return;
            _error ??= NowViewModel.LoadErrorText; // a save error stays the thing to read
        }
        RaiseAll();
    }

    private async Task AddComment()
    {
        if (_acting || _task is not { } task || !HasComment) return;
        var text = _comment;
        SetError(null);
        _undo = null;
        _foldUndo = null;
        try
        {
            await GatedActAsync(s => s.AddComment(task.Id, text));
            // Only now: a save that failed leaves the deleted comment's Undo, the one copy of its text.
            if (IsShowing(task.Id)) SetDeleted(null);
            // Another task's page may be open by now (while this saved): leave its box alone. Nor over what was typed since.
            if (_openId == task.Id)
            {
                if (_comment == text) CommentText = string.Empty;
            }
            else if (_drafts.GetValueOrDefault(task.Id) == text) _drafts.Remove(task.Id);
        }
        catch (Exception ex)
        {
            UiLog.Error("task comment add", ex);
            if (IsShowing(task.Id)) SetError(CommentErrorText); // the text stays in the box
            else SetNote($"Couldn't save your update on “{task.Summary}”."); // kept as that task's draft; say so here
        }
        if (IsShowing(task.Id)) await RefreshAsync(task.Id);
    }

    private async Task DeleteComment(TimelineLine? line)
    {
        if (_acting || _task is not { } task || line is not { CanDelete: true }) return;
        SetError(null);
        try
        {
            var deleted = await GatedActAsync(s =>
            {
                var comment = s.History(task.Id).FirstOrDefault(e => e.Seq == line.Seq); // the copy Undo puts back
                return s.DeleteComment(task.Id, line.Seq) ? comment : null;
            });
            if (IsShowing(task.Id))
            {
                if (deleted is null) SetNote(CommentGoneText); // gone already (another window): the refresh drops the line
                else
                {
                    SetDeleted(null); // the line goes and comes back, so a second delete is announced too
                    SetDeleted(deleted);
                }
            }
        }
        catch (Exception ex)
        {
            UiLog.Error("task comment delete", ex);
            if (IsShowing(task.Id)) SetError(NowViewModel.SaveErrorText);
        }
        if (IsShowing(task.Id)) await RefreshAsync(task.Id);
    }

    private async Task RestoreComment()
    {
        if (_acting || _deleted is not { } comment || _task?.Id != comment.TaskId) return;
        SetError(null);
        SetDeleted(null);
        try
        {
            await GatedActAsync(s => s.RestoreComment(comment));
        }
        catch (Exception ex)
        {
            UiLog.Error("task comment restore", ex);
            if (IsShowing(comment.TaskId))
            {
                SetError(NowViewModel.SaveErrorText);
                if (_deleted is null) SetDeleted(comment); // the text is only here now: offer it again
            }
        }
        if (IsShowing(comment.TaskId)) await RefreshAsync(comment.TaskId);
    }

    private void BeginEditComment(TimelineLine? line)
    {
        if (_acting || _task is null || line is not { CanEdit: true }) return;
        if (!Lines.Any(l => l.Seq == line.Seq && l.CanEdit)) return;
        _editingSeq = line.Seq;
        EditingCommentText = line.Text;
        RaiseEditing();
    }

    private void CancelEditComment() => EndEditComment();

    /// <summary>Leaves edit mode (nothing saved) and puts the row back to display.</summary>
    private void EndEditComment()
    {
        if (_editingSeq is null && _editingText.Length == 0) return;
        _editingSeq = null;
        EditingCommentText = string.Empty;
        RaiseEditing();
    }

    private TimelineLine WithEditing(TimelineLine line)
    {
        var editing = line.CanEdit && line.Seq == _editingSeq;
        return line.IsEditing == editing ? line : line with { IsEditing = editing };
    }

    private void RaiseEditing()
    {
        for (var i = 0; i < Lines.Count; i++)
        {
            var updated = WithEditing(Lines[i]);
            if (!ReferenceEquals(updated, Lines[i])) Lines[i] = updated;
        }
        Raise(nameof(EditingCommentSeq));
        Raise(nameof(IsEditingComment));
        Raise(nameof(CanSaveEditComment));
        SaveEditCommentCommand.RaiseCanExecuteChanged();
    }

    private async Task SaveEditComment()
    {
        if (_acting || _task is not { } task || _editingSeq is not { } seq || !CanSaveEditComment) return;
        var text = _editingText;
        SetError(null);
        try
        {
            var saved = await GatedActAsync(s => s.EditComment(task.Id, seq, text));
            if (IsShowing(task.Id))
            {
                if (!saved) SetNote(CommentGoneText); // deleted elsewhere: the refresh drops the line
                if (_editingSeq == seq) EndEditComment();
            }
        }
        catch (Exception ex)
        {
            UiLog.Error("task comment edit", ex);
            if (IsShowing(task.Id)) SetError(CommentErrorText); // the edit box keeps the text
        }
        if (IsShowing(task.Id)) await RefreshAsync(task.Id);
    }

    private void SetDeleted(TaskEvent? comment)
    {
        _deleted = comment;
        Raise(nameof(HasDeletedComment));
        RestoreCommentCommand.RaiseCanExecuteChanged();
    }

    private async Task SetStatus(StatusChoice? choice)
    {
        // The ticked chip does nothing: "No status" is the way to clear it.
        if (_acting || _task is not { IsOpen: true } task || choice is null || choice.Progress == task.Progress) return;
        SetError(null);
        var progress = choice.Progress;
        try
        {
            await GatedActAsync(s => s.SetProgress(task.Id, progress));
        }
        catch (Exception ex)
        {
            UiLog.Error("task status", ex);
            if (IsShowing(task.Id)) SetError(NowViewModel.SaveErrorText);
        }
        if (IsShowing(task.Id)) await RefreshAsync(task.Id);
    }

    /// <summary>Tags or clears the shown task's category.</summary>
    public async Task SetCategoryAsync(Guid? categoryId)
    {
        if (_acting || _task is not { } task || task.CategoryId == categoryId) return;
        SetError(null);
        try
        {
            await GatedActAsync(s => s.SetCategory(task.Id, categoryId));
        }
        catch (Exception ex)
        {
            UiLog.Error("task category", ex);
            if (IsShowing(task.Id)) SetError(NowViewModel.SaveErrorText);
        }
        if (IsShowing(task.Id)) await RefreshAsync(task.Id);
    }

    private async Task AddCategoryAsync()
    {
        if (_acting || _task is not { } task) return;
        var name = _newCategoryName;
        if (string.IsNullOrWhiteSpace(name)) return;
        SetCategoryError(null);
        try
        {
            await GatedActAsync(s =>
            {
                var created = s.AddCategory(name);
                s.SetCategory(task.Id, created.Id);
                return created;
            });
            IsAddingCategory = false;
            if (IsShowing(task.Id)) await RefreshAsync(task.Id);
            if (_list is not null) await _list.RefreshAsync();
        }
        catch (InvalidOperationException ex)
        {
            if (IsShowing(task.Id)) SetCategoryError(ex.Message);
        }
        catch (Exception ex)
        {
            UiLog.Error("task detail add category", ex);
            if (IsShowing(task.Id)) SetCategoryError(NowViewModel.SaveErrorText);
        }
    }

    private Task Start()
    {
        if (_task is { IsOpen: true, Direction: TaskDirection.Owed } task) StartRequested?.Invoke(task.Id);
        return Task.CompletedTask;
    }

    private async Task Done()
    {
        if (_acting || _task is not { IsOpen: true } task) return;
        if (DoneInList?.Invoke(task.Id) is { } done)
        {
            _acting = true;
            RaiseActing();
            try
            {
                await done;
                if (await _core.RunAsync(s => s.Get(task.Id) is { IsOpen: false }))
                    TaskMail.MarkReadBestEffort(_readMarker, _markReadEnabled, task, "detail");
            }
            finally { _acting = false; RaiseActing(); }
            return;
        }
        SetError(null);
        _undo = null;
        _foldUndo = null;
        CloseFoldPicker();
        try
        {
            // Read again here: the page's copy may be stale (closed in another window since). Done on a closed task would
            // re-stamp its close time, and an Undo for it would put back what the owner closed on purpose.
            var result = await GatedActAsync(s =>
                s.Get(task.Id) is { IsOpen: true } before ? ((TaskItem, TaskItem)?)(before, s.Done(task.Id)) : null);
            if (result is { } r)
            {
                if (IsShowing(task.Id)) _undo = (r.Item1, r.Item2, "Done", null);
                TaskMail.MarkReadBestEffort(_readMarker, _markReadEnabled, r.Item1, "detail");
            }
        }
        catch (Exception ex)
        {
            UiLog.Error("task done", ex);
            if (IsShowing(task.Id)) SetError(NowViewModel.SaveErrorText);
        }
        if (IsShowing(task.Id)) await RefreshAsync(task.Id);
    }

    private async Task SubmitDoneForNowAsync(DoneForNowRequest request)
    {
        if (_acting || _task is not { IsOpen: true, Direction: TaskDirection.Owed } task) return;
        SetError(null);
        _undo = null;
        _foldUndo = null;
        CloseFoldPicker();
        var until = DoneForNowViewModel.ResolveUntil(_clock.GetUtcNow(), _core.Service.Options.MorningHour, _clock.LocalTimeZone, request.When);
        try
        {
            var result = await GatedActAsync(s =>
            {
                if (s.Get(task.Id) is not { IsOpen: true } before) return ((TaskItem, TaskItem, TaskEvent?)?)null;
                var comment = string.IsNullOrWhiteSpace(request.Note) ? null : s.AddComment(task.Id, request.Note);
                s.SetProgress(task.Id, request.Progress);
                var after = s.Snooze(task.Id, until);
                return (before, after, comment);
            });
            if (result is { } r)
            {
                if (IsShowing(task.Id)) _undo = (r.Item1, r.Item2, "Shifted", r.Item3);
                TaskMail.MarkReadBestEffort(_readMarker, _markReadEnabled, r.Item1, "detail");
            }
        }
        catch (Exception ex)
        {
            UiLog.Error("task done for now", ex);
            if (IsShowing(task.Id)) SetError(NowViewModel.SaveErrorText);
        }
        if (IsShowing(task.Id)) await RefreshAsync(task.Id);
    }

    private Task Dismiss() => CloseOwed((s, id) => s.Drop(id), "Dismissed", "task dismiss");

    private Task NotForMe() => CloseOwed((s, id) => s.NotMine(id), "Not for me", "task not for me");

    private Task Snooze(SnoozeChoice? choice) => choice?.Until is { } until
        ? CloseOwed((s, id) => s.Snooze(id, until), "Snoozed", "task snooze")
        : Task.CompletedTask;

    private async Task CloseOwed(Func<TaskService, Guid, TaskItem> action, string label, string logContext)
    {
        if (_acting || _task is not { IsOpen: true, Direction: TaskDirection.Owed } task) return;
        DoneForNow.Close();
        CloseFoldPicker();
        SetError(null);
        _undo = null;
        _foldUndo = null;
        try
        {
            var result = await GatedActAsync(s =>
                s.Get(task.Id) is { IsOpen: true } before ? ((TaskItem, TaskItem)?)(before, action(s, task.Id)) : null);
            if (result is { } r)
            {
                if (IsShowing(task.Id)) _undo = (r.Item1, r.Item2, label, null);
                TaskMail.MarkReadBestEffort(_readMarker, _markReadEnabled, r.Item1, "detail");
            }
        }
        catch (Exception ex)
        {
            UiLog.Error(logContext, ex);
            if (IsShowing(task.Id)) SetError(NowViewModel.SaveErrorText);
        }
        if (IsShowing(task.Id)) await RefreshAsync(task.Id);
    }

    private async Task OpenFoldPickerAsync()
    {
        if (_task is not { IsOpen: true, Direction: TaskDirection.Owed } task) return;
        DoneForNow.Close();
        SetError(null);
        var seq = ++_foldLoad;
        try
        {
            var hits = await _core.RunAsync(s => s.SearchOpen(null));
            if (seq != _foldLoad || !IsShowing(task.Id)) return;
            _foldPool = hits.Where(h => h.Item.IsOpen && h.Item.Id != task.Id)
                .Select(h => (new FoldCandidate(h.Item.Id, h.Item.Summary, FoldMeta(h.Item)),
                    TaskSearch.Fold($"{h.Item.Summary} {h.Item.Requester} {h.Item.Notes}"))).ToList();
            (_foldPickerOpen, _foldQuery) = (true, string.Empty);
            ApplyFoldFilter();
            RaiseFoldState();
        }
        catch (Exception ex)
        {
            UiLog.Error("task fold candidates", ex);
            if (seq == _foldLoad && IsShowing(task.Id)) SetError(NowViewModel.LoadErrorText);
        }
    }

    private void CloseFoldPicker()
    {
        _foldLoad++;
        if (!_foldPickerOpen && _foldQuery.Length == 0 && _foldPool.Count == 0 && FoldCandidates.Count == 0) return;
        (_foldPickerOpen, _foldQuery, _foldPool) = (false, string.Empty, []);
        FoldCandidates.Clear();
        RaiseFoldState();
    }

    private void ApplyFoldFilter()
    {
        var words = TaskSearch.Words(_foldQuery);
        var filtered = (words.Count == 0 ? _foldPool : _foldPool.Where(e => words.All(w => e.Searchable.Contains(w, StringComparison.Ordinal))))
            .Select(e => e.Candidate).ToList();
        if (!filtered.SequenceEqual(FoldCandidates))
        {
            FoldCandidates.Clear();
            foreach (var c in filtered) FoldCandidates.Add(c);
        }
        foreach (var p in new[] { nameof(HasFoldCandidates), nameof(HasFoldEmpty), nameof(FoldEmptyText) }) Raise(p);
    }

    private void RaiseFoldState()
    {
        foreach (var p in new[] { nameof(FoldPickerOpen), nameof(FoldQuery), nameof(HasFoldCandidates), nameof(HasFoldEmpty), nameof(FoldEmptyText) })
            Raise(p);
        CancelFoldPickerCommand.RaiseCanExecuteChanged();
    }

    private static string FoldMeta(TaskItem item) => string.Join(" · ", new[]
    {
        item.Requester is { Length: > 0 } who ? $"from {who}" : null,
        item.Progress != TaskProgress.None ? TaskText.StatusLabel(item.Progress) : null,
        item.State == TaskState.Snoozed ? "Snoozed" : item.State == TaskState.New ? "New" : null,
    }.Where(p => p is not null));

    private async Task FoldIntoAsync(object? parameter)
    {
        var targetId = parameter is FoldCandidate c ? c.Id : parameter is Guid g ? g : (Guid?)null;
        if (_acting || _task is not { IsOpen: true, Direction: TaskDirection.Owed } source || targetId is not { } tid || tid == source.Id) return;
        SetError(null);
        (_undo, _foldUndo) = (null, null);
        CloseFoldPicker();
        try
        {
            var fold = await GatedActAsync(s => s.FoldInto(source.Id, tid));
            if (_openId != source.Id) return;
            _list?.SelectShown(tid);
            await OpenInternalAsync(tid, foldUndo: fold);
            if (_list is not null) await _list.RefreshAsync();
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        {
            if (IsShowing(source.Id)) { SetNote("That task is no longer open."); await RefreshAsync(source.Id); }
        }
        catch (Exception ex)
        {
            UiLog.Error("task fold", ex);
            if (IsShowing(source.Id)) { SetError(NowViewModel.SaveErrorText); await RefreshAsync(source.Id); }
        }
    }

    private async Task Undo()
    {
        if (_acting) return;
        if (_foldUndo is { } fold)
        {
            SetError(null);
            _foldUndo = null;
            try
            {
                if (!await GatedActAsync(s => s.UndoFold(fold)))
                {
                    if (IsShowing(fold.TargetId)) { SetNote(WaitingActions.StaleUndoText); await RefreshAsync(fold.TargetId); }
                }
                else if (IsShowing(fold.TargetId))
                {
                    _list?.SelectShown(fold.SourceId);
                    await OpenInternalAsync(fold.SourceId);
                    if (_list is not null) await _list.RefreshAsync();
                }
            }
            catch (Exception ex)
            {
                UiLog.Error("task fold undo", ex);
                if (IsShowing(fold.TargetId)) { _foldUndo ??= fold; SetError(NowViewModel.SaveErrorText); await RefreshAsync(fold.TargetId); }
            }
            return;
        }
        if (_undo is not { } u || _task is not { } task) return;
        SetError(null);
        _undo = null;
        try
        {
            // Changed elsewhere since (another window, a new mail): this Undo is stale and says so instead of overwriting.
            var restored = await GatedActAsync(s =>
            {
                if (s.Get(u.Before.Id) is not { } now || !WaitingActions.StillAsLeft(now, u.After)) return false;
                s.Restore(u.Before);
                if (u.Comment is { } c) s.DeleteComment(u.Before.Id, c.Seq);
                return true;
            });
            if (!restored && IsShowing(task.Id)) SetNote(WaitingActions.StaleUndoText);
        }
        catch (Exception ex)
        {
            UiLog.Error("task done undo", ex);
            if (IsShowing(task.Id)) { _undo ??= u; SetError(NowViewModel.SaveErrorText); }
        }
        if (IsShowing(task.Id)) await RefreshAsync(task.Id);
    }

    private async Task<T> GatedActAsync<T>(Func<TaskService, T> work)
    {
        _acting = true;
        RaiseActing();
        try { return await _core.ActAsync(work); }
        finally { _acting = false; RaiseActing(); }
    }

    private void RaiseActing()
    {
        DoneForNow.RaiseCanExecuteChanged();
        foreach (var c in new[] { AddCommentCommand, DeleteCommentCommand, BeginEditCommentCommand, SaveEditCommentCommand, SetStatusCommand, SetCategoryCommand, AddCategoryCommand,
                     StartCommand, DoneCommand, DismissCommand, NotForMeCommand, SnoozeCommand, OpenFoldPickerCommand,
                     FoldIntoCommand, UndoCommand, RestoreCommentCommand })
            c.RaiseCanExecuteChanged();
    }

    private static string Short(string summary) => summary.Length <= 40 ? summary : summary[..39].TrimEnd() + "…";

    private async Task OpenInOutlook(string? mailId)
    {
        if (_opener is not { } opener || mailId is not { } id || _openId is not { } task) return;
        SetNote(null);
        var message = TaskMail.Message(await TaskMail.OpenAsync(opener, id, "task detail"));
        if (_openId == task) SetNote(message); // never on the next task's page
    }

    private async Task ScheduleMeeting()
    {
        if (_scheduler is not { } scheduler || _task is not { } task || _openId is not { } id) return;
        SetNote(null);
        MailOpenResult result;
        try
        {
            var request = await _core.RunAsync(s => MeetingRequest(s, task));
            result = await scheduler.OpenMeetingDraftAsync(request, CancellationToken.None);
        }
        catch (Exception ex)
        {
            UiLog.Error("task detail schedule meeting", ex);
            result = MailOpenResult.Unavailable;
        }
        if (_openId == id) SetNote(result == MailOpenResult.Opened ? MeetingOpenedText : TaskMail.Message(result));
    }

    /// <summary>Core's thread: what the invite holds (see <see cref="ScheduleMeetingCommand"/>).</summary>
    internal static MeetingDraftRequest MeetingRequest(TaskService s, TaskItem task)
    {
        var contacts = s.ContactsWithKeys();
        static IEnumerable<string> Addresses(ContactWithKeys? c) =>
            c?.Keys.Where(k => k.Kind == ContactKeyKind.Address).Select(k => k.Value) ?? [];
        var requester = task.ContactId is { } cid
            ? contacts.FirstOrDefault(c => c.Contact.Id == cid && !c.Contact.Shared && !c.Contact.IsOwner) : null;
        var owner = s.Options.OwnerAddresses.Concat(s.Options.LastOwnerAddresses)
            .Concat(Addresses(contacts.FirstOrDefault(c => c.Contact.IsOwner)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var comments = s.History(task.Id)
            .Where(e => e.Kind == TaskEventKind.Comment && e.Cause == TaskEventCause.Owner && !string.IsNullOrWhiteSpace(e.Text))
            .OrderBy(e => e.At).ThenBy(e => e.Seq)
            .Select(e => e.Text!.Trim()).ToList();
        return new MeetingDraftRequest(
            task.Summary,
            TaskMail.IdOf(task) ?? TaskMail.SentIdOf(task),
            Addresses(requester).FirstOrDefault(),
            comments.Count == 0 ? null : string.Join(Environment.NewLine, comments),
            owner);
    }

    private async Task OpenLatestInThread()
    {
        if (_opener is not { } opener || _task is null || TaskMail.IdOf(_task) is not { } id || _openId is not { } task) return;
        SetNote(null);
        var message = TaskMail.Message(await TaskMail.OpenLatestInThreadAsync(opener, id, "task detail"));
        if (_openId == task) SetNote(message);
    }

    private async Task OpenThreadEmail(TimelineLine? line)
    {
        if (_opener is not { } opener || line is not { IsEmail: true, EntryId: { Length: > 0 } id } || _openId is not { } task) return;
        SetNote(null);
        var message = TaskMail.Message(await TaskMail.OpenAsync(opener, id, line.StoreId, "task detail thread"));
        if (_openId == task) SetNote(message); // never on the next task's page
    }

    /// <summary>Drops the thread shown and stops a read still under way (another task, or none, is shown now).</summary>
    private void ResetThread()
    {
        var cts = _threadCts;
        _threadCts = null;
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { } // that read had already finished
        (_threadKey, _threadEmails) = (null, []);
    }

    private void StartThreadRead(Guid taskId, string mailId)
    {
        ResetThread();
        if (_opener is not { } opener) return;
        _threadKey = (taskId, mailId);
        var cts = new CancellationTokenSource(ThreadReadLimit);
        _threadCts = cts;
        ThreadMailsTask = ReadThreadAsync(opener, taskId, mailId, cts);
    }

    private async Task ReadThreadAsync(IMailOpener opener, Guid taskId, string mailId, CancellationTokenSource cts)
    {
        try
        {
            IReadOnlyList<ThreadEmail> emails;
            try { emails = await opener.GetThreadEmailsAsync(mailId, cts.Token); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                UiLog.Error("task detail thread mails", ex);
                return;
            }
            // Another task (or another mail of this one) is shown by now: this thread is for nothing.
            if (_threadCts != cts || _threadKey != (taskId, mailId) || _task?.Id != taskId) return;
            _threadCts = null;
            _threadEmails = emails;
            if (emails.Count > 0) RebuildLines();
        }
        finally { cts.Dispose(); }
    }

    /// <summary>The timeline again from the history already read, now with the thread's mails.</summary>
    private void RebuildLines()
    {
        if (_task is not { } task) return;
        List<TimelineLine> lines;
        try
        {
            lines = TaskTimeline.Build(task, _events, _clock, _opener is not null, threadEmails: _threadEmails).Select(WithEditing).ToList();
        }
        catch (Exception ex)
        {
            UiLog.Error("task detail thread lines", ex);
            return;
        }
        if (lines.SequenceEqual(Lines)) return;
        Lines.Clear();
        foreach (var line in lines) Lines.Add(line);
        Raise(nameof(IsEmpty));
    }

    private async Task CopyTaskHelpPrompt()
    {
        if (_copilotHost is not { } host || _task is not { } task) return;
        var mailId = TaskMail.IdOf(task);
        var subject = (_threadEmails.FirstOrDefault(m => m.EntryId == mailId) ?? _threadEmails.FirstOrDefault(m => !m.IsSent))?.Subject;
        string? prompt;
        try { prompt = await _core.RunAsync(s => TaskHelpPrompt.Build(s, s.Get(task.Id) ?? task, subject, _clock.LocalTimeZone)); }
        catch (Exception ex)
        {
            UiLog.Error("detail ask copilot prompt", ex);
            prompt = null;
        }
        if (!IsShowing(task.Id)) return;
        SetNote(prompt is null ? TaskHelpPrompt.CopyFailedText : TaskHelpPrompt.Copy(host, prompt, "detail ask copilot copy"));
    }

    /// <summary>The page still shows this task: a save or delete that finished late must not touch another's page.</summary>
    private bool IsShowing(Guid id) => _task?.Id == id;

    private void SetNote(string? text)
    {
        _note = text;
        RaiseStatus();
    }

    private void SetError(string? text)
    {
        _error = text;
        RaiseStatus();
    }

    private void RaiseStatus()
    {
        foreach (var name in new[] { nameof(Status), nameof(HasStatus), nameof(Error), nameof(HasError), nameof(Note), nameof(HasNote) })
            Raise(name);
        RetryCommand.RaiseCanExecuteChanged();
    }

    private void RaiseAll()
    {
        Raise(string.Empty);
        SetStatusCommand.RaiseCanExecuteChanged();
        SetCategoryCommand.RaiseCanExecuteChanged();
        AddCategoryCommand.RaiseCanExecuteChanged();
        AddCommentCommand.RaiseCanExecuteChanged();
        RetryCommand.RaiseCanExecuteChanged();
        AskCopilotCommand.RaiseCanExecuteChanged();
        StartCommand.RaiseCanExecuteChanged();
        DoneCommand.RaiseCanExecuteChanged();
        DismissCommand.RaiseCanExecuteChanged();
        NotForMeCommand.RaiseCanExecuteChanged();
        SnoozeCommand.RaiseCanExecuteChanged();
        OpenFoldPickerCommand.RaiseCanExecuteChanged();
        CancelFoldPickerCommand.RaiseCanExecuteChanged();
        FoldIntoCommand.RaiseCanExecuteChanged();
        DoneForNow.RaiseCanExecuteChanged();
        foreach (var (_, ours) in _onRow) ours.RaiseCanExecuteChanged();
        UndoCommand.RaiseCanExecuteChanged();
        RestoreCommentCommand.RaiseCanExecuteChanged();
        OpenEarlierCommand.RaiseCanExecuteChanged();
        OpenLatestInThreadCommand.RaiseCanExecuteChanged();
        ScheduleMeetingCommand.RaiseCanExecuteChanged();
    }
}
