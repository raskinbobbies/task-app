namespace TaskApp.Core;

/// <summary>
/// Finds or makes the contact a task's requester is (rules: <c>docs/CONTACTS-PROFILE.md</c>, "Identity resolution").
/// A wrong merge is worse than a duplicate, so anything unsure becomes a new, unconfirmed contact. Runs inside the
/// caller's <see cref="TaskStore.Atomic{T}"/>; a failure rolls back only its own writes and gives no contact. Logs
/// counts and exception types only, never a name or address.
/// </summary>
public sealed class ContactResolver(TaskStore store, TimeProvider clock, Action<string>? log = null)
{
    /// <summary>The requester of the owner's own captures ("nobody else"): no contact.</summary>
    public const string Self = "Me";

    private const string BackfillKey = "contacts_backfilled_at";

    private readonly ContactStore _contacts = new(store);
    private bool _started;
    private bool _backfillFailed;

    private DateTimeOffset UtcNow => clock.GetUtcNow();

    /// <summary>
    /// Once per run, off the UI thread (the app's first background call, or the first ingest): <see cref="SyncOwner"/>,
    /// then <see cref="BackfillOnce"/>. A backfill that fails waits for the next start (a new resolver); one whose
    /// caller's transaction rolled back (no meta row, no failure) runs again on the next call.
    /// </summary>
    public void Start(CoreOptions options) => store.Atomic(() =>
    {
        if (_started && (_backfillFailed || Backfilled())) return 0;
        _started = true;
        SyncOwner(options);
        _backfillFailed = !BackfillOnce(options);
        return 0;
    });

    /// <summary>
    /// The contact for <paramref name="requester"/> (the task's requester text) and the sender's address when the
    /// requester is the sender of a mail. <paramref name="current"/>, the task's contact, is kept while it still
    /// fits, so a task taking a new ask doesn't leave its contact behind. Never throws.
    /// </summary>
    public (Guid? ContactId, string? Address) Resolve(SourceMessage message, ExtractedAsk ask, string? requester,
        CoreOptions options, Guid? current = null)
    {
        // Captures (rule 7) go by the model's requester; screen captures also by the OCR'd sender, by name only.
        var ownNote = message.Kind is SourceKind.ManualCapture or SourceKind.Meeting or SourceKind.Voice or SourceKind.Copilot;
        var name = ownNote ? Clean(ask.Requester) : requester;
        if (name is null || (IsCapture(message.Kind) && name.Equals(Self, StringComparison.OrdinalIgnoreCase)))
            return (null, null);

        // Rule 2 needs the requester to be the sender of a mail (rule 5: someone else named; rule 6: digests),
        // or a Copilot import whose requester email Copilot supplied.
        var isSender = Clean(ask.Requester) is not { } asked || SameName(asked, message.From);
        var address = message.Kind is SourceKind.Email or SourceKind.Copilot && isSender && message.FromAddress is { } a
            ? ContactKeys.PlainAddress(a)
            : null;
        return (Safely(() =>
            current is { } c && Fits(c, name, address) ? c
            : address is null ? ByName(name, null, options, ownerByName: true)
            : BySender(name, address, options)), address);
    }

    /// <summary>
    /// Read only: the contact <c>ByName</c> would pick for <paramref name="name"/> with no address (the owner by full
    /// name or a two-word alias, an alias, the one contact holding the full name, or one holding it with no address),
    /// or null where it would make one. Never writes, so text from Copilot that is only compared (de-dup) never adds a
    /// contact (docs/COPILOT.md, "Same person").
    /// </summary>
    public Guid? Find(string? name, CoreOptions options) => store.Atomic(() =>
    {
        name = Clean(name);
        if (name is null || ContactKeys.NormalizeName(name) is not { } norm) return (Guid?)null;
        var ownerId = _contacts.Owner()?.Id;
        if (options.OwnerAliases.Where(a => ContactKeys.NormalizeName(a)?.Contains(' ') == true).Prepend(options.OwnerName)
            .Any(o => SameName(o, name)))
            return ownerId;
        var oneWord = !norm.Contains(' ');
        bool Eligible(Contact c) => !c.Shared && c.Id != ownerId;
        var alias = _contacts.FindByKey(ContactKeyKind.Alias, name).FirstOrDefault(c => Eligible(c)
            && (!oneWord || _contacts.Keys(c.Id).Any(k => k.Kind == ContactKeyKind.Alias
                && k.Origin == ContactKeyOrigin.Owner && ContactKeys.NormalizeName(k.Value) == norm)));
        if (alias is not null) return alias.Id;
        var holders = _contacts.FindByKey(ContactKeyKind.Name, name).Where(Eligible).ToList();
        if (!oneWord && holders is [var only]) return only.Id;
        return holders.FirstOrDefault(c => !_contacts.Keys(c.Id).Any(k => k.Kind == ContactKeyKind.Address))?.Id;
    });

