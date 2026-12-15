using System.Globalization;
using TaskApp.Core;

namespace TaskApp.Outlook.Mapping;

/// <summary>The members of one Sent Items item the unguarded read needs. All are unguarded (docs/SENT-ITEMS.md).</summary>
public interface ISentItem
{
    /// <summary>MailItem.Class: 43 for mail; meeting responses and reports have other classes.</summary>
    int Class { get; }
    string EntryId { get; }
    string? Subject { get; }
    /// <summary>SentOn: local wall-clock time. Not ReceivedTime, which on a sent item is when it was saved.</summary>
    DateTime SentLocal { get; }
    string? ConversationId { get; }
}

/// <summary>What the last Sent Items read did, for the diagnostics line.</summary>
public sealed record SentReadStats(int Count, TimeSpan Elapsed, bool Partial, int Skipped, bool Unavailable = false);

/// <summary>
/// Sent Items as <see cref="SourceMessage"/>s (<see cref="SourceKind.Sent"/>). The unguarded members always; the guarded
/// ones (sender, "on behalf of", To/CC recipients, body) only through <see cref="GuardedMailReader.ReadSent"/> and the
/// connection's one <see cref="GuardGate"/>. When those aren't read, <c>From</c> is empty, <c>To</c>/<c>Cc</c> empty and
/// <c>Body</c> empty, because a source must not invent fields. COM-free, so the tests cover it on Mac.
/// </summary>
public static class SentItems
{
    public const int OlMail = 43;
    public const string UnavailableNote = "Sent Items couldn't be read, so replies won't offer Done";

    /// <summary>
    /// DASL restriction for items sent after <paramref name="since"/>: <c>urn:schemas:httpmail:date</c> is the message's
    /// sent time (Windows to check: docs/SENT-ITEMS.md). Same locale formatting and minute resolution as
    /// <see cref="MailMapper.ReceivedFilter"/>.
    /// </summary>
    public static string SentFilter(DateTimeOffset since, CultureInfo culture) =>
        $"@SQL=\"urn:schemas:httpmail:date\" > '{MailMapper.OutlookDate(since.UtcDateTime, culture)}'";

    /// <summary>
    /// The item as a <see cref="RawMail"/>, or null for non-mail. Only <see cref="RawMail.Degraded"/> fields are set
    /// (nothing guarded is touched, so the read can't add a prompt). SentOn gives <c>ReceivedAt</c> (the later instant in
    /// the DST fall-back hour) and <c>EarliestAt</c> (the earlier), as the Inbox does without PR_MESSAGE_DELIVERY_TIME.
    /// An item with no SentOn (Outlook's "no date", 4501) throws, so the scan skips and names it.
    /// </summary>
    public static RawMail? Read(ISentItem item, TimeZoneInfo zone)
    {
        if (item.Class != OlMail) return null;
        var sent = item.SentLocal;
        if (sent.Year is <= 1601 or >= 4501) throw new InvalidDataException("Sent item has no sent time");
        return new RawMail(item.EntryId, "", null, [], item.Subject ?? "", null, null, DeliveryTime.FromLocal(sent, zone), item.ConversationId)
        {
            Degraded = true,
            EarliestAt = MailMapper.EarliestUtc(sent, zone),
        };
    }

    /// <summary>
    /// <see cref="Read(ISentItem, TimeZoneInfo)"/>, then the guarded members through <paramref name="guarded"/>
    /// (<see cref="GuardedMailReader.ReadSent"/>, which hands the unguarded mail back when they can't be read), with the
    /// "on behalf of" half of F6 rule 4 folded into the sender (<see cref="FromWhom"/>).
    /// </summary>
    public static RawMail? Read(ISentItem item, TimeZoneInfo zone, Func<RawMail, RawMail> guarded, OwnerKeys owner) =>
        Read(item, zone) is { } raw ? KeepBccForNoteToSelf(FromWhom(guarded(raw), owner), owner) : null;

    /// <summary>
    /// Who a sent mail is from, for F6 rule 4 ("the sender and the 'on behalf of' address are both the owner's"), in the
    /// one <c>From</c> a <see cref="SourceMessage"/> has. Taken from the <see cref="RawMail"/>, never from a mapped
    /// message (the Inbox mapping puts the person represented in <c>From</c>). The sender stays unless the owner sent it
    /// on behalf of someone else (<see cref="RawMail.RepresentedName"/>, which the reader sets only for a person who
    /// isn't the owner): then <c>From</c> is that person, so the owner's own words for a manager aren't the owner's
    /// reply. A delegate's mail for the owner keeps the delegate. Without owner keys the sender stays.
    /// </summary>
    public static RawMail FromWhom(RawMail mail, OwnerKeys owner) =>
        mail.RepresentedName is null || owner.Matches(mail.SenderName, mail.SenderSmtp)
            ? mail
            : mail with { RepresentedName = null, RepresentedSmtp = null };

    /// <summary>
    /// What a non-mail item (meeting response, report) tells a scan about how far it got: its SentOn if it has one.
    /// </summary>
    public static DateTimeOffset? ReadThrough(ISentItem item, TimeZoneInfo zone) =>
        item.SentLocal is { Year: > 1601 and < 4501 } sent ? MailMapper.EarliestUtc(sent, zone) : null;

