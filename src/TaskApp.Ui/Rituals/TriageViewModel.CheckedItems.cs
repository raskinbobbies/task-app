using System.Collections.ObjectModel;
using System.Globalization;
using TaskApp.Core;

namespace TaskApp.Ui.Rituals;

// The flat list under "Other emails checked": its items, and how they follow Core's rows without rebuilding what is on screen.
public sealed partial class TriageViewModel
{
    /// <summary>One email. Kept per mail ID and updated in place, so its buttons and focus survive a refresh.</summary>
    public sealed class CheckedRow(CheckedEmail email) : Observable
    {
        private string _age = string.Empty, _timeLabel = string.Empty;

        private string _snippet = "";
        public string Snippet { get => _snippet; internal set => Set(ref _snippet, value); }

        public CheckedEmail Email { get; private set; } = email;
        public string Age { get => _age; private set => Set(ref _age, value); }
        public string TimeLabel { get => _timeLabel; private set => Set(ref _timeLabel, value); }
        public bool IsOpened => Email.OpenedAt is not null;
        public string ReadAutomationName => IsOpened ? $"Mark as read in Outlook - {Subject}, opened" : $"Mark as read in Outlook - {Subject}";
        public string Subject => string.IsNullOrWhiteSpace(Email.Subject) ? "(No subject)" : Email.Subject;
        public bool ShowAddress => HasAddress && !string.Equals(Email.SenderName.Trim(),
            Email.SenderAddress?.Trim(), StringComparison.OrdinalIgnoreCase);
        public bool HasAddress => !string.IsNullOrWhiteSpace(Email.SenderAddress);

        internal void Update(CheckedEmail email, string age, string timeLabel)
        {
            Age = age;
            TimeLabel = timeLabel;
            if (Email == email) return;
            Email = email;
            foreach (var name in new[] { nameof(Email), nameof(IsOpened), nameof(ReadAutomationName), nameof(Subject), nameof(HasAddress), nameof(ShowAddress) })
                Raise(name);
        }
    }

    /// <summary>A header over some rows, with "Mark read" for just those.</summary>
    public abstract class CheckedHeader : Observable
    {
        public IReadOnlyList<CheckedRow> Rows { get; private set; } = [];
        public int Count => Rows.Count;
        public abstract string Label { get; }
        public string MarkReadAutomationName => $"Mark {Count} from {Label} as read in Outlook";

        internal virtual void Update(IReadOnlyList<CheckedRow> rows)
        {
            Rows = rows;
            foreach (var name in new[] { nameof(Rows), nameof(Count), nameof(Label), nameof(AutomationName), nameof(MarkReadAutomationName) })
                Raise(name);
        }

        public virtual string AutomationName => $"{Label}, {Count} {(Count == 1 ? "email" : "emails")}";
    }

    public sealed class DayHeaderItem : CheckedHeader
    {
        private string _label = string.Empty;
        public override string Label => _label;

        internal void Update(string label, IReadOnlyList<CheckedRow> rows)
        {
            _label = label;
            Update(rows);
        }
    }

    public sealed class FilteredHeaderItem(TriageViewModel owner) : CheckedHeader
    {
        public override string Label => "Filtered";
        public override string AutomationName => $"Filtered, {Count} automated and newsletters";
        public bool Expanded { get => owner.FilteredExpanded; set => owner.FilteredExpanded = value; }
        internal void ExpandedChanged() => Raise(nameof(Expanded));
    }

    /// <summary>One sender's filtered mail. Kept for the visit: it remembers being open, and once it had two emails it keeps
    /// its header, so a run of Read clicks down to the last one moves nothing.</summary>
    public sealed class SenderHeaderItem(Action changed) : CheckedHeader
    {
        private bool _expanded;

        public bool Repeated { get; private set; }
        public override string Label => !string.IsNullOrWhiteSpace(Rows[0].Email.SenderName)
            ? Rows[0].Email.SenderName.Trim() : Rows[0].HasAddress ? Rows[0].Email.SenderAddress!.Trim() : "Unknown sender";
        public bool Expanded { get => _expanded; set { if (Set(ref _expanded, value)) changed(); } }

        internal override void Update(IReadOnlyList<CheckedRow> rows)
        {
            Repeated |= rows.Count >= 2;
            base.Update(rows);
        }
    }

    private IReadOnlyList<CheckedEmail> _checkedEmails = []; // as Core last listed them; rows being marked read are still in it
    private Dictionary<string, CheckedRow> _checkedRows = [];
    private Dictionary<DateTime, DayHeaderItem> _dayHeaders = [];
    private readonly Dictionary<string, SenderHeaderItem> _senderHeaders = [];
    private readonly Dictionary<string, int> _senderOrder = []; // by when this visit first saw the sender
    private FilteredHeaderItem? _filteredHeader;

    /// <summary>Everything the list shows, top to bottom: day headers and their rows, then Filtered and what is open under it.</summary>
    public ObservableCollection<object> CheckedItems { get; } = [];

    public IReadOnlyList<DayHeaderItem> NoTaskDayGroups { get; private set; } = [];
    public IReadOnlyList<SenderHeaderItem> FilteredSenderGroups { get; private set; } = [];
    public IReadOnlyList<CheckedRow> NoTaskEmails { get; private set; } = [];
    public IReadOnlyList<CheckedRow> FilteredEmails { get; private set; } = [];
    public IReadOnlyList<CheckedRow> OpenedEmails { get; private set; } = [];

