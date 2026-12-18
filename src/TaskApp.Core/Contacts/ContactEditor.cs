namespace TaskApp.Core;

/// <summary>Why two contacts are suggested as one person.</summary>
public enum DuplicateReason
{
    /// <summary>Both hold the same full name (a name key, alias or display name).</summary>
    SameName,

    /// <summary><see cref="DuplicateSuggestion.A"/> is known by one word only, the first name of the other.</summary>
    FirstName,
}

/// <summary>Two contacts that might be one person. Never merged until the owner says so.</summary>
public sealed record DuplicateSuggestion(Guid A, Guid B, DuplicateReason Reason);

/// <summary>Why <see cref="ContactEditor.AddContact"/> refused to create a contact.</summary>
public enum AddContactError { None, BlankName, InvalidName, OwnName, InvalidEmail, OwnAddress, DuplicateEmail }

/// <summary>Outcome of <see cref="ContactEditor.AddContact"/>: either the created contact or the reason it was refused.</summary>
public sealed record AddContactResult(Contact? Contact, AddContactError Error = AddContactError.None, Contact? ExistingHolder = null);

/// <summary>What <see cref="ContactEditor.Merge"/> changed, kept in memory so <see cref="ContactEditor.Undo"/> can put
/// it back. Nothing of it is stored.</summary>
public sealed class MergeUndo
{
    internal Contact Kept { get; init; } = null!;

    /// <summary>The kept contact's row as the merge left it: undo restores a field only while it still holds this.</summary>
    internal Contact Merged { get; init; } = null!;
    internal Contact Folded { get; init; } = null!;
    internal IReadOnlyList<ContactKey> FoldedKeys { get; init; } = [];
    internal IReadOnlyList<(ContactKeyKind Kind, string Norm)> MovedKeys { get; init; } = [];
    internal IReadOnlyList<Guid> MovedTasks { get; init; } = [];

    /// <summary>The kept contact's own tasks at the merge: undo never moves these to the folded contact.</summary>
    internal IReadOnlyList<Guid> KeptTasks { get; init; } = [];

    /// <summary>The memory rows the merge changed (person notes, evidence, tombstones), as they were.</summary>
    internal MemoryMove? Memory { get; init; }
    internal IReadOnlyList<NotSamePair> FoldedPairs { get; init; } = [];
    internal IReadOnlyList<Guid> PairsAdded { get; init; } = [];

    public Guid KeptId => Kept.Id;
    public Guid FoldedId => Folded.Id;
}

/// <summary>
/// The owner's operations on contacts (<c>docs/CONTACTS-PROFILE.md</c>, "Identity resolution" → Merge, Split, Edit,
/// Delete). Each runs in one <see cref="TaskStore.Atomic{T}"/>. A wrong merge is worse than a duplicate: nothing here
/// runs on its own, and <see cref="Suggestions"/> only lists. The owner contact's keys from settings are refused here
/// (they belong to settings); addresses the owner adds to it are stored with origin <c>auto</c>, which
/// <see cref="ContactResolver.SyncOwner"/> leaves alone. Names and aliases of the owner belong in settings only (rule 1
/// by name reads settings). Logs counts only.
/// </summary>
public sealed class ContactEditor(TaskStore store, TimeProvider clock, Action<string>? log = null)
{
    private readonly ContactStore _contacts = new(store);
    private readonly MemoryStore _memory = new(store, clock, log);

    private DateTimeOffset UtcNow => clock.GetUtcNow();

