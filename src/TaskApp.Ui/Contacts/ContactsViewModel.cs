using System.Collections.ObjectModel;
using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Contacts;

/// <summary>One contact in the page's list.</summary>
public sealed record ContactRow(Guid Id, string Name, string Detail)
{
    public string SpokenName => $"{Name}, {Detail}";
    public string AutomationId => $"Contacts.Row.{Id:N}";
}

/// <summary>One address, alias or name a contact is known by.</summary>
/// <param name="FromSettings">The owner's own, from settings: changed there, not here.</param>
public sealed record KeyRow(ContactKeyKind Kind, string Value, bool FromSettings)
{
    private string KindName => Kind switch
    {
        ContactKeyKind.Address => "address",
        ContactKeyKind.Alias => "alias",
        _ => "name on messages",
    };

    public string Caption => char.ToUpperInvariant(KindName[0]) + KindName[1..] + (FromSettings ? " · from Settings" : "");
    public bool CanRemove => !FromSettings;
    public string RemoveName => $"Remove {KindName} {Value}";
    public string AutomationId => $"Contacts.Remove.{Kind}.{Value}";
}

/// <summary>One suggested pair on the duplicates list. Neither is merged until the owner confirms.</summary>
public sealed record DuplicateRow(Guid A, Guid B, string NameA, string NameB, string Reason)
{
    private const string Sep = " · ";

    private (string Base, string? Tail) Parts(string name) =>
        name.IndexOf(Sep, StringComparison.Ordinal) is var i and > 0 ? (name[..i], name[(i + Sep.Length)..]) : (name, null);

    /// <summary>Two namesakes read as the name once, and their addresses on the line below.</summary>
    private bool Namesakes => Parts(NameA) is var (a, ra) && Parts(NameB) is var (b, rb)
        && ra is not null && rb is not null && string.Equals(a, b, StringComparison.CurrentCultureIgnoreCase);

    public string Title => Namesakes ? Parts(NameA).Base : $"{NameA} and {NameB}";
    public string Detail => Namesakes ? $"{Parts(NameA).Tail} and {Parts(NameB).Tail}" : string.Empty;
    public bool HasDetail => Detail.Length > 0;
    public string Pair => $"{NameA} and {NameB}";
    public string SpokenName => $"{Pair}. {Reason}";
    public string ReviewName => $"Review {Pair}";
    public string NotSameName => $"{Pair} are not the same person";
    public string ReviewId => $"Contacts.Review.{A:N}.{B:N}";
    public string NotSameId => $"Contacts.NotSame.{A:N}.{B:N}";
}

/// <summary>One of the two contacts on the merge confirm: what it is called, what it is known by, and whether it is kept.</summary>
public sealed record MergeSide(Guid Id, string Name, string KnownText, string Active, bool IsKept, bool IsOwner)
{
    public string Role => IsKept ? "Kept" : "Folded in";
    public string SpokenName => $"{Role}: {Name}. {KnownText.Replace("\n", ", ")}. {Active}.";
    public string AutomationId => $"Contacts.Merge.Side.{Id:N}";
}

/// <summary>A key on the split page, ticked to move to the new contact.</summary>
public sealed class SplitKey(KeyRow key) : Observable
{
    private bool _checked;

    public KeyRow Key { get; } = key;
    public string Label => Key.Value;
    public string Caption => Key.Caption;
    public string SpokenName => $"Move {Key.Value}, {Key.Caption.ToLowerInvariant()}";
    public string AutomationId => $"Contacts.Split.{Key.Kind}.{Key.Value}";
    public bool IsChecked { get => _checked; set => Set(ref _checked, value); }
}

/// <summary>What the page shows. The list and one contact are the two it opened with.</summary>
public enum ContactsPane { List, Duplicates, Detail, Merge, Split, Delete }

/// <summary>The contacts page: the list, and one contact with its edits.</summary>
public sealed class ContactsViewModel : Observable
{
    public const string ContactGoneText = AllTasksViewModel.ContactGoneText;
    public const string NeedsNameText = "A contact needs a name.";
    public const string BadAddressText = "That isn't a mail address.";
    public const string BadAliasText = "That isn't a name.";
    public const string BlankAliasText = "Type a name first.";
    public const string OwnAddressText = "That's already one of your addresses.";
    public const string OwnNameText = "That's already one of your names.";
    public const string OwnerText = "That comes from your settings. Change it in Settings, under You.";
    public const string KeyGoneText = "That was already removed.";
    public const string CantUndoText = "This merge can no longer be undone.";
    public const string SharedMergeText = "A shared address can't be merged. Turn off Shared address first.";
    public const string SplitPickText = "Pick some, but not all, of what it is known by.";
    public const string MergeFailedText = "Couldn't merge these. Try again.";
    private const string NotAllowed = "\0"; // an InvalidOperationException: the reason is looked up
    public const string NoOwnerDeleteText = "You can't delete yourself. Your name comes from Settings.";

