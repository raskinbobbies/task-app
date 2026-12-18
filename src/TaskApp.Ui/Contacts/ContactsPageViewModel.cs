using System.Collections.ObjectModel;
using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Contacts;

/// <summary>Sort order for the Contacts page.</summary>
public enum ContactSortMode
{
    Priority,
    MostTasks,
    Name,
}

/// <summary>Quick filter pill for the Contacts page.</summary>
public enum ContactFilterMode
{
    All,
    HighPriority,
    HasTasks,
}

/// <summary>How the Contacts page groups its rows.</summary>
public enum ContactGroupMode
{
    None,
    TeamOrOrg,
    Topic,
}

/// <summary>Whether the Contacts page shows its rows or the mindmap.</summary>
public enum ContactViewMode
{
    List,
    Map,
}

/// <summary>The header above the first row of a group.</summary>
public sealed record ContactGroupHeader(string Name, string Detail);

/// <summary>One plain-English priority tier on the Contacts page.</summary>
public sealed record PriorityTier(string Label, double Weight);

/// <summary>One priority chip for a single contact row (Low / Normal / High / Top).</summary>
public sealed class ContactPriorityChip(ContactPageRow owner, string label, double weight, bool isSelected) : Observable
{
    private bool _selected = isSelected;

    public ContactPageRow Owner { get; } = owner;
    public string Label { get; } = label;
    public double Weight { get; } = weight;
    public string AutomationId => $"Contacts.Priority.{Owner.Id:N}.{Label}";
    public string SpokenName => $"Set {Owner.Name} priority to {Label}";

    public bool IsSelected
    {
        get => _selected;
        set
        {
            _selected = value;
            Raise(nameof(IsSelected));
        }
    }
}

/// <summary>One priority chip in the inline "Add contact" form (Low / Normal / High / Top).</summary>
public sealed class NewContactPriorityChip(PriorityTier tier, bool isSelected) : Observable
{
    private bool _selected = isSelected;

    public PriorityTier Tier { get; } = tier;
    public string Label => Tier.Label;
    public double Weight => Tier.Weight;
    public string AutomationId => $"ContactsPage.NewPriority.{Label}";
    public string SpokenName => $"Set new contact priority to {Label}";
    public bool IsSelected { get => _selected; set => Set(ref _selected, value); }
}

/// <summary>One contact on the Contacts sidebar page: name, email, quiet task counts, plain-English priority, and a View tasks link.</summary>
public sealed class ContactPageRow : Observable
{
    private readonly string _baseSearchIndex;
    private string _searchIndex;
    private double _priorityWeight;
    private ContactGroupHeader? _header;
    private int _indentLevel;
    private bool _isGrouped;
    private string _jobTitle = string.Empty;
    private bool _showJobTitle;
    private string _memo;
    private string _draftMemo = string.Empty;
    private bool _isEditingMemo;

    public ContactPageRow(Guid id, string name, string fullName, string email, int activeCount, int waitingCount, double? weight, IEnumerable<string> keys, string? memo = null)
    {
        Id = id;
        Name = name;
        FullName = fullName;
        Email = email;
        ActiveCount = activeCount;
        WaitingCount = waitingCount;
        var mapped = ContactsPageViewModel.MapWeightToTier(weight);
        _priorityWeight = mapped;
        Priorities = [.. ContactsPageViewModel.PriorityTiers.Select(t => new ContactPriorityChip(this, t.Label, t.Weight, t.Weight == mapped))];
        _memo = memo ?? string.Empty;
        _baseSearchIndex = string.Join('\n', new[] { name, email }.Concat(keys).Where(s => !string.IsNullOrWhiteSpace(s)));
        _searchIndex = _memo.Length > 0 ? $"{_baseSearchIndex}\n{_memo}" : _baseSearchIndex;
    }

    public Guid Id { get; }
    public string Name { get; }
    public string FullName { get; }
    public string Email { get; }
    public bool HasEmail => Email.Length > 0;
    public int ActiveCount { get; }
    public int WaitingCount { get; }
    public bool HasActiveTasks => ActiveCount > 0;
    public bool HasTasks => ActiveCount > 0 || WaitingCount > 0;
    public double PriorityWeight => _priorityWeight;
    public bool IsHighPriority => _priorityWeight >= 2.0;

    public string ActiveCountText => ActiveCount > 0 ? $"{ActiveCount} open" : string.Empty;
    public string TaskCountText => CountText(ActiveCount, WaitingCount);

    internal static string CountText(int active, int waiting) => (active, waiting) switch
    {
        (0, 0) => "No open tasks",
        (> 0, 0) => $"{active} open",
        (0, > 0) => $"{waiting} waiting",
        _ => $"{active} open · {waiting} waiting",
    };

    public string DetailText => HasEmail ? $"{Email} · {TaskCountText}" : TaskCountText;
    public string MutedDetailText => !HasActiveTasks
        ? DetailText
        : (HasEmail, WaitingCount > 0) switch
        {
            (true, true) => $"{Email} · {WaitingCount} waiting",
            (true, false) => Email,
            (false, true) => $"{WaitingCount} waiting",
            (false, false) => string.Empty,
        };
    public bool HasMutedDetailText => MutedDetailText.Length > 0;
    public string RadioGroup => $"ContactPriority_{Id:N}";
    public string AutomationId => $"Contacts.Row.{Id:N}";
    public string ViewTasksAutomationId => $"Contacts.ViewTasks.{Id:N}";
    public string ViewTasksName => $"View tasks for {Name}";
    public IReadOnlyList<ContactPriorityChip> Priorities { get; }

