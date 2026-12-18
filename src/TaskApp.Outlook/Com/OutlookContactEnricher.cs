using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Com;

/// <summary>
/// Department, job title, company and manager of an address, from the running Outlook's address book on the
/// connection's STA thread. Read-only; the reads and their guard rules are <see cref="ContactOrgReader"/>'s.
/// </summary>
public sealed class OutlookContactEnricher : IContactOrgEnricher
{
    private readonly Func<Func<dynamic, (ContactOrgRead, ContactOrgInfo?)>, CancellationToken, Task<(ContactOrgRead, ContactOrgInfo?)>> _run;
    private readonly GuardGate _guard;

    public OutlookContactEnricher(OutlookConnection outlook)
        : this((work, ct) => outlook.InvokeAsync(work, ct, TimeSpan.FromSeconds(15)), outlook.Guard)
    {
    }

    internal OutlookContactEnricher(
        Func<Func<dynamic, (ContactOrgRead, ContactOrgInfo?)>, CancellationToken, Task<(ContactOrgRead, ContactOrgInfo?)>> run, GuardGate guard)
        => (_run, _guard) = (run, guard);

    /// <exception cref="OutlookUnavailableException">Outlook can't be read now, or its guard doesn't allow the lookup.</exception>
    /// <exception cref="ContactOrgLookupFailedException">Only this address couldn't be read now.</exception>
    public async Task<ContactOrgInfo?> LookupAsync(string email, CancellationToken ct)
    {
        var (read, info) = await _run(app => Lookup((object)app, email), ct).ConfigureAwait(false);
        // Thrown here, not on the STA thread: the connection turns whatever its work throws into OutlookUnavailableException.
        return read == ContactOrgRead.Transient
            ? throw new ContactOrgLookupFailedException("The address book couldn't answer for this address right now.")
            : info;
    }

    /// <summary>STA thread only.</summary>
    private (ContactOrgRead, ContactOrgInfo?) Lookup(object app, string email)
    {
        object? ns = null;
        try
        {
            ns = ((dynamic)app).GetNamespace("MAPI");
            var read = ContactOrgReader.TryRead(ns!, email, _guard, Com.Release, Com.IsFatal, out var info);
            if (read == ContactOrgRead.Blocked)
                throw new OutlookUnavailableException(_guard.Status, "Outlook doesn't allow address book reads right now.");
            return (read, info);
        }
        finally { Com.Release(ns); }
    }
}