    private readonly CoreGateway _core;
    private readonly TaskStore _store;
    private readonly ContactStore _contacts;
    private readonly ContactEditor _editor;
    private readonly TimeProvider _clock;
    private DateTimeOffset? _dismissedAt;
    private string? _lateError;
    private string _undoNames = string.Empty;
    private int _refresh;
    private Guid? _leftFrom;
    private bool _listLoaded;
    private bool _detailLoaded;
    private string _loadedName = string.Empty;
    private string _nameText = string.Empty;
    private string _newAddress = string.Empty;
    private string _newAlias = string.Empty;
    private string? _loadError;
    private string? _saveError;
    private string? _notice;
    private MergeUndo? _undo;
    private string _undoText = string.Empty;
    private Guid _mergeKeep;
    private Guid _mergeFold;
    private bool _ownerStage;
    private ContactsPane _mergeFrom;

    public ContactsViewModel(CoreGateway core, TaskStore store, ContactEditor editor, TimeProvider? clock = null)
    {
        (_core, _store, _editor) = (core, store, editor);
        _clock = clock ?? TimeProvider.System;
        _contacts = new ContactStore(store);
        OpenCommand = new AsyncCommand(p => p is ContactRow row ? OpenAsync(row.Id) : Task.CompletedTask);
        BackCommand = new AsyncCommand(BackAsync);
        RenameCommand = new AsyncCommand(CommitNameAsync);
        AddAddressCommand = new AsyncCommand(() => Add(ContactKeyKind.Address));
        AddAliasCommand = new AsyncCommand(() => Add(ContactKeyKind.Alias));
        RemoveKeyCommand = new AsyncCommand(p => Remove(p as KeyRow));
        ToggleSharedCommand = new AsyncCommand(ToggleShared);
        SetWeightCommand = new AsyncCommand(p => SetWeight(p as WeightChoice));
        OwnerSettingsCommand = new AsyncCommand(() => { OwnerSettingsRequested?.Invoke(); return Task.CompletedTask; });
        DuplicatesCommand = new AsyncCommand(OpenDuplicatesAsync);
        ReviewCommand = new AsyncCommand(p => p is DuplicateRow d ? BeginMerge(d.A, d.B, ContactsPane.Duplicates) : Task.CompletedTask);
        NotSameCommand = new AsyncCommand(p => NotSame(p as DuplicateRow));
        MergeIntoOwnerCommand = new AsyncCommand(MergeIntoOwner);
        SwapCommand = new AsyncCommand(() => BeginMerge(_mergeFold, _mergeKeep, _mergeFrom));
        ConfirmMergeCommand = new AsyncCommand(ConfirmMerge);
        OwnerConfirmCommand = new AsyncCommand(() => MergeNow(true), () => IsOwnerConfirm);
        UndoCommand = new AsyncCommand(UndoMerge);
        Waiting = new WaitingActions(core, RefreshAsync, id => WaitingTasks.Any(r => r.Id == id), "contact");
        Waiting.PropertyChanged += (_, _) => Raise(string.Empty);
        BeginSplitCommand = new AsyncCommand(BeginSplit);
        ConfirmSplitCommand = new AsyncCommand(ConfirmSplit, () => SplitReady);
        BeginDeleteCommand = new AsyncCommand(() => SetPane(ContactsPane.Delete));
        ConfirmDeleteCommand = new AsyncCommand(ConfirmDelete);
    }

    /// <summary>A contact's tasks moved or went: the All tasks filter on <c>from</c> moves to <c>to</c>, or clears if
    /// <c>to</c> is null. Raised on the UI thread after a merge, an undo or a delete.</summary>
    public event Action<Guid, Guid?>? FilterMoved;

    /// <summary>The owner's name and other names are changed in Settings.</summary>
    public event Action? OwnerSettingsRequested;

    public AsyncCommand OpenCommand { get; }
    public AsyncCommand BackCommand { get; }
    public AsyncCommand RenameCommand { get; }
    public AsyncCommand AddAddressCommand { get; }
    public AsyncCommand AddAliasCommand { get; }

    /// <summary>Parameter: one of <see cref="Keys"/>.</summary>
    public AsyncCommand RemoveKeyCommand { get; }

    public AsyncCommand ToggleSharedCommand { get; }

    /// <summary>Parameter: one of <see cref="Weights"/>.</summary>
    public AsyncCommand SetWeightCommand { get; }

    public AsyncCommand OwnerSettingsCommand { get; }

    /// <summary>The "N possible duplicates" link.</summary>
    public AsyncCommand DuplicatesCommand { get; }

