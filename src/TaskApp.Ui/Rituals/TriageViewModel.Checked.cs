using System.Globalization;
using TaskApp.Core;

namespace TaskApp.Ui.Rituals;

public sealed partial class TriageViewModel
{
    public sealed record CheckedRow(CheckedEmail Email, string Age, string TimeLabel)
    {
        public string Subject => string.IsNullOrWhiteSpace(Email.Subject) ? "(No subject)" : Email.Subject;
        public bool ShowAddress => HasAddress && !string.Equals(Email.SenderName.Trim(),
            Email.SenderAddress?.Trim(), StringComparison.OrdinalIgnoreCase);
        public bool HasAddress => !string.IsNullOrWhiteSpace(Email.SenderAddress);
    }

    public sealed record DayGroup(string Label, IReadOnlyList<CheckedRow> Rows, bool ShowHeader)
    {
        public string MarkReadAutomationName => $"Mark {Rows.Count} from {Label} as read in Outlook";
    }

    public sealed class SenderGroup(string key, IReadOnlyList<CheckedRow> rows, HashSet<string> expanded) : Observable
    {
        public IReadOnlyList<CheckedRow> Rows => rows;
        public bool Repeated => Rows.Count >= 2;
        public string Sender => !string.IsNullOrWhiteSpace(Rows[0].Email.SenderName)
            ? Rows[0].Email.SenderName.Trim() : Rows[0].HasAddress ? Rows[0].Email.SenderAddress!.Trim() : "Unknown sender";
        public string Label => $"{Sender} ({Rows.Count})";
        public string AutomationName => $"{Sender}, {Rows.Count} emails";
        public string MarkReadAutomationName => $"Mark {Rows.Count} from {Sender} as read in Outlook";

        private bool _expanded = expanded.Contains(key);
        public bool Expanded
        {
            get => _expanded;
            set
            {
                if (value) expanded.Add(key);
                else expanded.Remove(key);
                Set(ref _expanded, value);
            }
        }
    }

    private readonly HashSet<string> _expandedSenders = [];
    public IReadOnlyList<DayGroup> NoTaskDayGroups { get; private set; } = [];
    public IReadOnlyList<SenderGroup> FilteredSenderGroups { get; private set; } = [];

    private sealed record MarkedReadUndo(IReadOnlyList<string> MailIds, IReadOnlyList<string> ChangedIds);
    private MarkedReadUndo? _markedRead;
    private bool? _checkedOverride;
    private DateTime _checkedToday;
    private bool _filteredExpanded;
    private bool _checkedBusy;
    private int _checkedSession;
    private string? _checkedNotice;

    public bool CheckedExpanded
    {
        get => _checkedOverride ?? (_loaded && !Remaining);
        set => Set(ref _checkedOverride, value);
    }

    public bool FilteredExpanded
    {
        get => _filteredExpanded;
        set => Set(ref _filteredExpanded, value);
    }

    public IReadOnlyList<CheckedRow> NoTaskEmails { get; private set; } = [];
    public IReadOnlyList<CheckedRow> FilteredEmails { get; private set; } = [];
    public int CheckedCount => NoTaskEmails.Count + FilteredEmails.Count;
    public string MarkAllLabel => CheckedCount == 1 ? "Mark 1 read in Outlook" : $"Mark all {CheckedCount} read in Outlook";
    public bool HasCheckedEmails => CheckedCount > 0;
    public bool HasNoTask => NoTaskEmails.Count > 0;
    public bool HasFiltered => FilteredEmails.Count > 0;
    public bool CanUndoChecked => _markedRead is not null;
    public bool CheckedActionsEnabled => !_checkedBusy;
    public string? CheckedReadNotice => _markedRead?.MailIds.Count switch
    {
        null => null,
        1 => "Marked read in Outlook",
        var count => $"Marked {count} emails read in Outlook"
    };
    public string? CheckedNotice => _checkedNotice;
    public bool HasCheckedNotice => CheckedNotice is not null;