    /// <summary>
    /// Pairs that might be one person: two contacts holding the same normalised full name, or a contact known by one
    /// word only and a contact whose first name it is. Without the owner (a namesake must never be one click from
    /// joining it), <c>shared</c> contacts and "not the same" pairs. <see cref="DuplicateSuggestion.A"/> is the older
    /// contact (for <see cref="DuplicateReason.FirstName"/>, the one-word one).
    /// </summary>
    public IReadOnlyList<DuplicateSuggestion> Suggestions() => store.Atomic(() =>
    {
        var contacts = _contacts.All().Where(c => !c.Shared && !c.IsOwner).ToList();
        var order = contacts.Select((c, i) => (c.Id, i)).ToDictionary(x => x.Id, x => x.i);
        var names = contacts.ToDictionary(c => c.Id,
            c => IsAddress(c.DisplayName) || ContactKeys.NormalizeName(c.DisplayName) is not { } n ? [] : new HashSet<string> { n });
        using (var cmd = store.Command("SELECT contact_id, norm FROM contact_keys WHERE kind <> 'address';"))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                if (names.TryGetValue(Guid.Parse(r.GetString(0)), out var set)) set.Add(r.GetString(1));
        var notSame = _contacts.NotSame().Select(p => (p.A, p.B)).ToHashSet();
        var found = new List<(int, int, DuplicateSuggestion)>();
        var seen = new HashSet<(Guid, Guid)>();

        void Add(Guid a, Guid b, DuplicateReason reason)
        {
            var pair = string.CompareOrdinal(a.ToString(), b.ToString()) < 0 ? (a, b) : (b, a);
            if (a != b && !notSame.Contains(pair) && seen.Add(pair)) found.Add((order[a], order[b], new(a, b, reason)));
        }

        // Indexed by name, so the work grows with the pairs found, not with every pair of contacts.
        var byFullName = new Dictionary<string, List<Guid>>();
        var byFirstName = new Dictionary<string, List<Guid>>();
        foreach (var (id, set) in names)
            foreach (var n in set.Where(n => n.Contains(' ')))
            {
                (byFullName.TryGetValue(n, out var l) ? l : byFullName[n] = []).Add(id);
                var first = n[..n.IndexOf(' ')];
                if (!(byFirstName.TryGetValue(first, out var f) ? f : byFirstName[first] = []).Contains(id)) byFirstName[first].Add(id);
            }
        foreach (var holders in byFullName.Values)
        {
            var sorted = holders.OrderBy(h => order[h]).ToList();
            for (var i = 0; i < sorted.Count; i++)
                for (var j = i + 1; j < sorted.Count; j++) Add(sorted[i], sorted[j], DuplicateReason.SameName);
        }
        foreach (var (id, set) in names.Where(x => x.Value.Count > 0 && x.Value.All(n => !n.Contains(' '))))
            foreach (var word in set)
                foreach (var other in byFirstName.GetValueOrDefault(word) ?? []) Add(id, other, DuplicateReason.FirstName);
        return (IReadOnlyList<DuplicateSuggestion>)found.OrderBy(x => x.Item1).ThenBy(x => x.Item2).Select(x => x.Item3).ToList();
    });

