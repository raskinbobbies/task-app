namespace TaskApp.Core;

/// <summary>A person (or shared mailbox) who asks the owner for things.</summary>
public sealed record Contact
{
    public required Guid Id { get; init; }
    public required string DisplayName { get; init; }

    /// <summary>The owner's own contact. At most one.</summary>
    public bool IsOwner { get; init; }

    /// <summary>Its address was seen with two different names, so the address doesn't identify a person.</summary>
    public bool Shared { get; init; }

    /// <summary>Ranking weight, above 0. Null means 1.</summary>
    public double? Weight { get; init; }

    /// <summary>The owner edited, merged or weighted it.</summary>
    public bool Confirmed { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }

    // Org details from Outlook's address book, written only by ContactStore.SetOrgInfo.
    public string? Department { get; init; }
    public string? JobTitle { get; init; }
    public string? Company { get; init; }
    public string? ManagerAddress { get; init; }

    /// <summary>When the org details were last looked up. Null means never.</summary>
    public DateTimeOffset? OrgCheckedAt { get; init; }

    /// <summary>Owner's short personal note about this contact. Written only by <see cref="ContactStore.SetMemo"/>.</summary>
    public string? Memo { get; init; }
}

public enum ContactKeyKind
{
    /// <summary>An email address. One contact holds it.</summary>
    Address,

    /// <summary>A name the owner gave a contact. One contact holds it.</summary>
    Alias,

    /// <summary>A name seen on messages. Several contacts may hold it (two people called the same).</summary>
    Name,
}

public enum ContactKeyOrigin
{
    Auto,
    Owner,
}

/// <summary>
/// Something a contact is known by. <see cref="Value"/> is as seen (an address without a "mailto:" prefix); it matches
/// on its normalised form (<see cref="ContactKeys"/>).
/// </summary>
public sealed record ContactKey(
    Guid ContactId, ContactKeyKind Kind, string Value, ContactKeyOrigin Origin, DateTimeOffset AddedAt);

/// <summary>The owner said these two are not the same person. <see cref="A"/> sorts before <see cref="B"/>.</summary>
public sealed record NotSamePair(Guid A, Guid B, DateTimeOffset DecidedAt);
