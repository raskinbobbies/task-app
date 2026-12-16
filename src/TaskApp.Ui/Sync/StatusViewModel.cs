using System.Collections.ObjectModel;
using System.Windows.Input;
using TaskApp.Extraction;
using TaskApp.Pipeline;

namespace TaskApp.Ui.Sync;

/// <summary>What the status lines can ask the app to do.</summary>
public interface IStatusActions
{
    void OpenOutlook();
    /// <summary>Clears the Outlook guard state and reads mail again.</summary>
    Task TryOutlookAgainAsync();
    /// <summary>Asks the owner for a .gguf file; null when they cancel.</summary>
    string? PickModelFile();
    /// <summary>Loads the installed model so the worker can run; throws when it can't.</summary>
    Task UseModelAsync(string path);
    /// <summary>Reads the skipped messages from their source again.</summary>
    Task RetrySkippedAsync();
    /// <summary>Lets the model read waiting mail now, on battery too.</summary>
    void ReadNow();
    /// <summary>Stops listing the skipped messages that can't be read again (too old, or gone from Outlook).</summary>
    Task ClearSkippedAsync();
    /// <summary>Now's Refresh: reads every source the timer reads, now, and wakes the worker for what it finds (within the
    /// power rules). Done when the reads are.</summary>
    Task CheckNowAsync() => Task.CompletedTask;
}

/// <summary>One row of a status line's list: a skipped message's sender (<paramref name="Lead"/>) and subject.</summary>
/// <param name="Tip">The full subject and why it was skipped, as a tooltip.</param>
public sealed record StatusItem(string Lead, string Text, string? Tip = null)
{
    /// <summary>What a screen reader says for the row.</summary>
    public string Name => Lead.Length == 0 ? Text : $"{Lead}, {Text}";
}

/// <summary>One entry of a status line's menu button (the pause lengths).</summary>
public sealed record StatusChoice(string Text, ICommand Command, string AutomationId);

/// <summary>
/// One calm line above the Now card. Kept across updates (keyed by <see cref="Id"/>) and changed in place, so its
/// buttons keep focus while the text or progress changes.
/// </summary>
public sealed class StatusLine(string id) : Observable
{
    private string _text = "";
    private string? _hint, _detail, _actionText, _secondText;
    private ICommand? _action, _second;
    private double? _progress;
    private bool _isProblem;
    private bool? _secondExpanded;
    private IReadOnlyList<StatusItem>? _items;
    private string? _moreItemsText;
    private ICommand? _moreItems;
    private IReadOnlyList<StatusChoice>? _choices;
    private string _progressLabel = "Model progress";
    private string? _choicesText;
    private bool _isPaused;

    public string Id { get; } = id;
    public string Text { get => _text; set => Set(ref _text, value); }
    /// <summary>A second, quieter line shown under the text.</summary>
    public string? Hint { get => _hint; set => Set(ref _hint, value); }
    /// <summary>The source's own message, as a tooltip.</summary>
    public string? Detail { get => _detail; set => Set(ref _detail, value); }
    public string? ActionText { get => _actionText; set => Set(ref _actionText, value); }
    public ICommand? Action { get => _action; set => Set(ref _action, value); }
    public string? SecondText { get => _secondText; set => Set(ref _secondText, value); }
    public ICommand? Second { get => _second; set => Set(ref _second, value); }
    public double? Progress { get => _progress; set => Set(ref _progress, value); }
    /// <summary>What a screen reader calls the progress bar.</summary>
    public string ProgressLabel { get => _progressLabel; set => Set(ref _progressLabel, value); }
    /// <summary>A button that opens a menu of these (Pause: 1 hour, Until tomorrow, Until I resume); null: none.</summary>
    public IReadOnlyList<StatusChoice>? Choices { get => _choices; set => Set(ref _choices, value); }
    /// <summary>The menu button's text.</summary>
    public string? ChoicesText { get => _choicesText; set => Set(ref _choicesText, value); }
    /// <summary>The line says reading is paused (a pause glyph instead of the info one).</summary>
    public bool IsPaused { get => _isPaused; set => Set(ref _isPaused, value); }
    /// <summary>The action button's UI Automation id, from the line's id: <c>Status.Reading.Action</c>.</summary>
    public string ActionAutomationId => "Status." + char.ToUpperInvariant(Id[0]) + Id[1..] + ".Action";
    /// <summary>A button row shows: an action, or the pause menu.</summary>
    public bool HasButtons => ActionText is not null || Choices is not null;
    /// <summary>Not read out when it appears or changes (the reading line comes and goes with every mail check).</summary>
    public bool Silent { get; set; }
    /// <summary>Something failed (alert icon), rather than a state to know about (info icon).</summary>
    public bool IsProblem { get => _isProblem; set => Set(ref _isProblem, value); }
    /// <summary>A short list under the text (the skipped messages, when opened); null when closed.</summary>
    public IReadOnlyList<StatusItem>? Items { get => _items; set => Set(ref _items, value); }
    /// <summary>"and 4 more" or "Show fewer" under the list; null when the list is short or closed.</summary>
    public string? MoreItemsText { get => _moreItemsText; set => Set(ref _moreItemsText, value); }
    public ICommand? MoreItems { get => _moreItems; set => Set(ref _moreItems, value); }
    /// <summary>The second button opens and closes the list: whether it is open. Null when it is a plain button.</summary>
    public bool? SecondExpanded { get => _secondExpanded; set => Set(ref _secondExpanded, value); }
    /// <summary>
    /// When set, the line is read out when it appears and when this changes, not whenever its text does (a count
    /// that ticks down).
    /// </summary>
    public string? AnnounceKey { get; set; }

