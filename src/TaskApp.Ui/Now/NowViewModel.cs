using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using TaskApp.Ui;
using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Ui.Copilot;

namespace TaskApp.Ui.Now;

public enum FocusState
{
    /// <summary>The card shows the task and its actions.</summary>
    Idle,

    /// <summary>A 10-minute countdown is running on the card.</summary>
    Running,

    /// <summary>The countdown ran out: "Keep going / Done / Snooze".</summary>
    Ended,
}

/// <summary>A small row under the Now card.</summary>
public sealed record NextRow(Guid Id, string Summary, string Hint, TaskUrgency Urgency = TaskUrgency.None)
{
    /// <summary>What a screen reader says for an Up next row.</summary>
    public string Spoken => Hint.Length == 0 ? Summary : $"{Summary}, {Hint}";
}

/// <summary>One choice in the Snooze menu.</summary>
public sealed record SnoozeChoice(string Label, DateTimeOffset? Until);

/// <summary>One of the Effort choices in the More menu; <paramref name="IsCurrent"/> is ticked.</summary>
public sealed record EffortChoice(string Label, Effort Effort, bool IsCurrent);

/// <summary>Why Now has no card, which picks the empty state's words.</summary>
public enum EmptyKind
{
    /// <summary>Nothing anywhere yet: how to add something.</summary>
    FirstRun,

    /// <summary>Everything done today: "All clear. 3 done today."</summary>
    AllDone,

    /// <summary>Everything is snoozed: "Next up at 14:30."</summary>
    Snoozed,

    /// <summary>Nothing active but triage has new things: "Sort 4 new things".</summary>
    TriageWaiting,
}

/// <summary>What a plain letter key does on Now (the view runs it). <see cref="NowViewModel.MapKey"/> decides.</summary>
public enum NowKey { None, Start, Done, Defer, More, NotForMe, QuickWins, Triage, Undo, Retry, Note, AllTasks, Chase, StillWaiting }

/// <summary>
/// The main surface: one Now card, the next two, a quiet triage count and the "Quick wins first" switch.
/// A 10-minute focus stays on its task even if the ranking changes underneath it.
/// </summary>
public sealed class NowViewModel : Observable
{
    public static readonly TimeSpan FocusLength = TimeSpan.FromMinutes(10);

    /// <summary>The longest the card goes without a refresh (snoozes waking, the triage count, the tray).</summary>
    public static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(1);

    /// <summary>How long "Done · Undo" stays after an action.</summary>
    public static readonly TimeSpan UndoFor = TimeSpan.FromSeconds(6);

    public const string LoadErrorText = "Can't read your tasks.";
    public const string SaveErrorText = "Couldn't save that. Try again.";

    private readonly CoreGateway _core;
    private readonly TimeProvider _clock;
    private RankedTask? _top;
    private bool _noteShown;
    private IMailOpener? _opener;
    private IMailOpener? _replyOpener;
    private IMailReadMarker? _readMarker;
    private Func<bool>? _markReadEnabled;
    private string? _openMessage;
    private IWorkspaceOpener? _workspaceOpener;
    private bool _focusAvailable;
    private string? _focusMessage;
    private int _focusAttempt;
    private Task _statePush = Task.CompletedTask;
    private bool _acting; // an owner action is with Core
    private int _ownChanges; // owner actions whose new card isn't shown yet
    private bool _windowVisible;
    private bool _loaded;
    private bool _applied; // a card (or the empty state) has been shown once: a task after that arrives unseen
    private Guid? _lastSurfaced;
    private bool _energyLow;
    private int _triageCount, _waitingCount, _askedAgainCount, _copilotWaiting;
    private string _triageBannerSenders = string.Empty;
    private string? _loadError;
    private string? _actionError;
    private DateTimeOffset _nextRefreshAt;
    private int _doneToday;
    private bool _hasEverHadTask;
    private DateTimeOffset? _nextWake;
    private IReadOnlyDictionary<Guid, DateTimeOffset?> _since = new Dictionary<Guid, DateTimeOffset?>();
    private IReadOnlyDictionary<Guid, string?> _latestComments = new Dictionary<Guid, string?>();
    private IReadOnlyDictionary<Guid, ReplyOffer> _offers = new Dictionary<Guid, ReplyOffer>();
    private IReadOnlyDictionary<Guid, string?> _chasedFrom = new Dictionary<Guid, string?>();
    private bool _quickWinsFellBack;
    private bool _storeTemporary;
    private (TaskItem Before, TaskItem After, string Label, DateTimeOffset Until, TaskEvent? Comment)? _undo;

    // One refresh runs at a time. A request while one runs bumps the sequence; the running one then drops its
    // (stale) result and runs again, so the last request always wins and results never land out of order.
    private readonly object _refreshGate = new();
    private Task _refreshing = Task.CompletedTask;
    private bool _refreshRunning;
    private int _refreshRequested;
    private FocusState _focus;
    private DateTimeOffset _focusEnds;
    private TimeSpan _focusRemaining;

    public NowViewModel(CoreGateway core, TimeProvider clock)
    {
        _core = core;
        _clock = clock;
        Preview = new MailPreviewViewModel("now", clock, (id, summary) => MailGists.Keep(_core, id, summary, "now"),
            new CoreMailSummaryCache(_core));
        DoneForNow = new DoneForNowViewModel("now", SubmitDoneForNowAsync, () => !_acting && ShowCard && !IsWaiting);
        DoneForNow.PropertyChanged += OnDoneForNowChanged;
        StartFocusCommand = new AsyncCommand(() => StartFocus(openWorkspace: true), () => !_acting && ShowCard && !IsWaiting);
        KeepGoingCommand = new AsyncCommand(() => StartFocus(openWorkspace: false), () => !_acting && ShowCard && !IsWaiting);
        StopFocusCommand = new AsyncCommand(StopFocus);
        DoneCommand = new AsyncCommand(() => Act((s, id) => s.Done(id), "Done", markRead: true), () => !_acting && ShowCard);
        DismissCommand = new AsyncCommand(() => Act((s, id) => s.Drop(id), "Dismissed", markRead: true), () => !_acting && ShowCard && !IsWaiting);
        NotMineCommand = new AsyncCommand(() =>
        {
            var drop = IsWaiting; // read here, on the UI thread: a waiting task is dropped, an owed one is "not for me"
            return Act((s, id) => drop ? s.Drop(id) : s.NotMine(id), drop ? "Dropped" : "Not for me", markRead: true);
        }, () => !_acting && ShowCard);
        ChaseCommand = new AsyncCommand(Chase, () => !_acting && CanChase);
        OpenLatestWaitingCommand = new AsyncCommand(OpenLatestWaiting, () => !_acting && CanChase);
        StillWaitingCommand = new AsyncCommand(() => Act((s, id) => s.StillWaiting(id), "Still waiting", keepFocus: true), () => !_acting && ShowCard && IsWaiting);
        SnoozeCommand = new AsyncCommand(p => Snooze(p as SnoozeChoice), () => !_acting && ShowCard && !IsRunning && !IsWaiting);
        SnoozeTomorrowCommand = new AsyncCommand(
            () => Snooze(new SnoozeChoice("Tomorrow", SnoozeTimes.NextWorkdayMorning(_clock.GetUtcNow(), _core.Service.Options.MorningHour, _clock.LocalTimeZone))),
            () => !_acting && ShowCard && !IsWaiting);
        SetEffortCommand = new AsyncCommand(p => SetEffort(p as EffortChoice), () => !_acting && ShowCard && !IsWaiting);
        OpenTriageCommand = new AsyncCommand(() => { TriageRequested?.Invoke(); return Task.CompletedTask; });
        UndoCommand = new AsyncCommand(Undo, () => !_acting && _undo is not null);
        RetryCommand = new AsyncCommand(RefreshAsync, () => HasLoadError);
        OpenInOutlookCommand = new AsyncCommand(OpenInOutlook, () => !_acting && CanOpenInOutlook);
        OpenLatestInThreadCommand = new AsyncCommand(OpenLatestInThread, () => !_acting && CanOpenInOutlook);
        NotYetCommand = new AsyncCommand(() => Act((s, id) => s.NotYet(id), "Not yet", keepFocus: true), () => !_acting && ShowReply);
        ShowReplyCommand = new AsyncCommand(ShowMyReply, () => !_acting && CanShowReply);
        SetStatusCommand = new AsyncCommand(p => SetStatus(p as StatusChoice), () => !_acting && ShowCard && !IsWaiting);
        OpenDetailCommand = new AsyncCommand(() =>
        {
            if (TopId is { } id) DetailRequested?.Invoke(id);
            return Task.CompletedTask;
        }, () => ShowCard);
        OpenAskCopilotCommand = new AsyncCommand(CopyTaskHelpPrompt, () => ShowCard && AskCopilotHost is not null);
        OpenReplyPanelCommand = new AsyncCommand(() =>
        {
            // Offered and opened on the same current item: CanDraftReply judges _top.Item, and so does Open.
            if (CanDraftReply && _top is { } top && _replyMail is { } mail) ReplyPanel?.Open(top.Item, mail.Mail);
            return Task.CompletedTask;
        }, () => CanDraftReply);
        CopyMorningCopilotPromptCommand = new AsyncCommand(CopyMorningCopilotPrompt, () => _morningCopilotHost is not null);
        OpenMorningCopilotPasteCommand = new AsyncCommand(() => { CopilotRequested?.Invoke(); return Task.CompletedTask; });
        DismissMorningCopilotCommand = new AsyncCommand(DismissMorningCopilot);
    }

    private ICopilotHost? _morningCopilotHost;
    private Func<bool>? _morningCopilotEnabled;
    private Func<string?>? _morningCopilotDismissedOn;
    private Action<string>? _saveMorningCopilotDismissedOn;
    private Func<bool>? _isScanningMail;
    private DateOnly? _morningCopilotCopiedOn;
    private DateOnly? _morningCopilotDismissedLocal;