    /// <summary>
    /// Folds <paramref name="fold"/> into <paramref name="keep"/>: its tasks, keys and "not the same" pairs move to
    /// <paramref name="keep"/>, which takes its weight and org details if it has none, adds its memo, and becomes
    /// confirmed; then it is deleted. A name
    /// both hold stays once. The display name is <paramref name="displayName"/>, else the kept one's (unless that is
    /// only an address). A "not the same" pair of the two is dropped: the merge is the owner's later word. Refused:
    /// the owner as <paramref name="fold"/> (it comes back from settings); the owner as <paramref name="keep"/> unless
    /// <paramref name="confirmOwner"/> (the page asks a second time: the folded addresses become the owner's, so that
    /// person's asks would read as the owner's own); and a <c>shared</c> contact on either side (an address several
    /// people send from; clear Shared first).
    /// </summary>
    public MergeUndo Merge(Guid keep, Guid fold, string? displayName = null, bool confirmOwner = false) => store.Atomic(() =>
    {
        if (keep == fold) throw new ArgumentException("A merge needs two different contacts.", nameof(fold));
        var kept = Existing(keep);
        var folded = Existing(fold);
        if (folded.IsOwner) throw new InvalidOperationException("The owner contact can only be the one kept.");
        if (kept.IsOwner && !confirmOwner)
            throw new InvalidOperationException("Merging into the owner contact needs an explicit confirmation.");
        if (kept.Shared || folded.Shared) throw new InvalidOperationException("A shared contact can't be merged.");

        var keptNorms = _contacts.Keys(keep).Select(Norm).ToHashSet();
        var foldedKeys = _contacts.Keys(fold);
        var moved = foldedKeys.Select(Norm).Where(k => !keptNorms.Contains(k)).ToList();
        var pairs = _contacts.NotSame().Where(p => p.A == fold || p.B == fold).ToList();
        var tasks = TaskIds(fold);
        var keptTasks = TaskIds(keep);

        store.Exec("UPDATE tasks SET contact_id = $keep WHERE contact_id = $fold;", Ids(keep, fold));
        store.Exec("""
            DELETE FROM contact_keys WHERE contact_id = $fold AND EXISTS (SELECT 1 FROM contact_keys k
                WHERE k.contact_id = $keep AND k.kind = contact_keys.kind AND k.norm = contact_keys.norm);
            """, Ids(keep, fold));
        // On the owner contact, origin 'owner' means "from settings": SyncOwner would drop a moved key that had it.
        store.Exec($"UPDATE contact_keys SET contact_id = $keep{(kept.IsOwner ? ", origin = 'auto'" : "")} " +
            "WHERE contact_id = $fold;", Ids(keep, fold));
        var added = new List<Guid>();
        foreach (var other in pairs.Select(p => p.A == fold ? p.B : p.A).Where(o => o != keep))
            if (!_contacts.NotSame().Any(p => p.A == other && p.B == keep || p.A == keep && p.B == other))
            {
                _contacts.MarkNotSame(keep, other, UtcNow);
                added.Add(other);
            }
        var name = kept.IsOwner ? kept.DisplayName
            : Clean(displayName) ?? (IsAddress(kept.DisplayName) && !IsAddress(folded.DisplayName)
                ? folded.DisplayName : kept.DisplayName);
        var merged = kept with
        {
            DisplayName = name, Weight = kept.Weight ?? folded.Weight, Confirmed = true, UpdatedAt = UtcNow,
            Memo = MergedMemo(kept.Memo, folded.Memo),
        };
        if (!HasOrg(kept) && HasOrg(folded))
            merged = merged with
            {
                Department = folded.Department, JobTitle = folded.JobTitle, Company = folded.Company,
                ManagerAddress = folded.ManagerAddress, OrgCheckedAt = folded.OrgCheckedAt,
            };
        _contacts.Update(merged);
        if (merged.Memo != kept.Memo) _contacts.SetMemo(keep, merged.Memo);
        if (!SameOrg(merged, kept)) _contacts.CopyOrg(keep, merged);
        var memory = _memory.MoveContact(fold, keep); // before the delete, which cascades to its notes
        _contacts.Delete(fold);
        log?.Invoke($"contacts merged: {tasks.Count} tasks, {moved.Count} keys moved");
        return new MergeUndo
        {
            Kept = kept, Merged = merged, Folded = folded, FoldedKeys = foldedKeys, MovedKeys = moved,
            MovedTasks = tasks, KeptTasks = keptTasks, Memory = memory, FoldedPairs = pairs, PairsAdded = added,
        };
    });

