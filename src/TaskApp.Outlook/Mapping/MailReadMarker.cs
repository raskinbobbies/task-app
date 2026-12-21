namespace TaskApp.Outlook.Mapping;

/// <summary>The members of one Outlook mail item needed to mark it Read; the COM layer wraps a MailItem in this.</summary>
public interface IMailReadItem
{
    bool UnRead { get; set; }
    void Save();
}

/// <summary>COM-free logic for marking Outlook items as Read, shared by <c>OutlookMailReadMarker</c> and unit tests.</summary>
public static class MailReadMarker
{
    /// <summary>Returns distinct, trimmed, non-empty EntryIDs in order.</summary>
    public static IReadOnlyList<string> NormalizeIds(IReadOnlyList<string>? entryIds)
    {
        if (entryIds is null || entryIds.Count == 0) return [];
        var result = new List<string>(entryIds.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in entryIds)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var trimmed = raw.Trim();
            if (seen.Add(trimmed)) result.Add(trimmed);
        }
        return result;
    }

    /// <summary>Marks <paramref name="item"/> read and saves only when <see cref="IMailReadItem.UnRead"/> is true.
    /// Returns true if <see cref="IMailReadItem.Save"/> was called.</summary>
    public static bool MarkIfUnread(IMailReadItem item) => SetUnread(item, false);

    public static bool SetUnread(IMailReadItem item, bool unread)
    {
        if (item.UnRead == unread) return false;
        item.UnRead = unread;
        item.Save();
        return true;
    }
}
