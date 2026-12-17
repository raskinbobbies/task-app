using TaskApp.Core;
using TaskApp.Core.Copilot;

namespace TaskApp.Ui.Copilot;

/// <summary>
/// "Ask Copilot about this" on the task page (<c>docs/COPILOT.md</c>, F12 "Task status"): the prompt read-only with
/// Copy for Copilot, and Paste from Copilot, which proposes one comment and offers the status Copilot named. The
/// clipboard is read only on <see cref="PasteCommand"/>, and nothing is written until the owner presses
/// <see cref="AddCommand"/> (one comment), <see cref="MarkDoneCommand"/> or <see cref="SetWaitingCommand"/>: each is
/// its own click. Task never contacts Copilot.
/// </summary>
public sealed class AskCopilotViewModel : Observable
{
    public const string CouldntReadText = "Task couldn't read that answer.";
    public const string CouldntReadHint = "Copy Copilot's whole reply, then press Paste from Copilot again.";
    public const string AddedText = "Added as an update.";
    public const string DoneText = "Marked done.";
    public const string WaitingText = "Set to Waiting on someone.";
    public const string HintText = "Copilot sees your email, Teams and meetings; Task doesn't. Copy this, paste it into Copilot, then paste its answer back here.";
    public const string PasteHintText = "Nothing is saved until you press Add as update.";
    public const string ClosedElsewhereText = "That task was closed elsewhere. Nothing was changed.";
    public const string SaveErrorText = "Couldn't save that. Try again.";

    private readonly CoreGateway _core;
    private readonly ICopilotHost _host;
    private readonly TimeProvider _clock;
    private readonly Func<Task> _refresh;
    private TaskItem? _task;
    private bool _open, _hasComment, _busy, _couldntRead, _waitingOnMe;
    private string _prompt = string.Empty, _proposal = string.Empty;
    private string? _notice, _problem, _linksNote;
    private CopilotTaskStatus _status;

    /// <param name="refresh">Reloads the task page after something was written.</param>
    public AskCopilotViewModel(CoreGateway core, ICopilotHost host, TimeProvider clock, Func<Task> refresh)
    {
        (_core, _host, _clock, _refresh) = (core, host, clock, refresh);
        ToggleCommand = new AsyncCommand(() => { IsOpen = !IsOpen; return Task.CompletedTask; });
        CopyCommand = new AsyncCommand(Copy, () => !_busy && _task is not null);
        PasteCommand = new AsyncCommand(() => Gated(Paste), () => !_busy && _task is not null);
        AddCommand = new AsyncCommand(() => Gated(AddAsUpdate), () => !_busy && CanAdd);
        DiscardCommand = new AsyncCommand(() => { Discard(); return Task.CompletedTask; }, () => !_busy && HasAnything);
        MarkDoneCommand = new AsyncCommand(() => Gated(MarkDone), () => !_busy && OfferDone);
        SetWaitingCommand = new AsyncCommand(() => Gated(SetWaiting), () => !_busy && OfferWaiting);
    }

    /// <summary>The page's "Ask Copilot about this" button: opens and closes the panel. Copies and reads nothing.</summary>
    public AsyncCommand ToggleCommand { get; }
    public AsyncCommand CopyCommand { get; }
    public AsyncCommand PasteCommand { get; }
    public AsyncCommand AddCommand { get; }
    public AsyncCommand DiscardCommand { get; }
    public AsyncCommand MarkDoneCommand { get; }
    public AsyncCommand SetWaitingCommand { get; }

    public bool IsOpen
    {
        get => _open;
        set { if (Set(ref _open, value)) Raise(nameof(ToggleName)); }
    }

    /// <summary>The button's accessible name: it says what pressing it does now.</summary>
    public string ToggleName => _open ? "Hide the Copilot panel" : "Ask Copilot about this";

    /// <summary>The exact text Copy puts on the clipboard.</summary>
    public string Prompt => _prompt;

