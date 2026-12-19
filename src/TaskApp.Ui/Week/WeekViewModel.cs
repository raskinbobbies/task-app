using System.Collections.ObjectModel;
using System.Globalization;
using TaskApp.Core;
using TaskApp.Ui.Contacts;
using TaskApp.Ui.Now;
using TaskApp.Ui.Rituals;

namespace TaskApp.Ui.Week;

/// <summary>One done task: its id and summary.</summary>
public sealed record DoneRow(Guid Id, string Summary)
{
    public string AutomationId => "Week.Done." + Id.ToString("N");
}

/// <summary>One slipped task: its summary and why it slipped ("Due Tue 9 Dec · snoozed 4 times").</summary>
public sealed record SlippedRow(Guid Id, string Summary, string Detail, TaskUrgency Urgency = TaskUrgency.None);

/// <summary>One contact the owner owes: the name (<see cref="FullName"/> adds the address), "3 open · oldest 5 days",
/// and what a screen reader says.</summary>
public sealed record OwedRow(Guid ContactId, string Name, string FullName, int Open, string Detail)
{
    public string SpokenName => $"{FullName}, {Detail}. Shows their tasks";
    public string AutomationId => "Week.Owed." + ContactId.ToString("N");
}

/// <summary>A command that never blocks itself: holding an arrow key may press it many times, and only the last
/// press's week loads (see <see cref="WeekViewModel.StepAsync"/>).</summary>
public sealed class StepCommand(Action run, Func<bool> canRun) : System.Windows.Input.ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => canRun();
    public void Execute(object? parameter)
    {
        if (CanExecute(parameter)) run();
    }
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>One day's column in the wide week: what got done that day, the first <see cref="WeekViewModel.Shown"/> until
/// "and N more" is pressed.</summary>
public sealed class DoneDay : Observable
{
    private IReadOnlyList<DoneRow> _all = [];
    private bool _expanded, _today;

    public DoneDay(DateOnly date)
    {
        Date = date;
        ToggleCommand = new StepCommand(() => { _expanded = !_expanded; Fill(); }, () => true);
    }

    public DateOnly Date { get; }
    public ObservableCollection<DoneRow> Tasks { get; } = [];
    public StepCommand ToggleCommand { get; }

    public bool IsToday => _today;
    public string Header => _today ? "Today" : Date.ToString("ddd d", CultureInfo.InvariantCulture);
    private string LongDate => (_today ? "Today, " : "") + Date.ToString("dddd d MMMM", CultureInfo.InvariantCulture);
    public string SpokenName => $"{LongDate}, {(_all.Count == 0 ? "nothing" : _all.Count.ToString(CultureInfo.InvariantCulture))} done";
    public bool HasMore => _all.Count > WeekViewModel.Shown;
    public string MoreText => _expanded ? "Show fewer" : $"and {_all.Count - WeekViewModel.Shown} more";
    public string MoreSpokenName => $"{MoreText}, {LongDate}";
    public string AutomationId => "Week.Day." + Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    internal void Show(IReadOnlyList<DoneRow> all, bool today)
    {
        (_all, _today) = (all, today);
        Fill();
    }

    internal void Cut()
    {
        _expanded = false;
        Fill();
    }

    private void Fill()
    {
        var shown = _expanded ? _all : _all.Take(WeekViewModel.Shown).ToList();
        if (!Tasks.SequenceEqual(shown))
        {
            Tasks.Clear();
            foreach (var task in shown) Tasks.Add(task);
        }
        Raise(string.Empty);
    }
}

/// <summary>
/// "This week": what got done, what slipped and who the owner owes most, for seven local days (the rules are in
/// <see cref="WeeklyReview"/>). Read only; "Earlier" and "Later" step a week at a time, never past the current one and
/// never before the week of the oldest task. A contact opens All tasks filtered to them (<see cref="ContactRequested"/>);
/// "and N more" done tasks open All tasks with history on (<see cref="HistoryRequested"/>).
/// </summary>
public sealed class WeekViewModel : Observable
{
    /// <summary>How many done tasks and slipped tasks are listed before "and N more".</summary>
    public const int Shown = 5;