    /// <summary>
    /// Puts a merge back: the folded contact with its row, keys and pairs (those whose other contact still exists),
    /// its tasks still on the kept contact, and tasks that arrived on the kept contact since from one of its addresses.
    /// The kept contact gets back the display name, weight and confirmed state it had, each only while it still holds
    /// what the merge set. Other keys and tasks that arrived since stay. False (and nothing changed) if the kept
    /// contact is gone, the folded one exists again, one of its addresses or aliases is now held elsewhere, or memory
    /// the merge wrote has changed since (<see cref="MemoryStore.CanUndoMove"/>).
    /// </summary>
    public bool Undo(MergeUndo undo) => store.Atomic(() =>
    {
        if (_contacts.Get(undo.KeptId) is not { } current || _contacts.Get(undo.FoldedId) is not null) return false;
        var moved = undo.MovedKeys.ToHashSet();
        foreach (var key in undo.FoldedKeys.Where(k => k.Kind != ContactKeyKind.Name))
            if (_contacts.FindByKey(key.Kind, key.Value).FirstOrDefault() is { } holder
                && !(holder.Id == undo.KeptId && moved.Contains(Norm(key))))
                return false;
        if (undo.Memory is { } memory && !_memory.CanUndoMove(memory)) return false;

        _contacts.Add(undo.Folded);
        if (undo.Memory is not null) _memory.UndoMove(undo.Memory);
        foreach (var (kind, norm) in undo.MovedKeys)
            store.Exec("DELETE FROM contact_keys WHERE contact_id = $id AND kind = $kind AND norm = $norm;",
                ("$id", undo.KeptId.ToString()), ("$kind", Text(kind)), ("$norm", norm));
        foreach (var key in undo.FoldedKeys) _contacts.AddKey(key);

        var addresses = undo.FoldedKeys.Where(k => k.Kind == ContactKeyKind.Address).Select(k => Norm(k).Norm).ToHashSet();
        var back = undo.MovedTasks.ToHashSet();
        var keptOwn = undo.KeptTasks.ToHashSet();
        using (var cmd = store.Command(
                   "SELECT id, requester_address FROM tasks WHERE contact_id = $id AND requester_address IS NOT NULL;",
                   ("$id", undo.KeptId.ToString())))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                if (ContactKeys.NormalizeAddress(r.GetString(1)) is { } a && addresses.Contains(a)
                    && !keptOwn.Contains(Guid.Parse(r.GetString(0))))
                    back.Add(Guid.Parse(r.GetString(0)));
        foreach (var id in back)
            store.Exec("UPDATE tasks SET contact_id = $fold WHERE id = $id AND contact_id = $keep;",
                [.. Ids(undo.KeptId, undo.FoldedId), ("$id", id.ToString())]);

        foreach (var other in undo.PairsAdded) DeletePair(undo.KeptId, other);
        foreach (var pair in undo.FoldedPairs.Where(p => _contacts.Get(p.A) is not null && _contacts.Get(p.B) is not null))
            _contacts.MarkNotSame(pair.A, pair.B, pair.DecidedAt);

        var (was, set) = (undo.Kept, undo.Merged);
        var untouched = current == set;
        _contacts.Update(current with
        {
            DisplayName = current.DisplayName == set.DisplayName ? was.DisplayName : current.DisplayName,
            Weight = current.Weight == set.Weight ? was.Weight : current.Weight,
            Confirmed = untouched ? was.Confirmed : current.Confirmed,
            UpdatedAt = untouched ? was.UpdatedAt : UtcNow,
        });
        // The memo and org details the merge brought over go back, unless the owner or a lookup changed them since.
        if (current.Memo == set.Memo && set.Memo != was.Memo) _contacts.SetMemo(undo.KeptId, was.Memo);
        if (SameOrg(current, set) && !SameOrg(set, was)) _contacts.CopyOrg(undo.KeptId, was);
        return true;
    });

    /// <summary>The kept memo, else the folded one; both (distinct) joined by " / " within the memo cap.</summary>
    private static string? MergedMemo(string? kept, string? folded) =>
        string.IsNullOrWhiteSpace(folded) || string.Equals(kept?.Trim(), folded.Trim(), StringComparison.CurrentCultureIgnoreCase)
            ? kept
            : ContactStore.CleanMemo(string.IsNullOrWhiteSpace(kept) ? folded : $"{kept.Trim()} / {folded.Trim()}");

    private static bool HasOrg(Contact c) =>
        c.Department is not null || c.JobTitle is not null || c.Company is not null || c.ManagerAddress is not null;

    private static bool SameOrg(Contact a, Contact b) =>
        (a.Department, a.JobTitle, a.Company, a.ManagerAddress, a.OrgCheckedAt)
        == (b.Department, b.JobTitle, b.Company, b.ManagerAddress, b.OrgCheckedAt);