    /// <summary>A quiet line under the buttons: copied, added, marked done, or what failed.</summary>
    public string? Notice => _notice;
    public bool HasNotice => _notice is not null;

    /// <summary>The comment Paste proposed, editable. Add writes this text, not Copilot's.</summary>
    public string ProposalText
    {
        get => _proposal;
        set { if (Set(ref _proposal, value ?? string.Empty)) AddCommand.RaiseCanExecuteChanged(); }
    }

    /// <summary>A comment is proposed (the box shows).</summary>
    public bool HasComment => _hasComment;

    /// <summary>Paste read an answer but found no label: "Task couldn't read that answer", nothing to add.</summary>
    public bool CouldntRead => _couldntRead;

    /// <summary>Why nothing was read when it wasn't the answer's fault (no text on the clipboard, too long).</summary>
    public string? Problem => _problem;
    public bool HasProblem => _problem is not null;

    /// <summary>"1 link left out…" under the proposal, when SOURCE links were refused.</summary>
    public string? LinksNote => _linksNote;
    public bool HasLinksNote => _hasComment && _linksNote is not null;

    /// <summary>Done is offered: Copilot said done and the task is open. Never applied by Paste.</summary>
    public bool OfferDone => _status == CopilotTaskStatus.Done && _task is { IsOpen: true };

    /// <summary>"Set Waiting on someone" is offered: Copilot said waiting (and not on the owner), the task is open and not waiting already.</summary>
    /// <summary>Never on an ask the owner sent: it waits already, and wide mode has no chips to clear the mark.</summary>
    public bool OfferWaiting => _status == CopilotTaskStatus.Waiting && !_waitingOnMe &&
        _task is { IsOpen: true, Progress: not TaskProgress.Waiting, Direction: not TaskDirection.Waiting };

    public bool HasOffer => OfferDone || OfferWaiting;

    /// <summary>Nothing is proposed to add, but something shows (an offer, "couldn't read", a problem): Discard on its own puts it away.</summary>
    public bool DiscardAlone => !_hasComment && HasProposal;

    /// <summary>The proposal area shows: a comment, a status offer, or the quiet "couldn't read" line.</summary>
    public bool HasProposal => _hasComment || HasOffer || _couldntRead || _problem is not null;

    private bool CanAdd => _hasComment && !string.IsNullOrWhiteSpace(_proposal);
    private bool HasAnything => _hasComment || _status != CopilotTaskStatus.Unknown || _couldntRead || _problem is not null;

    /// <summary>The page loaded <paramref name="task"/> (or reloaded it after a change). The prompt follows the task; a
    /// different task starts clean, the same one keeps its proposal. Closed tasks offer no status.</summary>
    public void Show(TaskItem task)
    {
        if (_task?.Id != task.Id) Reset();
        _task = task;
        var prompt = CopilotPrompts.TaskStatus(task.Summary, task.Requester, task.AskedAt, _clock.LocalTimeZone);
        if (prompt != _prompt) _prompt = prompt;
        RaiseAll();
    }

    /// <summary>The page has no task (gone, or another is loading): nothing proposed stays.</summary>
    public void Clear()
    {
        _task = null;
        Reset();
        RaiseAll();
    }

    private void Reset()
    {
        (_open, _hasComment, _couldntRead, _waitingOnMe, _status) = (false, false, false, false, CopilotTaskStatus.Unknown);
        (_notice, _problem, _linksNote, _proposal, _prompt) = (null, null, null, string.Empty, string.Empty);
    }

    private async Task Gated(Func<Task> work)
    {
        if (_busy) return;
        _busy = true;
        RaiseAll();
        try { await work(); }
        finally
        {
            _busy = false;
            RaiseAll();
        }
    }

    private Task Copy()
    {
        SetNotice(_host.CopyToClipboard(_prompt) ? CopilotImportViewModel.CopiedText : CopilotImportViewModel.CopyFailedText);
        return Task.CompletedTask;
    }