    internal void CopyFrom(StatusLine s)
    {
        (Text, Hint, Detail, IsProblem, Progress) = (s.Text, s.Hint, s.Detail, s.IsProblem, s.Progress);
        (ActionText, Action, SecondText, Second) = (s.ActionText, s.Action, s.SecondText, s.Second);
        (SecondExpanded, MoreItemsText, MoreItems, AnnounceKey) = (s.SecondExpanded, s.MoreItemsText, s.MoreItems, s.AnnounceKey);
        (ProgressLabel, Choices, ChoicesText, Silent, IsPaused) = (s.ProgressLabel, s.Choices, s.ChoicesText, s.Silent, s.IsPaused);
        Raise(nameof(HasButtons));
        if (Items is null || s.Items is null || !Items.SequenceEqual(s.Items)) Items = s.Items;
    }
}

/// <summary>
/// Short status lines for the Now view: Outlook problems, the model, skipped mail, and a task list or mail queue that
/// couldn't open. At most <see cref="MaxShown"/> show until expanded; problems and lines with a button come first,
/// so "+1 more" never hides something to act on behind something to know. Call everything on the UI thread.
/// </summary>
public sealed class StatusViewModel : Observable
{
    public const string MailSource = PipelineHost.MailSource;
    public const int MaxShown = 2;
    /// <summary>Skipped messages listed before "and N more".</summary>
    public const int SkippedShown = 5;

    private readonly IStatusActions _actions;
    private readonly IModelSetup _model;
    private PipelineStatus? _pipeline;
    private long _applied;
    private ModelState _modelState = ModelState.Checking;
    private string? _modelNote;
    private string? _loadFailed; // installed model that couldn't start: offer Try again, not a download
    private bool _paused, _importing, _needsAddress;
    private double _progress;
    private CancellationTokenSource? _install;
    private bool _storeFailed, _syncOff, _expanded, _skippedOpen, _skippedAll, _scrolls;
    private string? _announcement, _announcedId, _moreText;
    private ReadingViewModel? _reading;
    private bool _manualCheckInFlight, _checkedNotice;
    private IDisposable? _checkedTimer;

    /// <summary>Runs an action later on the UI thread; Dispose cancels it. Tests pass a fake; the default uses <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</summary>
    public Func<TimeSpan, Action, IDisposable> After { get; init; } = DelayAfter;

    /// <summary>Whether the loaded model is on the CPU because the last load didn't finish.</summary>
    public Func<bool> CpuAfterUnfinishedLoad { get; init; } = () => LlamaBackend.CpuAfterUnfinishedLoad;

    public const string CpuFallbackText =
        "The model is reading on the CPU, which is slower, because its last load didn't finish. " +
        "Restart Task to try the GPU again.";

    public StatusViewModel(IStatusActions actions, IModelSetup model)
    {
        _actions = actions;
        _model = model;
        OpenOutlookCommand = new AsyncCommand(() => { _actions.OpenOutlook(); return Task.CompletedTask; });
        TryAgainCommand = new AsyncCommand(TryAgainAsync);
        DownloadCommand = new AsyncCommand(() => InstallAsync(null), CanInstall);
        ImportCommand = new AsyncCommand(ImportAsync, CanInstall);
        PauseCommand = new AsyncCommand(() => { _install?.Cancel(); return Task.CompletedTask; });
        MoreCommand = new AsyncCommand(() => { Expanded = !_expanded; Rebuild(); return Task.CompletedTask; });
        RetryModelCommand = new AsyncCommand(() => _loadFailed is { } path ? UseAsync(path) : Task.CompletedTask,
            () => _modelState == ModelState.Failed && _loadFailed is not null);
        // Paused: reading Outlook again would say "looking for them" while nothing looks.
        RetrySkippedCommand = new AsyncCommand(RetrySkippedAsync, () => _reading is not { IsPaused: true });
        ShowSkippedCommand = new AsyncCommand(() => { _skippedOpen = !_skippedOpen; _skippedAll = false; Rebuild(); return Task.CompletedTask; });
        MoreSkippedCommand = new AsyncCommand(() => { _skippedAll = !_skippedAll; Rebuild(); return Task.CompletedTask; });
        ClearSkippedCommand = new AsyncCommand(ClearSkippedAsync);
        ReadNowCommand = new AsyncCommand(() => { _actions.ReadNow(); return Task.CompletedTask; });
        // One check at a time (AsyncCommand); none while reading is paused, which reads nothing.
        CheckNowCommand = new AsyncCommand(CheckNowAsync, () => _reading is not { IsPaused: true });
        SetUpAddressCommand = new AsyncCommand(() => { SetUpAddress?.Invoke(); return Task.CompletedTask; });
    }

