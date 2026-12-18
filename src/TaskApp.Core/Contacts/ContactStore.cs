using Microsoft.Data.Sqlite;

namespace TaskApp.Core;

/// <summary>
/// Contacts, their keys and the "not the same person" pairs, in the <see cref="TaskStore"/> file. Every call runs in
/// <see cref="TaskStore.Atomic{T}"/>, so it joins a caller's transaction. Never log names or addresses.
/// </summary>
public sealed class ContactStore(TaskStore store)
{
    private const string Columns =
        "id, display_name, is_owner, shared, weight, confirmed, created_at, updated_at";

    private const string OrgColumns = "department, job_title, company, manager_address, org_checked_at";

    /// <summary>
    /// Adds a contact with no keys, with its memo and cached org details (so an undo puts a contact back whole).
    /// Throws if the id exists; <see cref="InvalidOperationException"/> if it would be a second owner.
    /// </summary>
    public void Add(Contact contact)
    {
        Check(contact);
        store.Atomic(() =>
        {
            CheckOwner(contact);
            return store.Exec(
                $"INSERT INTO contacts ({Columns}, {OrgColumns}, memo) VALUES ($id, $name, $owner, $shared, $weight, " +
                "$confirmed, $created, $updated, $department, $title, $company, $manager, $at, $memo);",
                [.. Values(contact), ("$created", TaskStore.Write(contact.CreatedAt)), .. OrgValues(contact),
                    ("$memo", (object?)CleanMemo(contact.Memo) ?? DBNull.Value)]);
        });
    }

    /// <summary>
    /// Saves every field but <see cref="Contact.CreatedAt"/>. False if the contact is gone.
    /// <see cref="InvalidOperationException"/> if it would be a second owner.
    /// </summary>
    public bool Update(Contact contact)
    {
        Check(contact);
        return store.Atomic(() =>
        {
            if (Get(contact.Id) is null) return false;
            CheckOwner(contact);
            return store.Exec(
                "UPDATE contacts SET display_name = $name, is_owner = $owner, shared = $shared, weight = $weight, " +
                "confirmed = $confirmed, updated_at = $updated WHERE id = $id;",
                Values(contact)) > 0;
        });
    }

    /// <summary>
    /// Removes the contact, its keys and its not-the-same pairs. Its tasks stay, with their requester text and no
    /// contact. False if there was none.
    /// </summary>
    public bool Delete(Guid id) =>
        store.Atomic(() => store.Exec("DELETE FROM contacts WHERE id = $id;", ("$id", id.ToString())) > 0);

    /// <summary>
    /// Saves what a lookup found (all null: nothing found) and when. <see cref="Update"/> leaves these columns alone.
    /// False if the contact is gone.
    /// </summary>
    public bool SetOrgInfo(Guid contactId, string? department, string? jobTitle, string? company, string? managerAddress,
        DateTimeOffset checkedAt) =>
        SetOrg(contactId, OrgValues(department, jobTitle, company, managerAddress, checkedAt));

    /// <summary>Copies <paramref name="from"/>'s org columns (a null check time: never looked up) onto the contact.
    /// False if it is gone.</summary>
    internal bool CopyOrg(Guid contactId, Contact from) => SetOrg(contactId, OrgValues(from));

    private bool SetOrg(Guid contactId, (string Name, object Value)[] values) =>
        store.Atomic(() => store.Exec(
            "UPDATE contacts SET department = $department, job_title = $title, company = $company, " +
            "manager_address = $manager, org_checked_at = $at WHERE id = $id;",
            [("$id", contactId.ToString()), .. values]) > 0);

    public const int MaxMemoLength = 240;

    /// <summary>
    /// Saves or clears the owner's short personal memo on a contact. <see cref="Update"/> leaves this column alone.
    /// Trims, strips control chars/newlines, caps at <see cref="MaxMemoLength"/> chars, and stores NULL when empty.
    /// False if the contact is gone.
    /// </summary>
    public bool SetMemo(Guid contactId, string? memo) =>
        store.Atomic(() => store.Exec(
            "UPDATE contacts SET memo = $memo WHERE id = $id;",
            ("$id", contactId.ToString()), ("$memo", (object?)CleanMemo(memo) ?? DBNull.Value)) > 0);

