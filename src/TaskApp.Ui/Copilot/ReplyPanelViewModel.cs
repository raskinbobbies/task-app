using TaskApp.Core;
using TaskApp.Core.Copilot;
using TaskApp.Extraction;

namespace TaskApp.Ui.Copilot;

/// <summary>The mail a reply is to: its subject and when it arrived, both read from the same queued message.</summary>
public sealed record ReplyMail(string Subject, DateTimeOffset Received);

/// <summary>
/// "Draft a reply" under the Now card (<c>docs/DRAFT-REPLY.md</c>, "What the owner sees"; <c>docs/COPILOT.md</c>, "Draft a
/// reply (exact text)"). Task writes no draft and calls no model: it fills a prompt from the stance and the owner's note,
/// shows it read-only, and <see cref="CopyCommand"/> puts it on the clipboard for the owner to paste into Copilot. Nothing
/// is kept: <see cref="Close"/>, or the card changing, throws the note and the prompt away. Task never contacts Copilot.
/// </summary>
public sealed class ReplyPanelViewModel : Observable
{
    public const string CopiedText = "Copied. Paste it into Copilot.";
    public const string CheckFactsText = "Check every fact before you send.";
    public const string YesOffText = "Yes is off for mail about payment, bank details or codes.";

    private readonly ICopilotHost _host;
    private readonly TimeProvider _clock;
    private bool _open, _yesOffered = true;
    private ReplyStance _stance = ReplyStance.Acknowledge;
    private string _note = string.Empty, _prompt = string.Empty, _heading = string.Empty;
    private string? _notice;
    private string _from = string.Empty, _subject = string.Empty;
    private DateTimeOffset _received;
    private Guid? _taskId;

    public ReplyPanelViewModel(ICopilotHost host, TimeProvider clock)
    {
        (_host, _clock) = (host, clock);
        CopyCommand = new AsyncCommand(Copy, () => _open);
        CloseCommand = new AsyncCommand(() => { Close(); return Task.CompletedTask; });
    }

    public AsyncCommand CopyCommand { get; }
    public AsyncCommand CloseCommand { get; }

    /// <summary>
    /// Whether the row shows for <paramref name="task"/>: a mail task (<see cref="SourceKind.Email"/>) in English mail
    /// (<see cref="DraftGuard.IsEnglish"/>, from the subject and the task line) with a sender and a subject to find it by.
    /// </summary>
    public static bool IsOffered(TaskItem task, string? subject) =>
        task.SourceKind == SourceKind.Email && !string.IsNullOrWhiteSpace(task.Requester) && !string.IsNullOrWhiteSpace(subject)
        && DraftGuard.IsEnglish(Request(task, subject));

    private static DraftRequest Request(TaskItem task, string subject) =>
        new(task.Requester ?? string.Empty, string.Empty, subject, task.Summary, task.Requester);

    /// <summary>Opens the panel for <paramref name="task"/> and <paramref name="mail"/> (its newest mail: the subject and the
    /// time come from that one message). Opening again for the same task keeps the owner's note and takes in what changed
    /// (<see cref="Update"/>). Acknowledge is picked first.</summary>
    public void Open(TaskItem task, ReplyMail mail)
    {
        if (_open && _taskId == task.Id)
        {
            Update(task, mail);
            return;
        }
        _taskId = task.Id;
        _stance = ReplyStance.Acknowledge;
        _note = string.Empty;
        _open = true;
        Judge(task, mail, force: true);
        CopyCommand.RaiseCanExecuteChanged();
    }

    /// <summary>The same card's task or mail changed while the panel is open (a refresh): the sender, subject, time and the
    /// Yes gate are judged again on the new item. If Yes turns off while picked, the stance goes back to Acknowledge. The
    /// owner's note stays.</summary>
    public void Update(TaskItem task, ReplyMail mail)
    {
        if (_open && _taskId == task.Id) Judge(task, mail);
    }

