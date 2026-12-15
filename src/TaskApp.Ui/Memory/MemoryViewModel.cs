using TaskApp.Core;

namespace TaskApp.Ui.Memory;

public sealed record ContactChoice(Guid Id, string Name);

/// <summary>A task behind a note, and what the owner did with it.</summary>
public sealed record EvidenceLine(string Summary, string What)
{
    public string Dotted => What.Length == 0 ? "" : $" · {What}";
}

public sealed record MemoryGroup(string Heading, IReadOnlyList<MemoryRow> Rows);

public sealed class MemoryRow(MemoryEntry entry, IReadOnlyList<EvidenceLine> why) : Observable
{
    private bool _showWhy, _editing;
    private string _draft = "", _draftGloss = "";

    public Guid Id => entry.Note.Id;
    public NoteFields Fields => entry.Note.Fields;
    public string Sentence => entry.Sentence;
    public bool Pinned => entry.Note.Pinned;
    public bool CanEdit => Fields.Kind != MemoryKind.EffortFact;
    public bool IsTerm => Fields.Kind == MemoryKind.Term;
    public bool ByOwner => entry.Note.Origin == MemoryOrigin.Owner;
    public string EditLabel => Fields.Kind switch { MemoryKind.Role => "Role", MemoryKind.Term => "Name", _ => "Topic" };
    public int MaxLength => MemoryViewModel.MaxLength(Fields.Kind);
    public IReadOnlyList<EvidenceLine> Why => why;
    public string NoWhy => why.Count > 0 ? "" : ByOwner ? "No tasks behind it. You wrote it." : "No tasks behind it.";

    public string Caption
    {
        get
        {
            var tasks = entry.Evidence.Select(e => e.TaskId).Distinct().Count();
            string?[] parts =
            [
                tasks == 0 ? null : tasks == 1 ? "from 1 task" : $"from {tasks} tasks",
                ByOwner ? "by you" : "written by Task",
                Pinned ? "pinned" : null,
            ];
            return string.Join(" · ", parts.OfType<string>());
        }
    }

    public bool ShowWhy { get => _showWhy; set => Set(ref _showWhy, value); }
    public bool IsEditing { get => _editing; set => Set(ref _editing, value); }

    /// <summary>The field being edited: the text, the topic, or a name (with <see cref="DraftGloss"/>).</summary>
    public string Draft { get => _draft; set => Set(ref _draft, value); }

    public string DraftGloss { get => _draftGloss; set => Set(ref _draftGloss, value); }
}

