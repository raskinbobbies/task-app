using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Rituals;

public enum TriageDecision { Keep, Snooze, Dismiss, NotForMe, Done }

/// <summary>
/// Morning triage: one New item at a time → Keep / Snooze (tomorrow morning) / Dismiss / Not for me / Already done,
/// the same verbs as the Now card. A sitting stops after <see cref="SittingSize"/> decisions so it never turns into a
/// chore; the rest wait for tomorrow unless the owner chooses to keep going. Items that arrive mid-triage are appended.
/// The finished screen stays until the owner closes it, so the last decision can still be undone.
/// </summary>
public sealed partial class TriageViewModel : Observable, IDisposable
{
    public const int SittingSize = 5;

    private readonly CoreGateway _core;
    private readonly TimeProvider _clock;
    private readonly List<TaskItem> _items = [];
    private readonly Stack<TaskItem> _undo = new();
    private int _pos;
    private int _sittingStart;
    private string _meta = string.Empty;
    private ReplyOffer? _offer;
    private bool _askedAgain;
    private string _askedAgainSpoken = string.Empty;
    private string? _status;
    private Func<Task>? _retry;
    private bool _loaded;
    private bool _busy;
    private Func<string, string?>? _subjectOf;
    private IMailOpener? _opener;
    private IMailReadMarker? _readMarker;
    private Func<bool>? _markReadEnabled;
    private string? _subject;
    private string? _requester;
    private Guid? _subjectFor, _metaFor, _openFor; // the task each of these was worked out for
    private string? _openMessage;
    private int _showGeneration;
    private int _refreshGeneration;
    private readonly MailPreviewViewModel _mail; // the card's live preview (kept in memory only, never stored)
    private bool _previewSlot;             // the card on show has a mail to preview
    private int _openTaskCount;
    private int _waitingTaskCount;

    public TriageViewModel(CoreGateway core, TimeProvider? clock = null)
    {
        _core = core;
        _clock = clock ?? core.Service.Clock;
        _mail = new MailPreviewViewModel("triage", _clock, (id, summary) => MailGists.Keep(_core, id, summary, "triage"),
            new CoreMailSummaryCache(_core));
        _mail.PropertyChanged += (_, e) => Raise(e.PropertyName); // the same names, gated on the card below
        // One shared gate: K then S before Core answers must not apply two decisions to one task.
        KeepCommand = new AsyncCommand(() => Gated(() => Decide(TriageDecision.Keep)), () => !_busy && HasCurrent);
        SnoozeCommand = new AsyncCommand(() => Gated(() => Decide(TriageDecision.Snooze)), () => !_busy && HasCurrent);
        DismissCommand = new AsyncCommand(() => Gated(() => Decide(TriageDecision.Dismiss)), () => !_busy && HasCurrent);
        NotForMeCommand = new AsyncCommand(() => Gated(() => Decide(TriageDecision.NotForMe)), () => !_busy && HasCurrent);
        UndoCommand = new AsyncCommand(() => Gated(Undo), () => !_busy && _undo.Count > 0);
        KeepGoingCommand = new AsyncCommand(() => Gated(() => { _sittingStart = _pos; return ShowAsync(); }), () => !_busy && IsPaused);
        RetryCommand = new AsyncCommand(() => Gated(() => { Trying(); return _retry?.Invoke() ?? Task.CompletedTask; }), () => !_busy && _retry is not null);
        CloseCommand = new AsyncCommand(() => { Closed?.Invoke(); return Task.CompletedTask; });
        OpenInOutlookCommand = new AsyncCommand(OpenInOutlook, () => !_busy && CanOpenInOutlook);
        OpenLatestInThreadCommand = new AsyncCommand(OpenLatestInThread, () => !_busy && CanOpenInOutlook);
        DoneCommand = new AsyncCommand(() => Gated(() => Decide(TriageDecision.Done)), () => !_busy && HasCurrent);
        UndoCheckedReadCommand = new AsyncCommand(UndoCheckedReadAsync, () => CanUndoChecked && !_checkedBusy);
        RefreshCommand = new AsyncCommand(() => Gated(RefreshAsync), () => !_busy);
    }