    public static string? CleanMemo(string? memo)
    {
        if (string.IsNullOrWhiteSpace(memo)) return null;
        var sb = new System.Text.StringBuilder(Math.Min(memo.Length, MaxMemoLength));
        var prevSpace = false;
        foreach (var c in memo)
        {
            if (c is '\r' or '\n' or '\t')
            {
                if (sb.Length > 0 && !prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }
            if (char.IsControl(c)) continue;
            if (c == ' ')
            {
                if (sb.Length == 0 || prevSpace) continue;
                sb.Append(' ');
                prevSpace = true;
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }
        var cleaned = sb.ToString().Trim();
        if (cleaned.Length == 0) return null;
        return cleaned.Length <= MaxMemoLength ? cleaned : cleaned[..MaxMemoLength].TrimEnd();
    }

    /// <summary>
    /// Per contact, the name of the category most of its active tasks carry (ties: first by name), counted over the same
    /// tasks as <see cref="TaskService.ActiveTasksByContact"/> so a topic group and its counts agree. A contact with no
    /// categorised active task is absent.
    /// </summary>
    public IReadOnlyDictionary<Guid, string> PrimaryCategories() => Read(
        """
        SELECT t.contact_id, c.name FROM tasks t JOIN task_categories c ON c.id = t.category_id
        WHERE t.contact_id IS NOT NULL AND t.state = $active
        GROUP BY t.contact_id, c.id ORDER BY COUNT(*) DESC, c.name COLLATE NOCASE;
        """,
        r => (Id: Guid.Parse(r.GetString(0)), Name: r.GetString(1)),
        ("$active", (int)TaskState.Active))
        .DistinctBy(x => x.Id).ToDictionary(x => x.Id, x => x.Name);

    public Contact? Get(Guid id) => Query("WHERE id = $id", ("$id", id.ToString())).SingleOrDefault();

    public Contact? Owner() => Query("WHERE is_owner = 1").SingleOrDefault();

    public IReadOnlyList<Contact> All() => Query("");

    /// <summary>The contacts holding this key, oldest first (then by name); at most one for an address or alias.</summary>
    public IReadOnlyList<Contact> FindByKey(ContactKeyKind kind, string value) =>
        ContactKeys.Normalize(kind, value) is { } norm
            ? Query("WHERE id IN (SELECT contact_id FROM contact_keys WHERE kind = $kind AND norm = $norm)",
                ("$kind", Text(kind)), ("$norm", norm))
            : [];

    /// <summary>
    /// Gives the contact a key. Returns null when it now holds it. An address or alias another contact holds is
    /// refused: nothing is written and that contact is returned. Adding a held key again changes nothing, except
    /// that the owner's spelling and origin replace an automatic one. Throws <see cref="ArgumentException"/> for a
    /// value <see cref="ContactKeys.Normalize"/> refuses, so check that first for anything read from a message.
    /// </summary>
    public Contact? AddKey(ContactKey key)
    {
        var norm = ContactKeys.Normalize(key.Kind, key.Value)
            ?? throw new ArgumentException("Not a usable contact key.", nameof(key));
        var value = key.Kind == ContactKeyKind.Address ? ContactKeys.PlainAddress(key.Value)! : key.Value.Trim();
        return store.Atomic(() =>
        {
            if (key.Kind != ContactKeyKind.Name
                && FindByKey(key.Kind, key.Value).FirstOrDefault(c => c.Id != key.ContactId) is { } holder)
                return holder;
            store.Exec("""
                INSERT INTO contact_keys (kind, norm, value, contact_id, origin, added_at)
                VALUES ($kind, $norm, $value, $id, $origin, $added)
                ON CONFLICT(kind, norm, contact_id) DO UPDATE SET value = excluded.value, origin = excluded.origin
                    WHERE excluded.origin = 'owner';
                """,
                ("$kind", Text(key.Kind)), ("$norm", norm), ("$value", value),
                ("$id", key.ContactId.ToString()), ("$origin", Text(key.Origin)), ("$added", TaskStore.Write(key.AddedAt)));
            return null;
        });
    }

    /// <summary>False if the contact didn't hold it.</summary>
    public bool RemoveKey(Guid contactId, ContactKeyKind kind, string value) =>
        ContactKeys.Normalize(kind, value) is { } norm && store.Atomic(() => store.Exec(
            "DELETE FROM contact_keys WHERE contact_id = $id AND kind = $kind AND norm = $norm;",
            ("$id", contactId.ToString()), ("$kind", Text(kind)), ("$norm", norm)) > 0);

    /// <summary>Every contact's keys in one read, in <see cref="Keys"/>'s order; a contact with none is absent.</summary>
    public IReadOnlyDictionary<Guid, IReadOnlyList<ContactKey>> AllKeys() => Read(
        "SELECT contact_id, kind, value, origin, added_at FROM contact_keys ORDER BY contact_id, kind, added_at, norm;",
        r => new ContactKey(Guid.Parse(r.GetString(0)), Enum.Parse<ContactKeyKind>(r.GetString(1), ignoreCase: true),
            r.GetString(2), Enum.Parse<ContactKeyOrigin>(r.GetString(3), ignoreCase: true), TaskStore.ReadTime(r, 4)!.Value))
        .GroupBy(k => k.ContactId).ToDictionary(g => g.Key, g => (IReadOnlyList<ContactKey>)g.ToList());

    public IReadOnlyList<ContactKey> Keys(Guid contactId) => Read(
        "SELECT kind, value, origin, added_at FROM contact_keys WHERE contact_id = $id ORDER BY kind, added_at, norm;",
        r => new ContactKey(contactId, Enum.Parse<ContactKeyKind>(r.GetString(0), ignoreCase: true), r.GetString(1),
            Enum.Parse<ContactKeyOrigin>(r.GetString(2), ignoreCase: true), TaskStore.ReadTime(r, 3)!.Value),
        ("$id", contactId.ToString()));

    /// <summary>Records the pair in either order; recording it again keeps the first time.</summary>
    public void MarkNotSame(Guid one, Guid other, DateTimeOffset at)
    {
        if (one == other) throw new ArgumentException("A pair needs two different contacts.", nameof(other));
        var (a, b) = (one.ToString(), other.ToString());
        if (string.CompareOrdinal(a, b) > 0) (a, b) = (b, a);
        store.Atomic(() => store.Exec(
            "INSERT INTO contact_not_same (a, b, decided_at) VALUES ($a, $b, $at) ON CONFLICT(a, b) DO NOTHING;",
            ("$a", a), ("$b", b), ("$at", TaskStore.Write(at))));
    }

    public IReadOnlyList<NotSamePair> NotSame() => Read(
        "SELECT a, b, decided_at FROM contact_not_same ORDER BY decided_at, a, b;",
        r => new NotSamePair(Guid.Parse(r.GetString(0)), Guid.Parse(r.GetString(1)), TaskStore.ReadTime(r, 2)!.Value));

    private IReadOnlyList<Contact> Query(string where, params (string Name, object Value)[] args) => Read(
        $"SELECT {Columns}, {OrgColumns}, memo FROM contacts {where} ORDER BY created_at, display_name COLLATE NOCASE, id;",
        r => new Contact
        {
            Id = Guid.Parse(r.GetString(0)),
            DisplayName = r.GetString(1),
            IsOwner = r.GetInt32(2) != 0,
            Shared = r.GetInt32(3) != 0,
            Weight = r.IsDBNull(4) ? null : r.GetDouble(4),
            Confirmed = r.GetInt32(5) != 0,
            CreatedAt = TaskStore.ReadTime(r, 6)!.Value,
            UpdatedAt = TaskStore.ReadTime(r, 7)!.Value,
            Department = r.IsDBNull(8) ? null : r.GetString(8),
            JobTitle = r.IsDBNull(9) ? null : r.GetString(9),
            Company = r.IsDBNull(10) ? null : r.GetString(10),
            ManagerAddress = r.IsDBNull(11) ? null : r.GetString(11),
            OrgCheckedAt = TaskStore.ReadTime(r, 12),
            Memo = r.IsDBNull(13) ? null : r.GetString(13),
        },
        args);

    private IReadOnlyList<T> Read<T>(string sql, Func<SqliteDataReader, T> row, params (string Name, object Value)[] args) =>
        store.Atomic(() =>
        {
            using var cmd = store.Command(sql, args);
            using var r = cmd.ExecuteReader();
            var rows = new List<T>();
            while (r.Read()) rows.Add(row(r));
            return (IReadOnlyList<T>)rows;
        });

    private void CheckOwner(Contact contact)
    {
        if (contact.IsOwner && Owner() is { } owner && owner.Id != contact.Id)
            throw new InvalidOperationException("There is already an owner contact.");
    }

    private static void Check(Contact contact)
    {
        if (string.IsNullOrWhiteSpace(contact.DisplayName))
            throw new ArgumentException("A contact needs a name.", nameof(contact));
        if (contact.Weight is { } w && (!(w > 0) || double.IsInfinity(w)))
            throw new ArgumentOutOfRangeException(nameof(contact), "A contact weight must be above 0.");
    }

    private static (string Name, object Value)[] Values(Contact c) =>
    [
        ("$id", c.Id.ToString()),
        ("$name", c.DisplayName),
        ("$owner", c.IsOwner ? 1 : 0),
        ("$shared", c.Shared ? 1 : 0),
        ("$weight", (object?)c.Weight ?? DBNull.Value),
        ("$confirmed", c.Confirmed ? 1 : 0),
        ("$updated", TaskStore.Write(c.UpdatedAt)),
    ];

    private static (string Name, object Value)[] OrgValues(Contact c) =>
        OrgValues(c.Department, c.JobTitle, c.Company, c.ManagerAddress, c.OrgCheckedAt);

    private static (string Name, object Value)[] OrgValues(string? department, string? jobTitle, string? company,
        string? managerAddress, DateTimeOffset? checkedAt) =>
    [
        ("$department", Optional(department)),
        ("$title", Optional(jobTitle)),
        ("$company", Optional(company)),
        ("$manager", Optional(managerAddress)),
        ("$at", checkedAt is { } at ? (object)TaskStore.Write(at) : DBNull.Value),
    ];

    private static object Optional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? DBNull.Value : value.Trim();

    private static string Text<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();
}
