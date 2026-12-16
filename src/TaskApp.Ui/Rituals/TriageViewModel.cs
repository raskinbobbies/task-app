using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Rituals;

public enum TriageDecision { Keep, Snooze, NotForMe, Done }

/// <summary>
/// Morning triage: one New item at a time → Keep / Snooze (tomorrow morning) / Not for me, the same verbs as the Now
/// card. A sitting stops after <see cref="SittingSize"/> decisions so it never turns into a chore; the rest wait for
/// tomorrow unless the owner chooses to keep going. Items that arrive mid-triage are appended. The finished screen
/// stays until the owner closes it, so the last decision can still be undone.
/// </summary>
public sealed class TriageViewModel : Observable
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
    private string? _subject;
    private Guid? _subjectFor, _metaFor, _openFor; // the task each of these was worked out for
    private string? _openMessage;
    private int _showGeneration;
    private IMailPreview? _previewer;
    private Guid? _previewFor;             // the card the preview below was asked for (kept in memory only, never stored)
    private MailPreview? _preview;
    private bool _previewMissed;           // asked and got nothing: the quiet line shows
    private bool _previewSlot;             // the card on show has a mail to preview
    private CancellationTokenSource? _previewLimit;

    public TriageViewModel(CoreGateway core, TimeProvider? clock = null)
    {
        _core = core;
        _clock = clock ?? TimeProvider.System;
        // One shared gate: K then S before Core answers must not apply two decisions to one task.
        KeepCommand = new AsyncCommand(() => Gated(() => Decide(TriageDecision.Keep)), () => !_busy && HasCurrent);
        SnoozeCommand = new AsyncCommand(() => Gated(() => Decide(TriageDecision.Snooze)), () => !_busy && HasCurrent);
        NotForMeCommand = new AsyncCommand(() => Gated(() => Decide(TriageDecision.NotForMe)), () => !_busy && HasCurrent);
        UndoCommand = new AsyncCommand(() => Gated(Undo), () => !_busy && _undo.Count > 0);
        KeepGoingCommand = new AsyncCommand(() => Gated(() => { _sittingStart = _pos; return ShowAsync(); }), () => !_busy && IsPaused);
        RetryCommand = new AsyncCommand(() => Gated(() => { Trying(); return _retry?.Invoke() ?? Task.CompletedTask; }), () => !_busy && _retry is not null);
        CloseCommand = new AsyncCommand(() => { Closed?.Invoke(); return Task.CompletedTask; });
        OpenInOutlookCommand = new AsyncCommand(OpenInOutlook, () => !_busy && CanOpenInOutlook);
        OpenLatestInThreadCommand = new AsyncCommand(OpenLatestInThread, () => !_busy && CanOpenInOutlook);
        DoneCommand = new AsyncCommand(() => Gated(() => Decide(TriageDecision.Done)), () => !_busy && HasCurrent);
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
        _previewer = previewer;
        _ = ShowAsync();
    }

    /// <summary>A backstop for a previewer that ignores its own limit: the Outlook one gives up after 1.5 s of its own (which
    /// includes any wait behind other Outlook work), so this only matters for a seam that doesn't.</summary>
    public static readonly TimeSpan PreviewLimit = TimeSpan.FromSeconds(3);

    /// <summary>Triage ended (finished, paused, empty or Esc); the window goes back to Now.</summary>
    public event Action? Closed;

    public AsyncCommand KeepCommand { get; }
    public AsyncCommand SnoozeCommand { get; }
    public AsyncCommand NotForMeCommand { get; }
    public AsyncCommand UndoCommand { get; }
    public AsyncCommand KeepGoingCommand { get; }
    public AsyncCommand RetryCommand { get; }
    public AsyncCommand CloseCommand { get; }
    public AsyncCommand OpenInOutlookCommand { get; }
    public AsyncCommand OpenLatestInThreadCommand { get; }

    /// <summary>"Already done" (key D): closes the item, in place of a decision, for something the owner dealt with outside Task.
    /// Same action as Done elsewhere (<see cref="TriageDecision.Done"/>); Undo brings it back.</summary>
    public AsyncCommand DoneCommand { get; }

    private bool Remaining => _pos < _items.Count;

    /// <summary>An item is on the card.</summary>
    public bool HasCurrent => Remaining && !IsPaused;

    /// <summary>This sitting's <see cref="SittingSize"/> are done and more are waiting.</summary>
    public bool IsPaused => Remaining && _pos - _sittingStart >= SittingSize;

    public bool IsFinished => _items.Count > 0 && !Remaining;

    /// <summary>The queue loaded without error and has nothing in it. A failed load shows the error, not this.</summary>
    public bool IsEmpty => _loaded && _items.Count == 0;

    /// <summary>The top-left Back is the way out (paused, finished, or loaded and empty): Enter and the B key act on it. Not while loading
    /// or after a failed load.</summary>
    public bool CanGoBack => _loaded && (IsPaused || IsFinished || IsEmpty);

    /// <summary>"Esc to stop" only means something while there is an item or a paused sitting.</summary>
    public bool ShowsStopHint => HasCurrent || IsPaused;

    /// <summary>The bottom hint: the card's keys, or just Esc while paused (the card's keys do nothing then).</summary>
    public string KeyHint => HasCurrent ? "K keep · S snooze · D done · N not for me · Esc stop" : "Esc to stop";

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
    public string PreviewHeader => CurrentPreview is { } p
        ? string.Join(" · ", new[] { p.From, p.Received is { } at ? TaskText.When(at, _clock) : "" }.Where(x => x.Length > 0))
        : string.Empty;

    /// <summary>The first lines of the new text of the mail, one per line; empty when there are none.</summary>
    public string PreviewText => CurrentPreview is { } p ? string.Join('\n', p.Lines) : string.Empty;

    /// <summary>The card on show has a mail to preview. Known as the card shows, before Outlook answers, so the view keeps the
    /// preview's room and the buttons under it don't move. Changes only with the card, never in between.</summary>
    public bool HasPreviewSlot => _previewSlot;

    /// <summary>A preview was read for this card and has something to show.</summary>
    public bool HasPreview => PreviewHeader.Length > 0 || PreviewText.Length > 0;

    /// <summary>Quiet line when the mail couldn't be read from Outlook (not running, moved, busy, slow): the card is as it
    /// was, plus this. Empty otherwise; never an error dialog.</summary>
    public string PreviewNote => _previewMissed && _previewFor is { } id && id == Current?.Id ? "Couldn't show this mail here" : string.Empty;
    public bool HasPreviewNote => PreviewNote.Length > 0;

    private MailPreview? CurrentPreview => _previewFor is { } id && id == Current?.Id ? _preview : null;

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
    public string? Status { get => _status; private set { if (Set(ref _status, value)) Raise(nameof(HasStatus)); } }
    public bool HasStatus => _status is not null;
    public bool CanRetry => _retry is not null;

    /// <summary>Starts a fresh sitting over the queue.</summary>
    public async Task StartAsync()
    {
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
        try
        {
            var queue = await _core.RunAsync(s => s.TriageQueue());
            var known = _items.Select(i => i.Id).ToHashSet();
            _items.AddRange(queue.Where(i => !known.Contains(i.Id)));
            _loaded = true;
            if (_retry == RefreshAsync) Fail(null, null);
        }
        catch (Exception ex)
        {
            UiLog.Error("triage refresh", ex);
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
                    TriageDecision.Snooze => s.SnoozeUntilTomorrowMorning(id),
                    TriageDecision.Done => s.Done(id),
                    _ => s.NotMine(id),
                };
                return b;
            });
            _undo.Push(before);
            _pos++;
            ClearPreview(); // the body belongs to the card that was decided, not the next one
            Fail(null, null);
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
            ClearPreview();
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

    /// <summary>Drops the preview held in memory and any read still on its way.</summary>
    private void ClearPreview()
    {
        try { _previewLimit?.Cancel(); }
        catch (ObjectDisposedException) { } // its read already ended and disposed it
        _previewLimit = null;
        _preview = null;
        _previewMissed = false;
        _previewFor = null;
        RaisePreview();
    }

    private void RaisePreview()
    {
        foreach (var name in new[] { nameof(PreviewHeader), nameof(PreviewText), nameof(HasPreview), nameof(PreviewNote), nameof(HasPreviewNote) })
            Raise(name);
    }

    /// <summary>
    /// Reads the card's mail from Outlook, once per card, without holding the card up: the answer lands when it comes, and
    /// only if the card is still the one asked about. Only the current card's preview is kept; moving on, undoing or a
    /// pause clears it. A miss of any kind is the quiet line, never an error. Nothing is logged but the error type.
    /// </summary>
    private void StartPreview(TaskItem? item)
    {
        if (item is null || _previewer is not { } previewer || TaskMail.IdOf(item) is not { } mailId)
        {
            ClearPreview();
            return;
        }
        if (_previewFor == item.Id) return; // already asked for this card (a refresh must not read the mail again)
        ClearPreview();
        _previewFor = item.Id;
        var limit = _previewLimit = new CancellationTokenSource(PreviewLimit);
        var token = limit.Token; // taken now: the source is disposed when the read ends
        _ = Fetch();

        async Task Fetch()
        {
            MailPreview? got = null;
            try { got = await Task.Run(() => previewer.GetAsync(mailId, token), token); }
            catch (OperationCanceledException) { } // the card moved on, or the limit passed: not a failure to log
            catch (Exception ex) { UiLog.Info($"triage preview: failed ({ex.GetType().Name})"); }
            finally { limit.Dispose(); }
            // The card moved on (decided, undone, closed) while Outlook answered: this body is not for the one on show.
            if (!ReferenceEquals(_previewLimit, limit) || _previewFor != item.Id || Current?.Id != item.Id) return;
            _preview = got;
            _previewMissed = got is null;
            RaisePreview();
        }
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
        foreach (var c in new[] { KeepCommand, SnoozeCommand, NotForMeCommand, UndoCommand, KeepGoingCommand, RetryCommand, OpenInOutlookCommand, OpenLatestInThreadCommand, DoneCommand })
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
        var meta = string.Empty;
        ReplyOffer? offer = null;
        var askedAgain = false;
        var askedAgainSpoken = string.Empty;
        try
        {
            if (item is not null)
            {
                // The queue's copy may be older than the reply or chaser: ask Core for the task as it is now.
                var (explanation, found, chased, spoken) = await _core.RunAsync(s =>
                {
                    var now = s.Get(item.Id) ?? item;
                    var isChased = now.AskedAgain;
                    var badge = isChased ? TaskText.AskedAgainSpoken(now, TaskText.RequesterOf(s, now), _clock) : string.Empty;
                    return (s.Explain(now), ReplyOffer.For(s, now, _clock), isChased, badge);
                });
                meta = TaskText.Card(found is null ? explanation : ReplyOffer.WithoutExplanation(explanation), item.Progress);
                offer = found;
                askedAgain = chased;
                askedAgainSpoken = spoken;
            }
        }
        catch (Exception ex) { UiLog.Error("triage meta", ex); }
        var subject = item is null ? null : await SubjectAsync(item);
        if (generation != _showGeneration) return;
        _meta = meta;
        _offer = offer;
        _askedAgain = askedAgain;
        _askedAgainSpoken = askedAgainSpoken;
        _metaFor = item?.Id;
        _subject = subject;
        _subjectFor = item?.Id;
        if (_openFor != item?.Id) OpenMessage = null;
        _previewSlot = _previewer is not null && TaskMail.IdOf(item) is not null;
        StartPreview(item);
        foreach (var name in new[] { nameof(MailSubject), nameof(HasMailSubject), nameof(CanOpenInOutlook), nameof(ReplyText), nameof(HasReply),
                     nameof(IsAskedAgain), nameof(AskedAgainSpoken), nameof(Current),
                     nameof(HasCurrent), nameof(IsPaused), nameof(IsFinished),
                     nameof(IsEmpty), nameof(ShowsStopHint), nameof(KeyHint), nameof(Summary), nameof(Meta), nameof(ProgressText),
                     nameof(PausedText), nameof(CanUndo), nameof(CanGoBack), nameof(HasPreviewSlot), nameof(PreviewHeader), nameof(PreviewText), nameof(HasPreview),
                     nameof(PreviewNote), nameof(HasPreviewNote) })
            Raise(name);
        RaiseCommands();
    }
}
