namespace TaskApp.Outlook.Mapping;

/// <summary>
/// The bounds of a mail's recipient read, COM-free so the tests cover them: at most <see cref="MaxRead"/> entries are
/// asked for (one <c>Item(i)</c> and <c>Type</c> each), and of those at most <see cref="MaxKept"/> To/Cc and, counted
/// apart, <see cref="MaxKept"/> Bcc are kept. Outlook doesn't promise To, Cc, Bcc order, so a long Bcc run can't push
/// the owner's own To entry out of the To/Cc ones.
/// </summary>
public static class RecipientReader
{
    public const int MaxRead = 200, MaxKept = 50;

    /// <summary>The kept recipients of <paramref name="count"/> entries; <paramref name="read"/> returns the entry at a 1-based index (null: skip it).</summary>
    public static List<RawRecipient> Read(int count, Func<int, RawRecipient?> read)
    {
        var list = new List<RawRecipient>();
        int toCc = 0, bcc = 0;
        for (var i = 1; i <= count && i <= MaxRead && (toCc < MaxKept || bcc < MaxKept); i++)
        {
            if (read(i) is not { } r) continue;
            if (r.Type == RecipientType.Bcc) { if (bcc++ >= MaxKept) continue; }
            else if (toCc++ >= MaxKept) continue;
            list.Add(r);
        }
        return list;
    }
}
