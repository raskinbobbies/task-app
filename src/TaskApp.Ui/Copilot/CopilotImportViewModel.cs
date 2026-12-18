using System.Collections.ObjectModel;
using System.Globalization;
using TaskApp.Core;
using TaskApp.Core.Copilot;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Copilot;

/// <summary>The app's side of the Ask Copilot page: the clipboard, the browser and the two settings it keeps. The page
/// itself never calls Copilot (<c>docs/COPILOT.md</c>, "The rule").</summary>
public interface ICopilotHost
{
    /// <summary>The clipboard's text, read only when the owner presses Paste; null when it holds none.</summary>
    string? ReadClipboardText();

    /// <summary>Puts <paramref name="text"/> on the clipboard, out of history and cloud sync; false if it failed.</summary>
    bool CopyToClipboard(string text);

    /// <summary>Hands the link to the owner's browser; false if it failed.</summary>
    bool OpenInBrowser(Uri uri);

    /// <summary>The SharePoint hosts the owner confirmed (<c>AppSettings.CopilotTenantHosts</c>).</summary>
    IReadOnlyList<string> TenantHosts { get; }

    /// <summary>The owner said <paramref name="host"/> is their company's SharePoint.</summary>
    void ConfirmTenantHost(string host);

    /// <summary>The local day of the last paste, or null.</summary>
    DateOnly? LastImportOn { get; }

    void RecordImport(DateOnly day);
}

/// <summary>A line Task couldn't read, with the text shown (cut to 300 characters by the parser).</summary>
public sealed record UnreadableRow(string Key, string Text)
{
    public string AutomationId => "Copilot.Unreadable." + Key[CopilotKeys.RawPrefix.Length..];
}

/// <summary>What a link on a card allows.</summary>
public enum CardLink { None, Open, AskTenant, Plain }

/// <summary>One proposal as the page shows it. <see cref="LinkText"/> is the full link as it will open
/// (<c>Uri.AbsoluteUri</c>), not the pasted text.</summary>
public sealed record CopilotCard(
    string Key, string Summary, string Meta, string? DueNote, string? MailNote, string? LikeNote, string? AlsoSaid,
    string? SameAsText, Guid? SameAsTaskId, CardLink Link, string? LinkText, string? LinkHost, string? Address,
    string? ClosedMatchNote = null)
{
    public bool HasSameAs => SameAsTaskId is not null;
    public bool IsClosedMatch => ClosedMatchNote is not null;
    public string SpokenSameAs => SameAsText is null ? "" : "Same as " + SameAsText;
    public bool HasLink => Link != CardLink.None;
    /// <summary>The button: "Open in Teams", "Open in Outlook" or "Open" (<c>docs/COPILOT.md</c>); null unless the link may
    /// be opened (<see cref="CardLink.Open"/>), so a plain or unconfirmed link has no button.</summary>
    public string? OpenLabel => Link != CardLink.Open ? null : LinkHost switch
    {
        { } h when h.StartsWith("teams.", StringComparison.Ordinal) => "Open in Teams",
        { } h when h.StartsWith("outlook.", StringComparison.Ordinal) => "Open in Outlook",
        _ => "Open",
    };
    public string? OpensText => Link == CardLink.Open ? "opens " + LinkHost : null;
    public string? AskText => Link == CardLink.AskTenant ? $"Is {LinkHost} your company's SharePoint?" : null;
    public bool HasOpen => Link == CardLink.Open;
    public bool HasAsk => Link == CardLink.AskTenant;
    /// <summary>The link's text shows when it can't be opened (a plain link, or a question not yet answered), so the owner can read it.</summary>
    public bool ShowLinkText => Link is CardLink.Plain or CardLink.AskTenant;
}

