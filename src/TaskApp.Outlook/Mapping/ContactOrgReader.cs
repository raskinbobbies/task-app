using TaskApp.Core;

namespace TaskApp.Outlook.Mapping;

/// <summary>
/// Reads one address's Exchange user from Outlook's address book, under the Object Model Guard like the triage preview:
/// nothing is read until mail sync has shown guarded reads pass (<see cref="GuardGate.AllowedSeen"/>). Late-bound and
/// COM-free itself; <see cref="Com.OutlookContactEnricher"/> supplies the namespace and the release.
/// </summary>
public static class ContactOrgReader
{
    /// <summary>
    /// <see cref="ContactOrgRead.Blocked"/> when the guard doesn't allow the reads (try again later);
    /// <see cref="ContactOrgRead.Transient"/> when this address hit a passing error, or didn't resolve while Outlook is
    /// offline or disconnected (an unknown address and an unreachable directory look the same then): nothing is known
    /// yet. Otherwise <see cref="ContactOrgRead.Resolved"/>, with the details, or null when there are none. Errors that
    /// <paramref name="isFatal"/> names propagate.
    /// </summary>
    public static ContactOrgRead TryRead(object ns, string email, GuardGate gate, Action<object?> release,
        Func<Exception, bool> isFatal, out ContactOrgInfo? info)
    {
        info = null;
        if (!gate.AllowedSeen) return ContactOrgRead.Blocked;
        object? recipient = null, addrEntry = null, exUser = null, mgr = null;
        try
        {
            var (made, baseline) = gate.Time(() => (object?)((dynamic)ns).CreateRecipient(email));
            recipient = made;
            if (recipient is null) return ContactOrgRead.Transient;
            if (!gate.ReadRestricted(() => (bool)((dynamic)recipient).Resolve(), baseline, out var resolved)) return ContactOrgRead.Blocked;
            if (resolved)
            {
                if (!gate.ReadMore(() => addrEntry = (object?)((dynamic)recipient).AddressEntry, out _)) return ContactOrgRead.Blocked;
                if (addrEntry is not null && !gate.ReadMore(() => exUser = (object?)((dynamic)addrEntry).GetExchangeUser(), out _)) return ContactOrgRead.Blocked;
            }
            else if (!DirectoryOnline(ns, isFatal)) return ContactOrgRead.Transient;
            if (exUser is null)
            {
                info = CompanyFromDomain(email) is { } company ? new ContactOrgInfo(null, null, company, null) : null;
                return ContactOrgRead.Resolved;
            }
            var user = exUser;
            if (!gate.ReadMore(() => new ContactOrgInfo(Clean((string?)((dynamic)user).Department),
                    Clean((string?)((dynamic)user).JobTitle), Clean((string?)((dynamic)user).CompanyName), null), out var found)) return ContactOrgRead.Blocked;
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
            return ContactOrgRead.Resolved;
        }
        catch (Exception e) when (!isFatal(e) && !GuardRules.IsGuardError(e)) { return ContactOrgRead.Transient; }
        finally
        {
            release(mgr);
            release(exUser);
            release(addrEntry);
            release(recipient);
        }
    }

    /// <summary>"sam@mail.acme.example" (or a two-part ccTLD like ".co.uk") gives "Acme"; null for a consumer mail provider or no usable domain.</summary>
    public static string? CompanyFromDomain(string email) => ContactDomainCompany.FromAddress(email);

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Whether a failed Resolve is the directory's answer: Outlook has no Exchange account (0) or is connected
    /// (OlExchangeConnectionMode 500 and up). Offline, cached-offline or disconnected (100 to 400), or unreadable: no.
    /// </summary>
    private static bool DirectoryOnline(object ns, Func<Exception, bool> isFatal)
    {
        try
        {
            var mode = (int)((dynamic)ns).ExchangeConnectionMode;
            return mode is 0 or >= 500;
        }
        catch (Exception e) when (!isFatal(e)) { return false; }
    }
}

/// <summary>What <see cref="ContactOrgReader.TryRead"/> could tell about one address.</summary>
public enum ContactOrgRead
{
    /// <summary>The directory answered: the details, or none to be had.</summary>
    Resolved,

    /// <summary>The Object Model Guard doesn't allow the reads now.</summary>
    Blocked,

    /// <summary>This address hit a passing error or an offline directory: nothing is known yet.</summary>
    Transient,
}
