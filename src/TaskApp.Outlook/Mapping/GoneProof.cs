namespace TaskApp.Outlook.Mapping;

/// <summary>What <c>Namespace.GetItemFromID</c> said about one entry id.</summary>
public enum ItemLookup
{
    /// <summary>Outlook returned the item (in any folder).</summary>
    Found,
    /// <summary>A "no such mail" error (<see cref="GoneProof.IsNoSuchMail"/>): the id names no item in the store.</summary>
    NotFound,
    /// <summary>Any other answer (another COM error, a timeout, the guard, Outlook closed): proves nothing.</summary>
    Unknown,
}

/// <summary>
/// The by-id gone proof for mail being tried again (docs/PLAN.md, "The gone proof"). COM-free, so it is unit-tested
/// on Mac. A sweep that didn't return a row's mail asks Outlook for it by entry id in the Inbox's store: only "not
/// found", or found under Deleted Items (the owner deleted it), is gone. Found anywhere else (moved to a subfolder or
/// any other folder of the store) is not gone, and anything Outlook couldn't answer proves nothing.
/// </summary>
public static class GoneProof
{
    /// <summary>MAPI_E_NOT_FOUND, MAPI_E_INVALID_ENTRYID, E_INVALIDARG: the id names no mail (moved, deleted, malformed).</summary>
    private static readonly HashSet<int> NoSuchMail = [unchecked((int)0x8004010F), unchecked((int)0x80040107), unchecked((int)0x80070057)];

    /// <summary>Whether a COM error from <c>GetItemFromID</c> means "no such mail" (any other error proves nothing).</summary>
    public static bool IsNoSuchMail(int hresult) => NoSuchMail.Contains(hresult);

    /// <summary>
    /// True: gone. False: still there. Null: nothing proved. <paramref name="folders"/> is the entry ids of the item's
    /// folder and its ancestors, nearest first (null: they couldn't be read); <paramref name="deletedItems"/> is the
    /// store's Deleted Items folder id (null: it couldn't be read, so nothing is proved). Hex ids compare ignoring case.
    /// </summary>
    public static bool? Decide(ItemLookup lookup, IReadOnlyList<string>? folders, string? deletedItems) => lookup switch
    {
        ItemLookup.NotFound => true,
        ItemLookup.Found when folders is null || folders.Count == 0 => null, // where it is is unknown: may be Deleted Items
        ItemLookup.Found when deletedItems is null => null,
        ItemLookup.Found => folders.Contains(deletedItems, StringComparer.OrdinalIgnoreCase),
        _ => null,
    };
}