    public enum ModelState { Checking, Missing, Installing, Loading, Ready, Failed }

    public AsyncCommand OpenOutlookCommand { get; }
    public AsyncCommand TryAgainCommand { get; }
    public AsyncCommand DownloadCommand { get; }
    public AsyncCommand ImportCommand { get; }
    public AsyncCommand PauseCommand { get; }
    public AsyncCommand MoreCommand { get; }
    /// <summary>Loads the installed model again after it couldn't start.</summary>
    public AsyncCommand RetryModelCommand { get; }
    /// <summary>Reads the skipped messages again.</summary>
    public AsyncCommand RetrySkippedCommand { get; }
    /// <summary>Opens or closes the list of skipped messages.</summary>
    public AsyncCommand ShowSkippedCommand { get; }
    /// <summary>Lists every skipped message ("and N more"), or the first few again.</summary>
    public AsyncCommand MoreSkippedCommand { get; }
    /// <summary>Stops listing the skipped messages that can't be read again.</summary>
    public AsyncCommand ClearSkippedCommand { get; }
    /// <summary>Reads waiting mail now instead of when plugged in.</summary>
    public AsyncCommand ReadNowCommand { get; }

    /// <summary>Now's Refresh button: checks for new mail now instead of at the next poll.</summary>
    public AsyncCommand CheckNowCommand { get; }

    public const string CheckNowText = "Check for new mail now";
    public const string CheckNowKey = "F5";
    public const string CheckNowPausedText = "Reading is paused";
    public const string CheckingText = "Checking Outlook…";
    public const string CheckedNoNewText = "Checked just now — no new tasks";
    /// <summary>How long <see cref="CheckedNoNewText"/> stays after a manual check finds no new mail.</summary>
    public static readonly TimeSpan CheckedNoticeLifetime = TimeSpan.FromSeconds(5);

    /// <summary>The Refresh button's tooltip: what it does and its key, or why it is off.</summary>
    public string CheckNowTip => _reading is { IsPaused: true } ? CheckNowPausedText : $"{CheckNowText} ({CheckNowKey})";

    private async Task CheckNowAsync()
    {
        ClearCheckedNotice();
        _manualCheckInFlight = true;
        Rebuild();
        var failed = false;
        try { await _actions.CheckNowAsync(); }
        catch (OperationCanceledException) { failed = true; }
        catch (Exception ex) { failed = true; UiLog.Error("check mail now", ex); } // the reading line shows the source's own problem
        finally { _manualCheckInFlight = false; }
        if (!failed && CanShowCheckedNoNew())
        {
            _checkedNotice = true;
            _checkedTimer = After(CheckedNoticeLifetime, () =>
            {
                if (!_checkedNotice) return;
                ClearCheckedNotice();
                Rebuild();
            });
        }
        Rebuild();
    }

    private void ClearCheckedNotice()
    {
        _checkedNotice = false;
        _checkedTimer?.Dispose();
        _checkedTimer = null;
    }

    private bool HasOutlookIssue() =>
        _pipeline?.Sources.FirstOrDefault(s => s.Name == MailSource) is { } mail && OutlookLine(mail) is not null;

    private bool CanShowCheckedNoNew() =>
        !_storeFailed && !_syncOff
        && _reading is not { Phase: ReadingPhase.Paused or ReadingPhase.Reading or ReadingPhase.WaitingForModel }
        && _pipeline is not { QueueDepth: > 0 }
        && !HasOutlookIssue();

    private static IDisposable DelayAfter(TimeSpan delay, Action action)
    {
        var cts = new CancellationTokenSource();
        _ = RunAsync(delay, action, cts);
        return new CancelHandle(cts);

        static async Task RunAsync(TimeSpan delay, Action action, CancellationTokenSource cts)
        {
            try
            {
                await Task.Delay(delay, cts.Token);
                if (!cts.IsCancellationRequested) action();
            }
            catch (OperationCanceledException) { }
            finally { cts.Dispose(); }
        }
    }

    private sealed class CancelHandle(CancellationTokenSource cts) : IDisposable
    {
        public void Dispose()
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>"Set up": opens Settings on the You tab, to add an address (the app sets what it does).</summary>
    public AsyncCommand SetUpAddressCommand { get; }