    private readonly CoreGateway _core;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _stepDelay;
    private readonly Func<IReadOnlySet<DayOfWeek>> _workdays;
    private CancellationTokenSource? _stepping;
    private int _weeksBack, _maxBack;
    private int _doneCount, _slippedCount;
    private ReviewWeek _week;
    private bool _loaded;
    private string? _status;
    private int _seq;

    /// <param name="stepDelay">How long a step waits for the next one before loading (default 150 ms).</param>
    /// <param name="workdays">Settings > Workdays, read at each load (default Monday to Friday).</param>
    public WeekViewModel(CoreGateway core, TimeProvider? clock = null, TimeSpan? stepDelay = null,
        Func<IReadOnlySet<DayOfWeek>>? workdays = null)
    {
        _workdays = workdays ?? (() => Workweek.Parse(Workweek.Default));
        _core = core;
        _clock = clock ?? TimeProvider.System;
        _stepDelay = stepDelay ?? TimeSpan.FromMilliseconds(150);
        EarlierCommand = new StepCommand(() => _ = StepAsync(1), () => CanGoEarlier);
        LaterCommand = new StepCommand(() => _ = StepAsync(-1), () => CanGoLater);
        HistoryCommand = new AsyncCommand(() => { HistoryRequested?.Invoke(); return Task.CompletedTask; });
        SummarizeForCopilotCommand = new AsyncCommand(() => { SummarizeForCopilotRequested?.Invoke(); return Task.CompletedTask; });
        RetryCommand = new AsyncCommand(ReadAsync, () => HasStatus);
        CloseCommand = new AsyncCommand(() => { Closed?.Invoke(); return Task.CompletedTask; });
        OpenContactCommand = new AsyncCommand(p =>
        {
            if (p is OwedRow row) ContactRequested?.Invoke(new ContactChoice(row.ContactId, row.Name, row.FullName, row.Open));
            return Task.CompletedTask;
        });
        OpenTaskCommand = new AsyncCommand(p =>
        {
            if (p is DoneRow done) DetailRequested?.Invoke(done.Id);
            else if (p is SlippedRow slipped) DetailRequested?.Invoke(slipped.Id);
            return Task.CompletedTask;
        });
    }

    public event Action? Closed;

    /// <summary>The owner picked a task in This week to inspect in Task detail.</summary>
    public event Action<Guid>? DetailRequested;

    /// <summary>The owner picked someone under "Who you owe".</summary>
    public event Action<ContactChoice>? ContactRequested;

    /// <summary>"and N more" done tasks: the owner wants All tasks with done and dropped tasks shown.</summary>
    public event Action? HistoryRequested;

    /// <summary>"Summarize for Copilot…" on the Done card: the App opens Export with done tasks of the last month as a Copilot prompt.</summary>
    public event Action? SummarizeForCopilotRequested;

    public StepCommand EarlierCommand { get; }
    public StepCommand LaterCommand { get; }
    public AsyncCommand HistoryCommand { get; }
    public AsyncCommand SummarizeForCopilotCommand { get; }
    public AsyncCommand RetryCommand { get; }
    public AsyncCommand CloseCommand { get; }
    public AsyncCommand OpenContactCommand { get; }
    public AsyncCommand OpenTaskCommand { get; }

    public ObservableCollection<DoneRow> Done { get; } = [];
    public ObservableCollection<SlippedRow> Slipped { get; } = [];
    public ObservableCollection<OwedRow> Owed { get; } = [];

    /// <summary>The wide layout's columns, oldest first: every workday, and a day off only with something done.</summary>
    public ObservableCollection<DoneDay> Days { get; } = [];

    public bool IsCurrentWeek => _weeksBack == 0;
    /// <summary>Earlier stops at the week of the oldest task; Earlier and Later are hidden while there is an error.</summary>
    public bool CanGoEarlier => !HasStatus && _weeksBack < _maxBack;
    public bool CanGoLater => !HasStatus && _weeksBack > 0;