    internal IReadOnlySet<string> Addresses { get; init; } = new HashSet<string>();
    internal ContactOrgInfo? Org { get; private set; }
    internal bool NeedsOrgLookup { get; private set; }
    internal string? Topic { get; init; }

    public ContactGroupHeader? Header => _header;
    public bool HasHeader => _header is not null;
    public int IndentLevel => _indentLevel;
    public bool IsGrouped => _isGrouped;
    public bool HasGuideLine => _indentLevel > 0;
    public double IndentWidth => (_isGrouped ? 14 : 0) + _indentLevel * 20;
    public string JobTitle => _jobTitle;
    public bool HasJobTitle => _showJobTitle && _jobTitle.Length > 0;
    public string Memo => _memo;
    public bool HasMemo => _memo.Length > 0;
    public bool IsEditingMemo => _isEditingMemo;
    public bool ShowMemoPill => HasMemo && !_isEditingMemo;
    public bool ShowAddMemo => !HasMemo && !_isEditingMemo;
    public string DraftMemo { get => _draftMemo; set => Set(ref _draftMemo, value ?? string.Empty); }
    public string MemoPillAutomationId => $"Contacts.Memo.{Id:N}";
    public string AddMemoAutomationId => $"Contacts.AddMemo.{Id:N}";
    public string MemoInputAutomationId => $"Contacts.MemoInput.{Id:N}";
    public string MemoSaveAutomationId => $"Contacts.MemoSave.{Id:N}";
    public string MemoCancelAutomationId => $"Contacts.MemoCancel.{Id:N}";
    public string MemoSpokenName => HasMemo ? $"Edit memo for {Name}: {Memo}" : $"Add memo for {Name}";

    internal void RestoreMemoDraft(string draft)
    {
        _draftMemo = draft;
        _isEditingMemo = true;
        RaiseMemoState();
    }

    internal void BeginEditMemo()
    {
        _draftMemo = _memo;
        _isEditingMemo = true;
        RaiseMemoState();
    }

    internal void CancelEditMemo()
    {
        if (!_isEditingMemo) return;
        _isEditingMemo = false;
        _draftMemo = string.Empty;
        RaiseMemoState();
    }

    internal void SetMemo(string? memo)
    {
        _memo = memo ?? string.Empty;
        _isEditingMemo = false;
        _draftMemo = string.Empty;
        _searchIndex = _memo.Length > 0 ? $"{_baseSearchIndex}\n{_memo}" : _baseSearchIndex;
        RaiseMemoState();
    }

    private void RaiseMemoState()
    {
        Raise(nameof(Memo));
        Raise(nameof(HasMemo));
        Raise(nameof(IsEditingMemo));
        Raise(nameof(ShowMemoPill));
        Raise(nameof(ShowAddMemo));
        Raise(nameof(DraftMemo));
        Raise(nameof(MemoSpokenName));
    }

    internal void SetOrg(ContactOrgInfo? org, bool needsLookup)
    {
        (Org, NeedsOrgLookup, _jobTitle) = (org, needsLookup, org?.JobTitle ?? string.Empty);
        Raise(string.Empty);
    }

    internal void Place(ContactGroupHeader? header, int indentLevel, bool showJobTitle, bool isGrouped = false)
    {
        if ((_header, _indentLevel, _showJobTitle, _isGrouped) == (header, indentLevel, showJobTitle, isGrouped)) return;
        (_header, _indentLevel, _showJobTitle, _isGrouped) = (header, indentLevel, showJobTitle, isGrouped);
        Raise(string.Empty);
    }

    public ContactChoice ToChoice() => new(Id, Name, FullName, ActiveCount, WaitingCount);

    public bool Matches(string query) =>
        _searchIndex.Contains(query, StringComparison.CurrentCultureIgnoreCase);

    internal void SelectWeight(double weight)
    {
        var mapped = ContactsPageViewModel.MapWeightToTier(weight);
        _priorityWeight = mapped;
        foreach (var chip in Priorities) chip.IsSelected = chip.Weight == mapped;
        Raise(nameof(PriorityWeight));
        Raise(nameof(IsHighPriority));
    }
}

/// <summary>The Contacts sidebar page: searchable list of saved contacts, plain-English priority (Low / Normal / High / Top),
/// and a link to jump to All tasks filtered to that person.</summary>
public sealed class ContactsPageViewModel : Observable, IDisposable
{
    public static IReadOnlyList<PriorityTier> PriorityTiers { get; } =
    [
        new("Low", 0.5),
        new("Normal", 1.0),
        new("High", 2.0),
        new("Top", 3.0),
    ];

    public static PriorityTier DefaultPriority => PriorityTiers[1];

    /// <summary>Maps any stored weight (including legacy 1.5 or null) onto the nearest plain-English tier without crashing.</summary>
    public static double MapWeightToTier(double? weight) => weight switch
    {
        null => 1.0,
        <= 0.75 => 0.5,
        < 1.5 => 1.0,
        < 2.5 => 2.0,
        _ => 3.0,
    };

    /// <summary>Default typing pause before rebuilding the list or map.</summary>
    public static readonly TimeSpan DefaultSearchDebounce = TimeSpan.FromMilliseconds(150);

    private static readonly IReadOnlyDictionary<string, (int Index, string OrgKey)> EmptyReportOrgByManager =
        new Dictionary<string, (int Index, string OrgKey)>(StringComparer.OrdinalIgnoreCase);