    /// <summary>
    /// The contact of a person the owner asked (F7): a To/Cc recipient as the mail's header names them, never a name
    /// only the text gives. With an address, as a sender's (rule 2); without, by name. Never throws.
    /// </summary>
    public Guid? ResolveRecipient(string name, string? address, CoreOptions options) =>
        Safely(() => address is null ? ByName(name, null, options, ownerByName: true) : BySender(name, address, options));

    /// <summary>
    /// Makes or updates the owner contact from <see cref="CoreOptions"/>: the owner's name, aliases and addresses as
    /// owner keys. Keys another contact already holds are skipped (rule 1 still matches them from the options).
    /// </summary>
    public void SyncOwner(CoreOptions options) => Safely(() =>
    {
        var name = Clean(options.OwnerName);
        var aliases = options.OwnerAliases.Select(Clean).OfType<string>().ToList();
        var addresses = options.OwnerAddresses.Select(ContactKeys.PlainAddress).OfType<string>().ToList();
        var wanted = (name is null ? [] : new[] { (Kind: ContactKeyKind.Name, Value: name) })
            .Concat(aliases.Select(v => (Kind: ContactKeyKind.Alias, Value: v)))
            .Concat(addresses.Select(v => (Kind: ContactKeyKind.Address, Value: v)))
            .ToList();
        var owner = _contacts.Owner();
        if (owner is null && wanted.Count == 0) return (Guid?)null;
        var display = name ?? aliases.FirstOrDefault() ?? addresses.FirstOrDefault() ?? owner!.DisplayName;
        if (owner is null)
        {
            owner = NewContact(display) with { IsOwner = true, Confirmed = true };
            _contacts.Add(owner);
        }
        else if (owner.DisplayName != display)
        {
            _contacts.Update(owner with { DisplayName = display, UpdatedAt = UtcNow });
        }

        var norms = wanted.Select(k => (k.Kind, Norm: ContactKeys.Normalize(k.Kind, k.Value))).ToHashSet();
        foreach (var key in _contacts.Keys(owner.Id).Where(k => k.Origin == ContactKeyOrigin.Owner))
            if (!norms.Contains((key.Kind, ContactKeys.Normalize(key.Kind, key.Value))))
                _contacts.RemoveKey(owner.Id, key.Kind, key.Value);
        var refused = wanted.Count(k =>
            _contacts.AddKey(new ContactKey(owner.Id, k.Kind, k.Value, ContactKeyOrigin.Owner, UtcNow)) is not null);
        if (refused > 0) log?.Invoke($"owner contact: {refused} keys held by other contacts");
        return owner.Id;
    });