/// <summary>
/// "Ask Copilot": copy the import prompt, paste Copilot's answer, then decide each proposal one at a time
/// (<c>docs/COPILOT.md</c>, F11). The clipboard is read only on <see cref="PasteCommand"/>; nothing the answer holds is
/// acted on before the owner presses Keep, Same as or Add as task. Links open only through <see cref="LinkCheck"/>'s uri.
/// </summary>
public sealed class CopilotImportViewModel : Observable
{
    public const int FirstDays = 7, MaxDays = 14;
    public const string NoTaskLinesText = "No TASK lines found. Copy Copilot's whole answer or try again.";
    public const string TooLongText = "Answer is too long to import at once.";
    public const string NoTextText = "Clipboard has no text. Copy Copilot's answer first.";
    public const string CopyFailedText = "Couldn't copy. Select the prompt and press Ctrl+C.";
    public const string CopiedText = "Copied. Run it in Copilot, then paste the answer here.";
    public const string ReadFailedText = "Couldn't read that. Try again.";
    public const string DecideFailedText = "Couldn't save that. Try again.";
    public const string LinkFailedText = "Couldn't open that link.";
    public const string LoadErrorText = "Can't read the Copilot items.";

    private readonly CoreGateway _core;
    private readonly ICopilotHost _host;
    private readonly TimeProvider _clock;
    private readonly HashSet<string> _notMine = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<CopilotProposal> _pending = [];
    private int _batchTotal;
    private IReadOnlyDictionary<Guid, TaskItem?> _matches = new Dictionary<Guid, TaskItem?>();
    private CopilotCard? _current;
    private DateOnly _since;
    private string? _summary, _status, _notice;
    private IReadOnlyList<string> _notes = [];
    private bool _importing, _loaded, _loadFailed, _busy, _hasCopied, _showPromptText;

    public CopilotImportViewModel(CoreGateway core, ICopilotHost host, TimeProvider? clock = null)
    {
        (_core, _host, _clock) = (core, host, clock ?? TimeProvider.System);
        // One shared gate: Keep then Dismiss before Core answers must not decide one card twice.
        CopyCommand = new AsyncCommand(CopyAsync, () => !_busy);
        PasteCommand = new AsyncCommand(PasteFromClipboardAsync, () => !_busy);
        KeepCommand = new AsyncCommand(() => Gated(() => Decide(c => s => s.KeepProposal(c.Key))), () => !_busy && HasCurrent);
        DoneCommand = new AsyncCommand(() => Gated(() => Decide(c => s => s.DoneProposal(c.Key))), () => !_busy && HasCurrent);
        SameAsCommand = new AsyncCommand(() => Gated(() => Decide(c => s => s.MergeProposal(c.Key, c.SameAsTaskId!.Value))), () => !_busy && Current?.HasSameAs == true);
        DismissCommand = new AsyncCommand(() => Gated(() => Decide(c => s => s.DismissProposal(c.Key))), () => !_busy && HasCurrent);
        DismissRestCommand = new AsyncCommand(() => Gated(DismissRestAsync), () => !_busy && _pending.Count > 0);
        DoneForNowCommand = new AsyncCommand(() => { Closed?.Invoke(); return Task.CompletedTask; });
        CloseCommand = new AsyncCommand(() => { Closed?.Invoke(); return Task.CompletedTask; });
        PasteAnotherCommand = new AsyncCommand(() => { HasCopied = false; ShowPromptText = false; Importing = true; return Task.CompletedTask; }, () => !_busy);
        BackToProposalsCommand = new AsyncCommand(() => { Importing = false; return Task.CompletedTask; }, () => !_busy && HasProposals);
        OpenLinkCommand = new AsyncCommand(OpenLink, () => Current?.Link == CardLink.Open);
        ConfirmHostCommand = new AsyncCommand(() => Gated(ConfirmHost), () => !_busy && Current?.Link == CardLink.AskTenant);
        NotMyHostCommand = new AsyncCommand(() => Gated(NotMyHost), () => !_busy && Current?.Link == CardLink.AskTenant);
        AddAsTaskCommand = new AsyncCommand(p => { if (p is UnreadableRow r) AddAsTaskRequested?.Invoke(r.Text); return Task.CompletedTask; });
        IgnoreCommand = new AsyncCommand(p => Gated(() => IgnoreAsync(p)), () => !_busy);
        RetryCommand = new AsyncCommand(() => Gated(LoadAsync), () => !_busy && _loadFailed);
        _since = DefaultSince();
    }