    public Action? SetUpAddress { get; set; }

    public const string AddressId = "address";

    /// <summary>No address of the owner's is saved, so the CC-only rule is off: a quiet line says so, with Set up.</summary>
    public bool NeedsOwnAddress { get => _needsAddress; set { if (_needsAddress == value) return; _needsAddress = value; Rebuild(); } }

    /// <summary>
    /// The view caps the lines' height and scrolls: every line shows (<see cref="Expanded"/>), or the whole skipped
    /// list is open.
    /// </summary>
    public bool Scrolls { get => _scrolls; private set => Set(ref _scrolls, value); }

    /// <summary>Every line shows (after "+N more"); the view caps the list's height and scrolls.</summary>
    public bool Expanded { get => _expanded; private set => Set(ref _expanded, value); }

    /// <summary>The lines shown, in order. Lines keep their identity while they stay.</summary>
    public ObservableCollection<StatusLine> Lines { get; } = [];

    /// <summary>"+2 more" or "Show less"; null when everything fits.</summary>
    public string? MoreText { get => _moreText; private set => Set(ref _moreText, value); }

    /// <summary>Text for screen readers when a line appears or its state changes (not on every percent).</summary>
    public string? Announcement => _announcement;

    public ModelState Model => _modelState;

    /// <summary>The download stopped (paused, or dropped) and keeps its partial file: the button says Resume.</summary>
    public bool ModelPaused => _paused;

    /// <summary>Added to the download-site failure on the status line, which has Import; Settings has no Import and drops it.</summary>
    public const string ImportHint = " You can import the file instead.";

    /// <summary>Share of the model download or copy done, 0 to 1 (what Settings shows too).</summary>
    public double ModelProgress => _progress;

    /// <summary>The line the model state carries: what is running, "Download paused…", or why it failed.</summary>
    public string? ModelNote => _modelNote;

    /// <summary>The file is installed but couldn't start (<see cref="ModelState.Failed"/>): not a reason to download again.</summary>
    public bool ModelLoadFailed => _loadFailed is not null;

    /// <summary>
    /// The task list couldn't open, so this session runs in memory. The Now view's banner says so; the status lines
    /// add nothing (no sync, no model offer), so there is one message.
    /// </summary>
    public bool StoreFailed { get => _storeFailed; set { _storeFailed = value; Rebuild(); } }

    /// <summary>Mail sync is off this session (the task list or the mail queue couldn't open).</summary>
    public bool SyncOff { get => _syncOff; set { _syncOff = value; Rebuild(); } }

    public string DownloadText => $"Download model (~{_model.SizeBytes / 1e9:0.#} GB)";

    /// <summary>Shows the reading and pause line (Reading mail… 3 left; Mail reading paused) from <paramref name="reading"/>.</summary>
    public ReadingViewModel? Reading => _reading;

    public void UseReading(ReadingViewModel reading)
    {
        _reading = reading;
        reading.Changed += () =>
        {
            RetrySkippedCommand.RaiseCanExecuteChanged();
            CheckNowCommand.RaiseCanExecuteChanged();
            Raise(nameof(CheckNowTip));
            Rebuild();
        };
        CheckNowCommand.RaiseCanExecuteChanged();
        Raise(nameof(CheckNowTip));
        Rebuild();
    }

    public const string OlderMailId = "older";

    private OlderMailReader? _olderMail;

    /// <summary>Stops the "Read older mail" read (the status line's Stop).</summary>
    public AsyncCommand StopOlderMailCommand { get; private set; } = new(() => Task.CompletedTask);

    /// <summary>Takes the end line of a read off (a problem stays until this).</summary>
    public AsyncCommand DismissOlderMailCommand { get; private set; } = new(() => Task.CompletedTask);

    /// <summary>
    /// Shows the app's "Read older mail" read as a line ("Reading mail from the last 14 days… 12 found so far." with Stop)
    /// while it runs, then how it ended: a success clears itself, a problem stays with Dismiss. So a read that ended after
    /// Settings closed still tells the owner how it went.
    /// </summary>
    public void UseOlderMail(OlderMailReader reader)
    {
        _olderMail = reader;
        StopOlderMailCommand = new AsyncCommand(() => { reader.Stop(); return Task.CompletedTask; }, () => reader.IsRunning);
        DismissOlderMailCommand = new AsyncCommand(() => { reader.DismissEnd(); return Task.CompletedTask; });
        reader.Changed += () =>
        {
            StopOlderMailCommand.RaiseCanExecuteChanged();
            Rebuild();
        };
        Rebuild();
    }

    /// <summary>Applies a status snapshot; one older than the last applied (it arrived late) is ignored.</summary>
    public void Update(PipelineStatus status, long sequence = 0)
    {
        if (sequence != 0)
        {
            if (sequence <= _applied) return;
            _applied = sequence;
        }
        _pipeline = status;
        Rebuild();
    }

