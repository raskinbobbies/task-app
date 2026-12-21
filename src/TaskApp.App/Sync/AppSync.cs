using System.Diagnostics;
using System.IO;
using TaskApp.App.Meetings;
using TaskApp.Core;
using System.Windows.Threading;
using Microsoft.Win32;
using TaskApp.Extraction;
using TaskApp.Outlook.Com;
using TaskApp.Outlook.Mapping;
using TaskApp.Pipeline;
using TaskApp.Ui;
using TaskApp.Ui.Settings;
using TaskApp.Ui.Meetings;
using TaskApp.Ui.Sync;
using TaskApp.Ui.Testing;

namespace TaskApp.App.Sync;

/// <summary>
/// Composition root for background sync, the Windows half of <see cref="SyncSession"/>: the Outlook connection and
/// mail source (Teams digests included), the rule filter, the run policy and the model loader; and the actions behind
/// the status lines (open Outlook, Try again, pick a model file). With <c>--fake-mail</c> or <c>--fake-model</c>
/// (<see cref="TestSeams"/>) the fixture source or the rule-based extractor takes the place of Outlook or the model.
/// </summary>
internal sealed class AppSync : IStatusActions, IMailOpener, IMailReplyOpener, IMeetingScheduler, IMailPreview, IMailReadMarker, IContactOrgEnricher, IAsyncDisposable
{
    private readonly CoreGateway _core;
    private readonly OwnerPreFilter _filter;
    private readonly ExtractorSettings _extractor;
    private readonly IModelSetup _modelSetup;
    private readonly TimeProvider _clock;
    private readonly FakeMail? _fakeMail;
    private readonly bool _fakeModel;
    private readonly MemoryStore? _learnInto; // the reflect pass is on (settings.LearnFromTasks)
    private readonly MemoryStore? _workMemory; // active work memory for local Qwen prompts (always available when store opened)
    private readonly object _gate = new();
    private OutlookConnection? _outlook;
    private bool _disposed;
    private volatile OutlookCalendarSource? _calendar;
    private volatile OutlookMailSource? _mail;
    private volatile ConditionsRunPolicy? _policy;
    private volatile OwnerKeys _owner; // who the owner is, for "on behalf of" mail (see OutlookMailSource)
    private readonly SentReplies _replies; // close on reply: the Sent Items source under its settings switch
    private volatile IReadOnlyList<SkippedFolder> _skipList = []; // the saved skip list, with paths: what a listing re-points
    private volatile MailFolderOptions _folders; // which Inbox subfolders to read; the source asks for it on each read
    private volatile int _initialLookbackDays;
    private volatile bool _markOutlookReadOnTriage;
    private volatile bool _learnFromTasks;

    public AppSync(CoreGateway core, bool storeFailed, Dispatcher ui, AppSettings settings, TestSeams seams,
        MemoryStore? learnInto = null, bool waitingStartsAtNow = false, Action? waitingStarted = null,
        MemoryStore? workMemory = null)
    {
        _learnInto = learnInto;
        _workMemory = workMemory ?? learnInto;
        _core = core;
        _clock = seams.Clock;
        _fakeMail = seams.FakeMailDir is { } folder ? new FakeMail(folder, _clock, BodyCleaner.CleanSent) : null;
        _fakeModel = seams.FakeModel;
        _modelSetup = seams.FakeModel ? new FakeModelSetup() : new ModelSetup(ModelCatalog.Default);
        _filter = new OwnerPreFilter(settings);
        _owner = OwnerKeysFor(settings, OwnerKeys.None);
        _replies = new SentReplies(core, settings.OfferDoneOnReply, startWaitingAtNow: waitingStartsAtNow, waitingStarted: waitingStarted);
        _folders = FolderOptionsFor(settings);
        _skipList = settings.SkippedFolders;
        _initialLookbackDays = Math.Clamp(settings.InitialLookbackDays, 1, 30);
        _markOutlookReadOnTriage = settings.MarkOutlookReadOnTriage;
        _learnFromTasks = settings.LearnFromTasks;
        _extractor = new ExtractorSettings(settings);
        // findModel: null, because the status lines find and load the model (and show its state).
        // The extractor reads its options for each message, so UpdateOwner reaches a model that is already loaded.
        Session = new SyncSession(storeFailed, Build, null,
            seams.FakeModel ? _ => new FakeAskExtractor() : path => LlamaAskExtractor.Load(() => _extractor.OptionsFor(path), LoadWorkContext));
        Status = new StatusViewModel(this, _modelSetup) { StoreFailed = storeFailed };
        // "Read older mail" belongs to the app, not to the Settings window: it goes on when Settings closes.
        OlderMail = new OlderMailReader(storeFailed ? null : ReadOlderMailAsync, a => ui.BeginInvoke(a), _clock);
        Status.UseOlderMail(OlderMail);
        // Snapshots are numbered when taken; the view model drops one that arrives after a newer one.
        Session.StatusChanged += (status, sequence) => ui.BeginInvoke(() => Status.Update(status, sequence));
        MailSummarizer = new MailSummaryGenerator(
            () => Session.Host?.Generator,
            new BusyProcessGuard(),
            () => Session.Host?.CanRunModel == true,
            () => _extractor.OwnerName,
            LoadWorkContext);
    }