    /// <summary>"Back": the view returns to Now.</summary>
    public event Action? Closed;

    /// <summary>"Add as task" on an unreadable line: the app opens Add a task with this text for the owner to edit.</summary>
    public event Action<string>? AddAsTaskRequested;

    public AsyncCommand CopyCommand { get; }
    public AsyncCommand PasteCommand { get; }
    public AsyncCommand KeepCommand { get; }
    public AsyncCommand DoneCommand { get; }
    public AsyncCommand SameAsCommand { get; }
    public AsyncCommand DismissCommand { get; }
    public AsyncCommand DismissRestCommand { get; }
    public AsyncCommand DoneForNowCommand { get; }
    public AsyncCommand CloseCommand { get; }
    public AsyncCommand PasteAnotherCommand { get; }
    public AsyncCommand BackToProposalsCommand { get; }
    public AsyncCommand OpenLinkCommand { get; }
    public AsyncCommand ConfirmHostCommand { get; }
    public AsyncCommand NotMyHostCommand { get; }

    /// <summary>Parameter: an <see cref="UnreadableRow"/>.</summary>
    public AsyncCommand AddAsTaskCommand { get; }

    /// <summary>Parameter: an <see cref="UnreadableRow"/>.</summary>
    public AsyncCommand IgnoreCommand { get; }

    public AsyncCommand RetryCommand { get; }

    public ObservableCollection<UnreadableRow> Unreadable { get; } = [];

    /// <summary>The first day the prompt asks about (that day included).</summary>
    public DateOnly Since
    {
        get => _since;
        set
        {
            var day = Clamp(value);
            if (!Set(ref _since, day)) return;
            HasCopied = false;
            Raise(nameof(SinceLabel));
            Raise(nameof(Prompt));
        }
    }

    /// <summary>The label on the "Since" calendar button: "Today", "Yesterday", "Tue 8 Dec".</summary>
    public string SinceLabel => _since == Today ? "Today"
        : _since == Today.AddDays(-1) ? "Yesterday"
        : _since.ToString(_since.Year == Today.Year ? "ddd d MMM" : "ddd d MMM yyyy", CultureInfo.InvariantCulture);

    /// <summary>Quiet last-imported status shown on the import card's top row.</summary>
    public string LastImportText => _host.LastImportOn is not { } day ? "Not imported yet"
        : day == Today ? "Last imported today"
        : day == Today.AddDays(-1) ? "Last imported yesterday"
        : $"Last imported {day.ToString(day.Year == Today.Year ? "ddd d MMM" : "ddd d MMM yyyy", CultureInfo.InvariantCulture)}";

    /// <summary>Earliest day the "Since" calendar allows (14 days back).</summary>
    public DateOnly EarliestSince => Today.AddDays(-MaxDays);

    /// <summary>Latest day the "Since" calendar allows (today; never future dates).</summary>
    public DateOnly LatestSince => Today;

    /// <summary>The exact text Copy puts on the clipboard, shown behind the collapsible prompt preview.</summary>
    public string Prompt => CopilotPrompts.Import(_since);

    /// <summary>True after the prompt has been copied for the current range; flips step 1 to secondary and promotes step 2 to primary.</summary>
    public bool HasCopied
    {
        get => _hasCopied;
        private set
        {
            if (Set(ref _hasCopied, value)) Raise(nameof(CopyButtonLabel));
        }
    }

    public string CopyButtonLabel => _hasCopied ? "Copied ✓" : "Copy prompt";

