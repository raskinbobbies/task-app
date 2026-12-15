using TaskApp.Core;

namespace TaskApp.Ui.Contacts;

/// <summary>What contacts are called on screen, the same in the filter menu and on the contacts page.</summary>
public static class ContactNames
{
    public const string Owner = "You";

    /// <summary>
    /// "You" for the owner. A shared contact reads as its address, because its display name is only whichever sender
    /// was seen first, unless the owner gave it a name of its own (one that is no name it was seen with). Otherwise the
    /// display name. Two entries that would read the same get their address added ("no address" for one without), and
    /// a number if even that matches. The owner never takes part: nobody else is called "You".
    /// </summary>
    public static IReadOnlyDictionary<Guid, string> For(IReadOnlyCollection<ContactWithKeys> contacts)
    {
        var same = StringComparer.CurrentCultureIgnoreCase;
        var names = contacts.ToDictionary(c => c.Contact.Id, Base);
        var others = contacts.Where(c => !c.Contact.IsOwner).ToList();
        var twice = others.GroupBy(c => names[c.Contact.Id], same).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(same);
        foreach (var c in others)
            if (names[c.Contact.Id] is var name && twice.Contains(name) && c.Address != name)
                names[c.Contact.Id] = $"{name} · {c.Address ?? "no address"}";
        foreach (var clash in others.GroupBy(c => names[c.Contact.Id], same).Where(g => g.Count() > 1).ToList())
        {
            var n = 0;
            foreach (var c in clash.OrderBy(c => c.Contact.CreatedAt).ThenBy(c => c.Contact.Id))
                names[c.Contact.Id] = $"{names[c.Contact.Id]} ({++n})";
        }
        return names;
    }

    private static string Base(ContactWithKeys c)
    {
        if (c.Contact.IsOwner) return Owner;
        return c.Contact.Shared && c.Address is { } address && !OwnerNamed(c) ? address : c.Contact.DisplayName;
    }

    /// <summary>The display name of a shared contact is the first sender's unless the owner renamed it: then it is
    /// neither an address nor a name the contact holds.</summary>
    private static bool OwnerNamed(ContactWithKeys c)
    {
        var name = c.Contact.DisplayName;
        if (ContactKeys.NormalizeAddress(name) is not null) return false;
        var norm = ContactKeys.NormalizeName(name);
        return !c.Keys.Any(k => k.Kind != ContactKeyKind.Address
            && (string.Equals(k.Value, name, StringComparison.CurrentCultureIgnoreCase) || ContactKeys.NormalizeName(k.Value) == norm));
    }
}