    /// <summary>Parameter: one of <see cref="Duplicates"/>. Opens the merge confirm; merges nothing.</summary>
    public AsyncCommand ReviewCommand { get; }

    /// <summary>Parameter: one of <see cref="Duplicates"/>. Dismisses the suggestion for good.</summary>
    public AsyncCommand NotSameCommand { get; }

    /// <summary>On a contact: it is really the owner (another address of theirs). Opens the merge confirm into "You".</summary>
    public AsyncCommand MergeIntoOwnerCommand { get; }

    /// <summary>Keep the other contact instead.</summary>
    public AsyncCommand SwapCommand { get; }

    /// <summary>Merges after the owner has seen both. Into the owner contact it only opens the second ask
    /// (<see cref="OwnerConfirmCommand"/>); it never merges there itself.</summary>
    public AsyncCommand ConfirmMergeCommand { get; }

    /// <summary>The second ask, on its own page and button: the only way to merge into the owner.</summary>
    public AsyncCommand OwnerConfirmCommand { get; }

    public AsyncCommand UndoCommand { get; }
    public AsyncCommand BeginSplitCommand { get; }
    public AsyncCommand ConfirmSplitCommand { get; }
    public AsyncCommand BeginDeleteCommand { get; }
    public AsyncCommand ConfirmDeleteCommand { get; }

    public ObservableCollection<ContactRow> Rows { get; } = [];
    public ObservableCollection<KeyRow> Keys { get; } = [];
    public ObservableCollection<TaskRow> Tasks { get; } = [];

    /// <summary>"Waiting on them" (F7): the open tasks the owner asked this contact for, by when they come back. Empty with
    /// waiting off and for the owner. Its rows act through <see cref="Waiting"/>, the same Chase, Still waiting, Done, Drop
    /// and Undo as the full list.</summary>
    public ObservableCollection<TaskRow> WaitingTasks { get; } = [];

    public bool HasWaiting => WaitingTasks.Count > 0;
    public WaitingActions Waiting { get; }

    /// <summary>Wires Chase on a "Waiting on them" row: the opener for sent mail. Null: no Chase button.</summary>
    public void UseMailOpener(IMailOpener? replyOpener) => Waiting.UseOpener(replyOpener);
    public ObservableCollection<DuplicateRow> Duplicates { get; } = [];
    public ObservableCollection<MergeSide> Sides { get; } = [];
    public ObservableCollection<SplitKey> SplitKeys { get; } = [];

    public IReadOnlyList<WeightChoice> Weights { get; } =
        [.. TaskService.ContactWeights.Select(w => new WeightChoice(w, "Contacts.Weight."))];

    public Guid? SelectedId { get; private set; }
    public ContactsPane Pane { get; private set; }
    public bool IsList => Pane == ContactsPane.List;
    public bool IsDetail => Pane == ContactsPane.Detail;
    public bool ShowsBack => IsDetail || IsDuplicates;
    public bool IsDuplicates => Pane == ContactsPane.Duplicates;
    public bool IsMerge => Pane == ContactsPane.Merge && !_ownerStage;
    public bool IsOwnerConfirm => Pane == ContactsPane.Merge && _ownerStage;
    public bool IsSplit => Pane == ContactsPane.Split;
    public bool IsDelete => Pane == ContactsPane.Delete;
    public bool IsEmpty => IsList && _listLoaded && Rows.Count == 0;

    public bool HasDuplicates => Duplicates.Count > 0;
    public string DuplicatesText => Duplicates.Count == 1 ? "1 possible duplicate" : $"{Duplicates.Count} possible duplicates";
    public string NoDuplicatesText => "No possible duplicates.";
    public bool NoDuplicates => IsDuplicates && _listLoaded && Duplicates.Count == 0;

    /// <summary>What a merge into the owner is about to do, said on its own confirm.</summary>
    public string OwnerConfirmText => Sides.FirstOrDefault(s => !s.IsKept) is { } fold
        ? $"Everything {fold.Name} is known by will become yours, and their asks will read as your own. " +
          "Merge only if that is you."
        : string.Empty;

    public string MergeIntro => "Keep one and fold the other into it. Their tasks, names and addresses move to the one you keep.";
    public string MergeButtonText => Sides.FirstOrDefault(s => s.IsKept) is { } kept
        ? (kept.IsOwner ? "Continue" : $"Merge into {kept.Name}")
        : "Merge";
    public string OwnerMergeButtonText => "Merge into you";
    public string SwapText => Sides.FirstOrDefault(s => !s.IsKept) is { IsOwner: false } other ? $"Keep {other.Name} instead" : string.Empty;
    public bool CanSwap => SwapText.Length > 0 && Sides.All(s => !s.IsOwner);