    /// <summary>
    /// Moves <paramref name="keys"/> (held by the contact) to a new confirmed contact and returns its id. Each task of
    /// the contact goes to whichever of the two its own evidence points to: its <c>requester_address</c>, then its
    /// requester name held by the new contact only; otherwise it stays. The pair is recorded as not the same. If the
    /// contact's display name was one of the moved keys, it takes the first key it keeps. Refused: moving no key or
    /// every key, and the owner contact's keys from settings. The new contact gets the contact's weight.
    /// </summary>
    public Guid Split(Guid contactId, IReadOnlyCollection<(ContactKeyKind Kind, string Value)> keys) => store.Atomic(() =>
    {
        var source = Existing(contactId);
        var held = _contacts.Keys(contactId);
        var wanted = keys.Select(k => (k.Kind, Norm: ContactKeys.Normalize(k.Kind, k.Value))).ToHashSet();
        var moving = held.Where(k => wanted.Contains(Norm(k))).ToList();
        if (moving.Count == 0 || moving.Count != wanted.Count)
            throw new ArgumentException("Pick keys the contact holds.", nameof(keys));
        if (moving.Count == held.Count) throw new ArgumentException("A split leaves at least one key.", nameof(keys));
        if (source.IsOwner && moving.Any(k => k.Origin == ContactKeyOrigin.Owner))
            throw new InvalidOperationException("The owner's keys from settings are changed in settings.");
        var staying = held.Except(moving).ToList();

        var made = new Contact
        {
            Id = Guid.NewGuid(), DisplayName = First(moving), Weight = source.Weight, Confirmed = true,
            CreatedAt = UtcNow, UpdatedAt = UtcNow,
        };
        _contacts.Add(made);
        foreach (var key in moving)
            store.Exec("UPDATE contact_keys SET contact_id = $new WHERE contact_id = $id AND kind = $kind AND norm = $norm;",
                ("$new", made.Id.ToString()), ("$id", contactId.ToString()), ("$kind", Text(key.Kind)), ("$norm", Norm(key).Norm));
        var renamed = moving.Any(k => SameKey(k, source.DisplayName)) && !source.IsOwner ? First(staying) : source.DisplayName;
        _contacts.Update(source with { DisplayName = renamed, Confirmed = true, UpdatedAt = UtcNow });

        var toNew = new List<Guid>();
        using (var cmd = store.Command("SELECT id, requester, requester_address FROM tasks WHERE contact_id = $id;",
                   ("$id", contactId.ToString())))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                if (GoesToNew(r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), moving, staying))
                    toNew.Add(Guid.Parse(r.GetString(0)));
        foreach (var id in toNew)
            store.Exec("UPDATE tasks SET contact_id = $new WHERE id = $id;", ("$new", made.Id.ToString()), ("$id", id.ToString()));
        _contacts.MarkNotSame(contactId, made.Id, UtcNow);
        log?.Invoke($"contact split: {moving.Count} keys, {toNew.Count} tasks moved");
        return made.Id;
    });

    /// <summary>Records that the two are not one person, so they are never suggested again.</summary>
    public void NotSame(Guid one, Guid other) => store.Atomic(() =>
    {
        Existing(one);
        Existing(other);
        _contacts.MarkNotSame(one, other, UtcNow);
        return 0;
    });

    /// <summary>
    /// Adds an address, alias or name. Returns null when the contact holds it; an address or alias another contact
    /// holds is refused and that contact returned ("Already on …", offering Merge). On the owner contact the key is
    /// stored with origin <c>auto</c>, so the next settings sync keeps it; a name or alias for the owner is refused
    /// (it goes in settings, which rule 1 reads). <see cref="ArgumentException"/> for a value that can't be a key.
    /// </summary>
    public Contact? AddKey(Guid contactId, ContactKeyKind kind, string value) => store.Atomic(() =>
    {
        var contact = Existing(contactId);
        if (contact.IsOwner && kind != ContactKeyKind.Address)
            throw new InvalidOperationException("The owner's names and aliases are changed in settings.");
        var origin = contact.IsOwner ? ContactKeyOrigin.Auto : ContactKeyOrigin.Owner;
        var holder = _contacts.AddKey(new ContactKey(contactId, kind, value, origin, UtcNow));
        if (holder is null) Confirm(contact);
        return holder;
    });

    /// <summary>False if the contact didn't hold it. The owner contact's keys from settings are refused. If the key was
    /// the display name, the contact takes its first remaining key, as <see cref="Split"/> does.</summary>
    public bool RemoveKey(Guid contactId, ContactKeyKind kind, string value) => store.Atomic(() =>
    {
        var contact = Existing(contactId);
        var norm = ContactKeys.Normalize(kind, value);
        var key = _contacts.Keys(contactId).FirstOrDefault(k => k.Kind == kind && Norm(k).Norm == norm);
        if (key is null) return false;
        if (contact.IsOwner && key.Origin == ContactKeyOrigin.Owner)
            throw new InvalidOperationException("The owner's keys from settings are changed in settings.");
        _contacts.RemoveKey(contactId, kind, value);
        var rest = _contacts.Keys(contactId).ToList();
        var name = !contact.IsOwner && SameKey(key, contact.DisplayName) && rest.Count > 0 ? First(rest) : contact.DisplayName;
        _contacts.Update(contact with { DisplayName = name, Confirmed = true, UpdatedAt = UtcNow });
        return true;
    });

    /// <summary>Sets the display name. The owner's comes from settings.</summary>
    public void Rename(Guid contactId, string name) => store.Atomic(() =>
    {
        var contact = NotOwner(contactId);
        var clean = Clean(name) ?? throw new ArgumentException("A contact needs a name.", nameof(name));
        return _contacts.Update(contact with { DisplayName = clean, Confirmed = true, UpdatedAt = UtcNow });
    });

    /// <summary>Sets or clears <see cref="Contact.Shared"/> (the owner can clear it for a person's own address).</summary>
    public void SetShared(Guid contactId, bool shared) => store.Atomic(() =>
    {
        var contact = NotOwner(contactId);
        return _contacts.Update(contact with { Shared = shared, Confirmed = true, UpdatedAt = UtcNow });
    });

    /// <summary>Proactively creates a confirmed contact with optional normalised email and weight (1 = unset), in one transaction.</summary>
    public AddContactResult AddContact(string name, string? email = null, double weight = 1.0, CoreOptions? options = null)
    {
        if (!TaskService.ContactWeights.Contains(weight))
            throw new ArgumentOutOfRangeException(nameof(weight), "Not one of the contact weights.");
        return store.Atomic(() =>
        {
            if (Clean(name) is not { } cleanName) return new AddContactResult(null, AddContactError.BlankName);
            string? normEmail = null;
            if (Clean(email) is { } rawEmail && (normEmail = ContactKeys.NormalizeAddress(rawEmail)) is null)
                return new AddContactResult(null, AddContactError.InvalidEmail);

            if (ContactKeys.NormalizeAddress(cleanName) is { } nameAddr)
            {
                if (IsOwnerAddress(nameAddr, options)) return new AddContactResult(null, AddContactError.OwnAddress);
                normEmail ??= nameAddr;
            }
            else if (!cleanName.Any(char.IsLetterOrDigit) || ContactKeys.NormalizeName(cleanName) is not { } normName)
                return new AddContactResult(null, AddContactError.InvalidName);
            else if (IsOwnerName(normName, options))
                return new AddContactResult(null, AddContactError.OwnName);

            if (normEmail is not null)
            {
                if (IsOwnerAddress(normEmail, options)) return new AddContactResult(null, AddContactError.OwnAddress);
                if (_contacts.FindByKey(ContactKeyKind.Address, normEmail).FirstOrDefault() is { } holder)
                    return new AddContactResult(null, AddContactError.DuplicateEmail, holder);
            }

            var now = UtcNow;
            var contact = new Contact
            {
                Id = Guid.NewGuid(), DisplayName = cleanName, Weight = weight == 1 ? null : weight,
                Confirmed = true, CreatedAt = now, UpdatedAt = now,
            };
            _contacts.Add(contact);
            if (!IsAddress(cleanName))
                _contacts.AddKey(new ContactKey(contact.Id, ContactKeyKind.Name, cleanName, ContactKeyOrigin.Owner, now));
            if (normEmail is not null)
                _contacts.AddKey(new ContactKey(contact.Id, ContactKeyKind.Address, normEmail, ContactKeyOrigin.Owner, now));
            log?.Invoke($"contact added: email={(normEmail is not null ? 1 : 0)}");
            return new AddContactResult(contact);
        });
    }

    private bool IsOwnerAddress(string normAddress, CoreOptions? options) =>
        options?.OwnerAddresses.Any(a => ContactKeys.NormalizeAddress(a) == normAddress) == true
        || _contacts.FindByKey(ContactKeyKind.Address, normAddress).Any(c => c.IsOwner);

    private bool IsOwnerName(string normName, CoreOptions? options) =>
        (options is not null && options.OwnerAliases.Prepend(options.OwnerName).Any(o => ContactKeys.NormalizeName(o) == normName))
        || (_contacts.Owner() is { } owner && (ContactKeys.NormalizeName(owner.DisplayName) == normName
            || _contacts.Keys(owner.Id).Any(k => k.Kind != ContactKeyKind.Address && ContactKeys.NormalizeName(k.Value) == normName)));

    /// <summary>Deletes the contact, its keys and pairs; its tasks keep their requester text. The owner contact is
    /// refused (it is made again from settings). False if there was none.</summary>
    public bool Delete(Guid contactId) => store.Atomic(() =>
        _contacts.Get(contactId) is { } c && (c.IsOwner
            ? throw new InvalidOperationException("The owner contact comes from settings.")
            : _contacts.Delete(contactId)));

    private static bool GoesToNew(string? requester, string? address, List<ContactKey> moving, List<ContactKey> staying)
    {
        if (address is not null && ContactKeys.NormalizeAddress(address) is { } a)
        {
            if (moving.Any(k => k.Kind == ContactKeyKind.Address && Norm(k).Norm == a)) return true;
            if (staying.Any(k => k.Kind == ContactKeyKind.Address && Norm(k).Norm == a)) return false;
        }
        return requester is not null && moving.Any(k => SameName(k, requester)) && !staying.Any(k => SameName(k, requester));
    }

    private void Confirm(Contact c) => _contacts.Update(c with { Confirmed = true, UpdatedAt = UtcNow });

    private Contact Existing(Guid id) =>
        _contacts.Get(id) ?? throw new KeyNotFoundException("No such contact.");

    private Contact NotOwner(Guid id) => Existing(id) is { IsOwner: false } c ? c
        : throw new InvalidOperationException("The owner contact is changed in settings.");

    private List<Guid> TaskIds(Guid contactId)
    {
        using var cmd = store.Command("SELECT id FROM tasks WHERE contact_id = $id;", ("$id", contactId.ToString()));
        using var r = cmd.ExecuteReader();
        var ids = new List<Guid>();
        while (r.Read()) ids.Add(Guid.Parse(r.GetString(0)));
        return ids;
    }

    private void DeletePair(Guid one, Guid other)
    {
        var (a, b) = (one.ToString(), other.ToString());
        if (string.CompareOrdinal(a, b) > 0) (a, b) = (b, a);
        store.Exec("DELETE FROM contact_not_same WHERE a = $a AND b = $b;", ("$a", a), ("$b", b));
    }

    /// <summary>The first name or alias among the keys, else the first address.</summary>
    private static string First(List<ContactKey> keys) =>
        (keys.FirstOrDefault(k => k.Kind != ContactKeyKind.Address) ?? keys[0]).Value;

    private static bool SameKey(ContactKey key, string text) =>
        key.Kind == ContactKeyKind.Address ? ContactKeys.NormalizeAddress(text) == Norm(key).Norm : SameName(key, text);

    private static bool SameName(ContactKey key, string name) =>
        key.Kind != ContactKeyKind.Address && ContactKeys.NormalizeName(name) is { } n && n == Norm(key).Norm;

    private static (ContactKeyKind Kind, string Norm) Norm(ContactKey k) => (k.Kind, ContactKeys.Normalize(k.Kind, k.Value)!);

    private static (string Name, object Value)[] Ids(Guid keep, Guid fold) =>
        [("$keep", keep.ToString()), ("$fold", fold.ToString())];

    private static bool IsAddress(string text) => ContactKeys.PlainAddress(text) is not null;

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string Text(ContactKeyKind kind) => kind.ToString().ToLowerInvariant();
}