    /// <summary>The owner asked to open Ask Copilot (e.g. "Paste reply" on the Morning Copilot check-in banner).</summary>
    public event Action? CopilotRequested;

    public AsyncCommand CopyMorningCopilotPromptCommand { get; }
    public AsyncCommand OpenMorningCopilotPasteCommand { get; }
    public AsyncCommand DismissMorningCopilotCommand { get; }

    /// <summary>
    /// Wires the quiet once-a-day Morning Copilot check-in banner on Now.
    /// </summary>
    public void UseMorningCopilot(
        ICopilotHost? host,
        Func<bool> isEnabled,
        Func<string?> dismissedOn,
        Action<string> saveDismissedOn,
        Func<bool>? isScanningMail = null)
    {
        _morningCopilotHost = host;
        _morningCopilotEnabled = isEnabled;
        _morningCopilotDismissedOn = dismissedOn;
        _saveMorningCopilotDismissedOn = saveDismissedOn;
        _isScanningMail = isScanningMail;
        _morningCopilotCopiedOn = null;
        _morningCopilotDismissedLocal = null;
        CopyMorningCopilotPromptCommand.RaiseCanExecuteChanged();
        OpenAskCopilotCommand.RaiseCanExecuteChanged();
        RefreshMorningCopilot();
    }

    /// <summary>Re-evaluates the Morning Copilot check-in banner visibility and copy (after settings, import, or scan state changes).</summary>
    public void RefreshMorningCopilot()
    {
        Raise(nameof(ShowMorningCopilotBanner));
        Raise(nameof(MorningCopilotCopied));
        Raise(nameof(MorningCopilotTitle));
        Raise(nameof(MorningCopilotSubtitle));
    }

    private DateOnly Today => LocalDate(_clock.GetUtcNow());