    /// <summary>Looks for an installed model on start; loads it if found. Never goes online.</summary>
    public async Task CheckModelAsync()
    {
        string? path;
        try { path = await _model.FindInstalledAsync(CancellationToken.None); }
        catch (Exception ex)
        {
            UiLog.Error("model check", ex);
            path = null;
        }
        if (path is null) SetModel(ModelState.Missing, null);
        else await UseAsync(path);
    }

    /// <summary>Stops a running download or import (app exit). The partial download is kept for next time.</summary>
    public void CancelInstall() => _install?.Cancel();

    private bool CanInstall() => _modelState is ModelState.Missing or ModelState.Failed;

    private Task ImportAsync()
    {
        var file = _actions.PickModelFile();
        return file is null ? Task.CompletedTask : InstallAsync(file);
    }

    private async Task InstallAsync(string? importFrom)
    {
        using var cts = _install = new CancellationTokenSource();
        _progress = 0;
        _paused = false;
        _importing = importFrom is not null;
        _loadFailed = null;
        SetModel(ModelState.Installing, importFrom is null ? "Downloading the model" : "Copying the model");
        var lastShown = -1;
        var progress = new Progress<ModelDownloadProgress>(p =>
        {
            if (_modelState != ModelState.Installing || p.BytesTotal <= 0) return;
            _progress = (double)p.BytesDone / p.BytesTotal;
            var percent = (int)(_progress * 100);
            if (percent != lastShown) { lastShown = percent; Raise(nameof(ModelProgress)); Rebuild(); }
        });
        try
        {
            var path = importFrom is null
                ? await _model.DownloadAsync(progress, cts.Token)
                : await _model.ImportAsync(importFrom, progress, cts.Token);
            _install = null;
            await UseAsync(path);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            _paused = importFrom is null;
            SetModel(ModelState.Missing, _paused ? "Download paused. It picks up where it stopped." : null);
        }
        catch (Exception ex)
        {
            UiLog.Error("model install", ex);
            // A stalled, dropped or timed-out download keeps its partial file, so the button resumes it.
            _paused = importFrom is null && Interrupted(ex);
            SetModel(ModelState.Failed, ex switch
            {
                InsufficientDiskSpaceException => "Not enough free space for the model.",
                InvalidDataException => importFrom is null
                    ? "The download didn't match the expected file, so it was discarded."
                    : "That file isn't the expected model. Nothing was installed.",
                ModelDownloadStalledException => "The download stopped. Resume to pick up where it left off.",
                HttpRequestException => "Couldn't reach the download site." + ImportHint,
                _ when importFrom is null && Interrupted(ex) => "The download stopped. Resume to pick up where it left off.",
                _ => "The model couldn't be installed. Details are in the log.",
            });
        }
        finally { _install = null; }
    }

    /// <summary>
    /// The connection stalled, dropped mid-body (<see cref="HttpIOException"/>) or timed out (a cancellation that
    /// isn't ours: Pause is caught before this). Disk-space and bad-file errors are not interruptions.
    /// </summary>
    private static bool Interrupted(Exception ex) =>
        ex is ModelDownloadStalledException or HttpRequestException or HttpIOException or OperationCanceledException;

    private async Task UseAsync(string path)
    {
        _loadFailed = null;
        _paused = false;
        SetModel(ModelState.Loading, null);
        try
        {
            await _actions.UseModelAsync(path);
            SetModel(ModelState.Ready, null);
            Announce(null, "Model ready."); // tied to no line: stays until the next announcement
        }
        catch (Exception ex)
        {
            UiLog.Error("model load", ex);
            _loadFailed = path;
            SetModel(ModelState.Failed, VcRuntime.IsMissing(ex)
                ? VcRuntime.MissingMessage
                : "The model is installed but couldn't start. Details are in the log.");
        }
    }

    private async Task TryAgainAsync()
    {
        try { await _actions.TryOutlookAgainAsync(); }
        catch (Exception ex) { UiLog.Error("outlook try again", ex); }
    }

    private async Task RetrySkippedAsync()
    {
        _skippedOpen = false;
        Rebuild();
        try { await _actions.RetrySkippedAsync(); }
        catch (Exception ex) { UiLog.Error("retry skipped", ex); }
    }

    private async Task ClearSkippedAsync()
    {
        try { await _actions.ClearSkippedAsync(); }
        catch (Exception ex) { UiLog.Error("clear skipped", ex); }
    }

    private void SetModel(ModelState state, string? note)
    {
        _modelState = state;
        _modelNote = note;
        Raise(nameof(Model));
        Raise(nameof(ModelNote));
        Raise(nameof(ModelLoadFailed));
        Raise(nameof(ModelPaused));
        Raise(nameof(ModelProgress));
        DownloadCommand.RaiseCanExecuteChanged();
        ImportCommand.RaiseCanExecuteChanged();
        RetryModelCommand.RaiseCanExecuteChanged();
        Rebuild();
    }

