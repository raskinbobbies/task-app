using System.Globalization;
using TaskApp.Core;

namespace TaskApp.Outlook.Mapping;

public static class MailMapper
{
    /// <summary>DASL restriction for mail currently flagged for follow-up (PR_FLAG_STATUS = 2), regardless of age.</summary>
    public const string FlaggedFilter = "@SQL=\"http://schemas.microsoft.com/mapi/proptag/0x10900003\" = 2";

    public static SourceMessage Map(RawMail m, TimeZoneInfo zone)
    {
        var digest = TeamsDigestParser.IsDigest(m.SenderSmtp);
        var body = digest && !string.IsNullOrEmpty(m.HtmlBody) ? TeamsDigestParser.Parse(m.HtmlBody) : BodyCleaner.Clean(m.Body, m.Subject);
        // "Jo on behalf of Sam": the requester is Sam. Jo has no field in SourceMessage and is dropped; Jo's address
        // must not stay with Sam's name, so the address is Sam's, or null when it couldn't be read.
        var onBehalf = !string.IsNullOrWhiteSpace(m.RepresentedName);
        return new SourceMessage(
            m.EntryId,
            digest ? SourceKind.TeamsDigest : SourceKind.Email,
            onBehalf ? m.RepresentedName!.Trim() : m.SenderName,
            onBehalf ? m.RepresentedSmtp : m.SenderSmtp,
            Recipients(m, RecipientType.To),
            Recipients(m, RecipientType.Cc),
            m.Subject,
            body,
            TimeZoneInfo.ConvertTime(m.ReceivedAt, zone), // the same instant, carrying the local offset
            string.IsNullOrEmpty(m.ConversationId) ? null : m.ConversationId,
            AlreadyRead: m.IsUnread == false);
    }

    /// <summary>Outlook COM returns wall-clock times in the machine's zone; attach that zone's offset (DST-aware).</summary>
    public static DateTimeOffset ToOffset(DateTime local, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>
    /// A local wall time as a UTC instant. In the DST fall-back hour (ambiguous) it takes the earlier instant, so a
    /// cut-off or resume point never lands past mail that hasn't been read.
    /// </summary>
    public static DateTimeOffset EarliestUtc(DateTime local, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset).ToUniversalTime();
    }

    /// <summary>
    /// DASL restriction for items received after <paramref name="since"/>. DASL compares in UTC and Outlook parses the
    /// date in the Windows user locale, to the minute; the source drops the few items at or before the watermark itself.
    /// </summary>
    public static string ReceivedFilter(DateTimeOffset since, CultureInfo culture) =>
        $"@SQL=\"urn:schemas:httpmail:datereceived\" > '{OutlookDate(since.UtcDateTime, culture)}'";

    /// <summary>
    /// Short date + time in the user's locale, as Restrict expects. ICU cultures put a narrow no-break space before
    /// AM/PM, which Outlook doesn't parse, so spaces are normalised.
    /// </summary>
    public static string OutlookDate(DateTime value, CultureInfo culture) =>
        value.ToString("g", culture).Replace('\u202F', ' ').Replace('\u00A0', ' ');

    internal static List<string> Recipients(RawMail m, RecipientType type) =>
        m.Recipients.Where(r => r.Type == type).Select(r => r.Smtp is null ? r.Name : $"{r.Name} <{r.Smtp}>").ToList();
}
