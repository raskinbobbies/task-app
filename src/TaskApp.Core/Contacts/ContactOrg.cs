namespace TaskApp.Core;

/// <summary>Where a person sits in their organisation, as far as it is known.</summary>
public sealed record ContactOrgInfo(string? Department, string? JobTitle, string? Company, string? ManagerAddress);

public interface IContactOrgEnricher
{
    /// <summary>
    /// The org details behind an address, or null when there are none to be had (unresolvable, or external with no
    /// company to derive). Throws when the lookup can't run at all right now, so the caller tries again another time.
    /// </summary>
    Task<ContactOrgInfo?> LookupAsync(string email, CancellationToken ct);
}