    private void SetCheckedEmails(IReadOnlyList<CheckedEmail> emails)
    {
        _snippetMisses = 0;
        foreach (var id in _checkedSnippets.Where(pair => pair.Value is null).Select(pair => pair.Key).ToArray())
            _checkedSnippets.Remove(id);
        _checkedEmails = emails;
        ShowCheckedEmails();
    }

    private void ShowCheckedEmails()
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
            var row = _checkedRows.GetValueOrDefault(email.MailId) ?? new CheckedRow(email);
            row.Update(email, relative, email.Kind == CheckedEmailKind.NoTask && local.Date != today
                ? local.ToString("HH:mm", CultureInfo.InvariantCulture) : relative);
            return row;
        }

        var current = _checkedEmails.ToDictionary(e => e.MailId, Row);
        foreach (var id in _checkedRows.Keys.Except(current.Keys))
        {
            _checkedRows[id].Snippet = "";
            _checkedSnippets.Remove(id);
            _snippetMissIds.Remove(id);
        }
        _checkedRows = current;
        var shown = _checkedEmails.Where(e => !_pendingReadIds.Contains(e.MailId)).Select(e => _checkedRows[e.MailId]).ToArray();
        NoTaskEmails = shown.Where(r => r.Email.Kind == CheckedEmailKind.NoTask).ToArray();
        FilteredEmails = shown.Where(r => r.Email.Kind == CheckedEmailKind.Filtered).ToArray();
        OpenedEmails = NoTaskEmails.Concat(FilteredEmails).Where(row => row.IsOpened).ToArray();

        var days = NoTaskEmails.OrderByDescending(r => r.Email.ReceivedAt)
            .GroupBy(r => TimeZoneInfo.ConvertTime(r.Email.ReceivedAt, zone).Date)
            .OrderByDescending(g => g.Key).ToArray();
        _dayHeaders = days.ToDictionary(g => g.Key, g =>
        {
            var header = _dayHeaders.GetValueOrDefault(g.Key) ?? new DayHeaderItem();
            header.Update(g.Key == today ? "Today" : g.Key == today.AddDays(-1) ? "Yesterday" : g.Key.ToString("ddd d MMM"), g.ToArray());
            return header;
        });
        NoTaskDayGroups = days.Select(g => _dayHeaders[g.Key]).ToArray();

        // Newest mail first when the visit starts; after that a sender keeps its place, so reading its newest email never
        // brings another sender under the mouse. One that turns up later goes last.
        static string SenderKey(CheckedEmail e) =>
            (string.IsNullOrWhiteSpace(e.SenderAddress) ? e.SenderName : e.SenderAddress).Trim().ToLowerInvariant();
        if (_loaded)
            foreach (var email in _checkedEmails.Where(e => e.Kind == CheckedEmailKind.Filtered).OrderByDescending(e => e.ReceivedAt))
                _senderOrder.TryAdd(SenderKey(email), _senderOrder.Count);
        FilteredSenderGroups = FilteredEmails.OrderByDescending(r => r.Email.ReceivedAt)
            .GroupBy(r => SenderKey(r.Email))
            .OrderBy(g => _senderOrder.GetValueOrDefault(g.Key, int.MaxValue))
            .Select(g =>
            {
                if (!_senderHeaders.TryGetValue(g.Key, out var header)) _senderHeaders[g.Key] = header = new(SyncCheckedItems);
                header.Update(g.ToArray());
                return header;
            }).ToArray();
        SyncCheckedItems();
        foreach (var name in new[] { nameof(NoTaskDayGroups), nameof(FilteredSenderGroups), nameof(NoTaskEmails), nameof(FilteredEmails),
                     nameof(CheckedCount), nameof(OpenedEmails), nameof(OpenedCount), nameof(HasOpenedCheckedEmails), nameof(MarkOpenedLabel),
                     nameof(MarkOpenedAutomationName), nameof(MarkAllAutomationName), nameof(HasCheckedEmails), nameof(HasNoTask), nameof(HasFiltered) })
            Raise(name);
        RaiseCheckedBar();
    }

    /// <summary>Brings <see cref="CheckedItems"/> to what should show with the fewest changes: an item that stays keeps its
    /// controls, and so its focus.</summary>
    private void SyncCheckedItems()
    {
        var wanted = new List<object>();
        foreach (var day in NoTaskDayGroups)
        {
            wanted.Add(day);
            wanted.AddRange(day.Rows);
        }
        if (HasFiltered)
        {
            wanted.Add(_filteredHeader ??= new(this));
            _filteredHeader.Update(FilteredEmails);
            foreach (var sender in FilteredExpanded ? FilteredSenderGroups : [])
            {
                if (sender.Repeated) wanted.Add(sender);
                if (sender.Expanded || !sender.Repeated) wanted.AddRange(sender.Rows);
            }
        }

        var keep = wanted.ToHashSet();
        for (var i = CheckedItems.Count - 1; i >= 0; i--)
            if (!keep.Contains(CheckedItems[i])) CheckedItems.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < CheckedItems.Count && ReferenceEquals(CheckedItems[i], wanted[i])) continue;
            var at = CheckedItems.IndexOf(wanted[i]);
            if (at >= 0) CheckedItems.Move(at, i);
            else CheckedItems.Insert(i, wanted[i]);
        }
        ScheduleCheckedSnippets();
    }
}