    /// <summary>
    /// The mail a read returns: sent after <paramref name="since"/>, oldest first, nothing past what a partial read got
    /// to (the same hold-back as the Inbox's, so the pipeline's watermark can't pass unread items).
    /// The body is cleaned for sent mail (<see cref="BodyCleaner.CleanSent(string?, bool)"/>, by its format), not as
    /// incoming mail.
    /// </summary>
    public static List<SourceMessage> Select(FolderRead read, DateTimeOffset since, TimeZoneInfo zone)
    {
        var raws = read.Items.GroupBy(m => m.EntryId).ToDictionary(g => g.Key, g => g.First());
        return MailMerge.Select(read, [], since, zone, int.MaxValue)
            .Select(m => m with { Kind = SourceKind.Sent, Cc = WithBcc(m.Cc, raws.GetValueOrDefault(m.SourceId)), Body = Clean(raws.GetValueOrDefault(m.SourceId)) })
            .ToList();

        static string Clean(RawMail? raw) => BodyCleaner.CleanSent(raw?.Body, raw?.PlainText ?? false);
    }

    /// <summary>
    /// Bcc recipients matter only to a mail whose To and Cc are empty or all the owner's: without them it would be
    /// dropped as a note to self, though the owner sent it to someone. For any other mail they are removed here, so
    /// To/Cc, who was asked (<see cref="AskedOfMatch"/>) and the waiting recipients stay exactly as they were. A To/Cc
    /// recipient with an address is the owner only by that address (<see cref="OwnerKeys.MatchesByAddressFirst"/>).
    /// </summary>
    public static RawMail KeepBccForNoteToSelf(RawMail mail, OwnerKeys owner) =>
        !mail.Recipients.Any(r => r.Type == RecipientType.Bcc)
        || mail.Recipients.Where(r => r.Type != RecipientType.Bcc).All(r => owner.MatchesByAddressFirst(r.Name, r.Smtp))
            ? mail
            : mail with { Recipients = mail.Recipients.Where(r => r.Type != RecipientType.Bcc).ToList() };

    /// <summary>
    /// The Bcc recipients <see cref="KeepBccForNoteToSelf"/> left on a sent mail, listed after its Cc ones: the owner did
    /// send it to them (a mail to self with a Bcc is a real send, not a note to self). <see cref="SourceMessage"/> has
    /// no Bcc field and the contract is unchanged. The Inbox never does this (<see cref="MailMapper.Map"/> ignores Bcc).
    /// </summary>
    internal static IReadOnlyList<string> WithBcc(IReadOnlyList<string> cc, RawMail? raw) =>
        raw is null || !raw.Recipients.Any(r => r.Type == RecipientType.Bcc) ? cc
            : [.. cc, .. MailMapper.Recipients(raw, RecipientType.Bcc)];

    /// <summary>
    /// The diagnostics line for the Sent Items read: how many items it read and how long it took (counts and time only,
    /// no subjects). The guard has its own line (the gate is the Inbox's).
    /// </summary>
    public static string Line(SentReadStats? stats) => stats switch
    {
        null => "Sent Items: not read yet",
        { Unavailable: true } => $"Sent Items: couldn't be read ({stats.Elapsed.TotalMilliseconds:0} ms); the next sync tries again",
        _ => $"Sent Items: {stats.Count} read in {stats.Elapsed.TotalMilliseconds:0} ms"
             + (stats.Skipped > 0 ? $", {stats.Skipped} skipped" : "") + (stats.Partial ? ", stopped early (the rest comes next sync)" : ""),
    };

    /// <summary>One Sent Items read, finished: what to return and what to report. See <see cref="Finish"/>.</summary>
    public sealed record Finished(List<SourceMessage> Messages, bool Partial, DateTimeOffset? Horizon, string? Note);

    /// <summary>
    /// Everything after the folder read, COM-free: moves <paramref name="cursor"/> (<see cref="ReadCursor.Update"/>, and
    /// <see cref="ReadCursor.SkipPast"/> after a skipped minute), selects the messages and works out the source's
    /// partial flag, proof horizon and note. <paramref name="unavailable"/> (the folder couldn't be read; <paramref name="read"/>
    /// is the empty stand-in) proves nothing: always partial, the horizon is <paramref name="since"/> (never null, so no
    /// mail is called gone), the note says why, and the same period is read again.
    /// </summary>
    public static Finished Finish(FolderRead read, bool unavailable, bool gaveUp, int cap, DateTimeOffset since, DateTimeOffset from,
        TimeZoneInfo zone, ReadCursor cursor, TimeSpan timeout)
    {
        cursor.Update(since, read);
        if (gaveUp) cursor.SkipPast(since, read);
        return new Finished(Select(read, since, zone), unavailable || gaveUp || read.Partial,
            unavailable ? since : MailMerge.Horizon(read, gaveUp, since, from, zone),
            unavailable ? UnavailableNote : PartialNote(read, gaveUp, cap, timeout));
    }

    /// <summary>What a cut-short read left out, for the owner; null when the read was complete.</summary>
    public static string? PartialNote(FolderRead read, bool gaveUp, int cap, TimeSpan timeout) =>
        gaveUp ? $"Sent Items read: over {cap} items were sent in one minute; {read.Items.Count} were read and the rest of that minute is skipped."
        : !read.Partial ? null
        : $"Sent Items read stopped {(read.Capped ? $"at {cap} items" : $"after {timeout.TotalMinutes:0} minutes")}; the rest comes in the next sync.";
}