    /// <summary>
    /// Wires the source mail's subject and "Open in Outlook". Set once sync exists (it is built after this view model).
    /// <paramref name="subjectOf"/> reads the queue's row for a bare mail id and may block (SQLite), so it runs off the
    /// UI thread. A null <paramref name="opener"/> (a fake-mail run, no Outlook) hides the button.
    /// </summary>
    public void UseMail(Func<string, string?>? subjectOf, IMailOpener? opener)
    {
        _subjectOf = subjectOf;
        _opener = opener;
        _ = ShowAsync();
    }

    /// <summary>
    /// Wires the live mail preview (sender, time and first lines of the card's mail, read from Outlook when the card shows).
    /// A null <paramref name="previewer"/> (a fake-mail run) shows neither the preview nor the quiet line.
    /// </summary>
    public void UsePreview(IMailPreview? previewer)
    {
        _mail.UsePreview(previewer);
        _ = ShowAsync();
    }

    /// <summary>Wires the opt-in Outlook mark-as-read action fired after a triage decision succeeds.</summary>
    public void UseMailReadMarker(IMailReadMarker? marker, Func<bool>? isEnabled = null)
    {
        _readMarker = marker;
        _markReadEnabled = isEnabled ?? (() => true);
    }

    /// <summary>A backstop for a previewer that ignores its own limit: the Outlook one gives up after 4 s of its own (which
    /// includes any wait behind other Outlook work), so this only matters for a seam that doesn't.</summary>
    public static readonly TimeSpan PreviewLimit = MailPreviewViewModel.Limit;

    /// <summary>Triage ended (finished, paused, empty or Esc); the window goes back to Now.</summary>
    public event Action? Closed;

    public AsyncCommand KeepCommand { get; }
    public AsyncCommand SnoozeCommand { get; }
    /// <summary>"Dismiss": drops this task without changing what Task learns; Undo brings it back.</summary>
    public AsyncCommand DismissCommand { get; }
    public AsyncCommand NotForMeCommand { get; }
    public AsyncCommand UndoCommand { get; }
    public AsyncCommand KeepGoingCommand { get; }
    public AsyncCommand RetryCommand { get; }
    /// <summary>Retries loading the current card's mail preview after a miss.</summary>
    public AsyncCommand RetryPreviewCommand => _mail.RetryCommand;
    public AsyncCommand CloseCommand { get; }
    public AsyncCommand OpenInOutlookCommand { get; }
    public AsyncCommand OpenLatestInThreadCommand { get; }

    /// <summary>"Already done" (key D): closes the item, in place of a decision, for something the owner dealt with outside Task.
    /// Same action as Done elsewhere (<see cref="TriageDecision.Done"/>); Undo brings it back.</summary>
    public AsyncCommand DoneCommand { get; }

    /// <summary>Reloads the triage queue.</summary>
    public AsyncCommand UndoCheckedReadCommand { get; }
    public AsyncCommand RefreshCommand { get; }

    private bool Remaining => _pos < _items.Count;

    /// <summary>Items still waiting in the triage queue.</summary>
    public int RemainingCount => Math.Max(0, _items.Count - _pos);

    /// <summary>An item is on the card.</summary>
    public bool HasCurrent => Remaining && !IsPaused;

    /// <summary>This sitting's <see cref="SittingSize"/> are done and more are waiting.</summary>
    public bool IsPaused => Remaining && _pos - _sittingStart >= SittingSize;

    public bool IsFinished => _items.Count > 0 && !Remaining;

    /// <summary>The queue loaded without error and has nothing in it. A failed load shows the error, not this.</summary>
    public bool IsEmpty => _loaded && _items.Count == 0;

    /// <summary>True when triage has 0 items and no error: shows the centered empty state.</summary>
    public bool ShowEmptyState => IsEmpty && !HasStatus;

    /// <summary>True when triage is empty or finished with no error: shows the centered empty/finished state.</summary>
    public bool ShowCenteredEmpty => (IsEmpty || IsFinished) && !HasStatus;

    /// <summary>True when the sitting cap is reached with no error: shows the centered paused state.</summary>
    public bool ShowCenteredPaused => IsPaused && !HasStatus;

    /// <summary>True when triage is showing one of the centered full-workspace states (empty, finished, or paused).</summary>
    public bool IsCenteredState => ShowCenteredEmpty || ShowCenteredPaused;

