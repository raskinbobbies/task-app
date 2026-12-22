using TaskApp.Core;

namespace TaskApp.Ui.Rituals;

public sealed partial class TriageViewModel
{
    /// <summary>One thing Undo takes back: a Read click, or a bulk action. It can be undone from the click on; Outlook's
    /// answer fills in what there is to take back.</summary>
    private sealed class ReadStep(IReadOnlyList<string> ids, int session)
    {
        public readonly int Session = session;               // the visit it was clicked in
        public readonly IReadOnlyList<string> ClickedIds = ids;
        public IReadOnlyList<string> MailIds = ids;          // those still to take back
        public IReadOnlyList<string> ChangedIds = [];        // those Outlook had as unread
        public bool Done;                                    // Outlook has them as read
        public bool UndoAsked;                               // an Undo click is for this one and waits its turn
    }

    private readonly List<ReadStep> _steps = [];             // this visit's, newest last
    private readonly HashSet<string> _pendingReadIds = [];   // clicked Read, already off the list, Outlook hasn't answered yet
    private readonly List<ReadStep> _readQueue = [];         // Read clicks not sent to Outlook yet, in click order, from any visit
    private readonly SemaphoreSlim _markGate = new(1, 1);    // one read or undo at Outlook at a time, in order
    private int _undoing;                                    // Undo clicks waiting for Outlook
    private Task _draining = Task.CompletedTask;
    private bool _checkedShown;
    private bool? _checkedOverride;
    private bool _filteredExpanded;
    private bool _checkedBusy;
    private int _checkedSession;
    private string? _checkedNotice;

    private IMailPreview? _preview;
    private readonly Dictionary<string, string?> _checkedSnippets = [];
    private readonly SemaphoreSlim _snippetGate = new(1, 1);
    private CancellationTokenSource? _snippetPump;
    private int _snippetMisses;                                    // in a row; three stop the pump until a refresh
    private readonly Dictionary<string, int> _snippetMissIds = []; // emails that gave no preview, by when they were last tried
    private int _snippetMissCount;
    private bool _snippetsExpanded;
    private bool _active; // Triage is on screen: only then is a preview read or kept

    public bool HasCheckedPreviewSlot => _preview is not null;

    private void ClearCheckedSnippets()
    {
        _snippetPump?.Cancel();
        _checkedSnippets.Clear();
        _snippetMissIds.Clear();
        _snippetMisses = 0;
        foreach (var row in _checkedRows.Values) row.Snippet = "";
    }

    /// <summary>The window shows another page: stops reading previews and drops the ones it has. <see cref="StartAsync"/>
    /// starts again.</summary>
    public void Leave()
    {
        _active = false;
        ClearCheckedSnippets();
    }

    private bool OutlookBusy => _pendingReadIds.Count > 0 || _readQueue.Count > 0 || _checkedBusy || _undoing > 0;

    private void ScheduleCheckedSnippets(bool onlyIfExpansionChanged = false)
    {
        if (onlyIfExpansionChanged && _snippetsExpanded == CheckedExpanded) return;
        _snippetsExpanded = CheckedExpanded;
        _snippetPump?.Cancel();
        if (!_active || !_loaded || !CheckedExpanded || _preview is null || OutlookBusy || _snippetMisses >= 3) return;

        // Emails never tried first, then the misses, longest ago first: a few protected ones can't hold up the rest.
        var rows = CheckedItems.OfType<CheckedRow>().Where(r => !_checkedSnippets.ContainsKey(r.Email.MailId))
            .OrderBy(r => _snippetMissIds.GetValueOrDefault(r.Email.MailId)).Take(25).ToArray();
        if (rows.Length == 0) return;
        _snippetPump = new();
        _ = PumpCheckedSnippetsAsync(_preview, rows, _snippetPump);
    }

