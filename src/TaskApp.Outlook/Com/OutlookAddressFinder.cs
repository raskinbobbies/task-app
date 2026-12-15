using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Com;

/// <summary>
/// The signed-in Outlook profile's own SMTP address, for Settings ("Use my Outlook address"). An Exchange profile's
/// current user is an "EX" entry whose <c>Address</c> is a legacy DN ("/O=EXCHANGELABS/..."), so the address is
/// resolved the way mail's senders are: the entry itself when it is SMTP or its cached PR_SMTP_ADDRESS, then the
/// Exchange user's primary SMTP address (a directory lookup, so later), then the SMTP address of the account that
/// delivers to the Inbox's store. Every one of these reads is on the Object Model Guard's list, so they go through
/// <see cref="OwnAddress"/>: nothing is read while the guard is closed, and a denial or a prompt ends the search.
/// Null when none gives an address.
/// </summary>
public static class OutlookAddressFinder
{
    private const int OlFolderInbox = 6;
    private const string PrSmtpAddress = "http://schemas.microsoft.com/mapi/proptag/0x39FE001F";

    /// <exception cref="OutlookUnavailableException">When Outlook can't be read.</exception>
    public static Task<string?> FindAsync(OutlookConnection outlook, CancellationToken cancellationToken) =>
        outlook.Guard.IsOpen
            ? outlook.InvokeAsync<string?>(app => Find((object)app, outlook.Guard), cancellationToken, TimeSpan.FromSeconds(30), urgent: true)
            : Task.FromResult<string?>(null);

    /// <summary>STA thread only.</summary>
    private static string? Find(object app, GuardGate gate)
    {
        object? ns = null;
        try
        {
            ns = ((dynamic)app).GetNamespace("MAPI");
            return OwnAddress.Find(gate, () => ProbeInbox(ns!), [() => EntryAddress(ns!), () => ExchangeAddress(ns!), () => AccountAddress(ns!)]);
        }
        finally { Com.Release(ns); }
    }

    /// <summary>An unguarded read (the Inbox's name), for the guard's timing baseline.</summary>
    private static void ProbeInbox(object ns)
    {
        object? inbox = null;
        try { inbox = ((dynamic)ns).GetDefaultFolder(OlFolderInbox); _ = (string?)((dynamic)inbox!).Name; }
        finally { Com.Release(inbox); }
    }

    private static string? EntryAddress(object ns)
    {
        object? user = null, entry = null;
        try
        {
            user = ((dynamic)ns).CurrentUser;
            entry = ((dynamic)user!).AddressEntry;
            var e = (dynamic)entry!;
            return string.Equals((string?)e.Type, "SMTP", StringComparison.OrdinalIgnoreCase) ? (string?)e.Address : Com.Prop(e, PrSmtpAddress);
        }
        finally { Com.Release(entry); Com.Release(user); }
    }

    private static string? ExchangeAddress(object ns)
    {
        object? user = null, entry = null, exchangeUser = null;
        try
        {
            user = ((dynamic)ns).CurrentUser;
            entry = ((dynamic)user!).AddressEntry;
            exchangeUser = ((dynamic)entry!).GetExchangeUser();
            return exchangeUser is null ? null : (string?)((dynamic)exchangeUser).PrimarySmtpAddress;
        }
        finally { Com.Release(exchangeUser); Com.Release(entry); Com.Release(user); }
    }

    /// <summary>The account whose delivery store is the Inbox's (the profile's main mailbox); one that can't be read is passed over.</summary>
    private static string? AccountAddress(object ns)
    {
        object? inbox = null, accounts = null;
        try
        {
            inbox = ((dynamic)ns).GetDefaultFolder(OlFolderInbox);
            var store = (string)((dynamic)inbox!).StoreID;
            accounts = ((dynamic)ns).Accounts;
            var count = (int)((dynamic)accounts!).Count;
            for (var i = 1; i <= count; i++)
            {
                object? account = null, delivery = null;
                try
                {
                    account = ((dynamic)accounts!).Item(i);
                    delivery = ((dynamic)account!).DeliveryStore;
                    if (delivery is not null && (string)((dynamic)delivery).StoreID == store) return (string?)((dynamic)account!).SmtpAddress;
                }
                // This account only, whatever the error: a shared or delegate store without permission also answers E_ACCESSDENIED,
                // which is no Deny of Outlook's guard.
                catch (Exception e) when (e is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or System.Reflection.TargetInvocationException) { }
                finally { Com.Release(delivery); Com.Release(account); }
            }
            return null;
        }
        finally { Com.Release(accounts); Com.Release(inbox); }
    }
}
