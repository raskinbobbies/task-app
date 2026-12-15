using TaskApp.Core;

namespace TaskApp.Outlook.Mapping;

/// <summary>Where a flagged mail lies (<see cref="FlaggedSentMail.PlaceOf"/>).</summary>
public enum MailPlace
{
    /// <summary>Any other folder, or one that couldn't be read.</summary>
    Elsewhere,
    /// <summary>The Inbox itself, not its subfolders.</summary>
    Inbox,
    /// <summary>Sent Items or a folder under it.</summary>
    SentItems,
}

/// <summary>
/// Flagged sent mail (docs/SENT-ITEMS.md, "Flagged sent mail"), handed from the <c>mail</c> source to the <c>sent</c>
/// source. Only made while waiting on others is on (<see cref="CoreOptions.TrackWaiting"/>); without one, flagged sent
/// mail stays a normal task through <c>mail</c>. The mail source's To-Do read tells mail the owner sent from received
/// mail (<see cref="Route{T}"/>) and reads each sent item as Sent Items does (<see cref="GuardedMailReader.ReadSent"/>, the same gate), leaves it out of its own
/// messages and flag set, and puts it here (<see cref="Set"/>); the sent source returns it with its own read
/// (<see cref="Add"/>) and the pipeline asks <see cref="Ids"/> whether a sent mail is flagged. One To-Do read per mail
/// poll; the sent source uses the latest. COM-free and thread-safe (one snapshot swapped whole).
/// </summary>
public sealed class FlaggedSentMail
{
    private sealed record Snapshot(IReadOnlyList<RawMail> Items, IReadOnlySet<string> Ids);

    private volatile Snapshot _last = new([], new HashSet<string>(StringComparer.Ordinal));

    /// <summary>The flagged sent mail the last To-Do read found.</summary>
    public IReadOnlyList<RawMail> Items => _last.Items;

    /// <summary>Their entry ids: the sent source's flag set.</summary>
    public IReadOnlySet<string> Ids => _last.Ids;

    /// <summary>Replaces the snapshot with what the last To-Do read found (empty when it failed).</summary>
    public void Set(IEnumerable<RawMail> items)
    {
        var list = items.ToList();
        _last = new Snapshot(list, list.Select(m => m.EntryId).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// The To-Do read's item reader with waiting on others on: mail the owner sent through <paramref name="readSent"/>,
    /// its entry id added to <paramref name="sentIds"/>; everything else through <paramref name="readReceived"/>.
    /// <para><paramref name="isSent"/> (<c>MailItem.Sent</c>) only rules out drafts: it is true for received mail too.
    /// What tells the two apart is the sender, read through the guard's gate by the two readers as for any mail: the
    /// owner sent it when its address is one of <paramref name="owner"/>'s (the rule Core's owner check has, so a mail
    /// routed as sent isn't dropped there for its address). Mail lying in the Inbox itself arrived, so it is received
    /// whoever sent it (the owner's mail to themselves). Only when the sender can't be read does the folder decide: Sent
    /// Items is sent, anything else received. So when nothing tells, the mail is received and its flag makes a task.</para>
    /// </summary>
    public static Func<T, RawMail?> Route<T>(Func<T, bool> isSent, Func<T, MailPlace> place, Func<T, RawMail?> readSent,
        Func<T, RawMail?> readReceived, OwnerKeys owner, HashSet<string> sentIds) => item =>
    {
        if (!isSent(item)) return readReceived(item);
        switch (place(item))
        {
            case MailPlace.Inbox:
                return readReceived(item);
            case MailPlace.SentItems:
                var sent = readSent(item);
                return sent is null || sent.Degraded || owner.IsSender(sent.SenderSmtp) ? Sent(sent) : readReceived(item);
            default:
                var mail = readReceived(item);
                return mail is { Degraded: false } && owner.IsSender(mail.SenderSmtp) ? Sent(readSent(item)) ?? mail : mail;
        }

        RawMail? Sent(RawMail? mail)
        {
            if (mail is not null) sentIds.Add(mail.EntryId);
            return mail;
        }
    };

    /// <summary>
    /// Where a mail lies, from the entry ids of its folder and that folder's parents, nearest first (null: unreadable).
    /// The Inbox's own subfolders are <see cref="MailPlace.Elsewhere"/>: the owner may file sent mail there.
    /// </summary>
    public static MailPlace PlaceOf(IReadOnlyList<string>? folders, string? inboxId, string? sentItemsId) =>
        folders is not { Count: > 0 } ? MailPlace.Elsewhere
        : inboxId is not null && folders[0] == inboxId ? MailPlace.Inbox
        : sentItemsId is not null && folders.Contains(sentItemsId) ? MailPlace.SentItems
        : MailPlace.Elsewhere;

    /// <summary>
    /// <see cref="UnreadableFlags.FlagState"/> for one of the two sources (<paramref name="own"/> is its flag set), except
    /// that a mail flagged through the <paramref name="other"/> one is "can't tell", never "not flagged": both can return
    /// the same mail (received mail dragged to Sent Items, sent mail filed under the Inbox), and a "no" from one would
    /// clear the flag the other set, so the mail would be read again at every poll.
    /// </summary>
    public static bool? FlagState(string id, IReadOnlySet<string> own, IReadOnlySet<string>? other, bool flagsKnown,
        IReadOnlySet<string> unreadable) =>
        !own.Contains(id) && other?.Contains(id) == true ? null : UnreadableFlags.FlagState(id, own, flagsKnown, unreadable);

    /// <summary>
    /// Splits a To-Do read into received mail and the items <paramref name="sentIds"/> names (read as sent mail), keeping
    /// the read's partial and capped marks on the received part.
    /// </summary>
    public static (FolderRead Received, List<RawMail> Sent) Split(FolderRead flagged, IReadOnlySet<string> sentIds) =>
        (flagged with { Items = flagged.Items.Where(m => !sentIds.Contains(m.EntryId)).ToList() },
            flagged.Items.Where(m => sentIds.Contains(m.EntryId)).ToList());

    /// <summary>
    /// A Sent Items read's messages plus <paramref name="flagged"/> it didn't return (any age, as flagged Inbox mail),
    /// mapped as Sent Items maps (<see cref="SentItems.Select"/>), oldest first. The pipeline moves the watermark to the
    /// newest returned, so after a partial read only flagged mail older than where the read got to
    /// (<paramref name="horizon"/>, else <paramref name="since"/>) is added; the rest comes with a later read.
    /// </summary>
    public static List<SourceMessage> Add(List<SourceMessage> read, IReadOnlyList<RawMail> flagged, bool partial,
        DateTimeOffset? horizon, DateTimeOffset since, TimeZoneInfo zone)
    {
        if (flagged.Count == 0) return read;
        var seen = read.Select(m => m.SourceId).ToHashSet(StringComparer.Ordinal);
        var extra = SentItems.Select(new FolderRead(flagged.ToList(), false), DateTimeOffset.MinValue, zone)
            .Where(m => !seen.Contains(m.SourceId) && (!partial || m.ReceivedAt < (horizon ?? since)));
        return read.Concat(extra).OrderBy(m => m.ReceivedAt).ToList();
    }
}