    private WorkContext? LoadWorkContext()
    {
        if (_workMemory is null) return null;
        try { return WorkContext.From(_workMemory); }
        catch (Exception ex) { AppLog.Error("work context", ex); return null; }
    }

    /// <summary>The skip list changed from a folder listing (a dead entry re-pointed, or a moved folder's path refreshed): the
    /// folders listed (current ids and paths, skipped ones resolved by id) and whether that is every folder. Raised off the UI
    /// thread; the app saves the change (<see cref="SkipRepoint"/>).</summary>
    public event Action<IReadOnlyList<SkippedFolder>, bool>? FoldersListed;

    /// <summary>Called by the mail source after each listing, before it chooses folders: re-points the skip list now, so this
    /// very read leaves a folder made again under a skipped name alone. Returns the skip ids to use, or null for no change.</summary>
    private IReadOnlySet<string>? RepointSkipList(IReadOnlyList<MailFolder> folders, bool complete)
    {
        var listed = folders.Select(f => new SkippedFolder(f.EntryId, f.Path)).ToList();
        if (SkipRepoint.Apply(_skipList, listed, complete) is not { } moved) return null;
        _skipList = moved;
        var ids = moved.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        _folders = _folders with { Skip = ids };
        FoldersListed?.Invoke(listed, complete);
        return ids;
    }

    public SyncSession Session { get; }
    public StatusViewModel Status { get; }

    /// <summary>Non-blocking, resident-only local Qwen summarizer for live email previews (never loads on battery or queues behind extraction).</summary>
    public IMailSummarizer MailSummarizer { get; }

    /// <summary>The one "Read older mail" read at a time: shown on the Now status line and in Settings, stopped by Stop or by exit.</summary>
    public OlderMailReader OlderMail { get; }

    /// <summary>Applies a changed owner name, aliases, addresses or end-of-day time: the filter from the next mail
    /// check, the model's prompt and due dates from the next message it reads.</summary>
    public void UpdateOwner(AppSettings settings)
    {
        _filter.Update(settings);
        _extractor.Update(settings);
        _owner = OwnerKeysFor(settings, _owner);
        _ = _replies.SetEnabled(settings.OfferDoneOnReply); // switching on starts Sent Items over from now
        var wasLearning = _learnFromTasks;
        _learnFromTasks = settings.LearnFromTasks;
        if (wasLearning && !_learnFromTasks) Session.Host?.InterruptLearning();
    }

    /// <summary>Applies the subfolder switch and skip list: the mail source reads them at its next read (a poll, a
    /// sweep or "Read older mail"), and lists the folders again when the skip list changed.</summary>
    public void UpdateMailFolders(AppSettings settings)
    {
        _skipList = settings.SkippedFolders;
        _folders = FolderOptionsFor(settings);
        _initialLookbackDays = Math.Clamp(settings.InitialLookbackDays, 1, 30);
        _markOutlookReadOnTriage = settings.MarkOutlookReadOnTriage;
        _learnFromTasks = settings.LearnFromTasks;
    }

    internal static MailFolderOptions FolderOptionsFor(AppSettings settings) =>
        new(settings.ReadSubfolders, settings.SkippedFolders.Select(f => f.Id).ToHashSet(StringComparer.Ordinal));