    /// <summary>Offered right after a merge, until the next change or close.</summary>
    public bool HasUndo => _undo is not null;
    public string UndoText => _undoText;
    public string? Notice => _notice;
    public bool HasNotice => _notice is not null;

    public bool CanSplit => _detailLoaded && Keys.Count(k => k.CanRemove) >= 1 && Keys.Count >= 2;
    public bool CanMergeIntoOwner => _detailLoaded && !IsOwner && !IsShared;
    public bool CanDelete => _detailLoaded && !IsOwner;
    public bool SplitReady => SplitKeys.Count(k => k.IsChecked) is var n && n >= 1 && n < Keys.Count;
    public string SplitIntro => $"Pick what should go to a new contact. Tasks follow the address or name they came from. " +
        $"Notes Task keeps about {Who} stay with {Who}.";
    private string Who => IsOwner ? "you" : Title;
    public string DeleteName => $"Delete {Title}";
    public string DeleteText => $"Delete {Title}? Their tasks stay, with the name from the message, but are no longer linked " +
        "to a contact. Notes Task keeps about them are deleted too. This can't be undone.";

    /// <summary>The open contact's name as the list says it.</summary>
    public string Title { get; private set; } = string.Empty;

    public bool IsOwner { get; private set; }
    public bool CanRename => _detailLoaded && !IsOwner;

    /// <summary>A shared contact is never found by name, so an alias on it would only keep that name from the person.</summary>
    public bool CanAddAlias => CanRename && !IsShared;
    public bool IsShared { get; private set; }
    public bool HasNoKeys => _detailLoaded && Keys.Count == 0;
    public bool HasNoTasks => _detailLoaded && Tasks.Count == 0;
    public string NoTasksText => IsOwner ? "Nothing active from you." : $"Nothing active from {Title}.";

    public string NameText { get => _nameText; set => Set(ref _nameText, value); }
    public string NewAddress { get => _newAddress; set => Set(ref _newAddress, value); }
    public string NewAlias { get => _newAlias; set => Set(ref _newAlias, value); }

    public string? Status => _saveError ?? Waiting.SaveError ?? _loadError;
    public bool HasStatus => Status is not null;

    /// <summary>Opens the page on the list.</summary>
    public Task OpenListAsync()
    {
        _saveError = null;
        Show(null);
        return RefreshAsync();
    }

    public Task OpenAsync(Guid id)
    {
        _saveError = null;
        Show(id);
        return RefreshAsync();
    }

    private Task OpenDuplicatesAsync()
    {
        _saveError = null;
        Show(null, ContactsPane.Duplicates);
        return RefreshAsync();
    }

    /// <summary>One step back: the confirm pages to where they came from, a contact to the list. Saves a name still
    /// being typed.</summary>
    private async Task BackAsync()
    {
        _saveError = _saveError == NeedsNameText && Pane == ContactsPane.Detail ? _saveError : null;
        switch (Pane)
        {
            case ContactsPane.Split or ContactsPane.Delete:
                Pane = ContactsPane.Detail;
                Raise(string.Empty);
                return;
            case ContactsPane.Merge when _mergeFrom == ContactsPane.Detail && SelectedId is not null:
                Pane = ContactsPane.Detail;
                Raise(string.Empty);
                return;
            case ContactsPane.Merge or ContactsPane.Duplicates:
                Show(null, Pane == ContactsPane.Merge ? ContactsPane.Duplicates : ContactsPane.List);
                await RefreshAsync();
                return;
        }
        // A blank name was just refused on leaving the box: that line stays to be read on the list.
        var rename = CommitNameAsync();
        Show(null);
        await rename;
        await RefreshAsync();
    }

    private void Show(Guid? id, ContactsPane? pane = null)
    {
        _refresh++; // a reload of what was showing must not fill what shows now
        _leftFrom = id is null ? SelectedId : null;
        SelectedId = id;
        if (id is null && _lateError is not null) (_saveError, _lateError) = (_lateError, null);
        Pane = pane ?? (id is null ? ContactsPane.List : ContactsPane.Detail);
        _detailLoaded = false;
        _ownerStage = false;
        _notice = null;
        // Never the last contact's name, keys or weight under another.
        Title = _loadedName = NameText = NewAddress = NewAlias = string.Empty;
        IsOwner = IsShared = false;
        Keys.Clear();
        Tasks.Clear();
        WaitingTasks.Clear();
        Waiting.Reset();
        Sides.Clear();
        SplitKeys.Clear();
        Select(null);
        Raise(string.Empty);
    }

    private Task SetPane(ContactsPane pane)
    {
        _saveError = null;
        if (pane == ContactsPane.Delete && IsOwner)
        {
            _saveError = NoOwnerDeleteText;
            Raise(string.Empty);
            return Task.CompletedTask;
        }
        Pane = pane;
        Raise(string.Empty);
        return Task.CompletedTask;
    }

