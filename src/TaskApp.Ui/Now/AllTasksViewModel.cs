using System.Collections.ObjectModel;
using System.Globalization;
using TaskApp.Core;
using TaskApp.Ui.Contacts;

namespace TaskApp.Ui.Now;

/// <summary>One row of the full list.</summary>
public sealed record TaskRow(Guid Id, string Summary, string Explanation)
{
    /// <summary>"Outlook", "Teams", "Meeting"...: where the task came from; null when unknown.</summary>
    public string? SourceLabel { get; init; }

    /// <summary>The muted line under the title: the source first, then the explanation.</summary>
    public string Meta => TaskText.WithSource(SourceLabel, Explanation);

    /// <summary>The mail an open row's button shows in Outlook; null (no button) for captures, Teams, history and when
    /// Outlook can't be asked.</summary>
    public string? MailId { get; init; }
    public bool HasMail => MailId is not null;

    /// <summary>"You replied on this thread today · 10:42" while the offer to close on a reply shows; null otherwise.
    /// "Not yet" goes with it.</summary>
    public string? ReplyLine { get; init; }
    public bool HasReply => ReplyLine is not null;

    /// <summary>The sent mail "Show my reply" opens; null (no link) with no reply offer, or when Outlook can't be asked.</summary>
    public string? ReplyId { get; init; }
    public bool HasReplyMail => ReplyId is { Length: > 0 };

    /// <summary>The link label: "Open reply" for an incoming reply on a waiting row, "Show my reply" for the owner's own sent reply.</summary>
    public string ShowReplyLabel => IsWaiting ? "Open reply" : "Show my reply";

    /// <summary>The link's accessible name: which task's reply it opens.</summary>
    public string ShowReplyName => IsWaiting
        ? $"Open reply for {Summary} in Outlook"
        : $"Show my reply for {Summary} in Outlook";

    /// <summary>The "Not yet" button's accessible name: which task's offer it hides.</summary>
    public string NotYetName => $"Not yet: hide the reply offer for {Summary}";

    /// <summary>The button's accessible name: which task's mail it opens.</summary>
    public string OpenName => $"Open the mail for {Summary} in Outlook";

    /// <summary>A "Waiting on" row (docs/SENT-ITEMS.md, F7): the buttons are Chase, Still waiting, Done and Drop.</summary>
    public bool IsWaiting { get; init; }

    /// <summary>The sent mail "Chase" opens; null (no link) when Outlook can't be asked.</summary>
    public string? ChaseId { get; init; }
    public bool HasChase => ChaseId is { Length: > 0 };
    public string ChaseName => $"Open sent email for {Summary} in Outlook";
    public string OpenLatestName => $"Open latest in thread for {Summary}";
    public string StillWaitingName => $"Still waiting on {Summary}: ask again in two working days";
    public string DoneName => $"Done waiting on {Summary}";
    public string DropName => $"Drop {Summary}: stop waiting";

    /// <summary>The Done button's accessible name on an open row you owe (a waiting row's is <see cref="DoneName"/>).</summary>
    public string MarkDoneName => $"Mark {Summary} done";

    /// <summary>The "Details" button's accessible name: which task's page it opens.</summary>
    public string DetailsName => $"Details for {Summary}";

    /// <summary>Someone chased after the owner last acted (<see cref="TaskItem.ChasedSinceTouched"/>): shows the amber "Asked again" badge.</summary>
    public bool IsAskedAgain { get; init; }

    /// <summary>What a screen reader hears for the badge ("Asked again by Sam, today").</summary>
    public string? AskedAgainSpoken { get; init; }

    /// <summary>Visual urgency level based on due date or time elapsed since the ask.</summary>
    public TaskUrgency Urgency { get; init; }

    /// <summary>A done task (history rows): green bar and "Done" pill, muted text. False for open rows.</summary>
    public bool IsDone { get; init; }

    /// <summary>A dropped or "Not for me" task (history rows): muted rose bar and pill, muted text. False for open rows.</summary>
    public bool IsDropped { get; init; }

    /// <summary>The pill: "Done", "Dropped" or "Not for me"; null for an open row.</summary>
    public string? ClosedLabel { get; init; }

    /// <summary>Optional user-defined category name shown as a subtle badge on the row; null when uncategorized.</summary>
    public string? CategoryName { get; init; }
    public bool HasCategory => CategoryName is { Length: > 0 };
    public string CategorySpoken => HasCategory ? $"Category {CategoryName}" : string.Empty;

    public bool IsClosedRow => IsDone || IsDropped;

    /// <summary>What the left bar's style reads: "Done", "Dropped", or "" (open row: the urgency bar shows instead).</summary>
    public string ClosedKind => IsDone ? "Done" : IsDropped ? "Dropped" : string.Empty;

    /// <summary>Marks the row with a closed task's state.</summary>
    internal TaskRow Closed(TaskItem task)
    {
        var mark = ClosedMark.Of(task);
        return this with { IsDone = mark.IsDone, IsDropped = mark.IsDropped, ClosedLabel = mark.Label };
    }
}