    private readonly CoreGateway _core;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _searchDebounce;
    private readonly List<ContactPageRow> _all = [];
    private string _search = string.Empty;
    private ContactSortMode _sortMode = ContactSortMode.Priority;
    private ContactFilterMode _filterMode = ContactFilterMode.All;
    private ContactGroupMode _groupMode = ContactGroupMode.None;
    private ContactViewMode _viewMode = ContactViewMode.List;
    private IReadOnlySet<string> _trackedAddresses = new HashSet<string>();
    private MapNode? _selected;
    private string _inspectorMemo = string.Empty;
    private IContactOrgEnricher? _enricher;
    private CancellationTokenSource? _orgLookupCts;
    // Bumped by every open and leave, so an open overtaken during its refresh starts no address book pass.
    private int _openGen;
    // Addresses whose lookup failed: not asked again until restart, so they can't use up each open's few lookups.
    private readonly HashSet<string> _orgLookupFailedThisSession = new(StringComparer.OrdinalIgnoreCase);
    private Guid? _pendingFocusMemoContactId;
    private CancellationTokenSource? _searchDebounceCts;
    private bool _loaded;
    private int _refresh;
    private string? _loadError;
    private string? _saveError;
    private string? _notice;
    private bool _isAdding;
    private string _newName = string.Empty;
    private string _newEmail = string.Empty;
    private PriorityTier _newPriority = DefaultPriority;
    private string? _addError;

    public ContactsPageViewModel(CoreGateway core, TimeProvider? clock = null, TimeSpan? searchDebounce = null)
    {
        _core = core;
        _clock = clock ?? TimeProvider.System;
        _searchDebounce = searchDebounce ?? TimeSpan.Zero;
        NewPriorities = [.. PriorityTiers.Select(t => new NewContactPriorityChip(t, t == _newPriority))];
        ClearSearchCommand = new AsyncCommand(() => { SearchText = string.Empty; return Task.CompletedTask; }, () => HasSearch);
        CloseCommand = new AsyncCommand(() => { Closed?.Invoke(); return Task.CompletedTask; });
        ManageCommand = new AsyncCommand(() => { _manageRequested?.Invoke(); return Task.CompletedTask; }, () => CanManage);
        SetPriorityCommand = new AsyncCommand(p => SetPriorityAsync(p as ContactPriorityChip));
        ViewTasksCommand = new AsyncCommand(p =>
        {
            if (p is ContactPageRow row) ContactTasksRequested?.Invoke(row.ToChoice());
            return Task.CompletedTask;
        });
        ToggleAddCommand = new AsyncCommand(() => { ToggleAdd(); return Task.CompletedTask; });
        CancelAddCommand = new AsyncCommand(() => { ResetAddForm(open: false); return Task.CompletedTask; });
        SaveNewContactCommand = new AsyncCommand(SaveNewContactAsync);
        SelectNewPriorityCommand = new AsyncCommand(p =>
        {
            if (p is NewContactPriorityChip chip) NewPriority = chip.Tier;
            else if (p is PriorityTier tier) NewPriority = tier;
            return Task.CompletedTask;
        });
        SetSortModeCommand = new AsyncCommand(p =>
        {
            if (p is ContactSortMode mode) SortMode = mode;
            else if (p is string s && Enum.TryParse<ContactSortMode>(s, out var parsed)) SortMode = parsed;
            return Task.CompletedTask;
        });
        SetGroupModeCommand = new AsyncCommand(p =>
        {
            if (p is ContactGroupMode mode) GroupMode = mode;
            return Task.CompletedTask;
        });
        SetFilterModeCommand = new AsyncCommand(p =>
        {
            if (p is ContactFilterMode mode) FilterMode = mode;
            else if (p is string s && Enum.TryParse<ContactFilterMode>(s, out var parsed)) FilterMode = parsed;
            return Task.CompletedTask;
        });
        SetViewModeCommand = new AsyncCommand(p =>
        {
            if (p is ContactViewMode mode) ViewMode = mode;
            return Task.CompletedTask;
        });
        SelectNodeCommand = new AsyncCommand(p =>
        {
            if (p is MapNode { IsSelectable: true } node) Select(node);
            return Task.CompletedTask;
        });
        TrackManagerCommand = new AsyncCommand(p => TrackManagerAsync(p as MapNode));
        SaveInspectorMemoCommand = new AsyncCommand(async () =>
        {
            if (SelectedRow is not { } row) return;
            row.DraftMemo = _inspectorMemo;
            await SaveMemoAsync(row);
            if (_saveError is null && ReferenceEquals(SelectedRow, row))
            {
                _inspectorMemo = row.Memo;
                Raise(nameof(InspectorMemo));
            }
        });
        BeginEditMemoCommand = new AsyncCommand(p =>
        {
            if (p is ContactPageRow row) BeginEditMemo(row);
            return Task.CompletedTask;
        });
        SaveMemoCommand = new AsyncCommand(p => SaveMemoAsync(p as ContactPageRow));
        CancelEditMemoCommand = new AsyncCommand(p =>
        {
            if (p is ContactPageRow row) row.CancelEditMemo();
            else foreach (var r in _all) r.CancelEditMemo();
            return Task.CompletedTask;
        });
    }

    public event Action? Closed;
    public event Action<ContactChoice>? ContactTasksRequested;

    private Action? _manageRequested;