    /// <summary>Where the owner is looking: a result that arrives after they went elsewhere must not write there.</summary>
    private (ContactsPane, Guid?, Guid, Guid) Here => (Pane, SelectedId, _mergeKeep, _mergeFold);

    /// <summary>A refusal belongs to the page it was asked on. Gone from it, it is said on the list, with the names.</summary>
    private void Report(string? error, bool here, string label)
    {
        if (error is null) return;
        if (here) _saveError = error;
        else if (Pane is ContactsPane.List or ContactsPane.Duplicates) _saveError = $"{label}: {error}";
        else _lateError = $"{label}: {error}";
    }

    private void ClearUndo()
    {
        (_undo, _undoText, _notice) = (null, string.Empty, null);
    }

    /// <summary>Reloads what is showing. The latest call wins.</summary>
    public async Task RefreshAsync()
    {
        var seq = ++_refresh;
        var (selected, keep, fold, merging) = (SelectedId, _mergeKeep, _mergeFold, Pane == ContactsPane.Merge);
        try
        {
            var page = await _core.RunAsync(s => _store.Atomic(() => Read(s, selected, merging ? (keep, fold) : null)));
            if (seq != _refresh || SelectedId != selected) return;
            _loadError = null;
            _listLoaded = true;
            Replace(Rows, page.Rows);
            Replace(Duplicates, page.Duplicates);
            if (selected is not null && page.Contact is null)
            {
                _saveError = ContactGoneText;
                Show(null);
            }
            else if (page.Contact is { } contact)
            {
                _detailLoaded = true;
                Title = page.Title;
                (IsOwner, IsShared) = (contact.IsOwner, contact.Shared);
                if (NameText == _loadedName) NameText = contact.DisplayName; // not over what is being typed
                _loadedName = contact.DisplayName;
                Select(contact.Weight ?? 1);
                Replace(Keys, page.Keys);
                Replace(Tasks, page.Tasks);
                Replace(WaitingTasks, page.Waiting);
                Waiting.Prune();
            }
            if (Pane == ContactsPane.Merge && merging && (keep, fold) == (_mergeKeep, _mergeFold))
            {
                // One of the two merged or deleted since it was opened: nothing to confirm any more.
                if (page.Sides.Count == 2) Replace(Sides, page.Sides);
                else
                {
                    _saveError = ContactGoneText;
                    Show(null, ContactsPane.Duplicates);
                }
            }
        }
        catch (Exception ex)
        {
            UiLog.Error("contacts refresh", ex);
            if (seq != _refresh) return;
            _loadError = NowViewModel.LoadErrorText;
        }
        Raise(string.Empty);
    }

    private sealed record Page(List<ContactRow> Rows, Contact? Contact, string Title, List<KeyRow> Keys, List<TaskRow> Tasks,
        List<TaskRow> Waiting, List<DuplicateRow> Duplicates, List<MergeSide> Sides);

    private Page Read(TaskService service, Guid? selected, (Guid Keep, Guid Fold)? merge)
    {
        var counts = service.ActiveTasksByContact();
        var active = counts.ToDictionary(c => c.Contact.Id, c => c.Active);
        // Waiting on them (F7): shown only while it is tracked.
        var waitingOn = service.Options.TrackWaiting ? counts.ToDictionary(c => c.Contact.Id, c => c.Waiting) : [];
        var all = service.ContactsWithKeys();
        var names = ContactNames.For(all);
        var rows = all
            .OrderByDescending(c => c.Contact.IsOwner)
            .ThenBy(c => names[c.Contact.Id], StringComparer.CurrentCultureIgnoreCase)
            .Select(c => new ContactRow(c.Contact.Id, names[c.Contact.Id],
                Detail(c.Contact, c.Address, names[c.Contact.Id], active.GetValueOrDefault(c.Contact.Id),
                    waitingOn.GetValueOrDefault(c.Contact.Id))))
            .ToList();
        var duplicates = _editor.Suggestions()
            .Select(d => new DuplicateRow(d.A, d.B, names[d.A], names[d.B],
                d.Reason == DuplicateReason.SameName ? "Same name" : "One goes by a first name only"))
            .ToList();
        List<MergeSide> sides = [];
        if (merge is var (keep, fold) && all.FirstOrDefault(c => c.Contact.Id == keep) is { } k
            && all.FirstOrDefault(c => c.Contact.Id == fold) is { } f)
        {
            MergeSide Side(ContactWithKeys c, bool kept) => new(c.Contact.Id, names[c.Contact.Id],
                c.Keys.Count == 0 ? "No addresses or names"
                    : string.Join("\n", c.Keys.OrderBy(x => x.Kind).ThenBy(x => x.Value, StringComparer.CurrentCultureIgnoreCase)
                        .Select(x => x.Value).Distinct()),
                (active.GetValueOrDefault(c.Contact.Id) switch { 0 => "Nothing active", 1 => "1 active task", var n => $"{n} active tasks" })
                    + (waitingOn.GetValueOrDefault(c.Contact.Id) is > 0 and var w ? $", {w} waiting on them" : ""),
                kept, c.Contact.IsOwner);
            sides = [Side(k, true), Side(f, false)];
        }
        if (selected is not { } id || all.FirstOrDefault(c => c.Contact.Id == id)?.Contact is not { } contact)
            return new Page(rows, null, string.Empty, [], [], [], duplicates, sides);
        var keys = all.First(c => c.Contact.Id == id).Keys
            .OrderBy(k => k.Kind).ThenBy(k => k.Value, StringComparer.CurrentCultureIgnoreCase)
            .Select(k => new KeyRow(k.Kind, k.Value, contact.IsOwner && k.Origin == ContactKeyOrigin.Owner))
            .ToList();
        var tasks = service.RankActive(id)
            .Select(r => new TaskRow(r.Item.Id, r.Item.Summary, r.Explanation) { Urgency = TaskUrgencyClassifier.Of(r.Item, _clock) }).ToList();
        var waiting = service.RankWaiting(id) // empty with waiting off
            .Select(r => Waiting.Row(r.Item, r.Explanation, ReplyOffer.For(service, r.Item, _clock), TaskUrgencyClassifier.Of(r.Item, _clock))).ToList();
        return new Page(rows, contact, names[id], keys, tasks, waiting, duplicates, sides);
    }