    // Reads the clipboard here and nowhere else. Parses; writes nothing.
    private Task Paste()
    {
        string? text;
        try { text = _host.ReadClipboardText(); }
        catch (Exception ex)
        {
            UiLog.Error("copilot status paste", ex);
            Propose(CopilotStatusAnswer.Unread, CopilotImportViewModel.ReadFailedText);
            return Task.CompletedTask;
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            Propose(CopilotStatusAnswer.Unread, CopilotImportViewModel.NoTextText);
            return Task.CompletedTask;
        }
        IReadOnlyList<string> hosts;
        try { hosts = _host.TenantHosts; }
        catch (Exception ex)
        {
            UiLog.Error("copilot status hosts", ex);
            hosts = []; // can't tell which SharePoint is theirs: keep no SharePoint link
        }
        var answer = CopilotStatusAnswer.Parse(text, hosts);
        Propose(answer, answer.TooLong ? CopilotImportViewModel.TooLongText : null);
        return Task.CompletedTask;
    }

    private void Propose(CopilotStatusAnswer answer, string? problem)
    {
        (_status, _waitingOnMe) = (answer.Status, answer.WaitingOnMe);
        var comment = answer.Comment;
        (_hasComment, _proposal) = (comment is not null, comment ?? string.Empty);
        _problem = problem;
        _couldntRead = problem is null && !answer.Recognised;
        _linksNote = answer.LinksLeftOut == 0 ? null
            : answer.LinksLeftOut == 1 ? "1 link was left out: Task keeps only Outlook, Teams and your SharePoint links."
            : $"{answer.LinksLeftOut} links were left out: Task keeps only Outlook, Teams and your SharePoint links.";
        _notice = null;
        RaiseAll();
    }

    private void Discard()
    {
        (_hasComment, _couldntRead, _status) = (false, false, CopilotTaskStatus.Unknown);
        (_proposal, _notice, _problem, _linksNote) = (string.Empty, null, null, null);
        RaiseAll();
    }

    private async Task AddAsUpdate()
    {
        if (_task is not { } task || !CanAdd) return;
        var text = _proposal;
        await Write(task, s => s.AddComment(task.Id, text), () => { (_hasComment, _proposal, _linksNote) = (false, string.Empty, null); }, AddedText);
    }

    // Done only if the task is still open when the click is acted on: one dropped or closed elsewhere is not turned into Done.
    private Task MarkDone() => _task is { } task && OfferDone
        ? Write(task, s => s.Get(task.Id) is { IsOpen: true } ? s.Done(task.Id) : null, () => _status = CopilotTaskStatus.Unknown, DoneText)
        : Task.CompletedTask;

    private Task SetWaiting() => _task is { } task && OfferWaiting
        ? Write(task, s => s.Get(task.Id) is { IsOpen: true } ? s.SetProgress(task.Id, TaskProgress.Waiting) : null, () => _status = CopilotTaskStatus.Unknown, WaitingText)
        : Task.CompletedTask;

    /// <summary>One write, one click. A failure keeps the proposal as it was and says so.</summary>
    private async Task Write(TaskItem task, Func<TaskService, object?> write, Action done, string said)
    {
        try
        {
            var written = await _core.ActAsync(write);
            if (_task?.Id == task.Id)
            {
                if (written is null) { _status = CopilotTaskStatus.Unknown; _notice = ClosedElsewhereText; }
                else { done(); _notice = said; }
            }
        }
        catch (Exception ex)
        {
            UiLog.Error("copilot status write", ex);
            if (_task?.Id == task.Id) _notice = SaveErrorText;
        }
        RaiseAll();
        if (_task?.Id == task.Id) await _refresh();
    }

    private void SetNotice(string? text)
    {
        _notice = text;
        RaiseAll();
    }

    private void RaiseAll()
    {
        Raise(string.Empty);
        foreach (var c in new[] { CopyCommand, PasteCommand, AddCommand, DiscardCommand, MarkDoneCommand, SetWaitingCommand })
            c.RaiseCanExecuteChanged();
    }
}