/// <summary>
/// "What Task knows about your work" (docs/CONTACTS-PROFILE.md, "UI"). Note text stays on the device and is never
/// logged here.
/// </summary>
public sealed class MemoryViewModel(
    CoreGateway core, MemoryStore memory, ContactStore contacts, Action? interruptLearning = null) : Observable
{
    /// <summary>The longest a role, and a topic, name or meaning, may be.</summary>
    public const int RoleMaxLength = 200;

    public const int FieldMaxLength = 40;

    private static readonly (MemoryKind Kind, string Heading)[] Headings =
    [
        (MemoryKind.Role, "Your role"), (MemoryKind.Work, "Recurring work"), (MemoryKind.Person, "People"),
        (MemoryKind.NotMine, "Not yours"), (MemoryKind.Term, "Names"), (MemoryKind.EffortFact, "Effort"),
    ];

    private IReadOnlyList<MemoryGroup> _groups = [];
    private IReadOnlyList<ContactChoice> _contacts = [];
    private bool _busy, _reload, _isEmpty, _loadFailed, _confirmingReset, _alsoMine;
    private string _error = "", _notice = "", _addText = "", _addGloss = "";
    private MemoryKind _addKind = MemoryKind.Role;
    private ContactChoice? _addContact;

    public IReadOnlyList<MemoryGroup> Groups { get => _groups; private set => Set(ref _groups, value); }
    public bool IsEmpty { get => _isEmpty; private set => Set(ref _isEmpty, value); }
    public bool LoadFailed { get => _loadFailed; private set => Set(ref _loadFailed, value); }
    public string Error { get => _error; private set => Set(ref _error, value); }
    public string Notice { get => _notice; private set => Set(ref _notice, value); }

    /// <summary>Everyone but the owner, for a person note.</summary>
    public IReadOnlyList<ContactChoice> Contacts { get => _contacts; private set => Set(ref _contacts, value); }

    public MemoryKind AddKind
    {
        get => _addKind;
        set
        {
            if (!Set(ref _addKind, value)) return;
            Raise(nameof(AddLabel));
            Raise(nameof(AddsTerm));
            Raise(nameof(AddsPerson));
            Raise(nameof(AddMaxLength));
            RaiseContactState();
            Raise(nameof(CanAdd));
        }
    }

    public string AddText { get => _addText; set { if (Set(ref _addText, value)) Raise(nameof(CanAdd)); } }
    public string AddGloss { get => _addGloss; set { if (Set(ref _addGloss, value)) Raise(nameof(CanAdd)); } }
    public bool AddsTerm => AddKind == MemoryKind.Term;
    public bool AddsPerson => AddKind == MemoryKind.Person;

    public ContactChoice? AddContact
    {
        get => _addContact;
        set
        {
            if (!Set(ref _addContact, value)) return;
            Raise(nameof(ContactLabel));
            Raise(nameof(CanAdd));
        }
    }

    public string ContactLabel => AddContact?.Name ?? "Choose a person";
    public bool CanPickContact => AddsPerson && Contacts.Count > 0;
    public bool LacksContacts => AddsPerson && Contacts.Count == 0;
    public int AddMaxLength => MaxLength(AddKind);

    public string AddLabel => AddKind switch
    {
        MemoryKind.Role => "What your job is",
        MemoryKind.Work => "The recurring work, such as pricing proposals",
        MemoryKind.Person => "What they ask you for",
        MemoryKind.NotMine => "What isn't yours, such as holiday rotas",
        _ => "The name",
    };

    /// <summary>False while notes are being read or written: the actions are disabled then.</summary>
    public bool IsIdle => !_busy;

    public bool CanAdd => IsIdle && Filled;

    private bool Filled => !string.IsNullOrWhiteSpace(AddText)
        && (!AddsTerm || !string.IsNullOrWhiteSpace(AddGloss)) && (!AddsPerson || AddContact is not null);

    public bool ConfirmingReset { get => _confirmingReset; set { if (Set(ref _confirmingReset, value)) AlsoMine = false; } }
    public bool AlsoMine { get => _alsoMine; set => Set(ref _alsoMine, value); }

    /// <summary>Brings the effort facts up to date, then shows every note.</summary>
    /// <remarks>The last action's result stays. Asked for during an action, it runs after it.</remarks>
    public async Task LoadAsync()
    {
        _reload = true;
        if (!_busy) await BusyAsync(() => Task.CompletedTask);
    }

    public static int MaxLength(MemoryKind kind) => kind == MemoryKind.Role ? RoleMaxLength : FieldMaxLength;

    public void ToggleWhy(MemoryRow row) => row.ShowWhy = !row.ShowWhy;

    public void StartEdit(MemoryRow row)
    {
        if (!row.CanEdit) return;
        row.Draft = (row.Fields.Kind switch
        {
            MemoryKind.Role => row.Fields.Text,
            MemoryKind.Term => row.Fields.Name,
            _ => row.Fields.Topic,
        }) ?? "";
        row.DraftGloss = row.Fields.Gloss ?? "";
        row.IsEditing = true;
    }

    public void CancelEdit(MemoryRow row) => row.IsEditing = false;

    public Task SaveEditAsync(MemoryRow row) => ActAsync("Couldn't save that. Try again.", async () =>
    {
        var fields = Fields(row.Fields.Kind, row.Draft, row.DraftGloss, row.Fields.ContactId);
        if (Problem(fields) is { } problem)
        {
            Error = problem;
            return;
        }
        var result = await core.RunAsync(_ => memory.Edit(row.Id, fields));
        // Refused edits keep the box open, so the typing isn't lost.
        if (result.Outcome is MemoryWrite.Merged or MemoryWrite.Missing) row.IsEditing = false;
        await ReadAsync();
        Say(result.Outcome, adding: false);
    });

    public Task AddAsync() => ActAsync("Couldn't save that. Try again.", async () =>
    {
        if (!Filled) return;
        var fields = Fields(AddKind, AddText, AddGloss, AddsPerson ? AddContact!.Id : null);
        if (Problem(fields) is { } problem)
        {
            Error = problem;
            return;
        }
        var result = await core.RunAsync(_ => memory.Add(fields, MemoryOrigin.Owner));
        if (result.Outcome is MemoryWrite.Added or MemoryWrite.Merged) AddText = AddGloss = "";
        await ReadAsync();
        Say(result.Outcome, adding: true);
    });

    public Task TogglePinAsync(MemoryRow row) => ActAsync($"Couldn't {(row.Pinned ? "unpin" : "pin")} that. Try again.", async () =>
    {
        var found = await core.RunAsync(_ => memory.SetPinned(row.Id, !row.Pinned));
        await ReadAsync();
        if (!found) Say(MemoryWrite.Missing, adding: false);
    });

    public Task DeleteAsync(MemoryRow row) => ActAsync("Couldn't delete that. Try again.", async () =>
    {
        var found = await core.RunAsync(_ => memory.Delete(row.Id));
        await ReadAsync();
        if (!found) Say(MemoryWrite.Missing, adding: false);
        else Notice = row.ByOwner ? "Deleted." : "Deleted. Task won't write it again until you reset.";
    });

    public Task ResetAsync() => ActAsync("Couldn't reset. Try again.", async () =>
    {
        var alsoMine = AlsoMine;
        interruptLearning?.Invoke(); // a reflect call in flight is cancelled, not waited for
        await core.RunAsync(_ =>
        {
            memory.Reset(alsoMine);
            return true;
        });
        ConfirmingReset = false;
        await ReadAsync();
        Notice = alsoMine ? "Reset. All notes are deleted." : "Reset. Your own notes are still here.";
    });

    /// <summary>What a write's outcome means to the owner.</summary>
    public static (string Notice, string Error) Describe(MemoryWrite outcome, bool adding) => outcome switch
    {
        MemoryWrite.Added => ("Note added.", ""),
        MemoryWrite.Merged => (adding ? "You already had that note, so it was updated." : "Saved.", ""),
        MemoryWrite.Unchanged => ("", "Another of your notes already says that."),
        MemoryWrite.Deleted => ("", "You deleted that note before, so it wasn't added."),
        MemoryWrite.Full => ("", adding
            ? $"You have {MemoryStore.OwnerCap} notes of your own. Delete a note to add one."
            : $"Editing this makes it yours, and you have {MemoryStore.OwnerCap} already. Delete one of yours first."),
        _ => ("", adding ? "That contact is gone. Choose another." : "That note is gone."),
    };

    private void Say(MemoryWrite outcome, bool adding) => (Notice, Error) = Describe(outcome, adding);

    private static NoteFields Fields(MemoryKind kind, string text, string gloss, Guid? contact) => kind switch
    {
        MemoryKind.Role => new(kind, Text: text.Trim()),
        MemoryKind.Term => new(kind, Name: text.Trim(), Gloss: gloss.Trim()),
        _ => new(kind, text.Trim(), contact),
    };

    /// <summary>What the store would refuse, in plain words.</summary>
    private static string? Problem(NoteFields f)
    {
        var main = f.Kind switch { MemoryKind.Role => f.Text, MemoryKind.Term => f.Name, _ => f.Topic };
        if (string.IsNullOrEmpty(main) || (f.Kind == MemoryKind.Term && string.IsNullOrEmpty(f.Gloss)))
            return "Type something first.";
        if (main.Length > MaxLength(f.Kind) || f.Gloss?.Length > FieldMaxLength)
            return $"Keep it to {MaxLength(f.Kind)} characters or fewer.";
        return f.Kind != MemoryKind.Role && MemoryText.Key(f) is null ? "Use a word that says what it's about." : null;
    }

    private async Task ActAsync(string failed, Func<Task> act)
    {
        if (_busy) return;
        await BusyAsync(async () =>
        {
            Error = Notice = "";
            try { await act(); }
            catch (Exception ex)
            {
                UiLog.Error("memory: write", ex);
                Error = failed;
            }
        });
    }

    /// <summary>One read or write at a time, so a double press can't add a note twice.</summary>
    private async Task BusyAsync(Func<Task> work)
    {
        SetBusy(true);
        try
        {
            await work();
            while (_reload)
            {
                _reload = false;
                await ReadAsync(refresh: true);
            }
        }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        Raise(nameof(IsIdle));
        Raise(nameof(CanAdd));
    }

    /// <summary>One line for each task behind a note, as many as its caption counts.</summary>
    public static IReadOnlyList<EvidenceLine> WhyLines(MemoryEntry entry, Func<Guid, TaskItem?> task) =>
        entry.Evidence.GroupBy(e => e.TaskId).Select(g =>
        {
            if (task(g.Key) is not { } found) return new EvidenceLine("A task that can't be read", "");
            var done = g.Select(e => e.Action switch
            {
                MemoryAction.Effort => $"you set it to {found.Effort}",
                MemoryAction.Done => "done",
                MemoryAction.Dropped => "dropped",
                _ => "not for you",
            });
            return new EvidenceLine(found.Summary, string.Join(", ", done.Distinct()));
        }).ToList();

    private async Task ReadAsync(bool refresh = false)
    {
        try
        {
            var (entries, why, people) = await core.RunAsync(service =>
            {
                if (refresh) memory.Refresh();
                var entries = memory.List();
                var why = entries.ToDictionary(e => e.Note.Id, e => WhyLines(e, service.Get));
                var people = contacts.All().Where(c => !c.IsOwner)
                    .OrderBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                    .Select(c => new ContactChoice(c.Id, c.DisplayName)).ToList();
                return (entries, why, people);
            });
            Show(entries, why, people);
            LoadFailed = false;
        }
        catch (Exception ex)
        {
            UiLog.Error("memory: load", ex);
            Groups = [];
            IsEmpty = false;
            LoadFailed = true;
        }
    }

    /// <summary>Rows keep their open "why" and half-typed edit across a re-read.</summary>
    private void Show(IReadOnlyList<MemoryEntry> entries, Dictionary<Guid, IReadOnlyList<EvidenceLine>> why,
        IReadOnlyList<ContactChoice> people)
    {
        var old = Groups.SelectMany(g => g.Rows).ToDictionary(r => r.Id);
        var rows = entries.Select(e =>
        {
            var row = new MemoryRow(e, why[e.Note.Id]);
            if (old.TryGetValue(row.Id, out var was))
                (row.ShowWhy, row.IsEditing, row.Draft, row.DraftGloss) =
                    (was.ShowWhy, was.IsEditing, was.Draft, was.DraftGloss);
            return row;
        }).ToList();
        // The store's order (the owner's first, then pinned) holds within each group.
        Groups = Headings
            .Select(h => new MemoryGroup(h.Heading, rows.Where(r => r.Fields.Kind == h.Kind).ToList()))
            .Where(g => g.Rows.Count > 0)
            .ToList();
        IsEmpty = rows.Count == 0;
        Contacts = people;
        AddContact = people.FirstOrDefault(c => c.Id == AddContact?.Id);
        RaiseContactState();
    }

    private void RaiseContactState()
    {
        Raise(nameof(ContactLabel));
        Raise(nameof(CanPickContact));
        Raise(nameof(LacksContacts));
    }
}