    /// <summary>Heading for the centered empty/finished state.</summary>
    public string EmptyStateTitle => IsFinished ? "All sorted" : "All caught up";

    /// <summary>True when the triage pair (card + mail, or error) should show.</summary>
    public bool ShowPair => !ShowCenteredEmpty && !ShowCenteredPaused;

    /// <summary>Live count of open tasks in Now, for the empty state's quiet status box.</summary>
    public int OpenTaskCount => _openTaskCount;

    /// <summary>Live count of waiting tasks, for the empty state's quiet status box.</summary>
    public int WaitingTaskCount => _waitingTaskCount;

    /// <summary>Truthful live summary shown inside the empty state's quiet status box.</summary>
    public string EmptyStatusText => (_openTaskCount, _waitingTaskCount) switch
    {
        (> 0, > 0) => $"{_openTaskCount} {(_openTaskCount == 1 ? "open task" : "open tasks")} · {_waitingTaskCount} waiting on others",
        (> 0, 0) => $"{_openTaskCount} {(_openTaskCount == 1 ? "open task" : "open tasks")} ready in Now",
        (0, > 0) => $"{_waitingTaskCount} waiting on others",
        _ => "No open tasks right now. New email asks will show up here.",
    };

    /// <summary>The top-left Back is the way out (paused, finished, or loaded and empty): Enter and the B key act on it. Not while loading
    /// or after a failed load.</summary>
    public bool CanGoBack => _loaded && (IsPaused || IsFinished || IsEmpty);

    /// <summary>"Esc to stop" only means something while there is an item or a paused sitting.</summary>
    public bool ShowsStopHint => HasCurrent || IsPaused;

    /// <summary>The bottom hint: the card's keys, or just Esc while paused (the card's keys do nothing then).</summary>
    public string KeyHint => HasCurrent ? "K keep · S snooze · D done · N dismiss · Esc stop" : "Esc to stop";

    public TaskItem? Current => HasCurrent ? _items[_pos] : null;
    public string Summary => Current?.Summary ?? string.Empty;

    /// <summary>"Due in 5 days · from Jordan · asked 1 day ago".</summary>
    public string Meta => _metaFor == Current?.Id ? _meta : string.Empty;

    /// <summary>"You replied on this thread today · 10:42" under the summary while the offer shows (the switch is on and the
    /// owner replied after their last action); empty otherwise.</summary>
    public string ReplyText => _metaFor == Current?.Id ? _offer?.Line ?? string.Empty : string.Empty;
    public bool HasReply => ReplyText.Length > 0;

    /// <summary>Someone chased on this item before it was triaged: shows the amber "Asked again" badge.</summary>
    public bool IsAskedAgain => _metaFor == Current?.Id && _askedAgain;

    /// <summary>What a screen reader hears for the badge ("Asked again by Sam, today").</summary>
    public string AskedAgainSpoken => _metaFor == Current?.Id ? _askedAgainSpoken : string.Empty;

    /// <summary>The source mail's subject; null (no line, no gap) for captures, Teams digests, a purged row, or when
    /// it only repeats the summary.</summary>
    public string? MailSubject => _subjectFor is { } id && id == Current?.Id ? _subject : null;
    public bool HasMailSubject => MailSubject is not null;

    /// <summary>"Jordan Lee · Today 10:42": who sent the mail and when; empty until a preview is read for this card.</summary>
    public string PreviewHeader => PreviewOnShow ? _mail.PreviewHeader : string.Empty;

    /// <summary>The first lines of the new text of the mail, one per line; empty when there are none.</summary>
    public string PreviewText => PreviewOnShow ? _mail.PreviewText : string.Empty;

    /// <summary>The card on show has a mail to preview. Known as the card shows, before Outlook answers, so the view keeps the
    /// preview's room and the buttons under it don't move. Changes only with the card, never in between.</summary>
    public bool HasPreviewSlot => _previewSlot;

    /// <summary>A preview was read for this card and has something to show.</summary>
    public bool HasPreview => PreviewHeader.Length > 0 || PreviewText.Length > 0;