    private void Rebuild()
    {
        var wanted = new List<StatusLine>();
        if (_syncOff && !_storeFailed)
            wanted.Add(Line("sync-off", "Mail isn't syncing this session. Restart Task to try again.", problem: true));
        if (_pipeline?.Sources.FirstOrDefault(s => s.Name == MailSource) is { } mail && OutlookLine(mail) is { } outlook)
            wanted.Add(outlook);
        if (!_storeFailed && !_syncOff && ModelLine() is { } model) wanted.Add(model);
        if (WaitingLine() is { } waiting) wanted.Add(waiting);
        if (ReadingLine() is { } reading) wanted.Add(reading);
        if (_olderMail is { RunningText: { } older })
            wanted.Add(new StatusLine(OlderMailId)
            {
                Text = older, Detail = "Started in Settings. It goes on if you close Settings.",
                ActionText = "Stop", Action = StopOlderMailCommand, AnnounceKey = "older",
            });
        else if (_olderMail is { EndText: { } ended, ResultIsProblem: var endProblem })
            wanted.Add(new StatusLine(OlderMailId)
            {
                Text = ended, IsProblem = endProblem, AnnounceKey = "older-end",
                ActionText = endProblem ? "Dismiss" : null, Action = endProblem ? DismissOlderMailCommand : null,
            });
        if (_pipeline is { FailedCount: > 0 and var n })
            wanted.Add(SkippedLine(_pipeline, n));
        else _skippedOpen = _skippedAll = false;
        if (_pipeline is { RetryingCount: > 0 and var retrying })
            wanted.Add(new StatusLine("retrying")
            {
                Text = retrying == 1 ? "Trying 1 message again…" : $"Trying {retrying} messages again…",
                Detail = "Task is looking for them in Outlook. Any it can't find go back to the skipped list.",
                AnnounceKey = "retrying",
            });
        // A nudge, not a problem: last, and not announced.
        if (_needsAddress && !_storeFailed && !_syncOff)
            wanted.Add(new StatusLine(AddressId) { Text = Settings.SettingsViewModel.NoAddressText, ActionText = "Set up", Action = SetUpAddressCommand, Silent = true });
        // Stable: what Task is doing right now first, then problems and lines with something to do, in the order above.
        wanted = [.. wanted.OrderBy(l => l.Id == ReadingId ? -1 : l.Id == AddressId ? 2 : l.IsProblem || l.ActionText is not null ? 0 : 1)];

        var overflow = wanted.Count > MaxShown;
        if (!overflow) Expanded = false;
        var shown = overflow && !_expanded ? wanted.Take(MaxShown).ToList() : wanted;
        MoreText = !overflow ? null : _expanded ? "Show less" : $"+{wanted.Count - MaxShown} more";
        Scrolls = _expanded || (_skippedOpen && _skippedAll);
        Reconcile(shown);
    }

    /// <summary>
    /// "Task skipped N messages" (or "only partly read" them): Try again while any can still be read; when none can (too old, or gone from
    /// Outlook), Clear instead, so the button always does something.
    /// </summary>
    private StatusLine SkippedLine(PipelineStatus pipeline, int n)
    {
        var retryable = Math.Min(n, pipeline.RetryableCount ?? n);
        var skipped = pipeline.Skipped ?? [];
        var all = _skippedAll || skipped.Count <= SkippedShown;
        var items = _skippedOpen ? SkippedItems(all ? skipped : [.. skipped.Take(SkippedShown)]) : null;
        // Past what the pipeline lists, there is nothing to open: say how many more as a last row.
        if (items is not null && all && n > skipped.Count) items.Add(new StatusItem("", $"and {n - skipped.Count} more"));
        return new StatusLine("skipped")
        {
            // A Teams digest read only in part is in this list too (its asks are tasks, the rest wasn't read).
            Text = !skipped.Any(m => m.PartlyRead) ? $"Task skipped {Messages(n)} it couldn't read."
                : n <= skipped.Count && skipped.All(m => m.PartlyRead) ? $"Task only partly read {Messages(n)}."
                : $"Task skipped or only partly read {Messages(n)}.",
            Hint = retryable == n ? null
                : retryable > 0 ? $"{n - retryable} of them can't be read again: too old, or no longer in the Inbox."
                : n == 1 ? "It can't be read again: too old, or no longer in the Inbox."
                : "They can't be read again: too old, or no longer in the Inbox.",
            ActionText = retryable > 0 ? "Try again" : "Clear",
            Action = retryable > 0 ? RetrySkippedCommand : ClearSkippedCommand,
            SecondText = _skippedOpen ? "Hide" : n == 1 ? "Show it" : "Show them", Second = ShowSkippedCommand,
            SecondExpanded = _skippedOpen,
            Items = items,
            MoreItemsText = items is null || skipped.Count <= SkippedShown ? null
                : _skippedAll ? "Show fewer" : $"and {n - SkippedShown} more",
            MoreItems = MoreSkippedCommand,
        };

        static string Messages(int n) => n == 1 ? "1 message" : $"{n} messages";
    }