    /// <summary>Whether the read-only prompt box is expanded. Collapsed by default and automatically collapsed on paste or reset.</summary>
    public bool ShowPromptText
    {
        get => _showPromptText;
        set
        {
            if (Set(ref _showPromptText, value)) Raise(nameof(PromptToggleLabel));
        }
    }

    public string PromptToggleLabel => _showPromptText ? "Hide prompt ▴" : "Show prompt ▾";

    private DateOnly Today => DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);

    /// <summary>The day of the last paste, else 7 days back; never more than 14 days back.</summary>
    public static DateOnly DefaultSince(DateOnly? lastImportOn, DateOnly today) =>
        Clamp(lastImportOn ?? today.AddDays(-FirstDays), today);

    /// <summary>Builds the daily Copilot import prompt for <paramref name="today"/> using the same default "Since" rule as the Ask Copilot screen.</summary>
    public static string DailyPrompt(DateOnly? lastImportOn, DateOnly today) =>
        CopilotPrompts.Import(DefaultSince(lastImportOn, today));

    private DateOnly DefaultSince() => DefaultSince(_host.LastImportOn, Today);

    private DateOnly Clamp(DateOnly day) => Clamp(day, Today);

    private static DateOnly Clamp(DateOnly day, DateOnly today) =>
        day > today ? today : day < today.AddDays(-MaxDays) ? today.AddDays(-MaxDays) : day;

    /// <summary>"Copilot found 10: 5 new, …" after a paste; empty before.</summary>
    public string? SummaryLine
    {
        get => _summary;
        private set
        {
            if (Set(ref _summary, value)) Raise(nameof(HasSummary));
        }
    }

    public bool HasSummary => _summary is not null;

    /// <summary>The parser's notes (a count mismatch, a cut-off answer, a table) under the summary line.</summary>
    public IReadOnlyList<string> Notes
    {
        get => _notes;
        private set
        {
            _notes = value;
            Raise();
            Raise(nameof(HasNotes));
        }
    }

    public bool HasNotes => _notes.Count > 0;

    /// <summary>A problem with the last action, drawn as an error; empty otherwise.</summary>
    public string? Status
    {
        get => _status;
        private set
        {
            if (Set(ref _status, value)) Raise(nameof(HasStatus));
        }
    }

    public bool HasStatus => _status is not null;

    /// <summary>A quiet confirmation ("Copied.", "Kept."); cleared by the next action.</summary>
    public string? Notice
    {
        get => _notice;
        private set
        {
            if (Set(ref _notice, value)) Raise(nameof(HasNotice));
        }
    }

    public bool HasNotice => _notice is not null;

    public CopilotCard? Current
    {
        get => _current;
        private set
        {
            _current = value;
            Raise();
            Raise(nameof(HasCurrent));
            Raise(nameof(HasProposals));
            Raise(nameof(ShowImport));
            Raise(nameof(ShowCard));
            Raise(nameof(ShowUnreadable));
            Raise(nameof(ProgressText));
            RaiseCommands();
        }
    }

    public bool HasCurrent => _current is not null;
    public bool HasProposals => _pending.Count > 0;

    /// <summary>"1 of 3", "3 of 3": where the card is in the current batch.</summary>
    public string ProgressText => _pending.Count == 0 ? "" : $"{Math.Max(1, _batchTotal - _pending.Count + 1)} of {Math.Max(_batchTotal, _pending.Count)}";

    /// <summary>The prompt, Copy and Paste: shown when nothing waits, or after "Paste another answer".</summary>
    public bool ShowImport => _importing || !HasProposals;

    public bool ShowCard => HasCurrent && !_importing;

    /// <summary>The lines Task couldn't read, after the last proposal.</summary>
    public bool ShowUnreadable => Unreadable.Count > 0 && !HasCurrent && !_importing;

    public string UnreadableTitle => Unreadable.Count == 1 ? "1 line Task couldn't read" : $"{Unreadable.Count} lines Task couldn't read";

    /// <summary>Everything is decided and nothing needs reading: the page says so.</summary>
    public bool ShowAllDone => _loaded && !HasProposals && Unreadable.Count == 0 && SummaryLine is not null;

    public bool Importing
    {
        get => _importing;
        private set
        {
            if (!Set(ref _importing, value)) return;
            Raise(nameof(ShowImport));
            Raise(nameof(ShowCard));
            Raise(nameof(ShowUnreadable));
            BackToProposalsCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>The page opens: a fresh visit (the summary line, notes and messages of the last one are cleared), then reload what waits.</summary>
    public async Task OpenAsync()
    {
        _matches = new Dictionary<Guid, TaskItem?>();
        _notMine.Clear();
        _batchTotal = 0;
        SummaryLine = null;
        Notes = [];
        Status = Notice = null;
        HasCopied = false;
        ShowPromptText = false;
        Importing = false;
        // Raised even when the day is the same: the day after an import the same day has a new label ("Today" is now "Yesterday").
        _since = DefaultSince();
        Raise(nameof(EarliestSince));
        Raise(nameof(LatestSince));
        Raise(nameof(Since));
        Raise(nameof(SinceLabel));
        Raise(nameof(LastImportText));
        Raise(nameof(Prompt));
        await LoadAsync();
    }

    /// <summary>Reloads the cards and unreadable lines (a task changed elsewhere, or after a decision). A failure shows
    /// <see cref="LoadErrorText"/> with Try again; a later success clears that line.</summary>
    public async Task LoadAsync()
    {
        try
        {
            var (pending, unreadable, matches) = await _core.RunAsync(s =>
            {
                var p = s.PendingProposals();
                var m = p.Where(x => x.MatchTaskId is not null).Select(x => x.MatchTaskId!.Value).Distinct()
                    .ToDictionary(id => id, id => s.Get(id));
                return (p, s.UnreadableLines(), (IReadOnlyDictionary<Guid, TaskItem?>)m);
            });
            _pending.Clear();
            _matches = matches;
            _pending.AddRange(pending);
            if (_pending.Count == 0) _batchTotal = 0;
            else if (_batchTotal < _pending.Count) _batchTotal = _pending.Count;
            Unreadable.Clear();
            foreach (var u in unreadable) Unreadable.Add(new UnreadableRow(u.Key, u.Raw ?? ""));
            var card = _pending.Count > 0 ? Card(_pending[0]) : null;
            if (_loadFailed && Status == LoadErrorText) Status = null;
            _loadFailed = false;
            _loaded = true;
            Raise(nameof(UnreadableTitle));
            Raise(nameof(ShowAllDone));
            Current = card;
        }
        catch (Exception ex)
        {
            UiLog.Error("copilot load", ex);
            _loadFailed = true;
            Status = LoadErrorText;
            RaiseCommands();
        }
    }

    private CopilotCard Card(CopilotProposal p)
    {
        var i = p.Item!;
        var inv = CultureInfo.InvariantCulture;
        string Day(DateOnly d) => d.ToString(d.Year == Today.Year ? "ddd d MMM" : "ddd d MMM yyyy", inv);
        var who = i.FromOwner ? "you" : i.From;
        var meta = string.Join(" · ", new[]
        {
            (i.FromOwner ? "you offered" : $"from {who}") + (i.FromAddress is { } a && !i.FromOwner ? $" ({a})" : ""),
            i.Source switch { CopilotSource.Teams => "Teams", CopilotSource.Meeting => "Meeting", CopilotSource.Email => "Mail", _ => null },
            i.Asked is { } asked ? $"asked {Day(asked)}" : null,
            i.Due is { } due ? $"due {Day(due)}" : null,
        }.Where(x => x is not null));
        string? same = null;
        Guid? sameId = null;
        string? closedMatch = null;
        if (p.MatchTaskId is { } id && _matches.TryGetValue(id, out var task) && task is not null)
        {
            if (task.IsOpen)
            {
                sameId = id;
                same = $"\"{task.Summary}\"";
            }
            else
            {
                var when = TaskText.ClosedWhen(task.ClosedAt ?? task.LastTouchedAt, _clock);
                var label = task.State == TaskState.Done ? "Already done"
                    : task.NotMine ? "Marked not for me"
                    : "Already dropped";
                closedMatch = $"{label} {when} — \"{task.Summary}\"";
            }
        }
        var (link, text, host) = LinkOf(i.Link);
        return new CopilotCard(p.Key, i.What, meta,
            i.DueText is { } said ? $"Copilot said due: {said}" : null,
            p.InMail ? "Copilot found this in mail" : null,
            p.LikeSummary is { } like
                ? $"Like one you dismissed{(p.LikeDismissedAt is { } at ? " " + Day(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, _clock.LocalTimeZone).DateTime)) : "")}: \"{like}\""
                : null,
            p.AlsoSaid.Count > 0 ? "Copilot also said: " + string.Join("; ", p.AlsoSaid) : null,
            same, sameId, link, text, host, i.FromAddress, closedMatch);
    }

    /// <summary>What a link allows. The text and host come from the parsed uri, never the pasted text; a refused link
    /// shows as it came (plain, never opened).</summary>
    private (CardLink Link, string? Text, string? Host) LinkOf(string? link)
    {
        if (string.IsNullOrWhiteSpace(link)) return (CardLink.None, null, null);
        var uri = LinkCheck.Parse(link);
        if (uri is null) return (CardLink.Plain, link, null);
        return LinkCheck.Check(link, _host.TenantHosts) switch
        {
            LinkVerdict.Allowed => (CardLink.Open, uri.AbsoluteUri, uri.Host),
            LinkVerdict.AskTenant when !_notMine.Contains(uri.Host) => (CardLink.AskTenant, uri.AbsoluteUri, uri.Host),
            _ => (CardLink.Plain, uri.AbsoluteUri, uri.Host),
        };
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
        foreach (var c in new[] { CopyCommand, PasteCommand, KeepCommand, DoneCommand, SameAsCommand, DismissCommand, DismissRestCommand, PasteAnotherCommand,
                     BackToProposalsCommand, OpenLinkCommand, ConfirmHostCommand, NotMyHostCommand, IgnoreCommand, RetryCommand })
            c.RaiseCanExecuteChanged();
    }

    private Task CopyAsync()
    {
        Status = null;
        bool ok;
        try { ok = _host.CopyToClipboard(Prompt); }
        catch (Exception ex) { UiLog.Error("copilot copy", ex); ok = false; }
        if (ok)
        {
            HasCopied = true;
            Notice = CopiedText;
        }
        else (Notice, Status) = (null, CopyFailedText);
        return Task.CompletedTask;
    }

    /// <summary>Reads the clipboard and proposes its Copilot reply (the same action as clicking Paste reply).</summary>
    public Task PasteFromClipboardAsync() => Gated(PasteAsync);

    private async Task PasteAsync()
    {
        (Status, Notice) = (null, null);
        ShowPromptText = false;
        string? text;
        try { text = _host.ReadClipboardText(); }
        catch (Exception ex)
        {
            UiLog.Error("copilot paste", ex);
            Status = ReadFailedText;
            return;
        }
        if (string.IsNullOrWhiteSpace(text)) { Status = NoTextText; return; }
        CopilotAnswer answer;
        CopilotImportSummary? summary = null;
        try
        {
            answer = CopilotAnswer.Parse(text, _core.Service.Options);
            if (answer.Status == CopilotStatus.Read)
                summary = await _core.ActAsync(s => s.ProposeFromCopilot(answer, _clock.GetUtcNow()));
        }
        catch (Exception ex)
        {
            UiLog.Error("copilot propose", ex);
            Status = ReadFailedText;
            return;
        }
        switch (answer.Status)
        {
            case CopilotStatus.TooLong: Status = TooLongText; return;
            case CopilotStatus.NoTaskLines: Status = NoTaskLinesText; return;
            case CopilotStatus.NothingFound:
                HasCopied = false;
                Notice = $"Copilot found nothing since {SinceWords(_since)}.";
                RecordImport();
                return;
        }
        _batchTotal = 0;
        SummaryLine = summary!.Line();
        Notes = answer.Notes();
        HasCopied = false;
        Importing = false;
        await LoadAsync();
        RecordImport(); // after the cards are on screen: a settings file that won't save must not hide saved proposals
    }

    /// <summary>Remembers today as the last paste (the next page's default Since). A failure only costs that default.</summary>
    private void RecordImport()
    {
        try { _host.RecordImport(Today); }
        catch (Exception ex) { UiLog.Error("copilot record import", ex); }
        Raise(nameof(LastImportText));
    }

    /// <summary>"today", "yesterday" or "Wed 3 Dec", for the middle of a sentence.</summary>
    private string SinceWords(DateOnly day) =>
        day == Today ? "today" : day == Today.AddDays(-1) ? "yesterday" : day.ToString("ddd d MMM", CultureInfo.InvariantCulture);

    /// <summary>Runs one Core decision on the card shown, then shows the next. A failed save leaves the card where it was.</summary>
    private async Task Decide(Func<CopilotCard, Action<TaskService>> act)
    {
        if (Current is not { } card) return;
        (Status, Notice) = (null, null);
        try
        {
            var run = act(card);
            await _core.ActAsync(s => { run(s); return 0; });
        }
        catch (Exception ex)
        {
            UiLog.Error("copilot decide", ex);
            Status = DecideFailedText;
        }
        await LoadAsync();
    }

    private async Task DismissRestAsync()
    {
        (Status, Notice) = (null, null);
        try
        {
            await _core.ActAsync(s => { s.DismissPendingProposals(); return 0; });
            Notice = "Skipped the rest.";
        }
        catch (Exception ex)
        {
            UiLog.Error("copilot dismiss rest", ex);
            Status = DecideFailedText;
        }
        await LoadAsync();
    }

    private async Task IgnoreAsync(object? p)
    {
        if (p is not UnreadableRow row) return;
        Status = null;
        try { await _core.ActAsync(s => { s.IgnoreUnreadable(row.Key); return 0; }); }
        catch (Exception ex)
        {
            UiLog.Error("copilot ignore", ex);
            Status = DecideFailedText;
        }
        await LoadAsync();
    }

    /// <summary>Opens the card's link in the browser: the uri is parsed and the host list checked again here, so the
    /// pasted text never reaches the browser.</summary>
    private Task OpenLink()
    {
        Status = null;
        if (_pending.Count == 0 || _pending[0].Item?.Link is not { } link) return Task.CompletedTask;
        bool ok;
        try
        {
            // The host list is read here too (settings may have changed since the card was built), inside the try.
            if (LinkCheck.Check(link, _host.TenantHosts) != LinkVerdict.Allowed || LinkCheck.Parse(link) is not { } uri)
                return Task.CompletedTask;
            ok = _host.OpenInBrowser(uri);
        }
        catch (Exception ex) { UiLog.Error("copilot open link", new LinkOpenException(ex)); ok = false; }
        if (!ok) Status = LinkFailedText;
        return Task.CompletedTask;
    }

    private async Task ConfirmHost()
    {
        if (Current?.LinkHost is not { } host) return;
        try { _host.ConfirmTenantHost(host); }
        catch (Exception ex)
        {
            UiLog.Error("copilot tenant host", ex);
            Status = DecideFailedText;
            return;
        }
        await LoadAsync();
    }

    private async Task NotMyHost()
    {
        if (Current?.LinkHost is not { } host) return;
        _notMine.Add(host); // for this visit only: a No stores nothing, and the next paste asks again
        await LoadAsync();
    }
}
