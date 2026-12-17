using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Com;

/// <summary>
/// Department, job title, company and manager of an address, from the running Outlook's address book on the
/// connection's STA thread. Read-only; the reads and their guard rules are <see cref="ContactOrgReader"/>'s.
/// </summary>
public sealed class OutlookContactEnricher(OutlookConnection outlook) : IContactOrgEnricher
{
    /// <exception cref="OutlookUnavailableException">Outlook can't be read now, or its guard doesn't allow the lookup.</exception>
    public Task<ContactOrgInfo?> LookupAsync(string email, CancellationToken ct) =>
        outlook.InvokeAsync<ContactOrgInfo?>(app => Lookup((object)app, email), ct, TimeSpan.FromSeconds(15));

    /// <summary>STA thread only.</summary>
    private ContactOrgInfo? Lookup(object app, string email)
    {
        object? ns = null;
        try
        {
            ns = ((dynamic)app).GetNamespace("MAPI");
            return ContactOrgReader.TryRead(ns!, email, outlook.Guard, Com.Release, Com.IsFatal, out var info)
                ? info
                : throw new OutlookUnavailableException(outlook.Guard.Status, "Outlook doesn't allow address book reads right now.");
        }
        finally { Com.Release(ns); }
    }
}