    /// <summary>For Settings: the folders last listed and the source's note about them; null when there is no source (Outlook not
    /// connected yet, or test mail).</summary>
    public SubfolderView? SubfolderInfo() =>
        _mail is { } mail
            ? new SubfolderView(mail.KnownFolders?.Select(f => new SkippedFolder(f.EntryId, f.Path)).ToList(), mail.SubfolderNote, mail.ListingComplete)
            : null;

    /// <summary>Settings can offer "Use my Outlook address": there is an Outlook to ask (not test mail).</summary>
    public bool CanFindOutlookAddress => _fakeMail is null;

    /// <summary>The profile's own SMTP address (Exchange users resolved from their EX entry); null when none could be read.</summary>
    /// <exception cref="OutlookUnavailableException">When Outlook can't be read.</exception>
    public Task<string?> FindOutlookAddressAsync(CancellationToken cancellationToken) =>
        Volatile.Read(ref _outlook) is { } outlook ? OutlookAddressFinder.FindAsync(outlook, cancellationToken) : Task.FromResult<string?>(null);

    /// <summary>The Contacts page's address book lookup. Never starts Outlook; throws while there is no connection.</summary>
    public Task<ContactOrgInfo?> LookupAsync(string email, CancellationToken ct) =>
        Volatile.Read(ref _outlook) is { } outlook
            ? new OutlookContactEnricher(outlook).LookupAsync(email, ct)
            : Task.FromException<ContactOrgInfo?>(new OutlookUnavailableException(OutlookStatus.NotRunning, "Outlook is not connected."));

    private static OwnerKeys OwnerKeysFor(AppSettings settings, OwnerKeys before) =>
        before.With(settings.OwnerAddresses, settings.OwnerAliases.Append(settings.OwnerName));

    /// <summary>Starts sync, then looks for the model; call once the main window exists. Slow work runs off the UI thread.</summary>
    public async Task StartAsync()
    {
        await Session.StartAsync();
        Status.SyncOff = Session.SyncOff;
        await Status.CheckModelAsync();
    }