    /// <summary>Updates <see cref="Lines"/> in place: same Id, same object.</summary>
    private void Reconcile(List<StatusLine> shown)
    {
        StatusLine? announce = null;
        var announcedGone = false;
        for (var i = Lines.Count - 1; i >= 0; i--)
            if (shown.All(s => s.Id != Lines[i].Id))
            {
                announcedGone |= Lines[i].Id == _announcedId;
                Lines.RemoveAt(i);
            }
        for (var i = 0; i < shown.Count; i++)
        {
            var want = shown[i];
            var at = IndexOf(want.Id);
            if (at < 0)
            {
                Lines.Insert(i, want);
                if (!want.Silent) announce = want;
                continue;
            }
            if (at != i) Lines.Move(at, i);
            var line = Lines[i];
            // Progress text changes every percent, and a waiting count with every message read; only a change of
            // state is worth announcing.
            var changed = want.AnnounceKey is { } key ? line.AnnounceKey != key : line.Progress is null && line.Text != want.Text;
            if (!want.Silent && (line.ActionText != want.ActionText || changed)) announce = want;
            line.CopyFrom(want);
        }
        if (announce is not null) Announce(announce.Id, announce.Text);
        // The announcer stays in the UI Automation tree, so a screen reader could still reach a line that is gone.
        else if (announcedGone) Announce(null, null);
    }

    /// <summary>Raised every time, even with the same text as last time (a line that went away and came back).</summary>
    private void Announce(string? id, string? text)
    {
        (_announcedId, _announcement) = (id, text);
        Raise(nameof(Announcement));
    }

    private int IndexOf(string id)
    {
        for (var i = 0; i < Lines.Count; i++) if (Lines[i].Id == id) return i;
        return -1;
    }

    private static StatusLine Line(string id, string text, string? detail = null, string? actionText = null,
        ICommand? action = null, bool problem = false) =>
        new(id) { Text = text, Detail = detail, ActionText = actionText, Action = action, IsProblem = problem };

    /// <summary>Mail is queued but the model isn't reading it: on battery (with "Read now"), or after it was busy.</summary>
    private StatusLine? WaitingLine()
    {
        if (_pipeline is not { QueueDepth: > 0 and var n, PausedReason: { } reason }) return null;
        var messages = n == 1 ? "1 message" : $"{n} messages";
        return reason switch
        {
            ConditionsRunPolicy.OnBattery => Keyed("battery", Line("waiting", $"{messages} waiting until you're plugged in.",
                "Reading mail uses a lot of power, so on battery Task waits until the laptop is plugged in.",
                "Read now", ReadNowCommand)),
            // The wait doubles from a minute up to half an hour, so no interval is promised.
            IngestPipeline.ModelHold => Keyed("hold", Line("waiting", $"Task couldn't read mail just now. {messages} will be tried again later.")),
            _ => null, // waiting for the model: the model line says so
        };
    }

    public const string ReadingId = "reading";

    /// <summary>
    /// What Task is doing with mail: "Reading mail… 3 left" (with Pause), "Waiting for the model",
    /// or "Mail reading paused until 14:00" (with Resume). Not shown when sync is off, nor while the model line already
    /// says the model is missing.
    /// </summary>
    private StatusLine? ReadingLine()
    {
        if (_storeFailed || _syncOff)
        {
            ClearCheckedNotice();
            return null;
        }
        if (_reading is { Phase: ReadingPhase.Paused } paused)
        {
            ClearCheckedNotice();
            return new StatusLine(ReadingId)
            {
                Text = paused.Text!, Hint = paused.Hint, ActionText = "Resume", Action = paused.ResumeCommand, AnnounceKey = "paused", IsPaused = true,
            };
        }
        if (_reading is { Phase: ReadingPhase.Reading or ReadingPhase.WaitingForModel } active)
        {
            ClearCheckedNotice();
            if (active.Phase == ReadingPhase.WaitingForModel && ModelLine() is not null) return null;
            return new StatusLine(ReadingId)
            {
                Text = active.Text!, Progress = active.Progress, ProgressLabel = "Reading progress", Silent = true,
                Choices = active.PauseChoices, ChoicesText = "Pause", AnnounceKey = active.Phase.ToString(),
            };
        }
        if (_manualCheckInFlight)
            return new StatusLine(ReadingId) { Text = CheckingText, AnnounceKey = "checking" };
        if (_checkedNotice)
        {
            if (!CanShowCheckedNoNew())
            {
                ClearCheckedNotice();
                return null;
            }
            return new StatusLine(ReadingId) { Text = CheckedNoNewText, AnnounceKey = "checked" };
        }
        // Background "Checking Outlook…" is the tray tooltip only: most polls outlast 1.5 s, and a line that comes and goes
        // would make the card jump.
        return null;
    }