    /// <summary>Opens the contacts manager (merge duplicates, edit emails, delete). Manage shows only while it's wired.</summary>
    public event Action? ManageRequested
    {
        add { _manageRequested += value; Raise(nameof(CanManage)); ManageCommand.RaiseCanExecuteChanged(); }
        remove { _manageRequested -= value; Raise(nameof(CanManage)); ManageCommand.RaiseCanExecuteChanged(); }
    }

    public bool CanManage => _manageRequested is not null;
    public AsyncCommand ManageCommand { get; }

    public ObservableCollection<ContactPageRow> Rows { get; } = [];
    public IReadOnlyList<NewContactPriorityChip> NewPriorities { get; }
    public AsyncCommand ClearSearchCommand { get; }
    public AsyncCommand CloseCommand { get; }
    public AsyncCommand SetPriorityCommand { get; }
    public AsyncCommand ViewTasksCommand { get; }
    public AsyncCommand ToggleAddCommand { get; }
    public AsyncCommand CancelAddCommand { get; }
    public AsyncCommand SaveNewContactCommand { get; }
    public AsyncCommand SelectNewPriorityCommand { get; }
    public AsyncCommand SetSortModeCommand { get; }
    public AsyncCommand SetFilterModeCommand { get; }
    public AsyncCommand SetGroupModeCommand { get; }
    public AsyncCommand BeginEditMemoCommand { get; }
    public AsyncCommand SetViewModeCommand { get; }
    public AsyncCommand SelectNodeCommand { get; }
    public AsyncCommand TrackManagerCommand { get; }
    public AsyncCommand SaveInspectorMemoCommand { get; }
    public AsyncCommand SaveMemoCommand { get; }
    public AsyncCommand CancelEditMemoCommand { get; }
    public bool IsEditingAnyMemo => _all.Any(r => r.IsEditingMemo);

    /// <summary>At most this many address book lookups per page open.</summary>
    public const int OrgLookupsPerOpen = 5;

    /// <summary>Cached org details older than this are looked up again (re-orgs, new managers).</summary>
    public static readonly TimeSpan OrgLookupTtl = TimeSpan.FromDays(30);

    /// <summary>The background address book pass started by the last <see cref="OpenAsync"/>.</summary>
    public Task OrgLookups { get; private set; } = Task.CompletedTask;

    /// <summary>The pending debounced search task, when search debouncing is enabled.</summary>
    internal Task PendingSearch { get; private set; } = Task.CompletedTask;

    /// <summary>Wires the address book. Without one, grouping uses only what is already cached.</summary>
    public void UseOrgEnricher(IContactOrgEnricher enricher) => _enricher = enricher;

    /// <summary>The page is left: any address book pass or debounced search still running stops.</summary>
    public void Leave()
    {
        _openGen++;
        _pendingFocusMemoContactId = null;
        // Not disposed: a pass still unwinding reads its token, and a plain source holds nothing to free.
        _orgLookupCts?.Cancel();
        _orgLookupCts = null;
        CancelPendingSearch();
    }

    public void Dispose() => Leave();

    public ContactViewMode ViewMode
    {
        get => _viewMode;
        set
        {
            if (!Set(ref _viewMode, value)) return;
            if (IsMap) foreach (var row in _all) row.CancelEditMemo();
            ApplyFilter();
            Raise(string.Empty);
        }
    }

    public bool IsMap => _viewMode == ContactViewMode.Map;
    public bool IsList => !IsMap;
    public ContactsMap Map { get; private set; } = ContactsMap.Empty;
    public MapNode? SelectedNode => _selected;
    public ContactPageRow? SelectedRow => _selected?.Row;
    public bool HasSelection => _selected is not null;
    public bool HasSelectedRow => _selected?.Row is not null;
    public bool HasSelectedGhost => _selected?.IsGhost == true;
    public string InspectorDetail => _selected switch
    {
        { Row: { } row } => string.Join(" · ", new[] { row.Org?.JobTitle, row.Org?.Department, row.DetailText }.Where(s => !string.IsNullOrWhiteSpace(s))),
        { } ghost => $"{ContactsMapLayout.GhostSubtitle} · {ghost.Address}",
        _ => string.Empty,
    };
    public string InspectorMemo { get => _inspectorMemo; set => Set(ref _inspectorMemo, value ?? string.Empty); }

    public void ClearSelection() => Select(null);

    private void Select(MapNode? node)
    {
        // A rebuild hands over a new node for the same person: the unsaved memo stays.
        if (node?.Key != _selected?.Key) _inspectorMemo = node?.Row?.Memo ?? string.Empty;
        if (_selected is not null) _selected.IsSelected = false;
        _selected = node;
        if (node is not null) node.IsSelected = true;
        Raise(string.Empty);
    }

    private ContactGroupMode EffectiveGroupMode =>
        IsMap && _groupMode == ContactGroupMode.None ? ContactGroupMode.TeamOrOrg : _groupMode;

    public ContactGroupMode GroupMode
    {
        get => _groupMode;
        set
        {
            if (!Set(ref _groupMode, value)) return;
            Raise(nameof(GroupLabel));
            ApplyFilter();
        }
    }

    public string GroupLabel => EffectiveGroupMode switch
    {
        ContactGroupMode.TeamOrOrg => "Group: Team / Org",
        ContactGroupMode.Topic => "Group: Topic",
        _ => "Group: None",
    };

    public ContactSortMode SortMode
    {
        get => _sortMode;
        set
        {
            if (!Set(ref _sortMode, value)) return;
            Raise(nameof(SortLabel));
            ApplyFilter();
        }
    }