    /// <summary>
    /// Once per database: gives every existing task with a requester a contact (rules 1, 3 and 4 on the text: old
    /// tasks have no address). Guarded by the meta row, so a contact the owner deletes later is never made again.
    /// False if it failed (its writes undone).
    /// </summary>
    public bool BackfillOnce(CoreOptions options) => Savepoint(() =>
    {
        if (Backfilled()) return;

        var captures = string.Join(',', new[]
            { SourceKind.ManualCapture, SourceKind.Meeting, SourceKind.Voice, SourceKind.ScreenCapture, SourceKind.Copilot }
            .Select(k => (int)k));
        // Direction 0 only: it reads requester as a name the owner was asked by (docs/SENT-ITEMS.md, F7).
        var unlinked = $"direction = 0 AND contact_id IS NULL AND requester IS NOT NULL AND TRIM(requester) <> '' " +
            $"AND NOT (requester = '{Self}' COLLATE NOCASE AND source_kind IN ({captures}))";
        var requesters = new List<string>();
        // Oldest first, so a contact's display name is the spelling seen first.
        using (var cmd = store.Command(
            $"SELECT requester FROM tasks WHERE {unlinked} GROUP BY requester ORDER BY MIN(created_at), requester;"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) requesters.Add(r.GetString(0));

        var (tasks, made) = (0, _contacts.All().Count);
        // "Sam Lee" and "lee, sam" are one name: resolved once, with the first spelling.
        foreach (var group in requesters.GroupBy(r => ContactKeys.NormalizeName(r) ?? r))
        {
            var id = ByName(group.First().Trim(), null, options, ownerByName: true).ToString();
            foreach (var requester in group)
                tasks += store.Exec($"UPDATE tasks SET contact_id = $c WHERE requester = $r AND {unlinked};",
                    ("$c", id), ("$r", requester));
        }
        made = _contacts.All().Count - made;
        store.Exec("INSERT INTO meta (key, value) VALUES ($key, $at);",
            ("$key", BackfillKey), ("$at", TaskStore.Write(UtcNow)));
        log?.Invoke($"contacts backfilled: {tasks} tasks, {made} new contacts");
    }, "contacts backfill failed"); // nothing kept: it runs again at the next start

    private bool Backfilled()
    {
        using var cmd = store.Command("SELECT 1 FROM meta WHERE key = $key;", ("$key", BackfillKey));
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>
    /// Rule 2: the requester is the sender of a mail with this address. The address is known and not the owner's,
    /// so rule 1 never matches by name here (a namesake of the owner is someone else).
    /// </summary>
    private Guid BySender(string name, string address, CoreOptions options)
    {
        if (OwnerByAddress(address, options) is { } owner) return owner;
        var held = _contacts.FindByKey(ContactKeyKind.Address, address).FirstOrDefault();
        // A sender "name" that is an address says nothing about who it is.
        var senderName = IsAddress(name) ? null : name;
        // A decorated name ("Sam Lee (Jira)", "Lee, Sam (Sales)") may be a tool or mailbox sending as someone: it
        // never joins an existing contact or becomes a name key. Its contact matches on the address only.
        var decorated = senderName is not null && Decorated(senderName);
        // An address on the owner contact (merged or added by the owner) is the owner's.
        if (held is { IsOwner: true }) return held.Id;
        if (held is null)
            return senderName is null || decorated
                ? Make(senderName ?? address, address, nameKey: false)
                : ByName(senderName, address, options, ownerByName: false);
        if (senderName is null) return held.Id;
        // A decorated name on a shared address has nothing safe to resolve by: it stays with the address.
        if (held.Shared) return decorated ? held.Id : ByName(senderName, null, options, ownerByName: false);

        // The names this address has been seen with: its name keys and aliases, and its display name (the first
        // name seen, when that was decorated and so not a key).
        var keys = _contacts.Keys(held.Id);
        var names = keys.Where(k => k.Kind is ContactKeyKind.Name or ContactKeyKind.Alias).Select(k => k.Value)
            .Concat(IsAddress(held.DisplayName) ? [] : [held.DisplayName]).ToList();
        if (names.Any(n => SameName(n, senderName))) return held.Id;
        if (names.Count == 0)
        {
            if (!decorated)
                _contacts.AddKey(new ContactKey(held.Id, ContactKeyKind.Name, senderName, ContactKeyOrigin.Auto, UtcNow));
            _contacts.Update(held with { DisplayName = senderName, UpdatedAt = UtcNow });
            return held.Id;
        }

        // A second, different name on one address: a shared mailbox or a notification sender.
        _contacts.Update(held with { Shared = true, UpdatedAt = UtcNow });
        return decorated ? held.Id : ByName(senderName, null, options, ownerByName: false);
    }

    /// <summary>
    /// Rules 1 (only with <paramref name="ownerByName"/>), 3, 4 and 8 on a name. The owner and <c>shared</c>
    /// contacts never match by name. Without <paramref name="address"/>: an alias, else the one contact holding the
    /// full name, else the one holding it with no address (made once, then reused). With an address no contact holds
    /// (rule 2): an alias, or the only contact holding the full name, takes it if it has no address of its own;
    /// otherwise (several holders, or rule 8) a new contact.
    /// </summary>
    private Guid ByName(string name, string? address, CoreOptions options, bool ownerByName)
    {
        if (ownerByName && OwnerByName(name, options) is { } owner) return owner;
        var norm = ContactKeys.NormalizeName(name)!;
        var oneWord = !norm.Contains(' ');
        var ownerId = _contacts.Owner()?.Id;
        bool Eligible(Contact c) => !c.Shared && c.Id != ownerId;
        bool NoAddress(Contact c) => !_contacts.Keys(c.Id).Any(k => k.Kind == ContactKeyKind.Address);

        var alias = _contacts.FindByKey(ContactKeyKind.Alias, name).FirstOrDefault(c => Eligible(c)
            && (!oneWord || _contacts.Keys(c.Id).Any(k => k.Kind == ContactKeyKind.Alias
                && k.Origin == ContactKeyOrigin.Owner && ContactKeys.NormalizeName(k.Value) == norm)));
        var holders = _contacts.FindByKey(ContactKeyKind.Name, name).Where(Eligible).ToList();
        if (address is null)
        {
            if (alias is not null) return alias.Id;
            if (!oneWord && holders is [var only]) return only.Id;
            return holders.FirstOrDefault(NoAddress)?.Id ?? Make(name, null);
        }

        var target = alias is not null ? (NoAddress(alias) ? alias : null)
            : !oneWord && holders is [var one] && NoAddress(one) ? one
            : null;
        if (target is null) return Make(name, address);
        _contacts.AddKey(new ContactKey(target.Id, ContactKeyKind.Address, address, ContactKeyOrigin.Auto, UtcNow));
        return target.Id;
    }

    /// <summary>The task's contact still fits: it holds the name and, for a sender with an address, that address. The
    /// owner and shared contacts are always resolved again, so rule 1 and the shared rules apply.</summary>
    private bool Fits(Guid contactId, string name, string? address) =>
        _contacts.Get(contactId) is { IsOwner: false, Shared: false } c
        && (address is null || _contacts.FindByKey(ContactKeyKind.Address, address).FirstOrDefault()?.Id == c.Id)
        && (SameName(c.DisplayName, name) || _contacts.Keys(c.Id).Any(k =>
            k.Kind is ContactKeyKind.Name or ContactKeyKind.Alias && SameName(k.Value, name)));

    /// <summary>A new unconfirmed contact holding the name (unless it is an address, or not <paramref name="nameKey"/>)
    /// and the address.</summary>
    private Guid Make(string name, string? address, bool nameKey = true)
    {
        var contact = NewContact(name);
        _contacts.Add(contact);
        if (nameKey && !IsAddress(name))
            _contacts.AddKey(new ContactKey(contact.Id, ContactKeyKind.Name, name, ContactKeyOrigin.Auto, UtcNow));
        if (address is not null)
            _contacts.AddKey(new ContactKey(contact.Id, ContactKeyKind.Address, address, ContactKeyOrigin.Auto, UtcNow));
        return contact.Id;
    }

    private Contact NewContact(string name) =>
        new() { Id = Guid.NewGuid(), DisplayName = name, CreatedAt = UtcNow, UpdatedAt = UtcNow };

    /// <summary>Rule 1 by address: one of the owner's addresses.</summary>
    private Guid? OwnerByAddress(string address, CoreOptions options) =>
        options.OwnerAddresses.Any(o => ContactKeys.NormalizeAddress(o) is { } n && n == ContactKeys.NormalizeAddress(address))
            ? OwnerId(options)
            : null;

    /// <summary>
    /// Rule 1 by name, for a requester with no address: the owner's full name, or an alias of two or more words. A
    /// one-word alias ("Lex") is too weak to say it is the owner.
    /// </summary>
    private Guid? OwnerByName(string name, CoreOptions options) =>
        options.OwnerAliases.Where(a => ContactKeys.NormalizeName(a)?.Contains(' ') == true).Prepend(options.OwnerName)
            .Any(o => SameName(o, name)) ? OwnerId(options) : null;

    private Guid? OwnerId(CoreOptions options)
    {
        if (_contacts.Owner() is null) SyncOwner(options);
        return _contacts.Owner()?.Id;
    }

    /// <summary>Runs contact writes so that a failure undoes only them, logs its type and gives no contact.</summary>
    private Guid? Safely(Func<Guid?> work)
    {
        Guid? id = null;
        Savepoint(() => id = work(), "contact not resolved");
        return id;
    }

    /// <summary>Runs <paramref name="work"/> in a savepoint of the caller's transaction; a failure undoes only its
    /// writes, logs <paramref name="failure"/> with the exception type and returns false.</summary>
    private bool Savepoint(Action work, string failure) => store.Atomic(() =>
    {
        store.Exec("SAVEPOINT contacts;");
        try
        {
            work();
            store.Exec("RELEASE contacts;");
            return true;
        }
        catch (Exception ex)
        {
            try
            {
                store.Exec("ROLLBACK TO contacts;");
                store.Exec("RELEASE contacts;");
            }
            catch (Exception)
            {
                // The caller's own write will report a broken connection.
            }
            log?.Invoke($"{failure} ({ex.GetType().Name})");
            return false;
        }
    });

    private static bool IsCapture(SourceKind kind) =>
        kind is SourceKind.ManualCapture or SourceKind.Meeting or SourceKind.Voice or SourceKind.ScreenCapture or SourceKind.Copilot;

    private static bool SameName(string? a, string? b) =>
        a is not null && b is not null && ContactKeys.NormalizeName(a) is { } n && n == ContactKeys.NormalizeName(b);

    private static bool IsAddress(string name) => ContactKeys.PlainAddress(name) is not null;

    /// <summary>The normaliser dropped a trailing "(…)" from it.</summary>
    private static bool Decorated(string name) =>
        name.TrimEnd().EndsWith(')') && ContactKeys.NormalizeName(name) is { } n && !n.EndsWith(')');

    private static string? Clean(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