    /// <summary>Quiet line when the mail couldn't be read from Outlook (not running, moved, busy, slow): the card is as it
    /// was, plus this. Empty otherwise; never an error dialog.</summary>
    public string PreviewNote => PreviewOnShow ? _mail.PreviewNote : string.Empty;
    public bool HasPreviewNote => PreviewNote.Length > 0;

    private bool PreviewOnShow => _mail.For is { } id && id == Current?.Id;

    /// <summary>The card is for an Outlook mail and Outlook can be asked to show it.</summary>
    public bool CanOpenInOutlook => _opener is not null && TaskMail.IdOf(Current) is not null;

    /// <summary>A quiet line when the mail couldn't be opened; empty otherwise. Cleared with the next card.</summary>
    public string? OpenMessage { get => _openMessage; private set { if (Set(ref _openMessage, value)) Raise(nameof(HasOpenMessage)); } }
    public bool HasOpenMessage => !string.IsNullOrEmpty(_openMessage);

    /// <summary>"3 of 7" — the only progress indicator.</summary>
    public string ProgressText => HasCurrent ? $"{_pos + 1} of {_items.Count}" : string.Empty;

    /// <summary>"5 sorted — 2 more tomorrow."</summary>
    public string PausedText => $"{_pos - _sittingStart} sorted — {_items.Count - _pos} more tomorrow.";

    public string FinishedText => "All sorted.";

    public bool CanUndo => _undo.Count > 0;

    /// <summary>A short error line when Core refused something; empty otherwise.</summary>
    public string? Status
    {
        get => _status;
        private set
        {
            if (!Set(ref _status, value)) return;
            Raise(nameof(HasStatus));
            Raise(nameof(ShowEmptyState));
            Raise(nameof(ShowCenteredEmpty));
            Raise(nameof(ShowCenteredPaused));
            Raise(nameof(IsCenteredState));
            Raise(nameof(ShowPair));
        }
    }
    public bool HasStatus => _status is not null;
    public bool CanRetry => _retry is not null;

    /// <summary>Starts a fresh sitting over the queue.</summary>
    public async Task StartAsync()
    {
        Interlocked.Increment(ref _refreshGeneration);
        _checkedSession++;
        _expandedSenders.Clear();
        foreach (var group in FilteredSenderGroups) group.Expanded = false;
        _markedRead = null;
        Raise(nameof(CanUndoChecked));
        Raise(nameof(CheckedReadNotice));
        _checkedOverride = null;
        _checkedNotice = null;
        Raise(nameof(CheckedNotice));
        Raise(nameof(HasCheckedNotice));
        FilteredExpanded = false;
        _items.Clear();
        _undo.Clear();
        _pos = _sittingStart = 0;
        _loaded = false;
        Fail(null, null);
        await RefreshAsync();
    }

    /// <summary>Appends New items that weren't in the queue yet. Safe to call whenever tasks change.</summary>
    public async Task RefreshAsync()
    {
        var generation = Interlocked.Increment(ref _refreshGeneration);
        try
        {
            var (queue, openCount, waitingCount, emails) = await _core.RunAsync(s =>
            {
                IReadOnlyList<CheckedEmail> checkedEmails;
                try { checkedEmails = s.ListCheckedEmails(); }
                catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
                {
                    LogCheckedError(e);
                    checkedEmails = [];
                }
                var q = s.TriageQueue();
                var active = s.RankActive(false);
                var waiting = s.RankWaiting().Count + active.Count(r => r.Item.Progress == TaskProgress.Waiting);
                return (q, active.Count, waiting, checkedEmails);
            });
            if (generation != _refreshGeneration) return;
            var known = _items.Select(i => i.Id).ToHashSet();
            _items.AddRange(queue.Where(i => !known.Contains(i.Id)));
            _openTaskCount = openCount;
            _waitingTaskCount = waitingCount;
            SetCheckedEmails(emails);
            _loaded = true;
            if (_retry == RefreshAsync) Fail(null, null);
        }
        catch (Exception ex)
        {
            UiLog.Error("triage refresh", ex);
            if (generation != _refreshGeneration) return;
            _loaded = false;
            Fail("Couldn't load triage.", RefreshAsync);
        }
        await ShowAsync();
    }