    private void SetCheckedEmails(IReadOnlyList<CheckedEmail> emails)
    {
        var now = _clock.GetUtcNow();
        var zone = _clock.LocalTimeZone;
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        CheckedRow Row(CheckedEmail email)
        {
            var age = now - email.ReceivedAt;
            var relative = age.TotalDays >= 1 ? $"{age.Days}d" :
                age.TotalHours >= 1 ? $"{age.Hours}h" : $"{Math.Max(0, age.Minutes)}m";
            var local = TimeZoneInfo.ConvertTime(email.ReceivedAt, zone);
            return new(email, relative, email.Kind == CheckedEmailKind.NoTask && local.Date != today
                ? local.ToString("HH:mm", CultureInfo.InvariantCulture) : relative);
        }

        var noTask = emails.Where(e => e.Kind == CheckedEmailKind.NoTask).Select(Row).ToArray();
        var filtered = emails.Where(e => e.Kind == CheckedEmailKind.Filtered).Select(Row).ToArray();
        if (_checkedToday == today && NoTaskEmails.SequenceEqual(noTask) && FilteredEmails.SequenceEqual(filtered)) return;
        _checkedToday = today;
        NoTaskEmails = noTask;
        FilteredEmails = filtered;
        var days = noTask.OrderByDescending(r => r.Email.ReceivedAt)
            .GroupBy(r => TimeZoneInfo.ConvertTime(r.Email.ReceivedAt, zone).Date)
            .OrderByDescending(g => g.Key).ToArray();
        NoTaskDayGroups = days.Select(g => new DayGroup(
            g.Key == today ? "Today" : g.Key == today.AddDays(-1) ? "Yesterday" : g.Key.ToString("ddd d MMM"),
            g.ToArray(), days.Length > 1 || g.Key != today)).ToArray();

        // GroupBy preserves first appearance, so newest mail determines sender order and display name.
        FilteredSenderGroups = filtered.OrderByDescending(r => r.Email.ReceivedAt)
            .GroupBy(r => (r.HasAddress ? r.Email.SenderAddress! : r.Email.SenderName).Trim().ToLowerInvariant())
            .Select(g => new SenderGroup(g.Key, g.ToArray(), _expandedSenders)).ToArray();
        Raise(nameof(NoTaskDayGroups));
        Raise(nameof(FilteredSenderGroups));
        Raise(nameof(NoTaskEmails));
        Raise(nameof(FilteredEmails));
        Raise(nameof(CheckedCount));
        Raise(nameof(MarkAllLabel));
        Raise(nameof(HasCheckedEmails));
        Raise(nameof(HasNoTask));
        Raise(nameof(HasFiltered));
    }

    private static void LogCheckedError(Exception e) =>
        UiLog.Info($"triage checked: {e.GetType().Name} 0x{e.HResult:X8}");

    private async Task CheckedAction(Func<Task<string?>> action)
    {
        if (_checkedBusy) return;
        _checkedBusy = true;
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
            Raise(nameof(CheckedActionsEnabled));
            Raise(nameof(CheckedNotice));
            Raise(nameof(HasCheckedNotice));
            Raise(nameof(CheckedReadNotice));
            Raise(nameof(CanUndoChecked));
        }
    }

    public Task MarkCheckedReadAsync(IEnumerable<CheckedRow> rows) => CheckedAction(async () =>
    {
        var ids = rows.Select(r => r.Email.MailId).ToArray();
        if (ids.Length == 0) return null;
        if (_readMarker is null) return "Couldn't reach Outlook right now.";
        var session = _checkedSession;
        var result = await _readMarker.MarkReadWithResultAsync(ids, CancellationToken.None);
        var present = result.ChangedIds.Concat(result.AlreadyInStateIds).ToArray();
        var resolved = present.Concat(result.MissingIds).ToArray();
        if (resolved.Length == 0)
            return result.Status == MailReadStatus.NotRunning
                ? "Open Classic Outlook to mark emails as read." : "Couldn't reach Outlook right now.";

        // Already-read rows can be restored locally. Never resurrect a missing item.
        if (session == _checkedSession && present.Length > 0) _markedRead = new(present, result.ChangedIds);
        await _core.RunAsync(s => { s.MarkCheckedEmailsRead(resolved); return true; });
        await RefreshAsync();
        return Problems(result);
    });

    private static string? Problems(MailReadResult result)
    {
        var parts = new List<string>();
        if (result.MissingIds.Count > 0) parts.Add($"{result.MissingIds.Count} couldn't be found.");
        if (result.FailedIds.Count > 0) parts.Add($"{result.FailedIds.Count} couldn't be reached.");
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    public Task UndoCheckedReadAsync() => CheckedAction(async () =>
    {
        if (_markedRead is not { } undo) return null;
        var result = undo.ChangedIds.Count == 0 ? new MailReadResult(MailReadStatus.Ok, [], [], [], [])
            : _readMarker is null ? new MailReadResult(MailReadStatus.Unavailable, [], [], [], undo.ChangedIds)
            : await _readMarker.MarkUnreadAsync(undo.ChangedIds, CancellationToken.None);
        var restore = undo.MailIds.Except(result.MissingIds).ToArray();
        await _core.RunAsync(s =>
        {
            s.RestoreCheckedEmailsUnread(restore);
            if (result.MissingIds.Count > 0) s.MarkCheckedEmailsRead(result.MissingIds);
            return true;
        });
        if (ReferenceEquals(_markedRead, undo))
            _markedRead = result.FailedIds.Count == 0 ? null : new(result.FailedIds, result.FailedIds);
        await RefreshAsync();
        return result.FailedIds.Count > 0 && result.MissingIds.Count == 0
            ? "Restored here. Couldn't mark unread in Outlook." : Problems(result);
    });

    public Task OpenCheckedAsync(CheckedRow row) => CheckedAction(async () =>
        _opener is null ? "Couldn't reach Outlook right now." :
        TaskMail.Message(await TaskMail.OpenAsync(_opener, row.Email.MailId, "triage")));

    public Task PromoteCheckedAsync(CheckedRow row) => CheckedAction(async () =>
    {
        var added = await _core.ActAsync(s => s.PromoteCheckedEmailToTask(row.Email.MailId));
        await RefreshAsync();
        return added is null ? "That email is no longer available." : "Added to your tasks";
    });
}