    private static StatusLine Keyed(string key, StatusLine line)
    {
        line.AnnounceKey = key;
        return line;
    }

    /// <summary>Sender, then subject, per skipped message, newest first; the tooltip adds why it was skipped.</summary>
    private static List<StatusItem> SkippedItems(IReadOnlyList<SkippedMessage> skipped) =>
        skipped.Select(m =>
        {
            var subject = string.IsNullOrWhiteSpace(m.Subject) ? "(no subject)" : m.Subject.Trim();
            var from = string.IsNullOrWhiteSpace(m.From) ? "Unknown sender" : m.From.Trim();
            var why = !m.CanRetry && m.Detail?.StartsWith(InboxStore.GoneDetail, StringComparison.Ordinal) != true
                ? "Too old to read again" : m.Detail;
            return new StatusItem(from, m.PartlyRead ? $"Partly read: {subject}" : subject, string.IsNullOrWhiteSpace(why) ? subject : $"{subject}\n{why}");
        }).ToList();

    /// <summary>The mail source's line; its note on the last read (what a cut-short read left out) goes in the detail.</summary>
    private StatusLine? OutlookLine(SourceStatus s)
    {
        var line = StateLine(s);
        if (s.Note is not { } note) return line;
        if (line is null) return Line("outlook", "Outlook's last read was cut short.", note);
        line.Detail = string.IsNullOrWhiteSpace(line.Detail) ? note : $"{line.Detail}\n{note}";
        return line;
    }

    private StatusLine? StateLine(SourceStatus s) => s.State.Code switch
    {
        "Ok" or "Unknown" => null,
        // Task's own queue file, not Outlook: the log has the error.
        "QueueError" => Line("outlook", $"{IngestPipeline.QueueFailed}.", problem: true),
        "NotRunning" => Line("outlook", "Outlook isn't running.", s.Message, "Open Outlook", OpenOutlookCommand),
        // One slow read (the gate's Suspect state, GuardRules.SlowMessage): probably a stall, so a calm line, no action.
        "GuardPrompting" when s.Message is { } slow && slow.StartsWith("Outlook was slow to answer.", StringComparison.Ordinal) =>
            Line("outlook", "Outlook was slow to answer. Task will try again in about 15 minutes."),
        "GuardPrompting" => Line("outlook", "Outlook asks before sharing senders, so Task is using subjects only.",
            s.Message, "Try again", TryAgainCommand),
        "GuardDenied" => Line("outlook", "Outlook declined access to senders, so Task is using subjects only.",
            s.Message, "Try again", TryAgainCommand),
        "NewOutlookActive" => Line("outlook", "Task works with classic Outlook. Turn off \"New Outlook\" (top right in Outlook) to switch back.",
            s.Message),
        "Busy" => Line("outlook", "Outlook is busy. Task will try again in a few minutes.", s.Message),
        // No action to take, so info rather than an alert.
        "NotInstalled" => Line("outlook", "Classic Outlook isn't installed, so Task can't read mail.", s.Message),
        _ => Line("outlook", "Couldn't read Outlook just now. Task will try again.", s.Message, problem: true),
    };

    private StatusLine? ModelLine() => _modelState switch
    {
        // Installed but wouldn't load: nothing to download, so no going-online hint.
        ModelState.Failed when _loadFailed is not null => new StatusLine("model")
        {
            Text = _modelNote ?? "",
            ActionText = "Try again", Action = RetryModelCommand,
            SecondText = "Import from file", Second = ImportCommand,
            IsProblem = true,
        },
        ModelState.Missing or ModelState.Failed => new StatusLine("model")
        {
            Text = _modelNote ?? "Task needs its reading model before it can sort mail. Mail waits until then.",
            Hint = "The download is the only time Task goes online.",
            ActionText = _paused ? "Resume download" : DownloadText, Action = DownloadCommand,
            SecondText = "Import from file", Second = ImportCommand,
            IsProblem = _modelState == ModelState.Failed,
        },
        ModelState.Installing => new StatusLine("model")
        {
            Text = $"{_modelNote}… {_progress * _model.SizeBytes / 1e9:0.0} of {_model.SizeBytes / 1e9:0.0} GB",
            ActionText = _importing ? "Cancel" : "Pause", Action = PauseCommand, Progress = _progress,
        },
        ModelState.Loading => new StatusLine("model") { Text = "Loading the model…" },
        ModelState.Ready when CpuAfterUnfinishedLoad() => new StatusLine("model") { Text = CpuFallbackText },
        _ => null,
    };
}