    private async Task Decide(TriageDecision decision)
    {
        if (Current is not { } item) return;
        var id = item.Id;
        Trying();
        try
        {
            var before = await _core.ActAsync<TaskItem>(s =>
            {
                var b = s.Get(id) ?? item;
                _ = decision switch
                {
                    TriageDecision.Keep => s.Keep(id),
                    TriageDecision.Snooze => s.Snooze(id, SnoozeTimes.NextWorkdayMorning(_clock.GetUtcNow(), s.Options.MorningHour, _clock.LocalTimeZone)),
                    TriageDecision.Dismiss => s.Drop(id),
                    TriageDecision.Done => s.Done(id),
                    _ => s.NotMine(id),
                };
                return b;
            });
            _undo.Push(before);
            _pos++;
            if (!Remaining) _checkedOverride = null;
            _mail.Clear(); // the body belongs to the card that was decided, not the next one
            Fail(null, null);
            TaskMail.MarkReadBestEffort(_readMarker, _markReadEnabled, before, "triage");
        }
        catch (Exception ex)
        {
            UiLog.Error("triage decide", ex);
            Fail("That didn't work.", () => Decide(decision));
        }
        await ShowAsync();
    }

    private async Task Undo()
    {
        if (_undo.Count == 0) return;
        var before = _undo.Peek();
        Trying();
        try
        {
            await _core.ActAsync(s => s.Restore(before));
            _undo.Pop();
            _pos--;
            _mail.Clear();
            _sittingStart = Math.Min(_sittingStart, _pos);
            Fail(null, null);
        }
        catch (Exception ex)
        {
            UiLog.Error("triage undo", ex);
            Fail("Couldn't undo.", Undo);
        }
        await ShowAsync();
    }

    private async Task OpenInOutlook()
    {
        if (_opener is not { } opener || Current is not { } item || TaskMail.IdOf(item) is not { } id) return;
        OpenMessage = null;
        var message = TaskMail.Message(await TaskMail.OpenAsync(opener, id, "triage"));
        // The owner may have moved on while Outlook answered; the message belongs to the card it was asked on.
        if (message is null || Current?.Id != item.Id) return;
        _openFor = item.Id;
        OpenMessage = message;
    }

    private async Task OpenLatestInThread()
    {
        if (_opener is not { } opener || Current is not { } item || TaskMail.IdOf(item) is not { } id) return;
        OpenMessage = null;
        var message = TaskMail.Message(await TaskMail.OpenLatestInThreadAsync(opener, id, "triage"));
        if (message is null || Current?.Id != item.Id) return;
        _openFor = item.Id;
        OpenMessage = message;
    }

    private async Task<string?> SubjectAsync(TaskItem item)
    {
        if (TaskMail.IdOf(item) is not { } id || _subjectOf is not { } subjectOf) return null;
        try
        {
            var subject = (await Task.Run(() => subjectOf(id)))?.Trim();
            return string.IsNullOrEmpty(subject) || string.Equals(subject, item.Summary.Trim(), StringComparison.OrdinalIgnoreCase)
                ? null : subject;
        }
        catch (Exception ex)
        {
            UiLog.Error("triage subject", ex);
            return null;
        }
    }

    /// <summary>
    /// Reads the card's mail from Outlook, once per card, without holding the card up (<see cref="MailPreviewViewModel"/>).
    /// Only the current card's preview is kept; moving on, undoing or a pause clears it.
    /// </summary>
    private void StartPreview(TaskItem? item, string? requester)
    {
        if (item is null) _mail.Clear();
        else _mail.Load(item.Id, TaskMail.IdOf(item), item.Summary, requester, isLatest: item.SourceIds.Count > 1);
    }

    /// <summary>Empties the error line while an action runs, so that the same failure again is a change a screen reader
    /// hears. The line and "Try again" stay.</summary>
    private void Trying()
    {
        if (HasStatus) Status = "";
    }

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

    private void RaiseCommands()
    {
        foreach (var c in new[] { KeepCommand, SnoozeCommand, DismissCommand, NotForMeCommand, UndoCommand, KeepGoingCommand, RetryCommand, OpenInOutlookCommand, OpenLatestInThreadCommand, DoneCommand, RefreshCommand })
            c.RaiseCanExecuteChanged();
    }