    private static string Detail(Contact contact, string? address, string name, int active, int waiting = 0)
    {
        var parts = new List<string>();
        if (contact.Shared) parts.Add("shared address");
        if (address is not null && !name.Contains(address, StringComparison.Ordinal)) parts.Add(address);
        else if (address is null && !contact.IsOwner && !name.Contains("no address", StringComparison.Ordinal))
            parts.Add("no address");
        parts.Add(active == 0 ? "nothing active" : $"{active} active");
        if (waiting > 0) parts.Add($"{waiting} waiting on them");
        return string.Join(" · ", parts);
    }

    /// <summary>Saves the typed name, if it changed. The owner's comes from settings.</summary>
    public async Task CommitNameAsync()
    {
        if (!CanRename || NameText == _loadedName) return;
        var (before, name) = (_loadedName, NameText.Trim());
        if (name.Length == 0)
        {
            _saveError = NeedsNameText;
            NameText = before;
            Raise(string.Empty);
            return;
        }
        // Taken as saved at once, so leaving the box and going back don't rename twice.
        _loadedName = NameText = name;
        if (name == before) return;
        var id = SelectedId;
        if (!await Change(c => { _editor.Rename(c, name); return null; }, NeedsNameText) && SelectedId == id)
            _loadedName = before;
    }

    private async Task Add(ContactKeyKind kind)
    {
        var address = kind == ContactKeyKind.Address;
        var value = (address ? NewAddress : NewAlias).Trim();
        var refused = value.Length == 0 ? (address ? BadAddressText : BlankAliasText)
            : !address && !value.Any(char.IsLetterOrDigit) ? BadAliasText
            : null;
        if (refused is not null)
        {
            _saveError = refused;
            Raise(string.Empty);
            return;
        }
        var id = SelectedId;
        var added = await Change(c => _editor.AddKey(c, kind, value) is { } holder ? Held(holder, kind) : null,
            address ? BadAddressText : BadAliasText);
        if (!added || SelectedId != id) return;
        if (address) NewAddress = string.Empty;
        else NewAlias = string.Empty;
    }

    /// <summary>Why a key can't be added: another contact holds it.</summary>
    private string Held(Contact holder, ContactKeyKind kind)
    {
        if (holder.IsOwner) return kind == ContactKeyKind.Address ? OwnAddressText : OwnNameText;
        return $"Already on {ContactNames.For(_core.Service.ContactsWithKeys())[holder.Id]}.";
    }

    private Task Remove(KeyRow? key) => key is null
        ? Task.CompletedTask
        : Change(c => _editor.RemoveKey(c, key.Kind, key.Value) ? null : KeyGoneText);

    private Task ToggleShared()
    {
        var shared = !IsShared;
        return Change(c => { _editor.SetShared(c, shared); return null; });
    }

    private Task SetWeight(WeightChoice? choice) => choice is null
        ? Task.CompletedTask
        : Change(c => _core.Service.SetContactWeight(c, choice.Value) ? null : ContactGoneText);

