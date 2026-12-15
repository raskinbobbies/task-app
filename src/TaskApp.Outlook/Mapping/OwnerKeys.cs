using TaskApp.Core;

namespace TaskApp.Outlook.Mapping;

/// <summary>
/// The owner's mail addresses and names (full name, aliases), so the mail source can tell that "Jo on behalf of Sam" has
/// the owner as Sam. Names match whole and ignoring case (exact, so a short alias is safe here); addresses match
/// ignoring case. COM-free.
/// </summary>
public sealed class OwnerKeys
{
    public static readonly OwnerKeys None = new([], []);

    private readonly HashSet<string> _addresses;
    private readonly HashSet<string> _names;
    private readonly HashSet<string> _senders; // _addresses, or the last ones there were (With)

    public OwnerKeys(IEnumerable<string> addresses, IEnumerable<string> names) : this(addresses, names, null) { }

    private OwnerKeys(IEnumerable<string> addresses, IEnumerable<string> names, HashSet<string>? last)
    {
        _addresses = new(addresses.Select(ContactKeys.NormalizeAddress).OfType<string>(), StringComparer.Ordinal);
        _names = new(names.Select(ContactKeys.NormalizeName).OfType<string>(), StringComparer.Ordinal);
        _senders = _addresses.Count > 0 || last is null ? _addresses : last;
    }

    /// <summary>
    /// The keys after a settings change. With no address left, <see cref="IsSender"/> alone goes by the last ones there
    /// were, as Core's owner check does (<see cref="CoreOptions.LastOwnerAddresses"/>); every other use has none at once.
    /// </summary>
    public OwnerKeys With(IEnumerable<string> addresses, IEnumerable<string> names) => new(addresses, names, _senders);

    /// <summary>True when the person (as named, with the address when it could be read) is the owner.</summary>
    public bool Matches(string? name, string? smtp) =>
        (smtp is not null && ContactKeys.NormalizeAddress(smtp) is { } a && _addresses.Contains(a))
        || (name is not null && ContactKeys.NormalizeName(name) is { } n && _names.Contains(n));

    /// <summary>True when the sender's address was read and is the owner's. Names don't count (a namesake isn't the owner).</summary>
    public bool IsSender(string? smtp) => ContactKeys.NormalizeAddress(smtp ?? "") is { } a && _senders.Contains(a);

    /// <summary>
    /// As <see cref="Matches"/>, but a person whose address could be read is the owner by that address alone, so a
    /// namesake of the owner at another address isn't (the Sent filter's rule, <c>RuleMessageFilter.EvaluateSent</c>).
    /// The name counts only when there is no address.
    /// </summary>
    public bool MatchesByAddressFirst(string? name, string? smtp) =>
        smtp is not null && ContactKeys.NormalizeAddress(smtp) is { } a ? _addresses.Contains(a) : Matches(name, null);
}
