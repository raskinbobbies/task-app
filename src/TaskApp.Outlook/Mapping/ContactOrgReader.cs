using System.Globalization;
using TaskApp.Core;

namespace TaskApp.Outlook.Mapping;

/// <summary>
/// Reads one address's Exchange user from Outlook's address book, under the Object Model Guard like the triage preview:
/// nothing is read until mail sync has shown guarded reads pass (<see cref="GuardGate.AllowedSeen"/>). Late-bound and
/// COM-free itself; <see cref="Com.OutlookContactEnricher"/> supplies the namespace and the release.
/// </summary>
public static class ContactOrgReader
{
    private static readonly HashSet<string> Consumer = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail", "googlemail", "outlook", "hotmail", "live", "msn", "yahoo", "ymail", "icloud", "me", "mac", "aol",
        "gmx", "proton", "protonmail",
    };

    private static readonly HashSet<string> SecondLevel = new(StringComparer.OrdinalIgnoreCase)
    {
        "co", "com", "org", "net", "ac", "gov", "edu",
    };

    /// <summary>
    /// False when the guard doesn't allow the reads (try again later). True otherwise, with the details, or null when
    /// there are none. Errors that <paramref name="isFatal"/> names propagate; any other counts as unresolvable.
    /// </summary>
    public static bool TryRead(object ns, string email, GuardGate gate, Action<object?> release,
        Func<Exception, bool> isFatal, out ContactOrgInfo? info)
    {
        info = null;
        if (!gate.AllowedSeen) return false;
        object? recipient = null, addrEntry = null, exUser = null, mgr = null;
        try
        {
            var (made, baseline) = gate.Time(() => (object?)((dynamic)ns).CreateRecipient(email));
            recipient = made;
            if (recipient is null) return true;
            if (!gate.ReadRestricted(() => (bool)((dynamic)recipient).Resolve(), baseline, out var resolved)) return false;
            if (resolved)
            {
                if (!gate.ReadMore(() => addrEntry = (object?)((dynamic)recipient).AddressEntry, out _)) return false;
                if (addrEntry is not null && !gate.ReadMore(() => exUser = (object?)((dynamic)addrEntry).GetExchangeUser(), out _)) return false;
            }
            if (exUser is null)
            {
                info = CompanyFromDomain(email) is { } company ? new ContactOrgInfo(null, null, company, null) : null;
                return true;
            }
            var user = exUser;
            if (!gate.ReadMore(() => new ContactOrgInfo(Clean((string?)((dynamic)user).Department),
                    Clean((string?)((dynamic)user).JobTitle), Clean((string?)((dynamic)user).CompanyName), null), out var found)) return false;
            string? manager = null;
            try
            {
                if (!gate.ReadMore<string?>(() =>
                    {
                        mgr = (object?)((dynamic)user).GetExchangeUserManager();
                        return mgr is null ? null : Clean((string?)((dynamic)mgr).PrimarySmtpAddress);
                    }, out manager)) manager = null;
            }
            catch (Exception e) when (!isFatal(e)) { } // no readable manager: keep the rest
            info = found! with { ManagerAddress = manager };
            return true;
        }
        catch (Exception e) when (!isFatal(e) && !GuardRules.IsGuardError(e)) { return true; }
        finally
        {
            release(mgr);
            release(exUser);
            release(addrEntry);
            release(recipient);
        }
    }

    /// <summary>"sam@mail.acme.example" (or a two-part ccTLD like ".co.uk") gives "Acme"; null for a consumer mail provider or no usable domain.</summary>
    public static string? CompanyFromDomain(string email)
    {
        var at = email.LastIndexOf('@');
        if (at < 0) return null;
        var labels = email[(at + 1)..].Trim().TrimEnd('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length < 2) return null;
        var i = labels.Length >= 3 && labels[^1].Length == 2 && SecondLevel.Contains(labels[^2]) ? labels.Length - 3 : labels.Length - 2;
        var name = labels[i];
        return Consumer.Contains(name) ? null : char.ToUpper(name[0], CultureInfo.InvariantCulture) + name[1..].ToLowerInvariant();
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