    /// <summary>"This week", "Last week", "3 weeks ago".</summary>
    public string Title => _weeksBack switch { 0 => "This week", 1 => "Last week", var n => $"{n} weeks ago" };

    /// <summary>"8 – 14 Dec", or "28 Nov – 4 Dec" across months.</summary>
    public string Range
    {
        get
        {
            var (a, b) = (_week.First, _week.Last);
            var inv = CultureInfo.InvariantCulture;
            return a.Month == b.Month && a.Year == b.Year
                ? $"{a.Day} – {b.Day} {b.ToString("MMM", inv)}"
                : $"{a.Day} {a.ToString("MMM", inv)} – {b.Day} {b.ToString("MMM", inv)}";
        }
    }

    public int DoneCount => _doneCount;
    public int SlippedCount => _slippedCount;
    public int OwedCount => Owed.Count;

    /// <summary>"12 done", or "None yet".</summary>
    public string DoneText => _doneCount == 0 ? NoDoneText : $"{_doneCount} done";

    /// <summary>The date range is only shown with the numbers it belongs to.</summary>
    public bool ShowRange => HasSummary;

    public bool HasDone => Done.Count > 0;
    public bool NoDone => HasSummary && Done.Count == 0;
    public const string NoDoneText = "None yet";
    public bool HasMoreDone => _doneCount > Shown;
    public string MoreDoneText => $"and {_doneCount - Shown} more";

    public bool HasSlipped => Slipped.Count > 0;
    public bool NoSlipped => HasSummary && Slipped.Count == 0;
    public const string NoSlippedText = "None slipped";
    public bool HasMoreSlipped => _slippedCount > Shown;
    public string MoreSlippedText => $"and {_slippedCount - Shown} more";

    /// <summary>Only the current week has this section: who is waiting on the owner is a fact about now.</summary>
    public bool ShowOwed => HasSummary && IsCurrentWeek;
    public bool HasOwed => Owed.Count > 0;
    public bool NoOwed => ShowOwed && Owed.Count == 0;
    public const string NoOwedText = "All clear";

    public bool HasSummary => _loaded && !HasStatus;
    public string? Status { get => _status; private set { if (Set(ref _status, value)) Raise(nameof(HasStatus)); } }
    public bool HasStatus => !string.IsNullOrEmpty(_status);

    /// <summary>What a screen reader is told when a week has loaded or failed; null while loading.</summary>
    public string? Spoken
    {
        get
        {
            if (HasStatus) return Status;
            if (!HasSummary) return null;
            var done = _doneCount == 0 ? "None done" : $"{_doneCount} done";
            var slipped = _slippedCount == 0 ? "none slipped" : $"{_slippedCount} slipped";
            return $"{Title}, {Range}. {done}. {char.ToUpperInvariant(slipped[0])}{slipped[1..]}.";
        }
    }

    /// <summary>Opens on the current week.</summary>
    public Task LoadAsync()
    {
        _stepping?.Cancel();
        (_weeksBack, _maxBack, _loaded) = (0, 0, false);
        foreach (var day in Days) day.Cut(); // opened again
        return ReadAsync();
    }

    /// <summary>
    /// Moves a week back (+1) or forward (-1), within the first and the current week. The title moves at once; the
    /// numbers load once the steps stop for <c>stepDelay</c>, so holding a key loads only the last week.
    /// </summary>
    public async Task StepAsync(int by)
    {
        var to = Math.Clamp(_weeksBack + by, 0, _maxBack);
        if (to == _weeksBack) return;
        var previous = _stepping;
        var stepping = _stepping = new CancellationTokenSource();
        previous?.Cancel();
        previous?.Dispose();
        (_weeksBack, _loaded) = (to, false);
        _seq++; // a read for the week we left must not land
        Show();
        try { await Task.Delay(_stepDelay, stepping.Token); }
        catch (OperationCanceledException) { return; } // a later step loads instead
        await ReadAsync();
    }

