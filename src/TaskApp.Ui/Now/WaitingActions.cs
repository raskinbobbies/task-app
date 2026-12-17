using TaskApp.Core;

namespace TaskApp.Ui.Now;

/// <summary>
/// What a "Waiting on" row does (docs/SENT-ITEMS.md, F7): Chase, Still waiting, Done, Drop, "Not yet" on the reply line,
/// and the Undo that goes with them. One class for the full list and the contacts page, so the two can't drift: each
/// owns an instance and refreshes itself after every action. Closed waiting tasks are not in the history search of the
/// page they were closed on, so a misclick is undone here; the Undo stays until the next action or <see cref="Reset"/>.
/// </summary>
public sealed class WaitingActions : Observable
{
    private readonly CoreGateway _core;
    private readonly Func<Task> _refresh;
    private readonly Func<Guid, bool> _isListed;
    private readonly string _page;
    private IMailOpener? _opener;
    public const string StaleUndoText = "Changed elsewhere; nothing undone.";

    private (TaskItem Before, string Label, TaskItem After)? _undo;
    private bool _acting;
    private string? _saveError;
    private string? _openMessage;
    private Guid? _openFor; // the task the open line is about

    /// <param name="refresh">Reloads the page the rows are on; run after each action, with its result on screen.</param>
    /// <param name="isListed">Whether the page still shows a task (a slow answer for one it dropped says nothing).</param>
    /// <param name="page">For the log: "all tasks", "contact".</param>
    public WaitingActions(CoreGateway core, Func<Task> refresh, Func<Guid, bool> isListed, string page)
    {
        (_core, _refresh, _isListed, _page) = (core, refresh, isListed, page);
        ChaseCommand = new AsyncCommand(p => p is TaskRow { ChaseId: { Length: > 0 } id } row && _opener is { } opener
            ? OpenMailAsync(opener, row, id, _page + " chase") : Task.CompletedTask);
        OpenLatestCommand = new AsyncCommand(p => p is TaskRow { ChaseId: { Length: > 0 } id } row && _opener is { } opener
            ? OpenLatestMailAsync(opener, row, id, _page + " latest") : Task.CompletedTask);
        ShowReplyCommand = new AsyncCommand(p => p is TaskRow { ReplyId: { Length: > 0 } id } row && _opener is { } opener
            ? OpenMailAsync(opener, row, id, _page + " reply") : Task.CompletedTask);
        StillWaitingCommand = new AsyncCommand(p => ActOn(p as TaskRow, (s, id) => s.StillWaiting(id), "Still waiting"), () => !_acting);
        DoneCommand = new AsyncCommand(p => ActOn(p as TaskRow, (s, id) => s.Done(id), "Done", closes: true), () => !_acting);
        DropCommand = new AsyncCommand(p => ActOn(p as TaskRow, (s, id) => s.Drop(id), "Dropped", closes: true), () => !_acting);
        NotYetCommand = new AsyncCommand(NotYet, () => !_acting);
        UndoCommand = new AsyncCommand(Undo, () => !_acting && _undo is not null);
    }

    /// <summary>Wires Chase (and "Show my reply" through <see cref="OpenMailAsync"/>): the opener for sent mail. Null: no buttons.</summary>
    public void UseOpener(IMailOpener? opener) => _opener = opener;

    /// <summary>Whether a row built now gets a Chase button.</summary>
    public bool CanChase => _opener is not null;

    /// <summary>Opens the sent mail the ask was in. Parameter: the <see cref="TaskRow"/>.</summary>
    public AsyncCommand ChaseCommand { get; }

    /// <summary>Opens the newest email in the same conversation as the sent ask. Parameter: the <see cref="TaskRow"/>.</summary>
    public AsyncCommand OpenLatestCommand { get; }

    /// <summary>Opens the reply mail behind the reply line (the incoming reply on a waiting row, or the owner's sent reply on an owed row). Parameter: the <see cref="TaskRow"/>.</summary>
    public AsyncCommand ShowReplyCommand { get; }