    /// <summary>Runs one edit of the open contact and reloads. False, with the reason in <see cref="Status"/>, when it
    /// was refused or failed.</summary>
    /// <param name="work">The edit; returns why it was refused, or null.</param>
    private async Task<bool> Change(Func<Guid, string?> work, string invalid = BadAliasText)
    {
        if (SelectedId is not { } id) return false;
        var title = Title;
        _saveError = null;
        ClearUndo();
        var (said, error) = await Attempt(_ => work(id), invalid, OwnerText);
        var refusal = error ?? said;
        // Only where the owner is still looking at that contact. On the list just left (a name refused as they went
        // back) it is said with the name; on any other contact it would read as that contact's.
        if (SelectedId == id) _saveError = refusal;
        else if (refusal is not null && SelectedId is null && _leftFrom == id)
            _saveError = title.Length > 0 ? $"{title}: {refusal}" : refusal;
        await RefreshAsync(); // also puts a switch or chip back after a refusal, and leaves a contact that is gone
        return refusal is null;
    }

    /// <summary>One edit in one transaction, then <see cref="CoreGateway.Changed"/>. The result, or why it failed.</summary>
    /// <param name="invalid">Said for an argument the editor refused.</param>
    /// <param name="notAllowed">Said for an operation the editor refused (the owner, a shared contact).</param>
    private async Task<(T? Value, string? Error)> Attempt<T>(Func<TaskService, T> work, string invalid, string notAllowed)
    {
        try
        {
            return (await _core.ActAsync(s => _store.Atomic(() => work(s))), null);
        }
        catch (KeyNotFoundException)
        {
            return (default, ContactGoneText);
        }
        catch (ArgumentException)
        {
            return (default, invalid);
        }
        catch (InvalidOperationException ex)
        {
            UiLog.Error("contact edit refused", ex);
            return (default, notAllowed);
        }
        catch (Exception ex)
        {
            UiLog.Error("contact edit", ex);
            return (default, NowViewModel.SaveErrorText);
        }
    }

    // ---- Duplicates and merge ----

    /// <summary>"Not the same": the pair is never suggested again. A second press right after is ignored: the next pair
    /// slides under the same button, and a double-click must not dismiss it too.</summary>
    private async Task NotSame(DuplicateRow? row)
    {
        if (row is null) return;
        if (_dismissedAt is { } at && _clock.GetUtcNow() - at < TimeSpan.FromMilliseconds(500)) return;
        _saveError = null;
        ClearUndo();
        var where = Here;
        var (_, error) = await Attempt(_ => { _editor.NotSame(row.A, row.B); return 0; }, NowViewModel.SaveErrorText, OwnerText);
        _dismissedAt = _clock.GetUtcNow();
        Report(error, Here == where, row.Pair);
        await RefreshAsync();
    }

    /// <summary>Opens the merge confirm for two contacts. Nothing is merged until it is confirmed there.</summary>
    private Task BeginMerge(Guid keep, Guid fold, ContactsPane from)
    {
        (_mergeKeep, _mergeFold, _mergeFrom, _ownerStage) = (keep, fold, from, false);
        _saveError = null;
        Sides.Clear();
        Pane = ContactsPane.Merge;
        Raise(string.Empty);
        return RefreshAsync();
    }

    private async Task MergeIntoOwner()
    {
        if (SelectedId is not { } id) return;
        var owner = await _core.RunAsync(s => s.ContactsWithKeys().FirstOrDefault(c => c.Contact.IsOwner)?.Contact.Id);
        if (SelectedId != id) return;
        if (owner is not { } keep)
        {
            _saveError = OwnerText;
            Raise(string.Empty);
            return;
        }
        await BeginMerge(keep, id, ContactsPane.Detail);
    }

    private async Task ConfirmMerge()
    {
        if (Pane != ContactsPane.Merge || Sides.FirstOrDefault(s => s.IsKept) is not { } kept) return;
        if (kept.IsOwner)
        {
            // Only the second look opens here: nothing has happened yet, and this command never merges into the owner.
            _ownerStage = true;
            Raise(string.Empty);
            OwnerConfirmCommand.RaiseCanExecuteChanged();
            return;
        }
        await MergeNow(false);
    }

    private async Task MergeNow(bool confirmOwner)
    {
        if (Pane != ContactsPane.Merge || Sides.FirstOrDefault(s => s.IsKept) is not { } kept
            || Sides.FirstOrDefault(s => !s.IsKept) is not { } folded) return;
        if (kept.IsOwner != confirmOwner) return;
        var (keep, fold, from, where) = (kept.Id, folded.Id, _mergeFrom, Here);
        var label = $"{kept.Name} and {folded.Name}";
        _saveError = null;
        ClearUndo();
        var (undo, error) = await Attempt(_ => _editor.Merge(keep, fold, null, confirmOwner), NowViewModel.SaveErrorText, NotAllowed);
        var here = Here == where; // the owner may have gone elsewhere while this waited
        if (undo is null)
        {
            if (error == NotAllowed)
                error = await _core.RunAsync(s => s.ContactsWithKeys().Any(c => c.Contact.Shared && (c.Contact.Id == keep || c.Contact.Id == fold)))
                    ? SharedMergeText : MergeFailedText;
            Report(error ?? NowViewModel.SaveErrorText, here, label);
            await RefreshAsync();
            return;
        }
        (_undo, _undoText, _undoNames) = (undo, $"Merged {folded.Name} into {kept.Name}.", label);
        FilterMoved?.Invoke(fold, keep);
        if (here) Show(null, from == ContactsPane.Duplicates ? ContactsPane.Duplicates : ContactsPane.List);
        await RefreshAsync();
    }