    public void OpenOutlook()
    {
        if (_fakeMail is not null) return; // a fake-mail run never starts real Outlook
        try { Process.Start(new ProcessStartInfo("outlook.exe") { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { AppLog.Error("open outlook", ex); return; }
        // Give Outlook time to load its profile, then read instead of waiting for the next poll.
        Session.After(TimeSpan.FromSeconds(30), () => Session.PollNowAsync(PipelineHost.MailSource));
    }

    /// <summary>
    /// "Open in Outlook" (triage, Now, All tasks). With no connection yet (sync is still starting, or off for good: then
    /// <c>_outlook</c> stays null) it answers as the connection would, from the same checks: not running, New Outlook
    /// and the rest. It never starts Outlook.
    /// </summary>
    public Task<MailOpenResult> OpenAsync(string entryId, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _outlook) is { } outlook) return new OutlookMailOpener(outlook, log: AppLog.Write).OpenAsync(entryId, cancellationToken);
        return CheckOutlookBeforeOpen();
    }

    /// <summary>Opens the newest mail in <paramref name="entryId"/>'s conversation (falling back to the item itself),
    /// using the same pre-attach fallback as <see cref="OpenAsync"/> when Outlook isn't connected yet.</summary>
    public Task<MailOpenResult> OpenLatestInThreadAsync(string entryId, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _outlook) is { } outlook) return new OutlookMailOpener(outlook, log: AppLog.Write).OpenLatestInThreadAsync(entryId, cancellationToken);
        return CheckOutlookBeforeOpen();
    }

    /// <summary>Opens one thread mail in the store it was read from, with the same fallback as <see cref="OpenAsync(string, CancellationToken)"/>.</summary>
    public Task<MailOpenResult> OpenAsync(string entryId, string? storeId, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _outlook) is { } outlook) return new OutlookMailOpener(outlook, log: AppLog.Write).OpenAsync(entryId, storeId, cancellationToken);
        return CheckOutlookBeforeOpen();
    }

    /// <summary>The task's Outlook conversation for the timeline, read live (never stored). Empty before Outlook is connected.</summary>
    public Task<IReadOnlyList<ThreadEmail>> GetThreadEmailsAsync(string entryId, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _outlook) is { } outlook) return new OutlookMailOpener(outlook, log: AppLog.Write).GetThreadEmailsAsync(entryId, cancellationToken);
        return Task.FromResult<IReadOnlyList<ThreadEmail>>([]);
    }

    /// <summary>"Schedule meeting…": a pre-filled, unsent Outlook invite, with the same fallback as <see cref="OpenAsync(string, CancellationToken)"/>.</summary>
    public Task<MailOpenResult> OpenMeetingDraftAsync(MeetingDraftRequest request, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _outlook) is { } outlook) return new OutlookMeetingScheduler(outlook, log: AppLog.Write).OpenMeetingDraftAsync(request, cancellationToken);
        return CheckOutlookBeforeOpen();
    }

    /// <summary>Focus's "reply with attachments": an unsent reply draft with the files attached, with the same fallback as
    /// <see cref="OpenAsync(string, CancellationToken)"/>.</summary>
    public async Task<MailReplyResult> OpenReplyWithAttachmentsAsync(MailReplyRequest request, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _outlook) is { } outlook)
            return await new OutlookMailOpener(outlook, log: AppLog.Write).OpenReplyWithAttachmentsAsync(request, cancellationToken).ConfigureAwait(false);
        var check = await CheckOutlookBeforeOpen().ConfigureAwait(false);
        AppLog.Write($"outlook reply: _outlook is null (check={check})");
        return new MailReplyResult(check, 0);
    }

    public async Task<MailReadResult> MarkCheckedReadAsync(IReadOnlyList<string> entryIds, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _outlook) is { } outlook)
            return await new OutlookMailReadMarker(outlook, log: AppLog.Write)
                .MarkReadWithResultAsync(entryIds, cancellationToken).ConfigureAwait(false);
        return new(await DetachedReadStatus().ConfigureAwait(false), [], [], [], entryIds);
    }

    public async Task<MailReadResult> MarkCheckedUnreadAsync(IReadOnlyList<string> entryIds, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _outlook) is { } outlook)
            return await new OutlookMailReadMarker(outlook, log: AppLog.Write)
                .MarkUnreadAsync(entryIds, cancellationToken).ConfigureAwait(false);
        return new(await DetachedReadStatus().ConfigureAwait(false), [], [], [], entryIds);
    }

    Task<MailReadResult> IMailReadMarker.MarkReadWithResultAsync(IReadOnlyList<string> ids, CancellationToken ct) =>
        MarkCheckedReadAsync(ids, ct);

    Task<MailReadResult> IMailReadMarker.MarkUnreadAsync(IReadOnlyList<string> ids, CancellationToken ct) =>
        MarkCheckedUnreadAsync(ids, ct);

    private static async Task<MailReadStatus> DetachedReadStatus() =>
        await CheckOutlookBeforeOpen().ConfigureAwait(false) == MailOpenResult.NotRunning
            ? MailReadStatus.NotRunning : MailReadStatus.Unavailable;

    private static Task<MailOpenResult> CheckOutlookBeforeOpen()
    {
        try
        {
            return Task.FromResult(OutlookConnection.CheckBeforeAttach() is { Status: OutlookStatus.NotRunning }
                ? MailOpenResult.NotRunning : MailOpenResult.Unavailable);
        }
        catch (Exception ex)
        {
            AppLog.Error("open in outlook check", ex);
            return Task.FromResult(MailOpenResult.Unavailable); // can't tell: don't claim it is closed
        }
    }

    /// <summary>The triage card's mail preview, read live from the running Outlook; null with no connection (sync still
    /// starting, or off) or on any miss. Never starts Outlook and keeps nothing.</summary>
    public Task<MailPreview?> GetAsync(string entryId, CancellationToken cancellationToken) =>
        Volatile.Read(ref _outlook) is { } outlook
            ? new OutlookMailPreview(outlook, log: AppLog.Write).GetAsync(entryId, cancellationToken)
            : Task.FromResult<MailPreview?>(null);

    /// <summary>Best-effort marks the given Outlook mail items as Read when the opt-in setting is on and Outlook is wired.</summary>
    public Task MarkReadAsync(IReadOnlyList<string> entryIds, CancellationToken cancellationToken = default) =>
        _markOutlookReadOnTriage && Volatile.Read(ref _outlook) is { } outlook
            ? new OutlookMailReadMarker(outlook, log: AppLog.Write).MarkReadAsync(entryIds, cancellationToken)
            : Task.CompletedTask;

    /// <summary>Outlook mail can be opened: not a fake-mail run, whose ids belong to no mailbox.</summary>
    public bool CanOpenMail => _fakeMail is null;

    public Task TryOutlookAgainAsync()
    {
        Volatile.Read(ref _outlook)?.Guard.Reset();
        return Session.PollNowAsync(PipelineHost.MailSource);
    }

    public string? PickModelFile()
    {
        var dialog = new OpenFileDialog { Title = "Import model", Filter = "Model file (*.gguf)|*.gguf", CheckFileExists = true };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public Task UseModelAsync(string path) => Session.UseModelAsync(path);

    public Task RetrySkippedAsync() => Session.RetrySkippedAsync();

    /// <summary>Settings "Read older mail": queues the mail source's unseen mail from the last <paramref name="lookback"/>.</summary>
    /// Inbox subfolders Task started reading recently are read back as far too (see <see cref="OutlookMailSource.ReadingBack"/>).
    public async Task<ReadBackResult> ReadOlderMailAsync(TimeSpan lookback, IProgress<int> progress, CancellationToken cancellationToken)
    {
        using var back = _mail?.ReadingBack();
        return await Session.ReadBackAsync(PipelineHost.MailSource, lookback, progress, cancellationToken);
    }
    public Task ClearSkippedAsync() => Session.ClearSkippedAsync();

    /// <summary>Now's Refresh: reads every source the pipeline polls on its timer (mail, Sent Items when on), then wakes the
    /// worker so what came in is read. The power rules still apply: on battery the status line keeps offering Read now.</summary>
    public async Task CheckNowAsync()
    {
        if (Session.Host is not { } host) return; // sync is off or still starting
        foreach (var source in host.Pipeline.SourceNames.ToList()) await Session.PollNowAsync(source);
        Session.Host?.Pipeline.ResumeNow();
    }

    /// <summary>Lets the model run for the next 30 minutes whatever the power state, and wakes the worker.</summary>
    public void ReadNow()
    {
        _policy?.RunNow();
        Session.Host?.Pipeline.ResumeNow();
    }

    private PipelineHost Build()
    {
        // Moves the queue from its old folder first, while nothing has it open.
        var path = PipelinePaths.ResolveDatabasePath(AppLog.Write);
        if (PipelinePaths.IsUnderSyncedFolder(path, PipelinePaths.SyncedRoots()))
            throw new InvalidOperationException($"The mail queue would be in a synced folder ({path}); sync is off.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var inbox = InboxStore.Open(path);
        OutlookConnection? outlook = null;
        try
        {
            // The fake model costs nothing to run, so it never waits for power.
            ISystemConditions conditions = _fakeModel ? new PluggedIn() : new WindowsSystemConditions();
            var policy = _policy = new ConditionsRunPolicy(conditions, _clock);
            PipelineHost? host = null;
            var sentUpdateClassifier = new SentUpdateClassifier(() => host?.Generator, new BusyProcessGuard());
            var taskCategoryClassifier = new TaskCategoryClassifier(
                () => host?.Generator,
                new BusyProcessGuard(),
                () => host?.CanRunModel == true,
                LoadWorkContext);
            var pipelineOptions = new PipelineOptions { InitialLookback = TimeSpan.FromDays(Math.Clamp(_initialLookbackDays, 1, 30)) };
            // Never touches Outlook: no connection, no calendar source.
            if (_fakeMail is { } fake)
                return host = new PipelineHost(_core, inbox, [fake.Source()], policy, _filter, options: pipelineOptions, clock: _clock, memory: _learnInto,
                    sent: fake.SentSource(), replies: _replies, sentUpdateClassifier: sentUpdateClassifier,
                    taskCategoryClassifier: taskCategoryClassifier, isLearningEnabled: () => _learnFromTasks);
            outlook = new OutlookConnection();
            var calendar = new OutlookCalendarSource(outlook, clock: _clock);
            // Waiting on others (read once, as SentReplies does): flagged sent mail goes to the sent source, else it stays mail.
            var flaggedSent = _core.Service.Options.TrackWaiting ? new FlaggedSentMail() : null;
            var source = new OutlookMailSource(outlook, owner: () => _owner, folders: () => _folders, clock: _clock,
                flaggedSent: flaggedSent,
                repoint: RepointSkipList);
            var mail = OutlookSync.Mail(outlook, source, flaggedSent);
            // Construct OutlookSentSource before publishing _outlook so its connection lifecycle hooks are registered
            // before any caller can trigger the first attach on the STA thread.
            var sentSource = new OutlookSentSource(outlook, clock: _clock, owner: () => _owner, flagged: flaggedSent);
            var sent = OutlookSync.Sent(outlook, sentSource, source, flaggedSent);
            lock (_gate)
            {
                // Quit while building: DisposeAsync has run (or is running) and won't see this connection.
                if (_disposed) throw new OperationCanceledException("Task is quitting.");
                _outlook = outlook;
                _calendar = calendar;
                _mail = source;
            }
            host = new PipelineHost(_core, inbox, [mail], policy, _filter, options: pipelineOptions, clock: _clock, memory: _learnInto,
                sent: sent, replies: _replies, sentUpdateClassifier: sentUpdateClassifier,
                taskCategoryClassifier: taskCategoryClassifier, isLearningEnabled: () => _learnFromTasks);
            sentSource.SentItemAdded += host.NotifySentItemAdded;
            return host;
        }
        catch
        {
            inbox.Dispose();
            lock (_gate)
            {
                if (_outlook == outlook)
                {
                    _outlook = null;
                    _calendar = null;
                }
            }
            outlook?.Dispose(); // its STA thread too
            throw;
        }
    }

    /// <summary>Meetings that ended within <paramref name="window"/>, for the meeting-end prompt. Throws until sync
    /// has connected to Outlook, and when Outlook can't be read (the watcher logs it and tries again).</summary>
    public async Task<IReadOnlyList<CalendarMeeting>> EndedMeetingsAsync(TimeSpan window, CancellationToken cancellationToken)
    {
        if (_fakeMail is { } fake) return await Task.Run(() => fake.EndedWithin(window), cancellationToken);
        var calendar = _calendar ?? throw new InvalidOperationException("Outlook isn't connected yet.");
        return (await calendar.GetEndedWithinAsync(window, cancellationToken)).Select(MeetingMap.ToCalendar).ToList();
    }

    /// <summary>Today's meetings (all of them, those already over too), for Plan my day. Throws until sync has
    /// connected to Outlook, and when Outlook can't be read: the plan then says so and assumes no meetings.</summary>
    public async Task<IReadOnlyList<CalendarMeeting>> TodayMeetingsAsync(CancellationToken cancellationToken)
    {
        if (_fakeMail is { } fake) return await Task.Run(fake.Today, cancellationToken);
        var calendar = _calendar ?? throw new InvalidOperationException("Outlook isn't connected yet.");
        return (await calendar.GetTodayAndTomorrowAsync(cancellationToken)).Select(MeetingMap.ToCalendar).ToList();
    }

    /// <summary>
    /// Stops a running download, stops sync (cancels its work, short drain), then releases the download connection
    /// and Outlook's COM objects. Call on the UI thread (it cancels the download through the view model).
    /// </summary>
    public ValueTask DisposeAsync() => StopAsync(ExitTimeouts.DrainFor(sessionEnding: false));

    /// <summary><see cref="DisposeAsync"/> with its own <paramref name="drain"/> for the mail being read.</summary>
    public async ValueTask StopAsync(TimeSpan drain)
    {
        Status.CancelInstall();
        OlderMail.Dispose(); // a running read stops (what it queued stays queued); the session below waits for it
        // The session cancels its shutdown token before its first await, so a Build that sees _disposed below
        // throws while ShuttingDown is set and SyncSession treats it as a quit, not a failure.
        var stopping = Session.StopAsync(drain);
        OutlookConnection? outlook;
        lock (_gate)
        {
            _disposed = true;
            outlook = _outlook;
            _outlook = null;
            _calendar = null;
        }
        // ConfigureAwait(false): App.OnExit blocks the UI thread on this.
        await stopping.ConfigureAwait(false);
        _modelSetup.Dispose();
        outlook?.Dispose();
    }
}