    /// <summary>The next chase moves two working days on. Parameter: the <see cref="TaskRow"/>.</summary>
    public AsyncCommand StillWaitingCommand { get; }

    public AsyncCommand DoneCommand { get; }
    public AsyncCommand DropCommand { get; }

    /// <summary>Hides the reply offer on a row for good. Parameter: the <see cref="TaskRow"/>.</summary>
    public AsyncCommand NotYetCommand { get; }

    /// <summary>"Dropped · Undo": puts the last Done, Drop or Still waiting back.</summary>
    public AsyncCommand UndoCommand { get; }

    public bool HasUndo => _undo is not null;
    public string UndoText => _undo is { } u ? $"{u.Label} · " : string.Empty;

    /// <summary>The task the last Done or Drop here closed (until the next action), and the one an Undo put back (until
    /// <see cref="RestoredSeen"/>: a refresh may overtake the Undo's own): which row the wide list selects next.</summary>
    public Guid? Acted { get; private set; }
    public Guid? Restored { get; private set; }

    /// <summary>The restored row was selected, or the owner chose another: it is never selected again by itself.</summary>
    public void RestoredSeen() => Restored = null;

    /// <summary>A save that failed; null otherwise.</summary>
    public string? SaveError => _saveError;

    /// <summary>A quiet line naming the task whose mail couldn't be opened; empty otherwise. Cleared by the next try, by
    /// <see cref="Reset"/>, or by <see cref="Prune"/> once that task leaves the page.</summary>
    public string? OpenMessage
    {
        get => _openMessage;
        private set
        {
            if (!Set(ref _openMessage, value)) return;
            Raise(nameof(HasOpenMessage));
        }
    }

    public bool HasOpenMessage => !string.IsNullOrEmpty(_openMessage);

    /// <summary>Forgets the Undo, the last error and the open line: the page was opened again, or the owner did something else.</summary>
    public void Reset()
    {
        ClearUndo();
        (Acted, Restored) = (null, null);
        _saveError = null;
        OpenMessage = null;
        _openFor = null;
        Raise(string.Empty);
    }

    /// <summary>Forgets the Undo only (another action on the page took its place).</summary>
    public void ClearUndo()
    {
        if (_undo is null) return;
        _undo = null;
        Raise(nameof(HasUndo));
        Raise(nameof(UndoText));
        UndoCommand.RaiseCanExecuteChanged();
    }

    public void ClearError()
    {
        if (_saveError is null) return;
        _saveError = null;
        Raise(nameof(SaveError));
    }

    /// <summary>Call after the page reloaded: the open line goes with the task it was about.</summary>
    public void Prune()
    {
        if (_openFor is { } shown && !_isListed(shown)) OpenMessage = null;
        UndoCommand.RaiseCanExecuteChanged();
    }

    /// <summary>Opens a mail by its entry id and, when it can't be shown, says so beside the task (never for a task the
    /// page no longer lists).</summary>
    public Task OpenMailAsync(IMailOpener opener, TaskRow row, string id, string what) =>
        RunOpenAsync(row, () => TaskMail.OpenAsync(opener, id, what));

    /// <summary>Opens the newest email in the same Outlook conversation as <paramref name="id"/>.</summary>
    public Task OpenLatestMailAsync(IMailOpener opener, TaskRow row, string id, string what) =>
        RunOpenAsync(row, () => TaskMail.OpenLatestInThreadAsync(opener, id, what));

    private async Task RunOpenAsync(TaskRow row, Func<Task<MailOpenResult>> open)
    {
        OpenMessage = null;
        _openFor = null;
        var message = TaskMail.Message(await open());
        // A slow answer for a task the page no longer shows (filter or search changed) would be about nothing on screen.
        if (message is null || !_isListed(row.Id)) return;
        _openFor = row.Id;
        OpenMessage = $"“{Short(row.Summary)}”: {message}";
    }