/// <summary>One contact in the filter menu.</summary>
/// <param name="FullName">The name with the address, for the tooltip and screen readers (the menu may trim it).</param>
/// <param name="Count">The active tasks the owner owes this contact.</param>
/// <param name="Waiting">The open tasks the owner waits on them for (F7); 0 with waiting off.</param>
public sealed record ContactChoice(Guid Id, string Name, string FullName, int Count, int Waiting = 0)
{
    /// <summary>What the menu shows beside the name: "3", "3 · 1 waiting", or "1 waiting" for someone only waited on.</summary>
    public string CountText => Waiting == 0 ? Count.ToString() : Count == 0 ? $"{Waiting} waiting" : $"{Count} · {Waiting} waiting";

    public string SpokenName
    {
        get
        {
            var active = Count == 1 ? "1 active task" : $"{Count} active tasks";
            return Waiting == 0 ? $"{FullName}, {active}"
                : Count == 0 ? $"{FullName}, {Waiting} waiting on them"
                : $"{FullName}, {active}, {Waiting} waiting on them";
        }
    }
}

/// <summary>One weight chip.</summary>
public sealed class WeightChoice(double value, string idPrefix = "AllTasks.Weight.") : Observable
{
    private bool _selected;

    public double Value { get; } = value;
    public string Label => "×" + Value.ToString("0.##", CultureInfo.InvariantCulture);
    public string SpokenName => $"Weight {Value.ToString("0.##", CultureInfo.InvariantCulture)} times";
    public string AutomationId => idPrefix + Value.ToString("0.##", CultureInfo.InvariantCulture);

    public bool IsSelected
    {
        get => _selected;
        // Raised even when unchanged: a click checks the radio button itself, and this puts it back if saving failed.
        set
        {
            _selected = value;
            Raise(nameof(IsSelected));
        }
    }
}

/// <summary>The full list behind "All tasks": every active task, ranked, optionally one contact's, and that
/// contact's weight. A search box narrows it (open tasks by text and contact), and "Include done and dropped" adds
/// the history below it, newest closed first, a page at a time.</summary>
public sealed partial class AllTasksViewModel : Observable
{
    public const string ContactGoneText = "That contact no longer exists.";

    /// <summary>How many closed tasks show before "Show more", and how many each press adds.</summary>
    public const int HistoryPage = 200;

    /// <summary>How long typing must pause before the list searches.</summary>
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(250);

    private readonly CoreGateway _core;
    private readonly Func<bool> _quickWinsFirst;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _debounce;
    private CancellationTokenSource? _typing;
    private string _search = string.Empty;
    private bool _history;
    private bool _askedAgainOnly;
    private List<TaskRow> _openRows = [];
    private int _historyLimit = HistoryPage;
    private bool _historyMore;
    private int _refresh;
    private bool _loaded;
    private Guid? _contactId;
    private string _contactName = string.Empty;
    private string _contactFullName = string.Empty;
    private Guid? _categoryId;
    private string _categoryName = string.Empty;
    private bool _isAddingCategory;
    private string _newCategoryName = string.Empty;
    private string? _categoryError;
    private string? _loadError;
    private string? _saveError;
    private IMailOpener? _opener;
    private IMailOpener? _replyOpener;

    public AllTasksViewModel(
        CoreGateway core, Func<bool>? quickWinsFirst = null, TimeProvider? clock = null, TimeSpan? debounce = null)
    {
        _core = core;
        _quickWinsFirst = quickWinsFirst ?? (() => false);
        _clock = clock ?? TimeProvider.System;
        _debounce = debounce ?? DefaultDebounce;
        Waiting = new WaitingActions(core, RefreshAsync, id => Rows.Any(r => r.Id == id) || WaitingRows.Any(r => r.Id == id) || OwnWaitingRows.Any(r => r.Id == id) || AskedAgainRows.Any(r => r.Id == id), "all tasks");
        // What the actions say (an Undo, an error, the open line) reads through this page's own properties.
        Waiting.PropertyChanged += (_, _) => Raise(string.Empty);
        ClearSearchCommand = new AsyncCommand(() => SetSearchAsync(string.Empty), () => HasSearch);
        ShowMoreCommand = new AsyncCommand(() =>
        {
            _historyLimit += HistoryPage;
            return RefreshAsync();
        });
        CloseCommand = new AsyncCommand(() => { Closed?.Invoke(); return Task.CompletedTask; });
        ClearCommand = new AsyncCommand(() =>
        {
            _saveError = null;
            Waiting.ClearError();
            return ShowContact(null);
        });
        SetWeightCommand = new AsyncCommand(p => SetWeight(p as WeightChoice));
        ToggleAskedAgainFilterCommand = new AsyncCommand(() => { AskedAgainOnly = !AskedAgainOnly; return Task.CompletedTask; });
        ContactsCommand = new AsyncCommand(() => { ContactsRequested?.Invoke(); return Task.CompletedTask; });
        ClearCategoryCommand = new AsyncCommand(() => ChooseCategoryAsync(null));
        ManageCategoriesCommand = new AsyncCommand(() => { ManageCategoriesRequested?.Invoke(); return Task.CompletedTask; });
        AddCategoryCommand = new AsyncCommand(AddCategoryAsync, () => !string.IsNullOrWhiteSpace(_newCategoryName));
        CancelAddCategoryCommand = new AsyncCommand(() => { IsAddingCategory = false; return Task.CompletedTask; });
        OpenInOutlookCommand = new AsyncCommand(p => OpenInOutlook(p as TaskRow));
        OpenDetailCommand = new AsyncCommand(p =>
        {
            if (p is TaskRow row) DetailRequested?.Invoke(row.Id);
            return Task.CompletedTask;
        });
    }