    private async Task UndoMerge()
    {
        if (_undo is not { } undo) return;
        _saveError = null;
        var (where, label) = (Here, _undoNames);
        var (restored, error) = await Attempt(_ => _editor.Undo(undo), NowViewModel.SaveErrorText, NowViewModel.SaveErrorText);
        var here = Here == where;
        if (error is not null)
            Report(error, here, label); // the bar stays: nothing was decided
        else if (ReferenceEquals(_undo, undo)) // a newer merge's offer is not ours to clear
        {
            ClearUndo();
            if (restored) FilterMoved?.Invoke(undo.KeptId, null);
            else Report(CantUndoText, here, label); // no reason guessed; nothing was changed
            _notice = restored ? "Merge undone." : null;
        }
        else if (restored) FilterMoved?.Invoke(undo.KeptId, null);
        await RefreshAsync();
    }

    // ---- Split and delete ----

    private Task BeginSplit()
    {
        if (!CanSplit) return Task.CompletedTask;
        _saveError = null;
        SplitKeys.Clear();
        foreach (var key in Keys.Where(k => k.CanRemove))
        {
            var row = new SplitKey(key);
            row.PropertyChanged += (_, _) =>
            {
                Raise(nameof(SplitReady));
                ConfirmSplitCommand.RaiseCanExecuteChanged();
            };
            SplitKeys.Add(row);
        }
        return SetPane(ContactsPane.Split);
    }

    private async Task ConfirmSplit()
    {
        if (SelectedId is not { } id || !SplitReady) return;
        var picks = SplitKeys.Where(k => k.IsChecked).Select(k => (k.Key.Kind, k.Key.Value)).ToList();
        _saveError = null;
        ClearUndo();
        var (where, name) = (Here, Title);
        var (made, error) = await Attempt(_ => (Guid?)_editor.Split(id, picks), SplitPickText, OwnerText);
        var here = Here == where;
        if (!here)
        {
            Report(error, false, name);
            await RefreshAsync();
            return;
        }
        if (error is null && made is { } newId)
        {
            var newName = await _core.RunAsync(s => ContactNames.For(s.ContactsWithKeys()).GetValueOrDefault(newId, "a new contact"));
            var addresses = picks.Count(p => p.Kind == ContactKeyKind.Address);
            if (picks.Any(p => p.Value == newName)) newName = "a new contact"; // the name would only repeat what moved
            Pane = ContactsPane.Detail;
            _notice = picks.Count == 1 ? $"Moved {picks[0].Value} to {newName}."
                : $"Moved {picks.Count} {(addresses == picks.Count ? "addresses" : addresses == 0 ? "names" : "addresses and names")} to {newName}.";
        }
        else _saveError = error;
        await RefreshAsync();
    }

    private async Task ConfirmDelete()
    {
        if (SelectedId is not { } id || IsOwner)
        {
            _saveError = IsOwner ? NoOwnerDeleteText : _saveError;
            Raise(string.Empty);
            return;
        }
        var name = Title;
        _saveError = null;
        ClearUndo();
        var where = Here;
        var (deleted, error) = await Attempt(_ => _editor.Delete(id), NowViewModel.SaveErrorText, NoOwnerDeleteText);
        var here = Here == where;
        if (error is not null)
        {
            Report(error, here, name); // on this contact's confirm, with the reason, if still there
            Raise(string.Empty);
            return;
        }
        FilterMoved?.Invoke(id, null);
        if (here) Show(null);
        if (deleted && here) _notice = $"Deleted {name}.";
        else if (!deleted) Report(ContactGoneText, here, name);
        await RefreshAsync();
    }

    private void Select(double? weight)
    {
        foreach (var w in Weights) w.IsSelected = w.Value == weight;
    }

    /// <summary>Only when it differs, so a refresh never takes keyboard focus from a row.</summary>
    private static void Replace<T>(ObservableCollection<T> rows, List<T> now)
    {
        if (rows.SequenceEqual(now)) return;
        rows.Clear();
        foreach (var row in now) rows.Add(row);
    }
}
