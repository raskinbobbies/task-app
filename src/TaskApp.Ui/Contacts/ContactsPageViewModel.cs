using System.Collections.ObjectModel;
using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Contacts;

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
public sealed class ContactPageRow
{
    private readonly string _searchIndex;

    public ContactPageRow(Guid id, string name, string fullName, string email, int activeCount, int waitingCount, double? weight, IEnumerable<string> keys)
    {
        Id = id;
        Name = name;
        FullName = fullName;
        Email = email;
        ActiveCount = activeCount;
        WaitingCount = waitingCount;
        var mapped = ContactsPageViewModel.MapWeightToTier(weight);
        Priorities = [.. ContactsPageViewModel.PriorityTiers.Select(t => new ContactPriorityChip(this, t.Label, t.Weight, t.Weight == mapped))];
        _searchIndex = string.Join('\n', new[] { name, email }.Concat(keys).Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    public Guid Id { get; }
    public string Name { get; }
    public string FullName { get; }
    public string Email { get; }
    public bool HasEmail => Email.Length > 0;
    public int ActiveCount { get; }
    public int WaitingCount { get; }
    public bool HasTasks => ActiveCount > 0 || WaitingCount > 0;

    public string TaskCountText => (ActiveCount, WaitingCount) switch
    {
        (0, 0) => "No open tasks",
        (> 0, 0) => $"{ActiveCount} open",
        (0, > 0) => $"{WaitingCount} waiting",
        _ => $"{ActiveCount} open · {WaitingCount} waiting",
    };

    public string DetailText => HasEmail ? $"{Email} · {TaskCountText}" : TaskCountText;
    public string RadioGroup => $"ContactPriority_{Id:N}";
    public string AutomationId => $"Contacts.Row.{Id:N}";
    public string ViewTasksAutomationId => $"Contacts.ViewTasks.{Id:N}";
    public string ViewTasksName => $"View tasks for {Name}";
    public IReadOnlyList<ContactPriorityChip> Priorities { get; }

    public ContactChoice ToChoice() => new(Id, Name, FullName, ActiveCount, WaitingCount);

    public bool Matches(string query) =>
        _searchIndex.Contains(query, StringComparison.CurrentCultureIgnoreCase);

    internal void SelectWeight(double weight)
    {
        var mapped = ContactsPageViewModel.MapWeightToTier(weight);
        foreach (var chip in Priorities) chip.IsSelected = chip.Weight == mapped;
    }
}

/// <summary>The Contacts sidebar page: searchable list of saved contacts, plain-English priority (Low / Normal / High / Top),
/// and a link to jump to All tasks filtered to that person.</summary>
public sealed class ContactsPageViewModel : Observable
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

    private readonly CoreGateway _core;
    private readonly List<ContactPageRow> _all = [];
    private string _search = string.Empty;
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

    public ContactsPageViewModel(CoreGateway core)
    {
        _core = core;
        NewPriorities = [.. PriorityTiers.Select(t => new NewContactPriorityChip(t, t == _newPriority))];
        ClearSearchCommand = new AsyncCommand(() => { SearchText = string.Empty; return Task.CompletedTask; }, () => HasSearch);
        CloseCommand = new AsyncCommand(() => { Closed?.Invoke(); return Task.CompletedTask; });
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
    }

    public event Action? Closed;
    public event Action<ContactChoice>? ContactTasksRequested;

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
            ApplyFilter();
        }
    }

    public bool HasSearch => _search.Trim().Length > 0;
    public bool IsEmpty => _loaded && Rows.Count == 0;
    public string EmptyText => HasSearch
        ? $"No contacts match \u201c{_search.Trim()}\u201d."
        : "No contacts yet. Task adds the people who ask you for things.";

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

    public Task OpenAsync()
    {
        _saveError = _notice = null;
        _search = string.Empty;
        ResetAddForm(open: false);
        ClearSearchCommand.RaiseCanExecuteChanged();
        Raise(string.Empty);
        return RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        var seq = ++_refresh;
        try
        {
            var (everyone, counts, tracking) = await _core.RunAsync(s =>
                (s.ContactsWithKeys(), s.ActiveTasksByContact(), s.Options.TrackWaiting));
            if (seq != _refresh) return;
            _loadError = null;
            _loaded = true;
            var names = ContactNames.For(everyone);
            var countsById = counts.ToDictionary(c => c.Contact.Id);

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
                    return new ContactPageRow(c.Contact.Id, name, full, email, active, waiting, c.Contact.Weight,
                        c.Keys.Select(k => k.Value));
                })
                .OrderByDescending(r => r.ActiveCount + r.WaitingCount)
                .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase);
            _all.AddRange(rows);
            ApplyFilter();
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
        var query = _search.Trim();
        var filtered = query.Length == 0 ? _all : _all.Where(r => r.Matches(query)).ToList();
        Rows.Clear();
        foreach (var row in filtered) Rows.Add(row);
        Raise(string.Empty);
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
            var (result, holderName) = await _core.RunAsync(s =>
            {
                var r = s.AddContact(name, email, weight);
                var existing = r.ExistingHolder is { } h
                    ? ContactNames.For(s.ContactsWithKeys()).GetValueOrDefault(h.Id, h.DisplayName)
                    : null;
                return (r, existing);
            });

            if (result.Contact is { } added)
            {
                _notice = $"Added {added.DisplayName}.";
                ResetAddForm(open: false);
                _core.NotifyChanged();
                await RefreshAsync();
                return;
            }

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