    // Nothing is rebuilt or raised when nothing changed: a refresh every minute must not clear "Copied." or rebind the chips.
    private void Judge(TaskItem task, ReplyMail mail, bool force = false)
    {
        var from = task.Requester ?? string.Empty;
        var yesOffered = DraftStanceCheck.IsOffered(DraftStance.Yes, Request(task, mail.Subject).MailText);
        var stance = _stance == ReplyStance.Yes && !yesOffered ? ReplyStance.Acknowledge : _stance;
        if (!force && from == _from && mail.Subject == _subject && mail.Received == _received
            && yesOffered == _yesOffered && stance == _stance)
            return;
        (_from, _subject, _received, _yesOffered, _stance) = (from, mail.Subject, mail.Received, yesOffered, stance);
        _heading = "Reply to " + CopilotPrompts.Quote(_from, 40).Trim('"');
        Rebuild();
        Raise(string.Empty);
    }

    /// <summary>Closes the panel and forgets the note and the prompt.</summary>
    public void Close()
    {
        if (!_open) return;
        _open = false;
        _taskId = null;
        (_from, _subject, _note, _prompt, _heading, _notice) = (string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, null);
        _stance = ReplyStance.Acknowledge;
        Raise(string.Empty);
        CopyCommand.RaiseCanExecuteChanged();
    }

    public bool IsOpen => _open;

    /// <summary>"Reply to Sam Rivers".</summary>
    public string Heading => _heading;

    public ReplyStance Stance
    {
        get => _stance;
        set
        {
            if (value == ReplyStance.Yes && !_yesOffered) return;
            if (!Set(ref _stance, value)) return;
            Rebuild();
            Raise(nameof(IsAcknowledge)); Raise(nameof(IsYes)); Raise(nameof(IsNo)); Raise(nameof(IsAsk));
        }
    }

    // One bool per radio button. A group un-checks the old one (false) before it checks the new one; only a check counts.
    public bool IsAcknowledge { get => _stance == ReplyStance.Acknowledge; set { if (value) Stance = ReplyStance.Acknowledge; } }
    public bool IsYes { get => _stance == ReplyStance.Yes; set { if (value) Stance = ReplyStance.Yes; } }
    public bool IsNo { get => _stance == ReplyStance.No; set { if (value) Stance = ReplyStance.No; } }
    public bool IsAsk { get => _stance == ReplyStance.Ask; set { if (value) Stance = ReplyStance.Ask; } }

    /// <summary>Yes can be picked. Off for mail about payment, bank details or codes (<see cref="DraftStanceCheck.IsOffered"/>).</summary>
    public bool YesEnabled => _yesOffered;
    public bool ShowYesOff => _open && !_yesOffered;

    /// <summary>The owner's own words for the reply, at most <see cref="CopilotPrompts.ReplyNoteChars"/> characters.</summary>
    public string Note
    {
        get => _note;
        set
        {
            value ??= string.Empty;
            if (value.Length > CopilotPrompts.ReplyNoteChars) value = value[..CopilotPrompts.ReplyNoteChars];
            if (!Set(ref _note, value)) return;
            Rebuild();
        }
    }

    public int NoteMaxLength => CopilotPrompts.ReplyNoteChars;

    /// <summary>The exact text Copy puts on the clipboard, shown read-only.</summary>
    public string Prompt => _prompt;

    /// <summary>A quiet line after Copy: copied, or why not.</summary>
    public string? Notice => _notice;
    public bool HasNotice => _notice is not null;

    private void Rebuild()
    {
        if (!_open) return;
        _prompt = CopilotPrompts.DraftReply(_from, _subject, _received, _clock.LocalTimeZone, _stance, _note);
        _notice = null; // a copy no longer matches what shows
        Raise(nameof(Prompt)); Raise(nameof(Notice)); Raise(nameof(HasNotice));
    }

    private Task Copy()
    {
        _notice = _host.CopyToClipboard(_prompt) ? CopiedText : CopilotImportViewModel.CopyFailedText;
        Raise(nameof(Notice)); Raise(nameof(HasNotice));
        return Task.CompletedTask;
    }
}
