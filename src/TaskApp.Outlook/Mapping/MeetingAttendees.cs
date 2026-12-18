namespace TaskApp.Outlook.Mapping;

/// <summary>
/// Who a "Schedule meeting…" invite goes to, COM-free so the tests cover it: the mail's sender and recipients (SMTP
/// only), each once whatever its case, without the owner; when that leaves nobody, the fallback address (the
/// requester), unless it is the owner's own.
/// </summary>
public static class MeetingAttendees
{
    /// <summary>An invite never gets more than this many attendees from one mail (a mail to a big list).</summary>
    public const int MaxAttendees = 50;

    public static IReadOnlyList<string> Pick(IEnumerable<string?> fromMail, string? fallback, IEnumerable<string?> ownerAddresses)
    {
        var owner = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in ownerAddresses)
            if (Clean(a) is { } o) owner.Add(o);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var a in fromMail)
        {
            if (list.Count >= MaxAttendees) break;
            if (Clean(a) is { } c && !owner.Contains(c) && seen.Add(c)) list.Add(c);
        }
        if (list.Count == 0 && Clean(fallback) is { } f && !owner.Contains(f)) list.Add(f);
        return list;
    }

    private static string? Clean(string? address)
    {
        if (!SmtpResolver.LooksLikeSmtp(address)) return null;
        var a = address!.Trim();
        return a.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? a[7..] : a;
    }
}