    public string SortLabel => _sortMode switch
    {
        ContactSortMode.MostTasks => "Sort: Most tasks",
        ContactSortMode.Name => "Sort: Name",
        _ => "Sort: Priority",
    };

    public ContactFilterMode FilterMode
    {
        get => _filterMode;
        set
        {
            if (!Set(ref _filterMode, value)) return;
            ApplyFilter();
        }
    }

    public string SearchText
    {
        get => _search;
        set
        {
            var next = value ?? string.Empty;
            if (next == _search) return;
            _search = next;
            Raise(nameof(SearchText));
            Raise(nameof(HasSearch));
            ClearSearchCommand.RaiseCanExecuteChanged();
            if (_searchDebounce <= TimeSpan.Zero || !HasSearch)
            {
                CancelPendingSearch();
                ApplyFilter();
            }
            else
            {
                CancelPendingSearch();
                var cts = _searchDebounceCts = new CancellationTokenSource();
                PendingSearch = DebounceSearchAsync(cts.Token);
            }
        }
    }

    private void CancelPendingSearch()
    {
        _searchDebounceCts?.Cancel();
        _searchDebounceCts = null;
    }

    private async Task DebounceSearchAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(_searchDebounce, _clock, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (ct.IsCancellationRequested) return;
        ApplyFilter();
    }

    public bool HasSearch => _search.Trim().Length > 0;
    public bool IsLoading => !_loaded && !HasStatus;
    public bool IsEmpty => _loaded && Rows.Count == 0;
    public string EmptyText => HasSearch
        ? $"No contacts match \u201c{_search.Trim()}\u201d."
        : _filterMode switch
        {
            ContactFilterMode.HighPriority => "No Top or High priority contacts.",
            ContactFilterMode.HasTasks => "No contacts with open or waiting tasks.",
            _ => "No contacts yet. Task adds the people who ask you for things.",
        };

    public bool IsAdding { get => _isAdding; private set => Set(ref _isAdding, value); }

    public string NewName
    {
        get => _newName;
        set { if (Set(ref _newName, value ?? string.Empty)) ClearAddError(); }
    }

    public string NewEmail
    {
        get => _newEmail;
        set { if (Set(ref _newEmail, value ?? string.Empty)) ClearAddError(); }
    }

    public PriorityTier NewPriority
    {
        get => _newPriority;
        set
        {
            var tier = PriorityTiers.First(t => t.Weight == MapWeightToTier(value?.Weight));
            if (!Set(ref _newPriority, tier)) return;
            foreach (var chip in NewPriorities) chip.IsSelected = chip.Tier == tier;
        }
    }

    public string? AddError => _addError;
    public bool HasAddError => _addError is not null;
    public string? Notice => _notice;
    public bool HasNotice => _notice is not null;
    public string? Status => _saveError ?? _loadError;
    public bool HasStatus => Status is not null;

    public async Task OpenAsync()
    {
        _saveError = _notice = null;
        ResetAddForm(open: false);
        ClearSearchCommand.RaiseCanExecuteChanged();
        Raise(string.Empty);
        // A new open replaces the pass of the last one, which stops at its next step.
        Leave();
        var gen = _openGen;
        await RefreshAsync();
        if (gen != _openGen) return;
        // Not awaited: the page is usable at once, and Outlook may take seconds per address.
        if (_enricher is { } enricher)
        {
            var cts = _orgLookupCts = new CancellationTokenSource();
            OrgLookups = LookUpOrgsAsync(enricher, cts.Token);
        }
    }