    private void Fail(string? message, Func<Task>? retry)
    {
        Status = message;
        _retry = retry;
        Raise(nameof(CanRetry));
        RetryCommand.RaiseCanExecuteChanged();
    }

    private async Task ShowAsync()
    {
        // Calls overlap (a decision, then the refresh Core's Changed starts). Only the newest sets what the card shows;
        // each answer is also tied to the task it was worked out for, so a slow one can't land on the next card.
        var generation = Interlocked.Increment(ref _showGeneration);
        var item = Current;
        var fresh = item;
        var meta = string.Empty;
        string? requester = null;
        ReplyOffer? offer = null;
        var askedAgain = false;
        var askedAgainSpoken = string.Empty;
        int? refreshedOpen = null;
        int? refreshedWaiting = null;
        try
        {
            if (item is not null)
            {
                // The queue's copy may be older than the reply or chaser: ask Core for the task as it is now.
                var (now, explanation, found, chased, spoken, req) = await _core.RunAsync(s =>
                {
                    var now = s.Get(item.Id) ?? item;
                    var isChased = now.AskedAgain;
                    var reqName = TaskText.RequesterOf(s, now);
                    var badge = isChased ? TaskText.AskedAgainSpoken(now, reqName, _clock) : string.Empty;
                    return (now, s.Explain(now), ReplyOffer.For(s, now, _clock), isChased, badge, reqName);
                });
                fresh = now;
                meta = TaskText.HeaderMeta(found is null ? explanation : ReplyOffer.WithoutExplanation(explanation), now.Progress, shortToday: true);
                requester = req;
                offer = found;
                askedAgain = chased;
                askedAgainSpoken = spoken;
            }
            else if (IsFinished)
            {
                var (openCount, waitingCount) = await _core.RunAsync(s =>
                {
                    var active = s.RankActive(false);
                    var waiting = s.RankWaiting().Count + active.Count(r => r.Item.Progress == TaskProgress.Waiting);
                    return (active.Count, waiting);
                });
                refreshedOpen = openCount;
                refreshedWaiting = waitingCount;
            }
        }
        catch (Exception ex) { UiLog.Error("triage meta", ex); }
        var subject = fresh is null ? null : await SubjectAsync(fresh);
        if (generation != _showGeneration) return;
        if (refreshedOpen is { } open && refreshedWaiting is { } waiting)
        {
            _openTaskCount = open;
            _waitingTaskCount = waiting;
        }
        _meta = meta;
        _requester = requester;
        _offer = offer;
        _askedAgain = askedAgain;
        _askedAgainSpoken = askedAgainSpoken;
        _metaFor = fresh?.Id;
        _subject = subject;
        _subjectFor = fresh?.Id;
        if (_openFor != fresh?.Id) OpenMessage = null;
        _previewSlot = _mail.IsEnabled && TaskMail.IdOf(fresh) is not null;
        StartPreview(fresh, requester ?? fresh?.Requester);
        foreach (var name in new[] { nameof(MailSubject), nameof(HasMailSubject), nameof(CanOpenInOutlook), nameof(ReplyText), nameof(HasReply),
                     nameof(IsAskedAgain), nameof(AskedAgainSpoken), nameof(Current),
                     nameof(CheckedExpanded), nameof(HasCurrent), nameof(RemainingCount), nameof(IsPaused), nameof(IsFinished),
                     nameof(IsEmpty), nameof(ShowEmptyState), nameof(ShowCenteredEmpty), nameof(ShowCenteredPaused), nameof(IsCenteredState),
                     nameof(EmptyStateTitle), nameof(ShowPair), nameof(OpenTaskCount), nameof(WaitingTaskCount), nameof(EmptyStatusText),
                     nameof(ShowsStopHint), nameof(KeyHint), nameof(Summary), nameof(Meta), nameof(ProgressText),
                     nameof(PausedText), nameof(CanUndo), nameof(CanGoBack), nameof(HasPreviewSlot), nameof(PreviewHeader), nameof(PreviewText), nameof(HasPreview),
                     nameof(PreviewNote), nameof(HasPreviewNote) })
            Raise(name);
        RaiseCommands();
    }

    public void Dispose() => _mail.Dispose();
}