    /// <summary>A row's "Details" (open or closed): the view shows that task's page.</summary>
    public event Action<Guid>? DetailRequested;

    /// <summary>Parameter: the <see cref="TaskRow"/>.</summary>
    public AsyncCommand OpenDetailCommand { get; }

    /// <summary>Wires "Open in Outlook" on open rows (set once sync exists, before the list loads). Null: no buttons.</summary>
    public void UseMailOpener(IMailOpener? opener, IMailOpener? replyOpener = null)
    {
        _opener = opener;
        _replyOpener = replyOpener ?? opener; // a fake-mail run gives its own, so "Show my reply" can be tested
        Waiting.UseOpener(_replyOpener);
    }

    /// <summary>Parameter: the <see cref="TaskRow"/>.</summary>
    public AsyncCommand OpenInOutlookCommand { get; }

    /// <summary>A row's "Show my reply" / "Open reply": opens the reply mail by its entry id. Parameter: the <see cref="TaskRow"/>.</summary>
    public AsyncCommand ShowReplyCommand => Waiting.ShowReplyCommand;

    /// <summary>The "Waiting on" rows' actions (Chase, Still waiting, Done, Drop, Not yet, Undo), shared with the contacts page.</summary>
    public WaitingActions Waiting { get; }

    /// <summary>A row's "Not yet" on the reply line: hides that offer for good. Parameter: the <see cref="TaskRow"/>.</summary>
    public AsyncCommand NotYetCommand => Waiting.NotYetCommand;

    /// <summary>A "Waiting on" row's Open sent email: opens the sent mail the ask was in. Parameter: the <see cref="TaskRow"/>.</summary>
    public AsyncCommand ChaseCommand => Waiting.ChaseCommand;

    /// <summary>A "Waiting on" row's Latest in thread: opens the newest mail in the ask's conversation. Parameter: the <see cref="TaskRow"/>.</summary>
    public AsyncCommand OpenLatestWaitingCommand => Waiting.OpenLatestCommand;

    /// <summary>Still waiting: the next chase moves two working days on. Parameter: the <see cref="TaskRow"/>.</summary>
    public AsyncCommand StillWaitingCommand => Waiting.StillWaitingCommand;

    /// <summary>Done and Drop on a waiting row (their Undo is <see cref="UndoCommand"/>). Parameter: the <see cref="TaskRow"/>.</summary>
    public AsyncCommand DoneWaitingCommand => Waiting.DoneCommand;
    public AsyncCommand DropWaitingCommand => Waiting.DropCommand;

    /// <summary>Done on an open row you owe (the main list and your own "Waiting on someone" tasks): the same
    /// <c>TaskService.Done</c> as Done on Now, so the timeline gets the same entry, and the same Undo
    /// (<see cref="UndoCommand"/>). The row leaves the list on the refresh that follows; with the history on it shows
    /// there. Parameter: the <see cref="TaskRow"/>.</summary>
    public AsyncCommand DoneCommand => Waiting.DoneCommand;

    /// <summary>"Done · Undo": puts the last Done, Drop or Still waiting on a row back. Closed waiting
    /// tasks are searched in the history too, but an Undo is quicker; it stays until the next action or until the list is
    /// opened again (nothing in this list ticks a clock).</summary>
    public AsyncCommand UndoCommand => Waiting.UndoCommand;
    public bool HasUndo => Waiting.HasUndo;
    public string UndoText => Waiting.UndoText;

    /// <summary>"Waiting on": the tasks the owner asked others to do, by when they come back. The contact filter and the
    /// search narrow it as they do the owed rows (a search also finds snoozed ones); empty with waiting off.</summary>
    public ObservableCollection<TaskRow> WaitingRows { get; } = [];

    /// <summary>The owner's own tasks marked "Waiting on someone" (task page status,
    /// <see cref="TaskProgress.Waiting"/>). They leave the main list for this one, below <see cref="WaitingRows"/>, in the
    /// order the main list had them (the ranker's, or a search's); a new mail that clears the status puts a task back in
    /// the main list on the next refresh. Rows are ordinary owed rows (Details, Open in Outlook), not Chase rows.
    /// Shown with waiting tracking off too: the status is the owner's own.</summary>
    public ObservableCollection<TaskRow> OwnWaitingRows { get; } = [];

    /// <summary>"Asked again": open tasks with <see cref="TaskItem.ChasedSinceTouched"/>, newest chase first. A view over the
    /// open list (they also stay in <see cref="Rows"/>).</summary>
    public ObservableCollection<TaskRow> AskedAgainRows { get; } = [];