    /// <summary>Reloads the week on show (after a task changed elsewhere). The latest call wins.</summary>
    public Task RefreshAsync() => _loaded || HasStatus ? ReadAsync() : Task.CompletedTask;

    private async Task ReadAsync()
    {
        var (seq, back) = (++_seq, _weeksBack);
        try
        {
            var (review, contacts) = await _core.RunAsync(s => (s.Review(back), s.ContactsWithKeys()));
            if (seq != _seq) return;
            var names = ContactNames.For(contacts);
            _week = review.Week;
            _doneCount = review.Done.Count;
            _slippedCount = review.Slipped.Count;
            Replace(Done, review.Done.Take(Shown).Select(t => new DoneRow(t.Id, t.Summary)));
            ShowDays(review);
            Replace(Slipped, review.Slipped.Take(Shown).Select(s => new SlippedRow(s.Task.Id, s.Task.Summary, Reason(s), TaskUrgencyClassifier.Of(s.Task, _clock))));
            Replace(Owed, review.Owed.Select(o => OwedRowFor(o, names, contacts)));
            (_maxBack, _loaded) = (review.MaxWeeksBack, true);
            Status = null;
        }
        catch (Exception ex)
        {
            UiLog.Error("week", ex);
            if (seq != _seq) return;
            Status = "Couldn't load your week.";
        }
        Show();
    }

    private void ShowDays(WeeklyReview review)
    {
        var done = review.Done.ToLookup(t => WeeklyReview.LocalDay(t.ClosedAt!.Value, _clock), t => new DoneRow(t.Id, t.Summary));
        var workdays = _workdays();
        var kept = Days.ToDictionary(d => d.Date); // a reload keeps the column, so what was opened in it stays open
        var dates = Enumerable.Range(0, ReviewWeek.Days).Select(review.Week.First.AddDays)
            .Where(d => workdays.Contains(d.DayOfWeek) || done.Contains(d));
        Replace(Days, dates.Select(d => kept.GetValueOrDefault(d) ?? new DoneDay(d)).ToList());
        var today = WeeklyReview.LocalDay(_clock.GetUtcNow(), _clock);
        foreach (var day in Days) day.Show(done[day.Date].ToList(), day.Date == today);
    }

    private static OwedRow OwedRowFor(OwedContact o, IReadOnlyDictionary<Guid, string> names, IReadOnlyList<ContactWithKeys> contacts)
    {
        var name = names.GetValueOrDefault(o.ContactId, "Someone");
        // As the All tasks menu names it, so its chip reads the same: "Name · address".
        var address = contacts.FirstOrDefault(c => c.Contact.Id == o.ContactId)?.Address;
        var full = address is not null && !name.Contains(address, StringComparison.Ordinal) ? $"{name} · {address}" : name;
        return new OwedRow(o.ContactId, name, full, o.Open, $"{o.Open} open · oldest {Age(o.OldestDays)}");
    }

    private string Reason(SlippedTask s)
    {
        var parts = new List<string>();
        if (s.DueMissed && s.Task.DueAt is { } due)
        {
            var local = TimeZoneInfo.ConvertTime(due, _clock.LocalTimeZone);
            parts.Add($"Due {local.ToString("ddd d MMM", CultureInfo.InvariantCulture)}");
        }
        if (s.OftenSnoozed) parts.Add(parts.Count == 0 ? $"Snoozed {s.Snoozes} times" : $"snoozed {s.Snoozes} times");
        return string.Join(" · ", parts);
    }

    private static string Age(int days) => days switch { 0 => "today", 1 => "1 day", var n => $"{n} days" };

    private static void Replace<T>(ObservableCollection<T> to, IEnumerable<T> items)
    {
        var list = items.ToList();
        if (to.SequenceEqual(list)) return;
        to.Clear();
        foreach (var item in list) to.Add(item);
    }

    private void Show()
    {
        Raise(string.Empty);
        EarlierCommand.RaiseCanExecuteChanged();
        LaterCommand.RaiseCanExecuteChanged();
        RetryCommand.RaiseCanExecuteChanged();
    }
}