    private async Task LookUpOrgsAsync(IContactOrgEnricher enricher, CancellationToken ct)
    {
        foreach (var row in _all.Where(r => r.NeedsOrgLookup && !_orgLookupFailedThisSession.Contains(r.Email)).Take(OrgLookupsPerOpen).ToList())
        {
            ContactOrgInfo? info;
            try
            {
                ct.ThrowIfCancellationRequested();
                info = await enricher.LookupAsync(row.Email, ct);
                ct.ThrowIfCancellationRequested();
                // Only while the contact still holds the address: a split or edit meanwhile must not get these details.
                if (!await _core.RunAsync(s => s.SetContactOrgInfo(row.Id, row.Email, info))) continue;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (ContactOrgLookupFailedException ex)
            {
                // Only this address: nothing is stamped, so the next start tries it again; the rest still run.
                _orgLookupFailedThisSession.Add(row.Email);
                UiLog.Error("contact org lookup", new InvalidOperationException(ex.GetType().Name));
                continue;
            }
            catch (Exception ex)
            {
                // Outlook closed, busy or guarded: nothing is stamped, so a later open tries again. No names in the log.
                UiLog.Error("contact org lookup", new InvalidOperationException(ex.GetType().Name));
                return;
            }
            if (ct.IsCancellationRequested) return;
            // In place: a full refresh would replace the rows under the owner's focus.
            _all.FirstOrDefault(r => r.Id == row.Id)?.SetOrg(info, needsLookup: false);
            // Not under a memo being typed: the row would jump, or the draft go.
            if (EffectiveGroupMode == ContactGroupMode.TeamOrOrg && !IsEditingAnyMemo) ApplyFilter();
        }
    }

    public async Task RefreshAsync()
    {
        var seq = ++_refresh;
        try
        {
            // One snapshot: contacts, counts and topics from the same moment, so a group and its counts agree.
            var (everyone, counts, tracking, topics, now) = await _core.RunAsync(s => s.Atomic(() =>
                (s.ContactsWithKeys(), s.ActiveTasksByContact(), s.Options.TrackWaiting, s.PrimaryCategoriesByContact(),
                    s.Clock.GetUtcNow())));
            if (seq != _refresh) return;
            _loadError = null;
            _loaded = true;
            var names = ContactNames.For(everyone);
            var countsById = counts.ToDictionary(c => c.Contact.Id);

            var activeDrafts = _all
                .Where(r => r.IsEditingMemo)
                .ToDictionary(r => r.Id, r => r.DraftMemo);
            _trackedAddresses = everyone.SelectMany(c => c.Keys).Where(k => k.Kind == ContactKeyKind.Address)
                .Select(k => k.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _all.Clear();
            var rows = everyone
                .Where(c => !c.Contact.IsOwner)
                .Select(c =>
                {
                    countsById.TryGetValue(c.Contact.Id, out var count);
                    var active = count is null ? 0 : count.Active - count.OwnWaiting;
                    var waiting = count is null ? 0 : (tracking ? count.Waiting : 0) + count.OwnWaiting;
                    var email = c.Keys.FirstOrDefault(k => k.Kind == ContactKeyKind.Address)?.Value ?? string.Empty;
                    var name = names[c.Contact.Id];
                    var full = email.Length > 0 && !name.Contains(email, StringComparison.OrdinalIgnoreCase)
                        ? $"{name} · {email}" : name;
                    var row = new ContactPageRow(c.Contact.Id, name, full, email, active, waiting, c.Contact.Weight,
                        c.Keys.Select(k => k.Value), c.Contact.Memo)
                    {
                        Addresses = c.Keys.Where(k => k.Kind == ContactKeyKind.Address).Select(k => k.Value)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase),
                        Topic = topics.GetValueOrDefault(c.Contact.Id),
                    };
                    var k = c.Contact;
                    row.SetOrg(new ContactOrgInfo(k.Department, k.JobTitle, k.Company, k.ManagerAddress),
                        needsLookup: (k.OrgCheckedAt is not { } checkedAt || now - checkedAt >= OrgLookupTtl)
                            && !k.Shared && email.Length > 0);
                    if (activeDrafts.TryGetValue(row.Id, out var draft))
                        row.RestoreMemoDraft(draft);
                    return row;
                });
            _all.AddRange(rows);
            ApplyFilter();
            Raise(string.Empty);
        }
        catch (Exception ex)
        {
            UiLog.Error("contacts page refresh", ex);
            if (seq != _refresh) return;
            _loadError = NowViewModel.LoadErrorText;
            Raise(string.Empty);
        }
    }

    private void ApplyFilter()
    {
        CancelPendingSearch();
        var query = _search.Trim();
        IEnumerable<ContactPageRow> seq = _all;
        seq = _filterMode switch
        {
            ContactFilterMode.HighPriority => seq.Where(r => r.IsHighPriority),
            ContactFilterMode.HasTasks => seq.Where(r => r.HasTasks),
            _ => seq,
        };
        if (query.Length > 0) seq = seq.Where(r => r.Matches(query));
        var ordered = (_sortMode switch
        {
            ContactSortMode.MostTasks => seq
                .OrderByDescending(r => r.ActiveCount + r.WaitingCount)
                .ThenByDescending(r => r.PriorityWeight)
                .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
            ContactSortMode.Name => seq
                .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => seq
                .OrderByDescending(r => r.PriorityWeight)
                .ThenByDescending(r => r.ActiveCount + r.WaitingCount)
                .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
        }).ToList();

        SyncRows(IsList ? Grouped(ordered) : ordered);
        Map = IsMap ? ContactsMapLayout.Build(ordered, EffectiveGroupMode, _trackedAddresses, _sortMode) : ContactsMap.Empty;
        var key = _selected?.Key;
        if (IsMap || key is not null) Select(key is null ? null : Map.Nodes.FirstOrDefault(n => n.IsSelectable && n.Key == key));
        Raise(nameof(Map));
        Raise(nameof(IsLoading));
        Raise(nameof(IsEmpty));
        Raise(nameof(EmptyText));
    }

    internal static Dictionary<string, (int Index, string OrgKey)> BuildReportOrgByManager(IReadOnlyList<ContactPageRow> rows)
    {
        var map = new Dictionary<string, (int Index, string OrgKey)>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Org?.ManagerAddress is not { } managerAddress || map.ContainsKey(managerAddress)) continue;
            var orgKey = ExplicitOrgKey(row) ?? DomainCompanyKey(row);
            if (orgKey is not null) map[managerAddress] = (i, orgKey);
        }
        return map;
    }

    internal static Dictionary<string, ContactPageRow> BuildAddressIndex(IReadOnlyList<ContactPageRow> rows)
    {
        var byAddress = new Dictionary<string, ContactPageRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            foreach (var address in row.Addresses)
                byAddress.TryAdd(address, row);
        }
        return byAddress;
    }

    /// <summary>Shared group key for both the Contacts list and map: org/domain first, then context/topic for generic handles, then "Other".</summary>
    internal static string GroupKey(
        ContactPageRow row,
        IReadOnlyDictionary<string, (int Index, string OrgKey)> reportOrgByManager,
        ContactGroupMode mode)
    {
        if (mode == ContactGroupMode.Topic)
            return NonEmpty(row.Topic) ?? "Uncategorized";

        return ExplicitOrgKey(row)
            ?? ManagerReportOrgKey(row, reportOrgByManager)
            ?? DomainCompanyKey(row)
            ?? NonEmpty(row.Topic)
            ?? "Other";
    }

    private static string? ExplicitOrgKey(ContactPageRow row) =>
        NonEmpty(row.Org?.Department) ?? NonEmpty(row.Org?.Company);

    private static string? DomainCompanyKey(ContactPageRow row) =>
        ContactDomainCompany.FromAddress(row.Email)
        ?? ContactDomainCompany.FromAddresses(row.Addresses.OrderBy(a => a, StringComparer.OrdinalIgnoreCase));

    // A manager with no org details yet (say, just tracked from a ghost node) joins their first report's team.
    private static string? ManagerReportOrgKey(
        ContactPageRow row,
        IReadOnlyDictionary<string, (int Index, string OrgKey)> reportOrgByManager)
    {
        var bestIndex = int.MaxValue;
        string? bestKey = null;
        foreach (var address in row.Addresses)
        {
            if (reportOrgByManager.TryGetValue(address, out var hit) && hit.Index < bestIndex)
                (bestIndex, bestKey) = hit;
        }
        return bestKey;
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Orders groups by the sort mode (Priority: top weight, then tasks; Most tasks: tasks, then top weight; Name: A to Z),
    /// ties broken A to Z, with the catch-all group always last.
    /// </summary>
    internal static IEnumerable<T> OrderGroups<T>(
        IEnumerable<T> groups, Func<T, string> name, Func<T, IEnumerable<ContactPageRow>> members, string fallback, ContactSortMode sort)
    {
        var withStats = groups.Select(g =>
        {
            var rows = members(g).ToList();
            return (Group: g, Name: name(g), Tasks: rows.Sum(r => r.ActiveCount + r.WaitingCount),
                Weight: rows.Count == 0 ? 0 : rows.Max(r => r.PriorityWeight));
        });
        var lastFallback = withStats.OrderBy(g => string.Equals(g.Name, fallback, StringComparison.CurrentCultureIgnoreCase));
        var ordered = sort switch
        {
            ContactSortMode.Priority => lastFallback.ThenByDescending(g => g.Weight).ThenByDescending(g => g.Tasks),
            ContactSortMode.MostTasks => lastFallback.ThenByDescending(g => g.Tasks).ThenByDescending(g => g.Weight),
            _ => lastFallback,
        };
        return ordered.ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).Select(g => g.Group);
    }

    /// <summary>Arranges filtered, sorted rows into groups (ordered by the sort mode, the catch-all last) and marks each group's first row.</summary>
    private List<ContactPageRow> Grouped(List<ContactPageRow> sorted)
    {
        if (_groupMode == ContactGroupMode.None)
        {
            foreach (var row in sorted) row.Place(null, 0, showJobTitle: false, isGrouped: false);
            return sorted;
        }
        var team = _groupMode == ContactGroupMode.TeamOrOrg;
        var fallback = team ? "Other" : "Uncategorized";
        var reportOrgByManager = team ? BuildReportOrgByManager(sorted) : EmptyReportOrgByManager;
        var groups = OrderGroups(
            sorted.GroupBy(r => GroupKey(r, reportOrgByManager, _groupMode), StringComparer.CurrentCultureIgnoreCase),
            g => g.Key, g => g, fallback, _sortMode);
        var result = new List<ContactPageRow>(sorted.Count);
        foreach (var group in groups)
        {
            var members = group.ToList();
            var people = members.Count == 1 ? "1 person" : $"{members.Count} people";
            var header = new ContactGroupHeader(group.Key,
                $"{people} · {ContactPageRow.CountText(members.Sum(r => r.ActiveCount), members.Sum(r => r.WaitingCount))}");
            var ordered = team ? ReportsUnderManagers(members) : [.. members.Select(r => (r, 0))];
            for (var i = 0; i < ordered.Count; i++)
            {
                ordered[i].Row.Place(i == 0 ? header : null, Math.Min(ordered[i].Depth, 3), showJobTitle: team, isGrouped: true);
                result.Add(ordered[i].Row);
            }
        }
        return result;
    }

    /// <summary>Each person after their manager, one level deeper, when the manager is in the same group.</summary>
    private static List<(ContactPageRow Row, int Depth)> ReportsUnderManagers(List<ContactPageRow> members)
    {
        var byAddress = BuildAddressIndex(members);
        ContactPageRow? ManagerOf(ContactPageRow row) =>
            row.Org?.ManagerAddress is { } address && byAddress.TryGetValue(address, out var manager) && manager != row
                ? manager
                : null;
        var reports = members.ToLookup(ManagerOf);
        var seen = new HashSet<ContactPageRow>();
        var result = new List<(ContactPageRow, int)>();
        void Add(ContactPageRow row, int depth)
        {
            if (!seen.Add(row)) return;
            result.Add((row, depth));
            foreach (var report in reports[row]) Add(report, depth + 1);
        }
        foreach (var root in reports[null]) Add(root, 0);
        foreach (var row in members) Add(row, 0); // a manager cycle has no root
        return result;
    }

    private void SyncRows(List<ContactPageRow> desired)
    {
        var desiredSet = desired.ToHashSet();
        for (var i = Rows.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(Rows[i])) Rows.RemoveAt(i);
        }
        for (var i = 0; i < desired.Count; i++)
        {
            if (i < Rows.Count && ReferenceEquals(Rows[i], desired[i])) continue;
            var existing = Rows.IndexOf(desired[i]);
            if (existing >= 0) Rows.Move(existing, i);
            else Rows.Insert(i, desired[i]);
        }
    }

    private async Task SetPriorityAsync(ContactPriorityChip? chip)
    {
        if (chip is null) return;
        _saveError = null;
        _notice = null;
        try
        {
            var saved = await _core.ActAsync(s => s.SetContactWeight(chip.Owner.Id, chip.Weight));
            if (!saved)
            {
                _saveError = AllTasksViewModel.ContactGoneText;
                await RefreshAsync();
                return;
            }
            chip.Owner.SelectWeight(chip.Weight);
            if (_selected is { } node && ReferenceEquals(node.Row, chip.Owner))
                node.NotifyPriorityChanged();
        }
        catch (Exception ex)
        {
            UiLog.Error("contact priority", ex);
            _saveError = NowViewModel.SaveErrorText;
            await RefreshAsync();
            return;
        }
        Raise(nameof(Status));
        Raise(nameof(HasStatus));
        Raise(nameof(Notice));
        Raise(nameof(HasNotice));
    }

    private void BeginEditMemo(ContactPageRow row)
    {
        foreach (var other in _all)
        {
            if (!ReferenceEquals(other, row) && other.IsEditingMemo) other.CancelEditMemo();
        }
        _pendingFocusMemoContactId = row.Id;
        row.BeginEditMemo();
    }

    /// <summary>
    /// True once after the owner asked to edit this contact's memo. A row scrolled back in, or rebuilt by a refresh with
    /// its draft, must not take the focus or move the caret.
    /// </summary>
    public bool ConsumePendingMemoFocus(Guid contactId)
    {
        if (_pendingFocusMemoContactId != contactId) return false;
        _pendingFocusMemoContactId = null;
        return true;
    }

    private async Task SaveMemoAsync(ContactPageRow? row)
    {
        if (row is null) return;
        _saveError = null;
        _notice = null;
        var cleaned = ContactStore.CleanMemo(row.DraftMemo);
        try
        {
            var saved = await _core.ActAsync(s => s.SetContactMemo(row.Id, cleaned));
            if (!saved)
            {
                _saveError = AllTasksViewModel.ContactGoneText;
                await RefreshAsync();
                return;
            }
            row.SetMemo(cleaned);
            ApplyFilter();
        }
        catch (Exception ex)
        {
            UiLog.Error("contact memo", ex);
            _saveError = NowViewModel.SaveErrorText;
            await RefreshAsync();
            return;
        }
        Raise(nameof(Status));
        Raise(nameof(HasStatus));
        Raise(nameof(Notice));
        Raise(nameof(HasNotice));
    }

    private async Task TrackManagerAsync(MapNode? ghost)
    {
        if (ghost is not { IsGhost: true }) return;
        _saveError = _notice = null;
        try
        {
            var result = await AddContactAsync(ghost.Title, ghost.Address, DefaultPriority.Weight);
            if (result.Contact is { } added)
            {
                var node = Map.Nodes.FirstOrDefault(n => n.Row?.Id == added.Id);
                if (node is not null) Select(node);
            }
            else _saveError = NowViewModel.SaveErrorText;
        }
        catch (Exception ex)
        {
            UiLog.Error("track manager", ex);
            _saveError = NowViewModel.SaveErrorText;
        }
        Raise(string.Empty);
    }

    private async Task<AddContactResult> AddContactAsync(string name, string email, double weight)
    {
        var result = await _core.RunAsync(s => s.AddContact(name, email, weight));
        if (result.Contact is { } added)
        {
            _notice = $"Added {added.DisplayName}.";
            _core.NotifyChanged();
            await RefreshAsync();
        }
        return result;
    }

    private void ToggleAdd()
    {
        if (_isAdding) { ResetAddForm(open: false); return; }
        _notice = null;
        ResetAddForm(open: true);
    }

    private void ResetAddForm(bool open)
    {
        (_newName, _newEmail, _newPriority, _addError, _isAdding) = (string.Empty, string.Empty, DefaultPriority, null, open);
        foreach (var chip in NewPriorities) chip.IsSelected = chip.Tier == DefaultPriority;
        Raise(string.Empty);
    }

    private void ClearAddError()
    {
        if (_addError is null) return;
        _addError = null;
        Raise(nameof(AddError));
        Raise(nameof(HasAddError));
    }

    private async Task SaveNewContactAsync()
    {
        _addError = null;
        var (name, email, weight) = (_newName, _newEmail, _newPriority.Weight);
        try
        {
            var result = await AddContactAsync(name, email, weight);
            if (result.Contact is not null)
            {
                ResetAddForm(open: false);
                return;
            }
            var holderName = result.ExistingHolder is { } h
                ? await _core.RunAsync(s => ContactNames.For(s.ContactsWithKeys()).GetValueOrDefault(h.Id, h.DisplayName))
                : null;

            _addError = result.Error switch
            {
                AddContactError.BlankName => ContactsViewModel.NeedsNameText,
                AddContactError.InvalidName => ContactsViewModel.BadAliasText,
                AddContactError.OwnName => ContactsViewModel.OwnNameText,
                AddContactError.InvalidEmail => ContactsViewModel.BadAddressText,
                AddContactError.OwnAddress => ContactsViewModel.OwnAddressText,
                AddContactError.DuplicateEmail => $"That email already belongs to {holderName}.",
                _ => NowViewModel.SaveErrorText,
            };
        }
        catch (Exception ex)
        {
            UiLog.Error("add contact", ex);
            _addError = NowViewModel.SaveErrorText;
        }
        Raise(nameof(AddError));
        Raise(nameof(HasAddError));
    }
}