    private static string Short(string summary) => summary.Length <= 40 ? summary : summary[..39].TrimEnd() + "…";

    private async Task NotYet(object? parameter)
    {
        if (_acting || parameter is not TaskRow row) return;
        Begin();
        try { await GatedActAsync(s => s.NotYet(row.Id)); }
        catch (Exception ex)
        {
            UiLog.Error(_page + " not yet", ex);
            Fail();
        }
        await Finish();
    }

    private async Task ActOn(TaskRow? row, Func<TaskService, Guid, TaskItem> action, string label, bool closes = false)
    {
        if (_acting || row is null) return;
        Begin();
        if (closes) Acted = row.Id;
        try
        {
            var (before, after) = await GatedActAsync(s =>
            {
                var before = s.Get(row.Id) ?? throw new KeyNotFoundException($"No task {row.Id}.");
                return (before, action(s, row.Id));
            });
            _undo = (before, label, after);
        }
        catch (Exception ex)
        {
            UiLog.Error(_page + " " + label, ex);
            Acted = null;
            Fail();
        }
        await Finish();
    }

    private async Task Undo()
    {
        if (_acting || _undo is not { } u) return;
        Begin();
        Restored = u.Before.Id;
        try
        {
            // All tasks and Contacts are separate windows with their own Undo: if the task was changed there since (Done,
            // Dropped, acted on again, asked again by a follow-up mail), this Undo is stale and would bring back something
            // the owner closed on purpose, or an old chase date. It says so quietly and changes nothing.
            var done = await GatedActAsync(s =>
            {
                if (s.Get(u.Before.Id) is not { } now || !StillAsLeft(now, u.After)) return false;
                s.Restore(u.Before);
                return true;
            });
            if (!done)
            {
                OpenMessage = StaleUndoText;
                Restored = null;
            }
        }
        catch (Exception ex)
        {
            UiLog.Error(_page + " undo", ex);
            _undo = u;
            Restored = null;
            Fail();
        }
        await Finish();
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
        foreach (var c in new[] { StillWaitingCommand, DoneCommand, DropCommand, NotYetCommand, UndoCommand })
            c.RaiseCanExecuteChanged();
    }

    // The task as the action left it: its own stamp (every owner action sets LastTouchedAt), state and close time. A sweep or
    // a mail changes other fields (next chase, reply), which an Undo is meant to keep.
    internal static bool StillAsLeft(TaskItem now, TaskItem after) =>
        now.State == after.State && now.LastTouchedAt == after.LastTouchedAt && now.ClosedAt == after.ClosedAt &&
        now.AskedAt == after.AskedAt; // a follow-up mail asks again: new chase date, count and answer

    // What changed is told before the page reloads (its own refresh may take a moment), and again by that page.
    private Task Finish()
    {
        Raise(string.Empty);
        UndoCommand.RaiseCanExecuteChanged();
        return _refresh();
    }

    private void Begin()
    {
        OpenMessage = null; // the last line was about the last action
        _openFor = null;
        _saveError = null;
        _undo = null;
        (Acted, Restored) = (null, null);
    }

    private void Fail() => _saveError = NowViewModel.SaveErrorText;

    /// <summary>The row for a waiting task: "Waiting on Pat Lee · asked 4 days ago", with the reply line when the person
    /// wrote back. <paramref name="why"/> is the ranker's explanation, or the state line for a snoozed task a search found.</summary>
    public TaskRow Row(TaskItem task, string why, ReplyOffer? offer, TaskUrgency urgency = TaskUrgency.None) => new(
        task.Id, task.Summary, TaskText.Card(offer is null ? why : ReplyOffer.WithoutExplanation(why), task.Progress))
    {
        IsWaiting = true,
        ChaseId = CanChase ? TaskMail.SentIdOf(task) : null,
        ReplyLine = offer?.Line,
        ReplyId = CanChase ? offer?.ReplyId : null,
        Urgency = urgency,
    };
}