    /// <summary>True when the quiet once-a-day Morning Copilot check-in banner should show above the Hero card.</summary>
    public bool ShowMorningCopilotBanner
    {
        get
        {
            if (!ShowChrome || ShowLoadError || _morningCopilotHost is null || _morningCopilotEnabled?.Invoke() != true)
                return false;
            var today = Today;
            if (_morningCopilotHost.LastImportOn == today || _morningCopilotDismissedLocal == today)
                return false;
            return !string.Equals(_morningCopilotDismissedOn?.Invoke(), today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }
    }

    /// <summary>True after clicking "Copy prompt" today; resets automatically the next day.</summary>
    public bool MorningCopilotCopied => _morningCopilotCopiedOn == Today;

    public string MorningCopilotTitle
    {
        get
        {
            if (MorningCopilotCopied) return "Prompt copied to clipboard";
            var hour = _clock.GetLocalNow().Hour;
            if (_isScanningMail?.Invoke() == true)
                return hour < 12 ? "Scanning morning mail" : "Scanning Outlook mail";
            var period = hour < 12 ? "Morning" : hour < 18 ? "Afternoon" : "Evening";
            return $"{period} Copilot check-in";
        }
    }

    public string MorningCopilotSubtitle => MorningCopilotCopied
        ? "Paste it into Copilot, then click Paste reply when it answers."
        : _isScanningMail?.Invoke() == true
            ? "Pull your Teams asks from Copilot while Outlook catches up."
            : "Copy today's prompt to pull Teams asks from Copilot.";

    private Task CopyMorningCopilotPrompt()
    {
        if (_morningCopilotHost is not { } host) return Task.CompletedTask;
        var today = Today;
        var prompt = CopilotImportViewModel.DailyPrompt(host.LastImportOn, today);
        bool ok;
        try { ok = host.CopyToClipboard(prompt); }
        catch (Exception ex) { UiLog.Error("now morning copilot copy", ex); ok = false; }
        if (ok)
        {
            _morningCopilotCopiedOn = today;
            RefreshMorningCopilot();
        }
        return Task.CompletedTask;
    }

    private ICopilotHost? _askCopilotHost;

    // Ask Copilot uses its own host when wired, else the morning check-in's: both are the same clipboard in the app.
    private ICopilotHost? AskCopilotHost => _askCopilotHost ?? _morningCopilotHost;

    /// <summary>Wires the card's "Ask Copilot about this" (null: falls back to the Morning Copilot host, or no copy).</summary>
    public void UseAskCopilot(ICopilotHost? host)
    {
        _askCopilotHost = host;
        OpenAskCopilotCommand.RaiseCanExecuteChanged();
    }

    // One click: the rich task-help prompt goes on the clipboard and a quiet line says so. Now stays where it is.
    private async Task CopyTaskHelpPrompt()
    {
        if (AskCopilotHost is not { } host || _top?.Item is not { } item) return;
        var subject = _replyMail is { } m && m.TaskId == item.Id ? m.Mail.Subject : null;
        string? prompt;
        try { prompt = await _core.RunAsync(s => TaskHelpPrompt.Build(s, s.Get(item.Id) ?? item, subject, _clock.LocalTimeZone)); }
        catch (Exception ex)
        {
            UiLog.Error("now ask copilot prompt", ex);
            prompt = null;
        }
        if (TopId != item.Id) return;
        FocusMessage = prompt is null ? TaskHelpPrompt.CopyFailedText : TaskHelpPrompt.Copy(host, prompt, "now ask copilot copy");
    }

    private Task DismissMorningCopilot()
    {
        var today = Today;
        _morningCopilotDismissedLocal = today;
        var dateText = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        try { _saveMorningCopilotDismissedOn?.Invoke(dateText); }
        catch (Exception ex) { UiLog.Error("now morning copilot dismiss", ex); }
        RefreshMorningCopilot();
        return Task.CompletedTask;
    }

    // The queued mail the "Draft a reply" row reads its subject and time from: the task's newest mail (TaskMail.IdOf), both
    // from that one message. A miss leaves it null and the next refresh tries again.
    private (Guid TaskId, string MailId, ReplyMail Mail)? _replyMail;
    private bool _replyLoading;
    private Func<string, ReplyMail?>? _mailOf;

    /// <summary>
    /// Wires "Draft a reply" (<c>docs/DRAFT-REPLY.md</c>): <paramref name="host"/> is the clipboard (null: no row) and
    /// <paramref name="mailOf"/> reads a queued mail's subject and time by its bare id (it may block, so it runs off the UI
    /// thread; null: no row). The panel only fills a prompt for the owner to copy; Task never contacts Copilot.
    /// </summary>
    public void UseReplyPanel(ICopilotHost? host, Func<string, ReplyMail?>? mailOf)
    {
        ReplyPanel?.Close();
        if (ReplyPanel is { } old) old.PropertyChanged -= OnReplyPanelChanged;
        _mailOf = mailOf;
        ReplyPanel = host is null || mailOf is null ? null : new ReplyPanelViewModel(host, _clock);
        if (ReplyPanel is { } panel) panel.PropertyChanged += OnReplyPanelChanged;
        _replyMail = null;
        _replyMiss = null;
        if (_top is { } top) StartReplyOffer(top.Item);
        RaiseState();
    }

    // The panel opening or closing changes whether Start is the default button (Enter in its note box).
    private void OnReplyPanelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ReplyPanelViewModel.IsOpen) or "" or null)
        {
            if (ReplyPanel is { IsOpen: true }) DoneForNow.Close();
            Raise(nameof(StartIsDefault));
        }
    }

    private void OnDoneForNowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DoneForNowViewModel.IsOpen) or "" or null)
        {
            if (DoneForNow.IsOpen) ReplyPanel?.Close();
            Raise(nameof(StartIsDefault));
            Raise(nameof(KeepGoingIsDefault));
        }
    }

    /// <summary>Inline "Done for now" progress/shift strip under the card's action buttons.</summary>
    public DoneForNowViewModel DoneForNow { get; }

    /// <summary>The panel under the card; null when the app has no clipboard.</summary>
    public ReplyPanelViewModel? ReplyPanel { get; private set; }

    /// <summary>The More menu shows "Draft a reply": a mail task in English mail with a sender and subject, on an idle card.</summary>
    public bool CanDraftReply => ReplyOfferedForCard && _replyMail is { } m && m.MailId == TaskMail.IdOf(_top!.Item);

    // The row would be offered for this card on the mail already read, whichever mail is its newest now. A newer mail
    // (a reply arriving) makes the row wait for its read, but an open panel stays open meanwhile (RaiseState).
    private bool ReplyOfferedForCard => ReplyPanel is not null && IsIdle && !IsWaiting && _top is { } top
        && _replyMail is { } m && m.TaskId == top.Item.Id && ReplyPanelViewModel.IsOffered(top.Item, m.Mail.Subject);

    /// <summary>The More menu row: opens the panel under the card.</summary>
    public AsyncCommand OpenReplyPanelCommand { get; }

    // Reads the mail's subject and time off the UI thread, then keeps them if the card is still on that task. Every refresh
    // calls this: a miss (no row yet, Outlook slow, a throw) is tried again, not kept; a card whose newest mail changed reloads.
    private void StartReplyOffer(TaskItem item)
    {
        if (ReplyPanel is null || _mailOf is not { } mailOf || _replyLoading || TaskMail.IdOf(item) is not { } mailId) return;
        if (_replyMail is { } have && have.TaskId == item.Id && have.MailId == mailId) return;
        // A permanent miss is not re-read on every refresh: once per ReplyRetryEvery, or at once for another mail.
        if (_replyMiss is { } miss && miss.TaskId == item.Id && miss.MailId == mailId && _clock.GetUtcNow() - miss.At < ReplyRetryEvery) return;
        _replyLoading = true;
        _ = LoadReplyOffer(item.Id, mailId, mailOf);
    }

    /// <summary>How long a mail that couldn't be read for "Draft a reply" is left alone before the next try.</summary>
    public static readonly TimeSpan ReplyRetryEvery = TimeSpan.FromSeconds(30);

    private (Guid TaskId, string MailId, DateTimeOffset At)? _replyMiss;

    private async Task LoadReplyOffer(Guid taskId, string mailId, Func<string, ReplyMail?> mailOf)
    {
        ReplyMail? mail = null;
        try { mail = await Task.Run(() => mailOf(mailId)); }
        catch (Exception ex) { UiLog.Error("now reply mail", ex); }
        _replyLoading = false;
        if (_top?.Item.Id != taskId)
        {
            if (_top is { } now) StartReplyOffer(now.Item); // the card moved on while this read ran
            return;
        }
        if (mail is null || string.IsNullOrWhiteSpace(mail.Subject))
        {
            _replyMiss = (taskId, mailId, _clock.GetUtcNow()); // tried again after ReplyRetryEvery, or at once for another mail
            return;
        }
        _replyMiss = null;
        _replyMail = (taskId, mailId, mail with { Subject = mail.Subject.Trim() });
        Raise(nameof(CanDraftReply));
        OpenReplyPanelCommand.RaiseCanExecuteChanged();
        // A panel left open while a newer mail was read takes it in now (its note stays), or closes if the row isn't offered for it.
        if (ReplyPanel is { IsOpen: true } panel && _top is { } top)
        {
            if (CanDraftReply) panel.Update(top.Item, _replyMail.Value.Mail);
            else panel.Close();
        }
    }

    /// <summary>The card's "Add update…" and "Details": show this task's page (the view opens it).</summary>
    public event Action<Guid>? DetailRequested;

    public AsyncCommand OpenDetailCommand { get; }
    public AsyncCommand OpenAskCopilotCommand { get; }

    /// <summary>Parameter: a <see cref="StatusChoice"/> from <see cref="StatusChoices"/>. The ticked one does nothing; "No status" clears.</summary>
    public AsyncCommand SetStatusCommand { get; }

    /// <summary>The "Set status" menu: None, In progress, Waiting on someone, the Now task's ticked.</summary>
    public IReadOnlyList<StatusChoice> StatusChoices() => TaskText.StatusChoices(_top?.Item.Progress ?? TaskProgress.None);

    // The ticked choice does nothing, as on the detail page.
    private Task SetStatus(StatusChoice? choice)
    {
        if (choice is null || choice.IsCurrent || IsWaiting) return Task.CompletedTask;
        var progress = choice.Progress;
        return Act((s, id) => s.SetProgress(id, progress), progress == TaskProgress.None ? "Status cleared" : $"Status: {TaskText.StatusLabel(progress)}", keepFocus: true);
    }

    /// <summary>Wires "Open in Outlook" (set once sync exists). Null (a fake-mail run, no Outlook) hides the button.
    /// <paramref name="replyOpener"/> is the one "Show my reply" uses; it defaults to <paramref name="opener"/> (a fake-mail
    /// run gives its own, so the offer can be tested without Outlook).</summary>
    public void UseMailOpener(IMailOpener? opener, IMailOpener? replyOpener = null)
    {
        _opener = opener;
        _replyOpener = replyOpener ?? opener;
        RaiseState();
    }

    /// <summary>Wires the opt-in Outlook mark-as-read action fired after a task action succeeds.</summary>
    public void UseMailReadMarker(IMailReadMarker? marker, Func<bool>? isEnabled = null)
    {
        _readMarker = marker;
        _markReadEnabled = isEnabled ?? (() => true);
    }

    /// <summary>Wires Focus ("Open the task's view in Focus when I press Start"). Null when the setting is off or in tests.</summary>
    public void UseWorkspaceOpener(IWorkspaceOpener? opener)
    {
        _workspaceOpener = opener;
        RefreshFocusAvailability();
    }

    /// <summary>Primary Start button label: "Launch in Focus" when Focus is available, "Start" otherwise.</summary>
    public string StartButtonText => _focusAvailable ? "Launch in Focus" : "Start";

    /// <summary>Primary Start button tooltip on Now.</summary>
    public string StartButtonToolTip => _focusAvailable ? "Launch in Focus (F)" : "Start working (F)";

    private void RefreshFocusAvailability()
    {
        var available = _workspaceOpener?.IsAvailable == true;
        if (_focusAvailable == available) return;
        _focusAvailable = available;
        Raise(nameof(StartButtonText));
        Raise(nameof(StartButtonToolTip));
    }

    /// <summary>Wires the live mail preview on the idle card (the task's mail, or the ask a waiting task sent). Null (a
    /// fake-mail run) shows none.</summary>
    public void UsePreview(IMailPreview? previewer)
    {
        Preview.UsePreview(previewer);
        SyncPreview();
    }

    /// <summary>Wires the optional local AI summarizer for the idle card's live mail preview.</summary>
    public void UseSummarizer(IMailSummarizer? summarizer, Func<string, string?>? subjectOf = null) =>
        Preview.UseSummarizer(summarizer, subjectOf);

    /// <summary>The idle card's mail preview, held in memory for that card only: another card or a focus clears it.</summary>
    public MailPreviewViewModel Preview { get; }

    private void SyncPreview()
    {
        if (IsIdle && _top is { } top)
        {
            var requester = _chasedFrom.GetValueOrDefault(top.Item.Id) ?? top.Item.Requester;
            Preview.Load(top.Item.Id, TaskMail.PreviewIdOf(top.Item), top.Item.Summary, requester, isLatest: top.Item.SourceIds.Count > 1, isSent: top.Item.Direction == TaskDirection.Waiting);
        }
        else Preview.Clear();
    }

    /// <summary>The owner asked for triage (the count was clicked).</summary>
    public event Action? TriageRequested;

    /// <summary>The 10 minutes are up. The app tells the owner quietly (balloon, taskbar flash); it never takes focus.</summary>
    public event Action? FocusEnded;

    /// <summary>An action on the card (Done, Tomorrow, Not for me, Done for now, Undo, effort...) changed a task and the card has
    /// refreshed: wide Now remakes Today's plan and Done today beside it.</summary>
    public event Action? TaskChanged;

    /// <summary>A refresh finished; the app should refresh again at <see cref="NextRefreshAt"/>.</summary>
    public event Action? RefreshScheduled;

    /// <summary>The Now task changed (null: nothing to do). The tray tooltip follows this.</summary>
    public event Action<string?>? NowChanged;

    /// <summary>The tray tooltip changed (the task, or the time left while a focus runs).</summary>
    public event Action<string>? TrayTooltipChanged;

    public AsyncCommand StartFocusCommand { get; }
    public AsyncCommand KeepGoingCommand { get; }
    public AsyncCommand StopFocusCommand { get; }
    public AsyncCommand DoneCommand { get; }
    /// <summary>"Dismiss": drops this owed task without changing what Task learns, with Undo.</summary>
    public AsyncCommand DismissCommand { get; }
    public AsyncCommand NotMineCommand { get; }

    /// <summary>Parameter: a <see cref="SnoozeChoice"/> from <see cref="SnoozeChoices"/>.</summary>
    public AsyncCommand SnoozeCommand { get; }

    /// <summary>The card's own "Tomorrow": snoozes the task to tomorrow morning in one click.</summary>
    public AsyncCommand SnoozeTomorrowCommand { get; }

    /// <summary>Parameter: an <see cref="EffortChoice"/> from <see cref="EffortChoices"/>.</summary>
    public AsyncCommand SetEffortCommand { get; }

    public AsyncCommand OpenTriageCommand { get; }
    public AsyncCommand UndoCommand { get; }

    /// <summary>The card is about to show another task, or a task arrives on the empty card, and no action on it asked for
    /// that (a sync, a snooze waking): the owner hasn't seen it, so the view takes focus off the card's buttons and holds
    /// its keys until it has been on screen a moment.</summary>
    public event Action? CardSwapped;
    public AsyncCommand RetryCommand { get; }
    public AsyncCommand OpenInOutlookCommand { get; }
    public AsyncCommand OpenLatestInThreadCommand { get; }

    /// <summary>Waiting on others: the Now task is one the owner is waiting on, not one they owe (docs/SENT-ITEMS.md, F7).</summary>
    public bool IsWaiting => _top?.Item.Direction == TaskDirection.Waiting;

    /// <summary>"Open sent email": opens the sent mail the ask was in (owner answer 10: a draft is a write to the mailbox). Reply all is one click from there.</summary>
    public AsyncCommand ChaseCommand { get; }

    /// <summary>"Latest in thread" on a waiting card: opens the newest email in the ask's conversation.</summary>
    public AsyncCommand OpenLatestWaitingCommand { get; }

    /// <summary>"Still waiting": the next chase moves two working days on (an owner action).</summary>
    public AsyncCommand StillWaitingCommand { get; }

    /// <summary>"Drop" (N): stops waiting without an answer; the same command as "Not for me", which a waiting task doesn't have.</summary>
    public AsyncCommand DropCommand => NotMineCommand;

    /// <summary>Enter starts the timer only on an owed card: a waiting card's default button is Chase, never Start. Not while the
    /// Draft a reply panel or Done for now strip is open either: Enter in its note box would start the timer (audit F1).</summary>
    public bool StartIsDefault => IsIdle && !IsWaiting && ReplyPanel is not { IsOpen: true } && !DoneForNow.IsOpen;

    /// <summary>Enter on the Ended card starts another focus session ("Keep going") unless the Done for now strip is open.</summary>
    public bool KeepGoingIsDefault => IsEnded && !DoneForNow.IsOpen;

    // Chase opens a sent mail, as "Show my reply" does, so it uses that opener (a fake-mail run's own records the id).
    public bool CanChase => IsIdle && IsWaiting && _replyOpener is not null && TaskMail.SentIdOf(_top?.Item) is not null;

    /// <summary>Whether the main window can be seen. Waiting tasks come back through <see cref="TaskService.Now"/>, which
    /// counts a task as shown and a comeback as used, so with waiting on the card asks it only while the window is up: a
    /// refresh nobody sees (tray tooltip, a background change) uses the owner's own ranking and leaves waiting tasks alone.
    /// Set by the app on show and hide; coming up refreshes the card.</summary>
    public bool WindowVisible
    {
        get => _windowVisible;
        set
        {
            if (!Set(ref _windowVisible, value)) return;
            if (!value)
            {
                ReplyPanel?.Close(); // hidden: nothing is kept (docs/DRAFT-REPLY.md)
                DoneForNow.Close();
                return;
            }
            _ = RefreshAsync();
        }
    }

    /// <summary>"Not yet" on the reply line: hides the offer for good (an owner action; nothing else changes).</summary>
    public AsyncCommand NotYetCommand { get; }

    /// <summary>"Show my reply": opens the sent mail in Outlook by its entry id. Reads nothing.</summary>
    public AsyncCommand ShowReplyCommand { get; }

    /// <summary>The offer to close the Now task because the owner replied on its thread (null: none, or the switch is off).</summary>
    public ReplyOffer? Reply => _top is { } t && _offers.TryGetValue(t.Item.Id, out var offer) ? offer : null;

    /// <summary>The reply line shows in the nudge line's place, on the plain card only; "Not yet" with it.</summary>
    public bool ShowReply => Reply is not null && ShowChrome && ShowCard;
    public string ReplyText => Reply?.Line ?? string.Empty;

    /// <summary>"Show my reply" / "Open reply" is offered: there is a reply mail to show and something can open it.</summary>
    public bool CanShowReply => ShowReply && IsIdle && _replyOpener is not null && !string.IsNullOrEmpty(Reply?.ReplyId);

    /// <summary>The reply link's label: "Open reply" for an incoming reply on a waiting card, "Show my reply" on an owed card.</summary>
    public string ShowReplyLabel => IsWaiting ? "Open reply" : "Show my reply";

    /// <summary>The Now task came from an Outlook mail and Outlook can be asked to show it. Hidden while focusing, like
    /// the rest of the chrome.</summary>
    public bool CanOpenInOutlook => _opener is not null && ShowCard && TaskMail.IdOf(_top?.Item) is not null;

    /// <summary>A quiet line when the mail couldn't be opened; empty otherwise. Cleared when the Now task changes.</summary>
    public string? OpenMessage { get => _openMessage; private set { if (Set(ref _openMessage, value)) Raise(nameof(HasOpenMessage)); } }
    public bool HasOpenMessage => !string.IsNullOrEmpty(_openMessage);

    /// <summary>A quiet line on the card in any state: Focus didn't open, or Ask Copilot copied its prompt; empty otherwise.</summary>
    public string? FocusMessage { get => _focusMessage; private set { if (Set(ref _focusMessage, value)) Raise(nameof(HasFocusMessage)); } }
    public bool HasFocusMessage => !string.IsNullOrEmpty(_focusMessage);

    public ObservableCollection<NextRow> Next { get; } = [];

    /// <summary>Wide Now's "Up next" beside the card: the tasks after it in Now's order, at most this many.</summary>
    public const int UpNextMax = 6;

    /// <summary>The tasks after the card in Now's order (<see cref="Next"/>, longer), without waiting asks.</summary>
    public ObservableCollection<NextRow> UpNext { get; } = [];

    /// <summary>The Up next list shows (wide only; the view decides that): not while a focus runs, nor in place of an error.</summary>
    public bool ShowUpNext => ShowChrome && !HasLoadError;

    public const string UpNextEmptyText = "Nothing else for now.";
    public bool UpNextIsEmpty => UpNext.Count == 0;

    /// <summary>Click or Enter on an Up next row: that task's page. The card stays as it is.</summary>
    public void OpenUpNext(Guid id) => DetailRequested?.Invoke(id);

    public bool HasTop => _top is not null;

    /// <summary>The card shows: there is a task and the last load worked (a failed load replaces the card). A running
    /// or just-ended focus keeps its card, so the timer and Done stay; the error shows inline instead.</summary>
    public bool ShowCard => HasTop && (!HasLoadError || _focus != FocusState.Idle);

    /// <summary>The load failed and there is no focus card to keep: "Can't read your tasks." and Retry.</summary>
    public bool ShowLoadError => HasLoadError && !ShowCard;

    /// <summary>The nudge pill shows on the plain card, not on the focus screen.</summary>
    public bool ShowNudge => HasNudge && ShowChrome && !ShowReply;

    /// <summary>The Now task was chased since the owner last acted: shows the amber "Asked again" badge beside quiet detail
    /// instead of a second amber nudge line.</summary>
    public bool ShowAskedAgain => _top?.Item.AskedAgain == true && ShowChrome && !ShowReply;

    /// <summary>A non-chaser nudge (untouched, flagged again, or waiting chase due): keeps the plain amber nudge pill.</summary>
    public bool ShowPlainNudge => ShowNudge && !ShowAskedAgain;

    /// <summary>What a screen reader hears for the "Asked again" badge ("Asked again by Sam, today").</summary>
    public string AskedAgainSpoken => _top is { } t && t.Item.AskedAgain
        ? TaskText.AskedAgainSpoken(t.Item, _chasedFrom.GetValueOrDefault(t.Item.Id) ?? t.Item.Requester, _clock)
        : string.Empty;

    /// <summary>Single signal pill text ("Asked again · today"), never repeating the requester name.</summary>
    public string AskedAgainPillText => _top is { } t && t.Item.AskedAgain
        ? TaskText.AskedAgainPill(t.Item, _clock)
        : string.Empty;

    /// <summary>Quiet detail beside the badge ("Sam · today", plus "· Flagged again" if also flagged).</summary>
    public string AskedAgainDetail
    {
        get
        {
            if (_top is not { } t || !t.Item.AskedAgain) return string.Empty;
            var detail = TaskText.AskedAgainDetail(t.Item, _chasedFrom.GetValueOrDefault(t.Item.Id) ?? t.Item.Requester, _clock);
            return t.Item.FlaggedSinceTouched ? $"{detail} · Flagged again" : detail;
        }
    }

    /// <summary>Nothing active, as of a load that worked. A failed load shows its error, not "Nothing to do".</summary>
    public bool IsEmpty => _loaded && _loadError is null && _top is null;
    public Guid? TopId => _top?.Item.Id;
    public string Summary => _top?.Item.Summary ?? string.Empty;

    /// <summary>"Outlook", "Teams", "Meeting"...: where the current task came from; empty with no task.</summary>
    public string SourceLabel => _top is { } t ? TaskText.SourceLabel(t.Item.SourceKind) : string.Empty;
    public bool HasSource => SourceLabel.Length > 0 && ShowChrome;

    /// <summary>Visual urgency of the current Now task based on due date or time elapsed since the ask.</summary>
    public TaskUrgency Urgency => _top is { } top ? TaskUrgencyClassifier.Of(top.Item, _clock) : TaskUrgency.None;

    /// <summary>Unified metadata line (&lt;Due&gt; · &lt;Person&gt; · asked &lt;age&gt;). The requester weight ("×2") is left out when the nudge pill already speaks for it.</summary>
    public string Explanation => _top is null ? string.Empty
        : TaskText.HeaderMeta(ShowReply ? ReplyOffer.WithoutExplanation(_top.Explanation)
                : HasNudge ? Regex.Replace(_top.Explanation, @" \(×[^)]*\)", string.Empty) : _top.Explanation, _top.Item.Progress,
            _since.TryGetValue(_top.Item.Id, out var at) && at is { } when ? TaskText.Since(when, _clock) : null);
    /// <summary>The Now task's note: the whole text of a capture (the summary is one line of it). Null: none.</summary>
    public string? Note => _top?.Item.Notes is { } n ? CaptureText.Cut(n, CaptureText.NotesLength, CaptureText.CutMarker) : null;

    /// <summary>Wide Now's quiet 1–2 line context preview under the metadata: the latest timeline comment, or else the task's note. Null when neither exists or while focusing.</summary>
    public string? ContextPreview
    {
        get
        {
            if (_top is not { } top || !IsIdle) return null;
            var raw = _latestComments.GetValueOrDefault(top.Item.Id);
            if (string.IsNullOrWhiteSpace(raw)) raw = top.Item.Notes;
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return Regex.Replace(raw.Trim(), @"\s+", " ");
        }
    }

    public bool HasContextPreview => !string.IsNullOrEmpty(ContextPreview);

    /// <summary>The card offers "Show note". Hidden while focusing, like the rest of the chrome.</summary>
    public bool HasNote => !string.IsNullOrWhiteSpace(Note) && IsIdle;

    /// <summary>The note is open (the toggle's checked state). Closed by default, and again whenever the Now task
    /// changes or a focus starts or ends.</summary>
    public bool NoteShown
    {
        get => _noteShown && HasNote;
        set
        {
            if (!Set(ref _noteShown, value && HasNote)) return;
            Raise(nameof(NoteToggleText));
        }
    }

    public string NoteToggleText => NoteShown ? "Hide note" : "Show note";

    public string? NudgeText => _top?.NudgeText;
    public bool HasNudge => !string.IsNullOrEmpty(NudgeText);
    public bool HasNext => Next.Count > 0 && ShowChrome && !HasLoadError;

    /// <summary>The load failed: the card is replaced by "Can't read your tasks." and Retry.</summary>
    public bool HasLoadError => _loadError is not null;

    /// <summary>The store couldn't open; the app runs in memory. A banner says so for the whole session.</summary>
    public bool StoreTemporary => _storeTemporary;

    public void MarkStoreTemporary()
    {
        _storeTemporary = true;
        Raise(nameof(StoreTemporary));
    }

    public EmptyKind EmptyKind =>
        TriageCount > 0 ? EmptyKind.TriageWaiting
        : _nextWake is not null ? EmptyKind.Snoozed
        : _hasEverHadTask ? EmptyKind.AllDone
        : EmptyKind.FirstRun;

    public string EmptyTitle => EmptyKind switch
    {
        EmptyKind.FirstRun => "Nothing yet.",
        EmptyKind.AllDone => "All clear.",
        EmptyKind.Snoozed => $"Next up {WhenText(_nextWake!.Value)}.",
        _ => "Nothing to do yet.",
    };

    public string EmptyDetail => EmptyKind switch
    {
        EmptyKind.AllDone or EmptyKind.Snoozed when _doneToday > 0 => $"{_doneToday} done today.",
        _ => string.Empty,
    };

    public bool HasEmptyDetail => EmptyDetail.Length > 0;

    /// <summary>Nothing active, triage waiting: the empty card's primary button.</summary>
    public bool CanSortTriage => IsEmpty && EmptyKind == EmptyKind.TriageWaiting;
    public string SortTriageText => TriageCount == 1 ? "Sort 1 new thing" : $"Sort {TriageCount} new things";

    /// <summary>Quick wins first is on but none are left, so the ranking is the normal one.</summary>
    public bool HasQuickWinsNote => _quickWinsFellBack && HasTop && !HasLoadError;
    public string QuickWinsNote => "No quick wins left, so this is the usual order.";

    /// <summary>"Done · Undo" shows in place of the status for <see cref="UndoFor"/> after an action.</summary>
    public bool HasUndo => _undo is not null && !HasStatus;
    public string UndoLabel => _undo?.Label ?? string.Empty;

    /// <summary>Header Triage button, Triage banner, and "Then" hide while a focus runs or has just ended.</summary>
    public bool ShowChrome => _focus == FocusState.Idle;

    /// <summary>Prominent triage banner directly above the hero card when new asks wait in idle Now.</summary>
    public bool ShowTriageBanner => ShowChrome && HasTriage && !ShowLoadError;

    /// <summary>Quiet header Triage button when no triage items wait (the banner takes over when items wait).</summary>
    public bool ShowTriageLink => ShowChrome && !HasTriage;

    public string TrayTooltip => TrayText.Tooltip(_top?.Item.Summary, IsRunning ? _focusRemaining : null);

    public bool EnergyLow
    {
        get => _energyLow;
        set
        {
            if (Set(ref _energyLow, value)) _ = RefreshAsync();
        }
    }

    public int TriageCount
    {
        get => _triageCount;
        private set
        {
            if (!Set(ref _triageCount, value)) return;
            Raise(nameof(HasTriage));
            Raise(nameof(ShowTriageBanner));
            Raise(nameof(ShowTriageLink));
            Raise(nameof(TriageBannerTitle));
            Raise(nameof(TriageText));
            Raise(nameof(TriageSpoken));
        }
    }

    public bool HasTriage => TriageCount > 0;

    /// <summary>Bold title on the triage banner ("1 new ask to triage" / "4 new asks to triage").</summary>
    public string TriageBannerTitle => TriageCount == 1 ? "1 new ask to triage" : $"{TriageCount} new asks to triage";

    /// <summary>Distinct requester preview for the triage banner (e.g. "from Sam Patel, Jordan Lee, +2"). Empty when none.</summary>
    public string TriageBannerSenders
    {
        get => _triageBannerSenders;
        private set
        {
            if (Set(ref _triageBannerSenders, value))
                Raise(nameof(HasTriageBannerSenders));
        }
    }

    public bool HasTriageBannerSenders => !string.IsNullOrEmpty(_triageBannerSenders);

    /// <summary>Open tasks waiting on someone (both asks you sent and your own tasks marked Waiting on someone).</summary>
    public int WaitingCount
    {
        get => _waitingCount;
        private set => Set(ref _waitingCount, value);
    }

    /// <summary>Open tasks chased since your last action (<see cref="TaskItem.AskedAgain"/>).</summary>
    public int AskedAgainCount
    {
        get => _askedAgainCount;
        private set => Set(ref _askedAgainCount, value);
    }

    /// <summary>Copilot proposals waiting for a decision (docs/COPILOT.md): the header menu row reads "From Copilot (3 to look at)".
    /// Nothing else on Now changes.</summary>
    public int CopilotWaiting
    {
        get => _copilotWaiting;
        private set
        {
            if (Set(ref _copilotWaiting, value)) Raise(nameof(CopilotMenuText));
        }
    }

    /// <summary>The header menu row: "Ask Copilot…", or "Ask Copilot (3 to look at)" while proposals wait.</summary>
    public string CopilotMenuText => _copilotWaiting == 0 ? "Ask Copilot…" : $"Ask Copilot ({_copilotWaiting} to look at)";

    public string TriageText => TriageCount == 0 ? "Triage" : TriageCount == 1 ? "1 to triage" : $"{TriageCount} to triage";

    public string TriageSpoken => TriageCount == 0 ? "Open triage" : $"Open triage, {TriageText}";

    /// <summary>A short error line when Core refused an action; empty otherwise. It stays until the next action,
    /// so a refresh that follows it can't wipe it. (A failed load replaces the card instead.)</summary>
    public string? Status => _actionError ?? (HasLoadError && ShowCard ? LoadErrorText : null);

    public bool HasStatus => !string.IsNullOrEmpty(Status);

    /// <summary>When the card should next refresh: a minute from the last refresh, or sooner if a snoozed task
    /// wakes before then.</summary>
    public DateTimeOffset NextRefreshAt => _nextRefreshAt;

    /// <summary>How long until <see cref="NextRefreshAt"/>, for the app's timer (at least a second).</summary>
    public TimeSpan RefreshDelay()
    {
        var delay = _nextRefreshAt - _clock.GetUtcNow();
        return delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay > RefreshEvery ? RefreshEvery : delay;
    }

    public FocusState Focus => _focus;
    public bool IsIdle => _focus == FocusState.Idle && ShowCard;
    public bool IsRunning => _focus == FocusState.Running;
    public bool IsEnded => _focus == FocusState.Ended;

    /// <summary>"9:42".</summary>
    public string FocusRemainingText => $"{(int)_focusRemaining.TotalMinutes}:{_focusRemaining.Seconds:00}";

    /// <summary>0 at the start of a focus, 1 at the end.</summary>
    public double FocusProgress => 1 - _focusRemaining / FocusLength;

    /// <summary>Snooze options for right now. "Pick a day" is handled by the view with <see cref="SnoozeToDay"/>.</summary>
    public IReadOnlyList<SnoozeChoice> SnoozeChoices()
    {
        var choices = new List<SnoozeChoice>();
        var now = _clock.GetUtcNow();
        var hour = _core.Service.Options.MorningHour;
        var zone = _clock.LocalTimeZone;
        if (SnoozeTimes.LaterToday(now, zone) is { } later)
            choices.Add(new($"Later today · {later:HH:mm}", later));
        DateTimeOffset? nextWorkday = MorningIsToday() ? null : SnoozeTimes.NextWorkdayMorning(now, hour, zone);
        choices.Add(new(nextWorkday is null ? "This morning" : "Tomorrow morning", nextWorkday));
        var nextWeek = SnoozeTimes.NextWeekMorning(now, hour, zone);
        if (nextWeek != nextWorkday) choices.Add(new("Next week", nextWeek));
        return choices;
    }

    /// <summary>After midnight, the next morning is today's, so it's "this morning", not "tomorrow".</summary>
    private bool MorningIsToday() =>
        LocalDate(_core.Service.NextMorning()) == LocalDate(_clock.GetUtcNow());

    private DateOnly LocalDate(DateTimeOffset at) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, _clock.LocalTimeZone).DateTime);

    /// <summary>"at 14:30", "tomorrow at 09:00", or "on Fri 12 Dec at 09:00".</summary>
    private string WhenText(DateTimeOffset at)
    {
        var local = TimeZoneInfo.ConvertTime(at, _clock.LocalTimeZone);
        var days = LocalDate(at).DayNumber - LocalDate(_clock.GetUtcNow()).DayNumber;
        var day = days <= 0 ? "" : days == 1 ? "tomorrow " : $"on {local:ddd d MMM} ";
        return $"{day}at {local:HH:mm}";
    }

    /// <summary>
    /// What a plain letter does. Only while the window is active and no text box has focus, so typing elsewhere
    /// (or in a box here) never acts on a task. F launch in Focus / keep going, D done, S pause or defer, M the More menu, N not for me,
    /// Q quick wins first, T triage, U undo, R retry, O note, L all tasks. On a waiting card: C chase, W still waiting,
    /// D done, N drop (F and S/M, which start, snooze and set effort, do nothing there).
    /// </summary>
    public NowKey MapKey(char letter, bool windowActive, bool textHasFocus)
    {
        if (!windowActive || textHasFocus) return NowKey.None;
        return char.ToUpperInvariant(letter) switch
        {
            'U' when _undo is not null => NowKey.Undo, // the Undo row stays usable even if a refresh failed
            'R' when HasLoadError => NowKey.Retry,
            _ when ShowLoadError => NowKey.None,
            'F' when ShowCard && !IsRunning && !IsWaiting => NowKey.Start,
            'C' when CanChase => NowKey.Chase,
            'W' when IsIdle && IsWaiting => NowKey.StillWaiting,
            'D' when ShowCard => NowKey.Done,
            'S' when ShowCard && !IsRunning && !IsWaiting => NowKey.Defer,
            'M' when ShowCard && !IsRunning && !IsWaiting => NowKey.More,
            'N' when IsIdle => NowKey.NotForMe,
            'O' when HasNote => NowKey.Note,
            'L' when ShowUpNext => NowKey.AllTasks,
            'Q' when ShowChrome => NowKey.QuickWins,
            'T' when ShowChrome => NowKey.Triage,
            _ => NowKey.None,
        };
    }

    /// <summary>The first day the "pick a day" calendar allows.</summary>
    public DateOnly FirstPickableDay =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), _clock.LocalTimeZone).DateTime).AddDays(1);

    public Task SnoozeToDay(DateOnly day) =>
        Snooze(new SnoozeChoice(day.ToString("D"),
            SnoozeTimes.MorningOf(day, _core.Service.Options.MorningHour, _clock.LocalTimeZone)));

    /// <summary>Reloads the card (waking any snoozed task whose time has come). Safe to call often: calls while
    /// one runs are folded into one more run, and the returned task completes when the latest request is shown.</summary>
    public Task RefreshAsync()
    {
        lock (_refreshGate)
        {
            _refreshRequested++;
            if (_refreshRunning) return _refreshing;
            _refreshRunning = true;
            return _refreshing = RefreshLoopAsync();
        }
    }

    private async Task RefreshLoopAsync()
    {
        while (true)
        {
            int seq;
            lock (_refreshGate) seq = _refreshRequested;
            await RefreshOnceAsync(seq);
            lock (_refreshGate)
            {
                if (_refreshRequested != seq) continue;
                _refreshRunning = false;
                return;
            }
        }
    }

    private bool IsStale(int seq)
    {
        lock (_refreshGate) return _refreshRequested != seq;
    }

    private async Task RefreshOnceAsync(int seq)
    {
        RefreshFocusAvailability();
        var energyLow = _energyLow;
        var keep = _top?.Item.Id;
        // Waiting tasks join the ranking only for a window someone can see, and not under a running focus (Now's three
        // would end a focus whose task slipped to fourth).
        var seen = _windowVisible && _focus == FocusState.Idle;
        try
        {
            var (ranked, rest, triage, triageSenders, waitingCount, askedAgainCount, wake, done, fellBack, ever, since, latestComments, offers, chasedFrom, copilot) = await _core.RunAsync(s =>
            {
                var withWaiting = seen && s.Options.TrackWaiting;
                IReadOnlyList<RankedTask> rest = [];
                IReadOnlyList<RankedTask> Rank(bool low)
                {
                    if (!withWaiting) return s.RankActive(low);
                    var now = s.Now(low);
                    rest = s.RankActive(low); // Now() keeps three: Up next goes on in the owner's own order
                    return now.Top is null ? [] : [now.Top, .. now.Next];
                }
                // Quick wins first with none left: show the usual order (and say so) rather than a reshuffle. Decided on the
                // owner's own ranking first, so Now() (which marks what it returns as shown) runs once, for what is kept.
                var owed = energyLow ? s.RankActive(true) : null;
                var fellBack = owed is { Count: > 0 } && !owed.Any(r => r.Item.Effort == Effort.Quick);
                // Without waiting tasks the owed ranking just made is the card's own: no second RankActive.
                var ranked = !withWaiting && owed is not null && !fellBack ? owed : Rank(energyLow && !fellBack);
                var triageQueue = s.TriageQueue();
                var (triage, wake, done) = (triageQueue.Count, s.NextSnoozeWake(), s.DoneToday().Count);
                var triageSenders = FormatTriageSenders(triageQueue, s);
                var activeAll = withWaiting ? rest : ranked;
                var waitingCount = s.RankWaiting().Count + activeAll.Count(r => r.Item.Progress == TaskProgress.Waiting);
                var askedAgainCount = s.SearchOpen(null, null, false).Count(h => h.Item.AskedAgain);
                // First run means the store has never held a task, not "nothing today" (only asked when Now is empty).
                var ever = ranked.Count > 0 || triage > 0 || wake is not null || done > 0 || s.HasAnyTask();
                // When the status was set, for "Waiting on someone · since Tue", and the latest timeline comment for wide Now's
                // context preview: only for the tasks the card can show (the first, and the one a running focus keeps).
                var topHistories = ranked.Where(r => r == ranked[0] || r.Item.Id == keep)
                    .DistinctBy(r => r.Item.Id)
                    .ToDictionary(r => r.Item.Id, r => s.History(r.Item.Id));
                var since = ranked.Where(r => r.Item.Progress != TaskProgress.None && topHistories.ContainsKey(r.Item.Id))
                    .ToDictionary(r => r.Item.Id, r => topHistories[r.Item.Id].FirstOrDefault(e =>
                        e.Kind == TaskEventKind.Progress && e.Cause != TaskEventCause.Undo && e.New == TaskEvent.ProgressName(r.Item.Progress))?.At);
                var latestComments = topHistories
                    .ToDictionary(kv => kv.Key, kv => kv.Value.FirstOrDefault(e =>
                        e.Kind == TaskEventKind.Comment && !string.IsNullOrWhiteSpace(e.Text))?.Text);
                // The offer to close on a reply, for the same two tasks the card can show.
                var offers = ranked.Where(r => r == ranked[0] || r.Item.Id == keep)
                    .Select(r => (r.Item.Id, Offer: ReplyOffer.For(s, r.Item, _clock)))
                    .Where(o => o.Offer is not null).ToDictionary(o => o.Id, o => o.Offer!);
                var chasedFrom = ranked.Where(r => r == ranked[0] || r.Item.Id == keep)
                    .DistinctBy(r => r.Item.Id)
                    .ToDictionary(r => r.Item.Id, r => TaskText.RequesterOf(s, r.Item));
                return (ranked, rest, triage, triageSenders, waitingCount, askedAgainCount, wake, done, fellBack, ever, since, latestComments, offers, chasedFrom, s.PendingProposalCount());
            });
            if (IsStale(seq)) return; // a newer request is queued; its result replaces this one
            _loaded = true;
            (_doneToday, _nextWake, _quickWinsFellBack, _hasEverHadTask, _since, _latestComments, _offers, _chasedFrom) = (done, wake, fellBack, ever, since, latestComments, offers, chasedFrom);
            TriageCount = triage;
            TriageBannerSenders = triageSenders;
            WaitingCount = waitingCount;
            AskedAgainCount = askedAgainCount;
            CopilotWaiting = copilot;
            SetLoadError(null);
            Apply(ranked, rest);
            ScheduleNext(wake);
        }
        catch (Exception ex)
        {
            UiLog.Error("now refresh", ex);
            if (IsStale(seq)) return;
            SetLoadError(LoadErrorText);
            ScheduleNext(null);
        }
    }

    private static string FormatTriageSenders(IReadOnlyList<TaskItem> queue, TaskService service)
    {
        if (queue.Count == 0) return string.Empty;
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in queue)
        {
            var name = TaskText.RequesterOf(service, item)?.Trim();
            if (string.IsNullOrEmpty(name)) continue;
            if (seen.Add(name)) names.Add(name);
        }
        return names.Count switch
        {
            0 => string.Empty,
            1 => $"from {names[0]}",
            2 => $"from {names[0]}, {names[1]}",
            _ => $"from {names[0]}, {names[1]}, +{names.Count - 2}",
        };
    }

    private void ScheduleNext(DateTimeOffset? wake)
    {
        var now = _clock.GetUtcNow();
        var next = now + RefreshEvery;
        if (wake is { } w && w < next) next = w < now ? now : w;
        _nextRefreshAt = next;
        Raise(nameof(NextRefreshAt));
        RefreshScheduled?.Invoke();
    }

    /// <summary>Called every second by the view while a focus runs or Undo shows.</summary>
    public void Tick()
    {
        if (_undo is { } u && _clock.GetUtcNow() >= u.Until) SetUndo(null);
        if (_focus != FocusState.Running) return;
        var left = _focusEnds - _clock.GetUtcNow();
        if (left <= TimeSpan.Zero)
        {
            SetRemaining(TimeSpan.Zero);
            SetFocus(FocusState.Ended);
            FocusEnded?.Invoke();
            return;
        }
        SetRemaining(left);
    }

    private void Apply(IReadOnlyList<RankedTask> ranked, IReadOnlyList<RankedTask> rest)
    {
        // Read the focus now, not when the refresh started: a focus may have begun while Core was queried.
        // A running focus keeps its task as long as the task is still active.
        var focusedId = _focus == FocusState.Idle ? null : _top?.Item.Id;
        var top = (focusedId is { } f ? ranked.FirstOrDefault(r => r.Item.Id == f) : null) ?? ranked.FirstOrDefault();
        if (top is null || top.Item.Id != focusedId) SetFocus(FocusState.Idle);

        var changed = top?.Item.Id != _top?.Item.Id;
        if (changed)
        {
            // A task arriving on the empty card counts too; the first card after start replaces nothing.
            if ((_top is not null || _applied) && _ownChanges == 0) CardSwapped?.Invoke();
            _noteShown = false;
            OpenMessage = null;
            FocusMessage = null;
            ReplyPanel?.Close(); // the owner's note and prompt belong to the card they were written on
            DoneForNow.Close();
            _replyMail = null;
        }
        _top = top;
        _applied = true;
        if (top is not null) StartReplyOffer(top.Item); // every refresh: a miss is retried, a changed mail reloads
        Next.Clear();
        foreach (var r in ranked.Where(r => r != top).Take(2))
            Next.Add(new NextRow(r.Item.Id, r.Item.Summary, ThenHint(TaskText.Card(r.Explanation, r.Item.Progress)), TaskUrgencyClassifier.Of(r.Item, _clock)));
        // Wide Now's list: "Then" grown longer, in the same order, without the asks the owner waits on (their own tab).
        var upNext = ranked.Concat(rest).DistinctBy(r => r.Item.Id)
            .Where(r => r.Item.Id != top?.Item.Id && r.Item.Direction != TaskDirection.Waiting).Take(UpNextMax)
            .Select(r => new NextRow(r.Item.Id, r.Item.Summary, ThenHint(TaskText.Card(r.Explanation, r.Item.Progress)), TaskUrgencyClassifier.Of(r.Item, _clock))).ToList();
        SyncUpNext(upNext);

        RaiseState();
        NowChanged?.Invoke(top?.Item.Summary);
        TrayTooltipChanged?.Invoke(TrayTooltip);
        if (top is not null && top.Item.Id != _lastSurfaced)
        {
            _lastSurfaced = top.Item.Id;
            var id = top.Item.Id;
            _ = _core.RunAsync(s => s.MarkSurfaced(id)).ContinueWith(
                t => UiLog.Error("now mark surfaced", t.Exception!.GetBaseException()),
                TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private void SyncUpNext(IReadOnlyList<NextRow> next)
    {
        // Update in place so a background refresh changing another row does not drop focus from a focused row.
        for (var i = UpNext.Count - 1; i >= 0; i--)
        {
            if (!next.Any(r => r.Id == UpNext[i].Id)) UpNext.RemoveAt(i);
        }
        for (var i = 0; i < next.Count; i++)
        {
            var row = next[i];
            if (i < UpNext.Count && UpNext[i].Id == row.Id)
            {
                if (UpNext[i] != row) UpNext[i] = row;
                continue;
            }
            var existing = -1;
            for (var j = i + 1; j < UpNext.Count; j++)
            {
                if (UpNext[j].Id == row.Id) { existing = j; break; }
            }
            if (existing >= 0)
            {
                UpNext.Move(existing, i);
                if (UpNext[i] != row) UpNext[i] = row;
            }
            else
            {
                UpNext.Insert(i, row);
            }
        }
    }

    /// <summary>A "Then" row's hint: the due date if there is one, otherwise how long it has waited. Never a lone
    /// "quick win" or a requester.</summary>
    public static string ThenHint(string explanation)
    {
        var parts = explanation.Split(" · ");
        var hint = parts.FirstOrDefault(p => p.StartsWith("Due") || p.StartsWith("Overdue"))
                   ?? parts.FirstOrDefault(p => p.StartsWith("waiting") || p.StartsWith("asked ") && p.EndsWith(" ago") || p == "asked today")
                   ?? parts[0];
        hint = hint.Length == 0 ? hint : char.ToUpperInvariant(hint[0]) + hint[1..];
        // A Waiting task keeps its status on the row ("Asked 3 days ago · Waiting on someone"), not only its age.
        var waiting = TaskText.StatusLabel(TaskProgress.Waiting);
        return parts.Contains(waiting) && hint != waiting ? $"{hint} · {waiting}" : hint;
    }

    /// <summary>Everything the card, empty state and footer show changed (one refresh, an error, Undo).</summary>
    private void RaiseState()
    {
        // The panel lives only while the row would still be offered for this card: a focus, a move to Waiting or a card that
        // is no longer a mail task drops it and the note. A newer mail on the card (its read pending) does not: the panel
        // stays on the mail it has until LoadReplyOffer brings the new one. It follows the current item (the Yes gate reads
        // the latest summary and sender).
        if (ReplyPanel is { IsOpen: true } panel)
        {
            if (ReplyOfferedForCard && _top is { } shown && _replyMail is { } mail) panel.Update(shown.Item, mail.Mail);
            else panel.Close();
        }
        if (!ShowCard || IsWaiting) DoneForNow.Close();
        Raise(string.Empty);
        SyncPreview();
        DoneForNow.RaiseCanExecuteChanged();
        foreach (var c in new[] { StartFocusCommand, KeepGoingCommand, DoneCommand, DismissCommand, NotMineCommand, SnoozeCommand, SnoozeTomorrowCommand,
                     SetEffortCommand, UndoCommand, RetryCommand, OpenInOutlookCommand, OpenLatestInThreadCommand, SetStatusCommand, OpenDetailCommand, OpenAskCopilotCommand,
                     NotYetCommand, ShowReplyCommand, ChaseCommand, OpenLatestWaitingCommand, StillWaitingCommand, OpenReplyPanelCommand })
            c.RaiseCanExecuteChanged();
    }

    /// <summary>Restarts the 10-minute focus timer if the current card is <paramref name="taskId"/> (used by the Focus pipe).</summary>
    public bool TryKeepGoing(Guid taskId)
    {
        if (!ShowCard || IsWaiting || TopId != taskId) return false;
        _ = StartFocus(openWorkspace: false);
        return true;
    }

    /// <summary>
    /// If <paramref name="taskId"/> is currently running in Focus, pushes an updated <c>task-state</c>
    /// with <paramref name="nextStep"/> so Focus's Task bar updates live.
    /// </summary>
    public void NotifyNoteAdded(Guid taskId, string nextStep)
    {
        if (_focus != FocusState.Running || _top is not { } top || top.Item.Id != taskId) return;
        if (_workspaceOpener is not { } opener) return;
        var update = new TaskStateUpdate(
            TaskStateKind.Running,
            top.Item.Id,
            WorkspaceOpen.SanitizeTitle(top.Item.Summary),
            _focusEnds,
            WorkspaceOpen.SanitizeNextStep(nextStep));
        var previous = _statePush;
        _statePush = SendStateOrderedAsync(previous, opener, update);
    }

    /// <summary>
    /// Starts a 10-minute focus session on any open owed task (not only the #1 ranked Now task).
    /// Wakes a snoozed or new task via <see cref="TaskService.Keep"/> first, pins it on the Now card,
    /// starts or restarts the timer and Focus bridge, and refreshes the card's surrounding state.
    /// </summary>
    public async Task<bool> StartTaskAsync(Guid id)
    {
        RankedTask? target;
        try
        {
            var task = await _core.RunAsync(s => s.Get(id));
            if (task is null || !task.IsOpen || task.Direction != TaskDirection.Owed) return false;
            if (task.State is TaskState.Snoozed or TaskState.New)
                await _core.ActAsync(s => s.Keep(id));
            var ranked = await _core.RunAsync(s => s.RankActive(_energyLow));
            target = ranked.FirstOrDefault(r => r.Item.Id == id);
            if (target is null) return false;
        }
        catch (Exception ex)
        {
            UiLog.Error("now start task", ex);
            return false;
        }

        var changed = _top?.Item.Id != target.Item.Id;
        if (changed)
        {
            _noteShown = false;
            OpenMessage = null;
            FocusMessage = null;
            ReplyPanel?.Close();
            DoneForNow.Close();
            _replyMail = null;
        }
        _top = target;
        _loaded = true;
        _loadError = null;
        await StartFocus(openWorkspace: true, force: true);
        if (changed) NowChanged?.Invoke(target.Item.Summary);
        _ownChanges++;
        try { await RefreshAsync(); }
        finally { _ownChanges--; }
        return true;
    }

    private async Task StopFocus()
    {
        SetFocus(FocusState.Idle);
        _ownChanges++;
        try { await RefreshAsync(); }
        finally { _ownChanges--; }
    }

    private async Task StartFocus(bool openWorkspace, bool force = false)
    {
        if (!ShowCard || IsWaiting || _top is not { } top) return;
        _focusEnds = _clock.GetUtcNow() + FocusLength;
        SetRemaining(FocusLength);
        SetFocus(FocusState.Running, pushState: false, force: force);
        var attempt = ++_focusAttempt;
        RefreshFocusAvailability();
        if (_focusAvailable && _workspaceOpener is { } opener)
            _ = PushStartedAsync(opener, top.Item, _focusEnds, openWorkspace, attempt);
        // Starting is an owner action: it clears "Asked again". The timer starts at once; the command returns once Core has it.
        try { await _core.ActAsync(s => s.Touch(top.Item.Id)); }
        catch (Exception ex)
        {
            UiLog.Error("now start focus", ex);
            SetActionError(SaveErrorText);
        }
    }

    private async Task PushStartedAsync(IWorkspaceOpener opener, TaskItem item, DateTimeOffset endsAt, bool openWorkspace, int attempt)
    {
        if (openWorkspace)
            await OpenWorkspaceAsync(opener, item, attempt);
        if (!IsRunning || TopId != item.Id || _focusAttempt != attempt) return;
        await PushTaskStateAsync(opener, TaskStateKind.Running, item, endsAt, attempt);
    }

    private async Task OpenWorkspaceAsync(IWorkspaceOpener opener, TaskItem item, int attempt)
    {
        var title = WorkspaceOpen.SanitizeTitle(item.Summary);
        var mailId = TaskMail.IdOf(item);
        WorkspaceOpenResult result;
        try
        {
            result = await Task.Run(() => opener.OpenTaskAsync(item.Id, title, mailId, CancellationToken.None));
        }
        catch (Exception ex)
        {
            UiLog.Error("now focus bridge", ex);
            result = WorkspaceOpenResult.NoAnswer;
        }
        if (!IsRunning || TopId != item.Id || _focusAttempt != attempt) return;
        FocusMessage = WorkspaceOpen.Message(result);
    }

    private async Task PushTaskStateAsync(IWorkspaceOpener opener, TaskStateKind state, TaskItem? item, DateTimeOffset? endsAt, int attempt)
    {
        try
        {
            string? nextStep = null;
            if (state != TaskStateKind.Idle && item is not null)
                nextStep = await _core.RunAsync(s => LatestNextStep(s, item.Id));
            if (state != TaskStateKind.Idle && (_focusAttempt != attempt || TopId != item?.Id)) return;
            var update = state switch
            {
                TaskStateKind.Running when item is not null =>
                    new TaskStateUpdate(TaskStateKind.Running, item.Id, WorkspaceOpen.SanitizeTitle(item.Summary), endsAt, nextStep),
                TaskStateKind.Ended when item is not null =>
                    new TaskStateUpdate(TaskStateKind.Ended, item.Id, WorkspaceOpen.SanitizeTitle(item.Summary), NextStep: nextStep),
                _ => new TaskStateUpdate(TaskStateKind.Idle, item?.Id),
            };
            var previous = _statePush;
            var next = SendStateOrderedAsync(previous, opener, update);
            _statePush = next;
            await next;
        }
        catch (Exception ex)
        {
            UiLog.Error("now focus state", ex);
        }
    }

    private static async Task SendStateOrderedAsync(Task previous, IWorkspaceOpener opener, TaskStateUpdate update)
    {
        try { await previous.ConfigureAwait(false); }
        catch (Exception) { }
        try { await opener.SendTaskStateAsync(update, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { UiLog.Error("now focus state", ex); }
    }

    private static string? LatestNextStep(TaskService s, Guid id)
    {
        var comment = s.History(id).FirstOrDefault(e => e.Kind == TaskEventKind.Comment && !string.IsNullOrWhiteSpace(e.Text))?.Text;
        return WorkspaceOpen.SanitizeNextStep(comment);
    }

    private Task Snooze(SnoozeChoice? choice)
    {
        if (choice is null || IsWaiting) return Task.CompletedTask;
        return choice.Until is { } until
            ? Act((s, id) => s.Snooze(id, until), "Snoozed", markRead: true)
            : Act((s, id) => s.SnoozeUntilNextMorning(id), "Snoozed", markRead: true);
    }

    public IReadOnlyList<EffortChoice> EffortChoices() =>
        new[] { Effort.Quick, Effort.Medium, Effort.Large }
            .Select(e => new EffortChoice(e.ToString(), e, _top?.Item.Effort == e)).ToList();

    // A correction isn't the end of anything, so "Keep going?" stays up.
    private Task SetEffort(EffortChoice? choice) =>
        choice is null || IsWaiting || choice.Effort == _top?.Item.Effort
            ? Task.CompletedTask
            : Act((s, id) => s.SetEffort(id, choice.Effort), $"Effort: {choice.Label}", keepFocus: true);

    private async Task OpenInOutlook()
    {
        if (_opener is not { } opener || !CanOpenInOutlook) return;
        var item = _top!.Item;
        OpenMessage = null;
        var message = TaskMail.Message(await TaskMail.OpenAsync(opener, TaskMail.IdOf(item)!, "now"));
        if (message is not null && TopId == item.Id) OpenMessage = message; // not on the next task, if it moved on
    }

    private async Task OpenLatestInThread()
    {
        if (_opener is not { } opener || !CanOpenInOutlook) return;
        var item = _top!.Item;
        OpenMessage = null;
        var message = TaskMail.Message(await TaskMail.OpenLatestInThreadAsync(opener, TaskMail.IdOf(item)!, "now"));
        if (message is not null && TopId == item.Id) OpenMessage = message;
    }

    private async Task Chase()
    {
        if (_replyOpener is not { } opener || !CanChase) return;
        var item = _top!.Item;
        OpenMessage = null;
        var message = TaskMail.Message(await TaskMail.OpenAsync(opener, TaskMail.SentIdOf(item)!, "now chase"));
        if (message is not null && TopId == item.Id) OpenMessage = message;
    }

    private async Task OpenLatestWaiting()
    {
        if (_replyOpener is not { } opener || !CanChase) return;
        var item = _top!.Item;
        OpenMessage = null;
        var message = TaskMail.Message(await TaskMail.OpenLatestInThreadAsync(opener, TaskMail.SentIdOf(item)!, "now chase latest"));
        if (message is not null && TopId == item.Id) OpenMessage = message;
    }

    private async Task ShowMyReply()
    {
        if (_replyOpener is not { } opener || Reply is not { ReplyId: { Length: > 0 } replyId } || !CanShowReply) return;
        var id = _top!.Item.Id;
        OpenMessage = null;
        var message = TaskMail.Message(await TaskMail.OpenAsync(opener, replyId, "now reply"));
        if (message is not null && TopId == id) OpenMessage = message; // not on the next task, if it moved on
    }

    private async Task SubmitDoneForNowAsync(DoneForNowRequest request)
    {
        if (_acting || !ShowCard || IsWaiting) return;
        var id = _top!.Item.Id;
        var until = DoneForNowViewModel.ResolveUntil(_clock.GetUtcNow(), _core.Service.Options.MorningHour, _clock.LocalTimeZone, request.When);
        SetActionError(null);
        SetUndo(null);
        _acting = true;
        _ownChanges++;
        RaiseActing();
        try
        {
            var (before, after, comment) = await _core.ActAsync(s =>
            {
                var before = s.Get(id) ?? throw new KeyNotFoundException($"No task {id}.");
                var comment = string.IsNullOrWhiteSpace(request.Note) ? null : s.AddComment(id, request.Note);
                s.SetProgress(id, request.Progress);
                var after = s.Snooze(id, until);
                return (before, after, comment);
            });
            if (TopId == id) SetFocus(FocusState.Idle);
            SetUndo((before, after, "Shifted", _clock.GetUtcNow() + UndoFor, comment));
            TaskMail.MarkReadBestEffort(_readMarker, _markReadEnabled, before, "now");
        }
        catch (Exception ex)
        {
            UiLog.Error("now done for now", ex);
            SetActionError(SaveErrorText);
        }
        finally
        {
            _acting = false;
            RaiseActing();
        }
        try { await RefreshAsync(); TaskChanged?.Invoke(); }
        finally { _ownChanges--; }
    }

    /// <summary>Runs an action on the Now task. The id is read here, on the UI thread, before going to Core.</summary>
    /// <summary>On success, offers Undo for <see cref="UndoFor"/> with <paramref name="label"/> ("Done").</summary>
    private async Task Act(Func<TaskService, Guid, TaskItem> action, string label, bool keepFocus = false, bool markRead = false)
    {
        if (_acting || !ShowCard) return;
        var id = _top!.Item.Id;
        SetActionError(null);
        SetUndo(null);
        _acting = true;
        _ownChanges++;
        RaiseActing();
        try
        {
            var (before, after) = await _core.ActAsync(s =>
            {
                var before = s.Get(id) ?? throw new KeyNotFoundException($"No task {id}.");
                var after = action(s, id);
                return (before, after);
            });
            if (TopId == id && !keepFocus) SetFocus(FocusState.Idle);
            SetUndo((before, after, label, _clock.GetUtcNow() + UndoFor, null));
            if (markRead) TaskMail.MarkReadBestEffort(_readMarker, _markReadEnabled, before, "now");
        }
        catch (Exception ex)
        {
            UiLog.Error("now action", ex);
            SetActionError(SaveErrorText);
        }
        finally
        {
            _acting = false;
            RaiseActing();
        }
        try { await RefreshAsync(); TaskChanged?.Invoke(); }
        finally { _ownChanges--; }
    }

    // An action is with Core (or has come back): every command that waits for it re-reads whether it can run.
    private void RaiseActing()
    {
        DoneForNow.RaiseCanExecuteChanged();
        foreach (var c in new[] { StartFocusCommand, KeepGoingCommand, DoneCommand, DismissCommand, NotMineCommand,
                     SnoozeCommand, SnoozeTomorrowCommand, SetEffortCommand, SetStatusCommand, UndoCommand,
                     OpenInOutlookCommand, OpenLatestInThreadCommand, ChaseCommand, OpenLatestWaitingCommand,
                     StillWaitingCommand, NotYetCommand, ShowReplyCommand })
            c.RaiseCanExecuteChanged();
    }

    private async Task Undo()
    {
        if (_acting || _undo is not { } u) return;
        SetUndo(null);
        SetActionError(null);
        _acting = true;
        _ownChanges++;
        RaiseActing();
        try
        {
            var restored = await _core.ActAsync(s =>
            {
                if (s.Get(u.Before.Id) is not { } now || !WaitingActions.StillAsLeft(now, u.After)) return false;
                s.Restore(u.Before);
                if (u.Comment is { } c) s.DeleteComment(u.Before.Id, c.Seq);
                return true;
            });
            if (!restored) SetActionError(WaitingActions.StaleUndoText);
        }
        catch (Exception ex)
        {
            UiLog.Error("now undo", ex);
            if (_undo is null) SetUndo(u);
            SetActionError(SaveErrorText);
        }
        finally
        {
            _acting = false;
            RaiseActing();
        }
        try { await RefreshAsync(); TaskChanged?.Invoke(); }
        finally { _ownChanges--; }
    }

    private void SetUndo((TaskItem Before, TaskItem After, string Label, DateTimeOffset Until, TaskEvent? Comment)? undo)
    {
        if (_undo is null && undo is null) return;
        _undo = undo;
        Raise(nameof(HasUndo));
        Raise(nameof(UndoLabel));
        UndoCommand.RaiseCanExecuteChanged();
    }

    private void SetLoadError(string? text)
    {
        if (_loadError == text) return;
        _loadError = text;
        RaiseState();
    }

    private void SetActionError(string? text)
    {
        if (_actionError == text) return;
        _actionError = text;
        RaiseStatus();
    }

    private void RaiseStatus()
    {
        Raise(nameof(Status));
        Raise(nameof(HasStatus));
        Raise(nameof(HasUndo));
    }

    private void SetFocus(FocusState state, bool pushState = true, bool force = false)
    {
        if (!force && _focus == state) return;
        var item = _top?.Item;
        _focus = state;
        var attempt = ++_focusAttempt;
        _noteShown = false;
        FocusMessage = null;
        Raise(nameof(Focus));
        RaiseState(); // the card, the load-error card, the pill and the chrome all depend on the focus
        TrayTooltipChanged?.Invoke(TrayTooltip);
        if (pushState && _workspaceOpener is { } opener)
        {
            var kind = state == FocusState.Ended ? TaskStateKind.Ended : TaskStateKind.Idle;
            _ = PushTaskStateAsync(opener, kind, item, endsAt: null, attempt);
        }
    }

    private void SetRemaining(TimeSpan left)
    {
        _focusRemaining = left;
        Raise(nameof(FocusRemainingText));
        Raise(nameof(FocusProgress));
        if (_focus == FocusState.Running) TrayTooltipChanged?.Invoke(TrayTooltip);
    }
}