    /// <summary>A quiet line naming the task whose mail couldn't be opened; empty otherwise. Cleared by the next try,
    /// when that task leaves the list (another filter or search), or when the list is opened again. A refresh that
    /// still lists the task keeps it.</summary>
    public string? OpenMessage => Waiting.OpenMessage;
    public bool HasOpenMessage => Waiting.HasOpenMessage;

    private async Task OpenInOutlook(TaskRow? row)
    {
        if (_opener is not { } opener || row?.MailId is not { } id) return;
        await Waiting.OpenMailAsync(opener, row, id, "all tasks");
    }

    /// <summary>The screen's Back (and Esc) was used.</summary>
    public event Action? Closed;

    public AsyncCommand CloseCommand { get; }

    /// <summary>The menu's way to the contacts page.</summary>
    public event Action? ContactsRequested;

    public AsyncCommand ContactsCommand { get; }

    /// <summary>The Categories menu's way to Settings &gt; Categories.</summary>
    public event Action? ManageCategoriesRequested;

    public AsyncCommand ClearCategoryCommand { get; }
    public AsyncCommand ManageCategoriesCommand { get; }
    public AsyncCommand AddCategoryCommand { get; }
    public AsyncCommand CancelAddCategoryCommand { get; }

    /// <summary>The chip's clear: back to everyone.</summary>
    public AsyncCommand ClearCommand { get; }

    /// <summary>Parameter: one of <see cref="Weights"/>.</summary>
    public AsyncCommand SetWeightCommand { get; }

    /// <summary>Toggles filtering All tasks to only chased tasks.</summary>
    public AsyncCommand ToggleAskedAgainFilterCommand { get; }

    /// <summary>True while the "Asked again (N)" filter chip is active on All tasks.</summary>
    public bool AskedAgainOnly
    {
        get => _askedAgainOnly;
        set
        {
            if (_askedAgainOnly == value) return;
            _askedAgainOnly = value;
            ApplyAskedAgainFilter();
        }
    }

    private void ApplyAskedAgainFilter()
    {
        Fill(Rows, _askedAgainOnly ? [.. AskedAgainRows] : _openRows);
        if (_loaded) FillListRows((_contactId, _categoryId, _search, _askedAgainOnly));
        Raise(string.Empty);
    }

    /// <summary>The search box's clear button (and Esc in the box).</summary>
    public AsyncCommand ClearSearchCommand { get; }

    /// <summary>"Show more" under the history.</summary>
    public AsyncCommand ShowMoreCommand { get; }

    public ObservableCollection<TaskRow> Rows { get; } = [];

    /// <summary>Done and dropped tasks, newest closed first. Empty unless <see cref="IncludeHistory"/>.</summary>
    public ObservableCollection<TaskRow> HistoryRows { get; } = [];

    /// <summary>What the owner typed. Setting it searches after a short pause, so typing never waits on the database.</summary>
    public string SearchText
    {
        get => _search;
        set => _ = SetSearchAsync(value);
    }

    public bool HasSearch => _search.Trim().Length > 0;

    /// <summary>Add done and dropped tasks below the open ones.</summary>
    public bool IncludeHistory
    {
        get => _history;
        set => _ = SetHistoryAsync(value);
    }

    public bool HasHistoryRows => HistoryRows.Count > 0;
    public bool HasMoreHistory => ShowHistory && _historyMore;

    /// <summary>The history's own heading and empty line show once the first page has loaded, on the Tasks tab (closed waiting
    /// tasks are in it too).</summary>
    public bool ShowHistory => _history && _loaded && _tab == AllTasksTab.Tasks;

    public bool HistoryIsEmpty => ShowHistory && HistoryRows.Count == 0;

    public string HistoryEmptyText => HasSearch ? $"No done or dropped tasks match {Quoted}." : "No done or dropped tasks yet.";

    /// <summary>Sets the search text and refreshes after the pause (at once when cleared). The latest text wins: a call
    /// that a newer one overtook returns without searching.</summary>
    public async Task SetSearchAsync(string? text)
    {
        text ??= string.Empty;
        if (text == _search) return;
        _search = text;
        _historyLimit = HistoryPage;
        Raise(nameof(SearchText));
        Raise(nameof(HasSearch));
        ClearSearchCommand.RaiseCanExecuteChanged();
        var previous = _typing;
        var typing = _typing = new CancellationTokenSource();
        previous?.Cancel();
        previous?.Dispose();
        try
        {
            if (HasSearch) await Task.Delay(_debounce, typing.Token);
        }
        catch (OperationCanceledException)
        {
            return; // typed again meanwhile
        }
        await RefreshAsync();
    }

    /// <summary>Turns the history on or off and refreshes.</summary>
    public Task SetHistoryAsync(bool on)
    {
        if (on == _history) return Task.CompletedTask;
        (_history, _historyLimit) = (on, HistoryPage);
        Raise(nameof(IncludeHistory));
        return RefreshAsync();
    }