    private async Task PumpCheckedSnippetsAsync(IMailPreview preview, CheckedRow[] rows, CancellationTokenSource pump)
    {
        var ct = pump.Token;
        try
        {
            // A cancelled Outlook call can still be finishing on the STA.
            await _snippetGate.WaitAsync(ct);
            try
            {
                foreach (var row in rows)
                {
                    if (ct.IsCancellationRequested || OutlookBusy) break;
                    var id = row.Email.MailId;
                    MailPreview? result = null;
                    try { result = await preview.GetAsync(id, ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
                    {
                        LogCheckedError(e);
                    }
                    if (ct.IsCancellationRequested) break;
                    if (result is null)
                    {
                        _checkedSnippets[id] = null;
                        _snippetMissIds[id] = ++_snippetMissCount;
                        if (++_snippetMisses >= 3) break;
                        continue;
                    }

                    _snippetMisses = 0;
                    _snippetMissIds.Remove(id);
                    row.Snippet = _checkedSnippets[id] = CheckedSnippet.From(result.Lines);
                }
            }
            finally { _snippetGate.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            var more = _snippetPump == pump && !ct.IsCancellationRequested;
            if (_snippetPump == pump) _snippetPump = null;
            pump.Dispose();
            if (more) ScheduleCheckedSnippets(); // the next batch, if there is one and nothing else wants Outlook
        }
    }

    public bool CheckedExpanded
    {
        get => _checkedOverride ?? (_loaded && !Remaining);
        set
        {
            if (!Set(ref _checkedOverride, value)) return;
            ScheduleCheckedSnippets(onlyIfExpansionChanged: true);
            RaiseCheckedBar();
        }
    }

    public bool FilteredExpanded
    {
        get => _filteredExpanded;
        set
        {
            if (!Set(ref _filteredExpanded, value)) return;
            SyncCheckedItems();
            _filteredHeader?.ExpandedChanged();
        }
    }

    public int CheckedCount => NoTaskEmails.Count + FilteredEmails.Count;
    public int OpenedCount => OpenedEmails.Count;
    public bool HasOpenedCheckedEmails => OpenedCount > 0 && OpenedCount < CheckedCount;
    public string MarkOpenedLabel => OpenedCount == 1 ? "Mark 1 opened read" : $"Mark {OpenedCount} opened read";
    public string MarkOpenedAutomationName => OpenedCount == 1 ? "Mark 1 opened email as read in Outlook"
        : $"Mark {OpenedCount} opened emails as read in Outlook";
    public string MarkAllLabel => "Mark all read";
    public string MarkAllAutomationName => CheckedCount == 1 ? "Mark 1 email as read in Outlook" : $"Mark all {CheckedCount} emails as read in Outlook";
    public bool HasCheckedEmails => CheckedCount > 0;
    public bool HasNoTask => NoTaskEmails.Count > 0;
    public bool HasFiltered => FilteredEmails.Count > 0;
    public bool CanUndoChecked => _steps.Count > 0;
    public bool CheckedActionsEnabled => !_checkedBusy;
    public string? CheckedReadNotice => _steps.Where(s => s.Done).SelectMany(s => s.MailIds).Distinct().Count() switch
    {
        0 => null,
        1 => "Marked read in Outlook",
        var count => $"{count} marked read"
    };
    public string UndoCheckedLabel => _steps.Count > 1 ? "Undo last" : "Undo";
    public bool ShowMarkOpened => HasOpenedCheckedEmails;

    /// <summary>The fixed bar under the list. Once the list was open it stays for the visit, empty or not, so an Undo that
    /// comes or goes never moves the rows.</summary>
    public bool ShowCheckedBar => _checkedShown || CanUndoChecked || HasCheckedNotice || ShowMarkOpened;
    public string? CheckedNotice => _checkedNotice;
    public bool HasCheckedNotice => CheckedNotice is not null;

    private void RaiseCheckedBar()
    {
        _checkedShown |= HasCheckedEmails && CheckedExpanded;
        foreach (var name in new[] { nameof(CheckedNotice), nameof(HasCheckedNotice), nameof(CheckedReadNotice), nameof(CanUndoChecked),
                     nameof(UndoCheckedLabel), nameof(ShowMarkOpened), nameof(ShowCheckedBar) })
            Raise(name);
    }

    private void ResetChecked()
    {
        _checkedSession++;
        ClearCheckedSnippets();
        _senderHeaders.Clear();
        _senderOrder.Clear();
        _steps.Clear();
        _checkedOverride = null;
        _checkedNotice = null;
        _checkedShown = false;
        FilteredExpanded = false;
    }

    private static void LogCheckedError(Exception e) =>
        UiLog.Info($"triage checked: {e.GetType().Name} 0x{e.HResult:X8}");

    private async Task CheckedAction(Func<Task<string?>> action)
    {
        if (_checkedBusy) return;
        _checkedBusy = true;
        _snippetPump?.Cancel(); // what was clicked doesn't wait behind a preview
        Raise(nameof(CheckedActionsEnabled));
        var session = _checkedSession;
        try
        {
            var notice = await action();
            if (session == _checkedSession) _checkedNotice = notice;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            LogCheckedError(e);
            if (session == _checkedSession) _checkedNotice = "Couldn't finish that action.";
        }
        finally
        {
            _checkedBusy = false;
            ScheduleCheckedSnippets();
            Raise(nameof(CheckedActionsEnabled));
            RaiseCheckedBar();
        }
    }

    /// <summary>Marks a group of rows read: one step to undo. They leave the list once Outlook has answered.</summary>
    public Task MarkCheckedReadAsync(IEnumerable<CheckedRow> rows)
    {
        var ids = rows.Select(r => r.Email.MailId).ToArray();
        return CheckedAction(async () =>
        {
            if (ids.Length == 0) return null;
            var step = new ReadStep(ids, _checkedSession);
            _steps.Add(step);
            RaiseCheckedBar();
            await _markGate.WaitAsync();
            try
            {
                var (notice, _) = await MarkReadAsync([step]);
                await RefreshAsync();
                return notice;
            }
            finally { _markGate.Release(); }
        });
    }

    /// <summary>"Read" on one row: it leaves the list at once and waits its turn for Outlook, so a run of quick clicks loses
    /// none. The task ends when every click so far is dealt with.</summary>
    public Task ReadCheckedRowAsync(CheckedRow row)
    {
        if (!_pendingReadIds.Add(row.Email.MailId)) return _draining;
        var step = new ReadStep([row.Email.MailId], _checkedSession);
        _steps.Add(step);
        _readQueue.Add(step);
        ShowCheckedEmails();
        return _draining.IsCompleted ? _draining = DrainReadsAsync() : _draining;
    }

    private enum ReadOutcome { Ok, ZeroUnavailable, Down }

    private async Task DrainReadsAsync()
    {
        var lastSession = -1;
        var consecutiveUnavailable = 0;
        while (_readQueue.Count > 0)
        {
            await _markGate.WaitAsync();
            // Whatever was clicked while Outlook was busy goes in one call, but not an earlier visit's clicks with this one's.
            var sent = _readQueue.TakeWhile(s => s.Session == _readQueue[0].Session).ToArray();
            _readQueue.RemoveRange(0, sent.Length);
            string? notice = null;
            var outcome = ReadOutcome.Ok;
            try
            {
                if (sent.Length > 0) (notice, outcome) = await MarkReadAsync(sent);
            }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                LogCheckedError(e);
                (notice, outcome) = ("Couldn't finish that action.", ReadOutcome.Down);
            }
            finally { _markGate.Release(); }
            if (sent.Length == 0) continue; // undone, or read by a bulk action, while it waited
            var batchSession = sent[0].Session;
            if (batchSession != lastSession)
            {
                lastSession = batchSession;
                consecutiveUnavailable = 0;
            }
            consecutiveUnavailable = outcome == ReadOutcome.ZeroUnavailable ? consecutiveUnavailable + 1 : 0;
            var down = outcome == ReadOutcome.Down || consecutiveUnavailable >= 2;
            if (down)
            {
                // Outlook isn't answering: don't try the clicks behind these in this visit, put their rows back too.
                var dropped = _readQueue.Where(s => s.Session == batchSession).ToArray();
                foreach (var step in dropped)
                {
                    _readQueue.Remove(step);
                    _steps.Remove(step);
                }
                sent = [.. sent, .. dropped];
            }
            if (batchSession == _checkedSession) _checkedNotice = notice;
            await RefreshAsync(); // the rows stay hidden until Core has them as read
            _pendingReadIds.ExceptWith(sent.SelectMany(s => s.ClickedIds));
            ShowCheckedEmails();
        }
    }

    /// <summary>Marks read in Outlook, then in Core, and settles the steps: one that got nothing read is gone, so an Undo
    /// waiting for it does nothing. Returns the line to show, and whether Outlook wasn't there at all.</summary>
    private async Task<(string? Notice, ReadOutcome Outcome)> MarkReadAsync(ReadStep[] steps)
    {
        try
        {
            if (_readMarker is null) return ("Couldn't reach Outlook right now.", ReadOutcome.Down);
            var ids = steps.SelectMany(s => s.MailIds).ToArray();
            var result = await _readMarker.MarkReadWithResultAsync(ids, CancellationToken.None);
            var changed = result.ChangedIds.ToHashSet();
            var present = changed.Concat(result.AlreadyInStateIds).ToHashSet();
            var resolved = present.Concat(result.MissingIds).ToHashSet();
            var closed = result.Status == MailReadStatus.NotRunning;
            if (resolved.Count == 0)
                return (closed ? "Open Classic Outlook to mark emails as read." : "Couldn't reach Outlook right now.",
                    closed ? ReadOutcome.Down : ReadOutcome.ZeroUnavailable);

            // Already-read rows can be restored locally. Never resurrect a missing item.
            foreach (var step in steps)
            {
                step.MailIds = step.MailIds.Where(present.Contains).ToArray();
                step.ChangedIds = step.MailIds.Where(changed.Contains).ToArray();
                step.Done = step.MailIds.Count > 0;
            }
            await _core.RunAsync(s => { s.MarkCheckedEmailsRead([.. resolved]); return true; });
            _checkedEmails = _checkedEmails.Where(e => !resolved.Contains(e.MailId)).ToArray();
            // Clicked while a bulk action already had it.
            foreach (var step in _readQueue.Where(s => s.MailIds.All(resolved.Contains)).ToArray())
            {
                _readQueue.Remove(step);
                _steps.Remove(step);
                _pendingReadIds.ExceptWith(step.MailIds);
            }
            return (Problems(result), closed ? ReadOutcome.Down : ReadOutcome.Ok);
        }
        finally
        {
            foreach (var step in steps.Where(s => !s.Done)) _steps.Remove(step);
        }
    }

    private static string? Problems(MailReadResult result)
    {
        var parts = new List<string>();
        if (result.MissingIds.Count > 0) parts.Add($"{result.MissingIds.Count} couldn't be found.");
        if (result.FailedIds.Count > 0) parts.Add($"{result.FailedIds.Count} couldn't be reached.");
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    /// <summary>Takes back the newest step no other Undo click is for yet: one Read click, or one bulk action. Which one is
    /// settled at the click, and clicks wait their turn for Outlook, so a run of them loses none and a read that fails
    /// meanwhile doesn't make Undo take back an earlier one.</summary>
    public Task UndoCheckedReadAsync()
    {
        if (_steps.FindLast(s => !s.UndoAsked) is not { } step) return Task.CompletedTask;
        if (_readQueue.Remove(step)) // hasn't gone to Outlook yet: nothing to undo there
        {
            _steps.Remove(step);
            _pendingReadIds.ExceptWith(step.MailIds);
            ShowCheckedEmails();
            return Task.CompletedTask;
        }

        step.UndoAsked = true;
        _undoing++;
        _snippetPump?.Cancel();
        return UndoStepAsync(step);
    }

    private async Task UndoStepAsync(ReadStep step)
    {
        try
        {
            await _markGate.WaitAsync();
            try
            {
                if (!step.Done) return; // it was never read; its own failure is on the bar
                var notice = await MarkUnreadAsync(step);
                if (step.Session == _checkedSession) _checkedNotice = notice;
            }
            finally { _markGate.Release(); }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            LogCheckedError(e);
            step.UndoAsked = false;
            if (step.Session == _checkedSession) _checkedNotice = "Couldn't finish that action.";
        }
        finally
        {
            _undoing--;
            ScheduleCheckedSnippets();
            RaiseCheckedBar();
        }
    }

    private async Task<string?> MarkUnreadAsync(ReadStep step)
    {
        var result = step.ChangedIds.Count == 0 ? new MailReadResult(MailReadStatus.Ok, [], [], [], [])
            : _readMarker is null ? new MailReadResult(MailReadStatus.Unavailable, [], [], [], step.ChangedIds)
            : await _readMarker.MarkUnreadAsync(step.ChangedIds, CancellationToken.None);
        var restore = step.MailIds.Except(result.MissingIds).ToArray();
        await _core.RunAsync(s =>
        {
            s.RestoreCheckedEmailsUnread(restore);
            if (result.MissingIds.Count > 0) s.MarkCheckedEmailsRead(result.MissingIds);
            return true;
        });
        if (result.FailedIds.Count == 0) _steps.Remove(step);
        else
        {
            step.MailIds = step.ChangedIds = result.FailedIds; // another Undo tries just these
            step.UndoAsked = false;
        }
        await RefreshAsync();
        return result.FailedIds.Count > 0 && result.MissingIds.Count == 0
            ? "Restored here. Couldn't mark unread in Outlook." : Problems(result);
    }

    public Task OpenCheckedAsync(CheckedRow row) => CheckedAction(async () =>
    {
        if (_opener is null) return "Couldn't reach Outlook right now.";
        var result = await TaskMail.OpenAsync(_opener, row.Email.MailId, "triage");
        if (result == MailOpenResult.Opened && !row.IsOpened)
        {
            await _core.RunAsync(s => { s.MarkCheckedEmailOpened(row.Email.MailId); return true; });
            await RefreshAsync();
        }
        return TaskMail.Message(result);
    });

    public Task PromoteCheckedAsync(CheckedRow row) => CheckedAction(async () =>
    {
        var added = await _core.ActAsync(s => s.PromoteCheckedEmailToTask(row.Email.MailId));
        await RefreshAsync();
        return added is null ? "That email is no longer available." : "Added to your tasks";
    });
}
