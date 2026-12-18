namespace TaskApp.Core;

/// <summary>Where a person sits in their organisation, as far as it is known.</summary>
public sealed record ContactOrgInfo(string? Department, string? JobTitle, string? Company, string? ManagerAddress);

public interface IContactOrgEnricher
{
    /// <summary>
    /// The org details behind an address, or null when there are none to be had (unresolvable, or external with no
    /// company to derive). Throws <see cref="ContactOrgLookupFailedException"/> when only this address couldn't be read
    /// now (the next one may work), and anything else when the lookup can't run at all right now; either way the caller
    /// stamps nothing and tries again another time.
    /// </summary>
    Task<ContactOrgInfo?> LookupAsync(string email, CancellationToken ct);
}

/// <summary>One address's lookup hit a passing error (a busy or offline directory): nothing is known about it yet.</summary>
public sealed class ContactOrgLookupFailedException(string message, Exception? inner = null) : Exception(message, inner);