    private string Quoted
    {
        get
        {
            var text = string.Join(' ', _search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return "\u201c" + (text.Length > 40 ? text[..40] + "…" : text) + "\u201d";
        }
    }

    /// <summary>Contacts with active tasks, most first: the filter menu.</summary>
    public IReadOnlyList<ContactChoice> Contacts { get; private set; } = [];

    /// <summary>User-defined categories, ordered by name: the category filter menu.</summary>
    public IReadOnlyList<TaskCategory> Categories { get; private set; } = [];

    public Guid? CategoryId => _categoryId;
    public string CategoryName => _categoryName;
    public bool IsCategoryFiltered => _categoryId is not null;
    public bool IsAllCategories => !IsCategoryFiltered;

    public bool IsAddingCategory
    {
        get => _isAddingCategory;
        set
        {
            if (!Set(ref _isAddingCategory, value)) return;
            if (!value) { _newCategoryName = string.Empty; SetCategoryError(null); Raise(nameof(NewCategoryName)); }
            AddCategoryCommand.RaiseCanExecuteChanged();
        }
    }

    public string NewCategoryName
    {
        get => _newCategoryName;
        set { if (!Set(ref _newCategoryName, value ?? string.Empty)) return; SetCategoryError(null); AddCategoryCommand.RaiseCanExecuteChanged(); }
    }

    public string? CategoryError => _categoryError;
    public bool HasCategoryError => _categoryError is not null;
    private void SetCategoryError(string? err) { if (Set(ref _categoryError, err, nameof(CategoryError))) Raise(nameof(HasCategoryError)); }

    /// <summary>The same five objects for the view's life, so a refresh never takes keyboard focus from a chip.</summary>
    public IReadOnlyList<WeightChoice> Weights { get; } = [.. TaskService.ContactWeights.Select(w => new WeightChoice(w))];

    public Guid? ContactId => _contactId;
    public string ContactName => _contactName;
    public string ContactFullName => _contactFullName;
    public bool IsFiltered => _contactId is not null;
    public bool IsEveryone => !IsFiltered;

    public bool IsEmpty => _loaded && (_tab == AllTasksTab.Waiting ? WaitingCount == 0 : Rows.Count == 0);
    public string EmptyText =>
        _tab == AllTasksTab.Waiting
            ? HasSearch ? $"Nothing waiting matches {Quoted}." : IsFiltered ? $"Nothing waiting on {_contactName}{InCategory}." : IsCategoryFiltered ? $"Nothing waiting in {_categoryName}." : "Nothing waiting on an answer."
        : _askedAgainOnly
            ? HasSearch ? $"Nothing asked again matches {Quoted}." : IsFiltered ? $"Nothing asked again from {_contactName}{InCategory}." : IsCategoryFiltered ? $"Nothing asked again in {_categoryName}." : "Nothing asked again."
        : HasSearch
            ? (_history ? "No open tasks" : "Nothing") + (IsFiltered ? $" from {_contactName}" : "") + InCategory + $" match{(_history ? "" : "es")} {Quoted}." +
              (_history ? "" : " Turn on Include done and dropped to search those too.")
            : IsFiltered ? $"Nothing active from {_contactName}{InCategory}." : IsCategoryFiltered ? $"No active tasks in {_categoryName}." : "No active tasks.";

    private string InCategory => IsCategoryFiltered ? $" in {_categoryName}" : string.Empty;

    /// <summary>What a screen reader announces when the list changes: the empty line, or with a search how many it found.
    /// Null when there is nothing to say (no search and rows showing).</summary>
    public string? ResultSpoken
    {
        get
        {
            if (!_loaded) return null;
            if (!HasSearch) return IsEmpty ? EmptyText : HistoryIsEmpty ? HistoryEmptyText : null;
            var open = _tab == AllTasksTab.Waiting ? WaitingCount : Rows.Count;
            var parts = new List<string> { open > 0 ? $"{open} open {(open == 1 ? "task" : "tasks")} found" : EmptyText };
            if (ShowHistory)
                parts.Add(HistoryRows.Count == 0
                    ? HistoryEmptyText
                    : $"{HistoryRows.Count} done or dropped {(HasMoreHistory ? "shown, more available" : "found")}");
            return string.Join(" ", parts);
        }
    }

    /// <summary>The search box's Esc: empties the box and returns true, or returns false when it is already empty so the
    /// key goes on to its usual job (back to Now).</summary>
    public bool EscapeInSearch(string boxText)
    {
        if (boxText.Length == 0) return false;
        _ = SetSearchAsync(string.Empty);
        return true;
    }

    public string? Status => _saveError ?? Waiting.SaveError ?? _loadError;
    public bool HasStatus => Status is not null;

    /// <summary>Opens the list unfiltered.</summary>
    public Task OpenAsync()
    {
        _saveError = null;
        Waiting.Reset();
        // A fresh page: no search left from last time.
        _typing?.Cancel();
        (_search, _history, _historyLimit, _askedAgainOnly) = (string.Empty, false, HistoryPage, false);
        (_categoryId, _categoryName, _isAddingCategory, _newCategoryName, _categoryError) = (null, string.Empty, false, string.Empty, null);
        _openRows = [];
        ResetTabs(); // opens on Tasks
        HistoryRows.Clear();
        CancelPause();
        _selectedId = null; // and the top row selected
        return ShowContact(null);
    }

    /// <summary>A contact picked from the menu.</summary>
    public Task ChooseAsync(ContactChoice choice)
    {
        _saveError = null;
        Waiting.ClearError();
        return ShowContact(choice);
    }

    /// <summary>Filters All tasks by one category, or clears the filter when <paramref name="categoryId"/> is null.</summary>
    public Task ChooseCategoryAsync(Guid? categoryId)
    {
        _saveError = null;
        Waiting.ClearError();
        (_categoryId, _categoryName, _loaded) = (categoryId, Categories.FirstOrDefault(c => c.Id == categoryId)?.Name ?? string.Empty, false);
        ResetRows();
        Raise(string.Empty);
        return RefreshAsync();
    }

    private void ResetRows()
    {
        Rows.Clear(); _openRows = []; WaitingRows.Clear(); OwnWaitingRows.Clear(); AskedAgainRows.Clear();
        ClearListRows(); ClearHistory();
    }

    private async Task AddCategoryAsync()
    {
        var name = _newCategoryName;
        SetCategoryError(null);
        try { await _core.ActAsync(s => s.AddCategory(name)); IsAddingCategory = false; await RefreshAsync(); }
        catch (InvalidOperationException ex) { SetCategoryError(ex.Message); }
        catch (Exception ex) { UiLog.Error("all tasks add category", ex); SetCategoryError(NowViewModel.SaveErrorText); }
    }

    /// <summary>A contact was merged away (<paramref name="to"/> is the one kept), undone or deleted
    /// (<paramref name="to"/> is null): a filter on <paramref name="from"/> follows it, or clears.</summary>
    public Task MoveFilterAsync(Guid from, Guid? to)
    {
        if (_contactId != from) return Task.CompletedTask;
        if (to is not { } kept) return ShowContact(null);
        // The name and weight come from the next refresh, which looks the contact up even with nothing active.
        (_contactId, _contactName, _contactFullName, _loaded) = (kept, string.Empty, string.Empty, false);
        Rows.Clear();
        _openRows = [];
        WaitingRows.Clear();
        OwnWaitingRows.Clear();
        AskedAgainRows.Clear();
        ClearListRows();
        ClearHistory();
        Select(null);
        Raise(string.Empty);
        return RefreshAsync();
    }

    private Task ShowContact(ContactChoice? contact)
    {
        (_contactId, _contactName, _contactFullName, _loaded) =
            (contact?.Id, contact?.Name ?? string.Empty, contact?.FullName ?? string.Empty, false);
        Rows.Clear(); // never the last filter's rows or weight under a new name
        _openRows = [];
        WaitingRows.Clear();
        OwnWaitingRows.Clear();
        AskedAgainRows.Clear();
        ClearListRows();
        ClearHistory();
        Select(null);
        Raise(string.Empty);
        return RefreshAsync();
    }

    /// <summary>Reloads the list and the menu. The latest call wins.</summary>
    public async Task RefreshAsync()
    {
        var seq = ++_refresh;
        var (contactId, categoryId, quick, text, history, limit) = (_contactId, _categoryId, _quickWinsFirst(), _search, _history, _historyLimit);
        var searching = TaskSearch.Words(text).Count > 0;
        try
        {
            var (ranked, askedAgainHits, counts, everyone, closed, offers, waiting, tracking, categories, activeCat) = await _core.RunAsync(s =>
            {
                var cats = s.ListCategories();
                var effCat = categoryId is { } cid && cats.Any(c => c.Id == cid) ? cid : (Guid?)null;
                // As on Now: "Quick wins first" with none left keeps the usual order.
                var energyLow = quick && s.RankActive().Any(r => r.Item.Effort == Effort.Quick && r.Item.Progress != TaskProgress.Waiting);
                var open = s.SearchOpen(searching ? text : null, contactId, energyLow, effCat);
                // Active tasks first (ranked), then snoozed owed tasks ordered by wake time, urgency and summary;
                // a search also includes unsorted (New) tasks.
                var hits = searching
                    ? open
                    : open.Where(h => h.Item.State == TaskState.Active)
                        .Concat(open.Where(h => h.Item.State == TaskState.Snoozed)
                            .OrderBy(h => h.Item.SnoozedUntil ?? DateTimeOffset.MaxValue)
                            .ThenByDescending(h => TaskUrgencyClassifier.Of(h.Item, _clock))
                            .ThenBy(h => h.Item.Summary, StringComparer.CurrentCultureIgnoreCase)
                            .ThenBy(h => h.Item.Id))
                        .ToList();
                // "Asked again" includes any open task (including New tasks after Done) asked again since the owner's last action.
                var askedAgain = open.Where(h => h.Item.AskedAgain).ToList();
                var closed = history ? s.SearchClosed(text, contactId, limit, categoryId: effCat) : null;
                // The same filter and search as the owed rows; all empty with waiting off.
                var waiting = searching
                    ? s.SearchWaiting(text, contactId, effCat)
                    : (contactId is { } who ? s.RankWaiting(who) : s.RankWaiting())
                        .Where(r => effCat is null || r.Item.CategoryId == effCat)
                        .Select(r => new SearchHit(r.Item, r.Explanation)).ToList();
                var offers = hits.Concat(askedAgain).Select(h => h.Item).Concat(waiting.Select(w => w.Item))
                    .DistinctBy(t => t.Id)
                    .Select(t => (t.Id, Offer: ReplyOffer.For(s, t, _clock)))
                    .Where(o => o.Offer is not null).ToDictionary(o => o.Id, o => o.Offer!);
                return (hits, askedAgain, s.ActiveTasksByContact(), s.ContactsWithKeys(), closed, offers, waiting, s.Options.TrackWaiting, cats, effCat);
            });
            if (seq != _refresh) return;
            _loadError = null;
            _loaded = true;
            Categories = categories;
            if (activeCat is null && _categoryId is not null) (_categoryId, _categoryName) = (null, string.Empty);
            else if (activeCat is { } chosenCat) _categoryName = categories.First(c => c.Id == chosenCat).Name;
            var catNames = categories.ToDictionary(c => c.Id, c => c.Name);
            string? CatOf(TaskItem t) => t.CategoryId is { } cid ? catNames.GetValueOrDefault(cid) : null;
            Contacts = Choices(counts, ContactNames.For(everyone), tracking);
            // A contact with nothing left active drops out of the counts: keep its name and weight as last seen.
            if (counts.FirstOrDefault(c => c.Contact.Id == contactId) is { } chosen)
            {
                var listed = Contacts.First(c => c.Id == contactId);
                (_contactName, _contactFullName) = (listed.Name, listed.FullName);
                Select(chosen.Contact.Weight ?? 1);
            }
            else if (_contactName.Length == 0 && everyone.FirstOrDefault(c => c.Contact.Id == contactId) is { } known)
            {
                // A filter moved here by a merge: the kept contact may have nothing active.
                _contactName = _contactFullName = ContactNames.For(everyone)[known.Contact.Id];
                Select(known.Contact.Weight ?? 1);
            }
            var contactsById = everyone.ToDictionary(c => c.Contact.Id, c => c.Contact);
            TaskRow OwedRow(SearchHit h)
            {
                var offer = offers.GetValueOrDefault(h.Item.Id);
                var why = h.Explanation ?? OpenState(h.Item);
                var chased = h.Item.AskedAgain;
                return new TaskRow(h.Item.Id, h.Item.Summary, TaskText.ListMeta(offer is null ? why : ReplyOffer.WithoutExplanation(why), h.Item.Progress))
                {
                    MailId = _opener is null ? null : TaskMail.IdOf(h.Item),
                    ReplyLine = offer?.Line,
                    ReplyId = _replyOpener is null ? null : offer?.ReplyId,
                    IsAskedAgain = chased,
                    AskedAgainSpoken = chased ? TaskText.AskedAgainSpoken(h.Item, TaskText.RequesterOf(h.Item, contactsById), _clock) : null,
                    Urgency = TaskUrgencyClassifier.Of(h.Item, _clock),
                    CategoryName = CatOf(h.Item),
                    SourceLabel = TaskText.SourceLabel(h.Item.SourceKind),
                };
            }
            // "Asked again": open tasks asked again since the owner's last action, newest first.
            var askedAgainOrdered = askedAgainHits
                .OrderByDescending(h => h.Item.AskedAgainAt).ThenBy(h => h.Item.Id).Select(OwedRow).ToList();
            Fill(AskedAgainRows, askedAgainOrdered);
            // Float chased open tasks (newest chase first) to the top of All tasks, followed by remaining open tasks in their existing order.
            var chasedOpen = askedAgainHits
                .Where(h => h.Item.Progress != TaskProgress.Waiting)
                .OrderByDescending(h => h.Item.AskedAgainAt).ThenBy(h => h.Item.Id)
                .Select(OwedRow).ToList();
            var chasedIds = chasedOpen.Select(r => r.Id).ToHashSet();
            _openRows = [.. chasedOpen, .. ranked.Where(h => h.Item.Progress != TaskProgress.Waiting && !chasedIds.Contains(h.Item.Id)).Select(OwedRow)];
            // The owner's own "Waiting on someone" tasks move down to the "Waiting on" section; the rest stay in the list.
            Fill(Rows, _askedAgainOnly ? [.. AskedAgainRows] : _openRows);
            Fill(OwnWaitingRows, ranked.Where(h => h.Item.Progress == TaskProgress.Waiting).Select(OwedRow).ToList());
            Fill(WaitingRows, waiting.Select(w =>
                Waiting.Row(w.Item, w.Explanation ?? OpenState(w.Item), offers.GetValueOrDefault(w.Item.Id),
                    TaskUrgencyClassifier.Of(w.Item, _clock)) with { CategoryName = CatOf(w.Item), SourceLabel = TaskText.SourceLabel(w.Item.SourceKind) }).ToList());
            Waiting.Prune();
            Fill(HistoryRows, closed?.Items.Select(t => (new TaskRow(t.Id, t.Summary, ClosedState(t)) with { CategoryName = CatOf(t), SourceLabel = TaskText.SourceLabel(t.SourceKind) }).Closed(t)).ToList() ?? []);
            _historyMore = closed?.HasMore ?? false;
            FillListRows((contactId, activeCat, text, _askedAgainOnly));
        }
        catch (Exception ex)
        {
            UiLog.Error("all tasks refresh", ex);
            if (seq != _refresh) return;
            _loadError = NowViewModel.LoadErrorText;
        }
        Raise(string.Empty);
    }

    private void ClearHistory()
    {
        HistoryRows.Clear();
        (_historyLimit, _historyMore) = (HistoryPage, false);
    }

    private static void Fill(ObservableCollection<TaskRow> target, List<TaskRow> rows)
    {
        if (rows.SequenceEqual(target)) return;
        target.Clear();
        foreach (var row in rows) target.Add(row);
    }

    /// <summary>"Snoozed until tomorrow · from Sam Rivers" or "Snoozed until Mon 14 Dec · from Sam Rivers".</summary>
    private string OpenState(TaskItem task) => Join(
        task.State == TaskState.Snoozed
            ? task.SnoozedUntil is { } until ? $"Snoozed until {SnoozeDay(until)}" : "Snoozed"
            : "Waiting to be sorted",
        task);

    /// <summary>"tomorrow" for the next local calendar day, "today HH:mm" for later today, else "Thu 18 Dec".</summary>
    private string SnoozeDay(DateTimeOffset at)
    {
        var (local, now) = (TimeZoneInfo.ConvertTime(at, _clock.LocalTimeZone), _clock.GetLocalNow());
        return (local.Date - now.Date).Days switch
        {
            0 => $"today {local.ToString("HH:mm", CultureInfo.InvariantCulture)}",
            1 => "tomorrow",
            _ => Day(at),
        };
    }

    /// <summary>"Tue 15 Dec · Maya Lin" (the colored pill already says Done / Dropped / Not for me). A waiting task
    /// says who: "Tue 15 Dec · Waiting on Pat Lee".</summary>
    private string ClosedState(TaskItem task)
    {
        var when = task.ClosedAt is { } closedAt ? Day(closedAt) : null;
        var who = task.Direction == TaskDirection.Waiting
            ? (task.Requester is { Length: > 0 } them ? $"Waiting on {them}" : "Waiting on someone")
            : (task.Requester is { Length: > 0 } name ? name : null);
        return string.Join(" · ", new[] { when, who }.Where(part => part is not null));
    }

    private string Join(string state, TaskItem task, DateTimeOffset? at = null) => string.Join(" · ",
        new[] { state, at is { } when ? Day(when) : null, task.Requester is { Length: > 0 } who ? $"from {who}" : null }
            .Where(part => part is not null));

    /// <summary>"Fri 11 Dec", with the year when it isn't this one.</summary>
    private string Day(DateTimeOffset at)
    {
        var (local, now) = (TimeZoneInfo.ConvertTime(at, _clock.LocalTimeZone), _clock.GetLocalNow());
        return local.ToString(local.Year == now.Year ? "ddd d MMM" : "ddd d MMM yyyy", CultureInfo.CurrentCulture);
    }

    private async Task SetWeight(WeightChoice? choice)
    {
        if (choice is null || _contactId is not { } id) return;
        _saveError = null;
        Waiting.ClearUndo();
        Waiting.ClearError();
        try
        {
            var saved = await _core.ActAsync(s => s.SetContactWeight(id, choice.Value));
            if (_contactId == id)
            {
                // Merged or deleted since it was chosen: nothing was stored, so no chip and no filter.
                if (!saved)
                {
                    _saveError = ContactGoneText;
                    await ShowContact(null);
                    return;
                }
                Select(choice.Value);
            }
        }
        catch (Exception ex)
        {
            UiLog.Error("contact weight", ex);
            _saveError = NowViewModel.SaveErrorText;
        }
        await RefreshAsync();
    }

    private void Select(double? weight)
    {
        foreach (var w in Weights) w.IsSelected = w.Value == weight;
    }

    /// <summary>The menu's entries, named as <see cref="ContactNames"/> says, among every contact so that the page and the
    /// menu agree.</summary>
    private static IReadOnlyList<ContactChoice> Choices(
        IReadOnlyList<ContactActiveTasks> counts, IReadOnlyDictionary<Guid, string> names, bool trackWaiting)
    {
        return counts
            // The owner's own "Waiting on someone" tasks are "Waiting on" rows, not main-list rows: they count as waiting.
            // Someone only waited on is listed too, while waiting shows (their tasks are the "Waiting on" rows).
            .Select(c => (Contact: c with { Active = c.Active - c.OwnWaiting }, Waiting: (trackWaiting ? c.Waiting : 0) + c.OwnWaiting))
            .Where(c => c.Contact.Active > 0 || c.Waiting > 0)
            .Select(x =>
            {
                var (c, waiting) = x;
                var name = names[c.Contact.Id];
                var full = c.Address is { } at && !name.Contains(at, StringComparison.Ordinal) ? $"{name} · {at}" : name;
                return new ContactChoice(c.Contact.Id, name, full, c.Active, waiting);
            })
            .OrderByDescending(c => c.Count)
            .ThenByDescending(c => c.Waiting)
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }
}
