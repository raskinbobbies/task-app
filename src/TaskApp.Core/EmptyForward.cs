using System.Globalization;
using System.Text.RegularExpressions;

namespace TaskApp.Core;

/// <summary>
/// A received mail forwarded with nothing typed above the forwarded header (docs/EXTRACTION.md, "Empty forwards"). The
/// Outlook cleaner keeps the first forwarded message under a fixed note line (<see cref="Note"/>); the note is how the
/// extractor and Core know the mail is one. Its text was written by someone else, often to someone else, so: the
/// requester is the forwarder, relative dates count from the forwarded message's date (dropped when it wasn't read), and
/// its asks never merge into an open task of the thread, so they land in triage.
/// </summary>
public static partial class EmptyForward
{
    private const string Lead = "[The sender forwarded this without a comment.";

    /// <summary>FW, Fwd, WG or TR, any case, also after RE: or AW: ("RE: FW: Budget") and bracketed tags ("[EXTERNAL] FW:").</summary>
    public static bool IsForwardSubject(string? subject) => subject is not null && ForwardSubject().IsMatch(subject);

    /// <summary>The fixed line above the forwarded text, with the forwarded message's local send time when it was read.</summary>
    public static string Note(DateTime? sentAt) =>
        sentAt is { } at ? $"{Lead} It was first sent on {at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}.]" : Lead + "]";

    /// <summary>An incoming mail whose body is an empty forward's text (<see cref="Note"/> first, and a forward subject).</summary>
    public static bool Is(SourceMessage m) =>
        m.Kind == SourceKind.Email && IsForwardSubject(m.Subject) && m.Body.StartsWith(Lead, StringComparison.Ordinal);

    /// <summary>
    /// What relative dates in an empty forward count from: the forwarded message's send time, in the received time's
    /// offset; null when it wasn't read or can't be right (after the mail came, or over a year before), and then only
    /// absolute due dates are kept. Any other mail: its received time.
    /// </summary>
    public static DateTimeOffset? DateAnchor(SourceMessage m)
    {
        if (!Is(m)) return m.ReceivedAt;
        var match = NoteLine().Match(m.Body);
        if (!match.Success || !match.Groups[1].Success) return null;
        var local = DateTime.ParseExact(match.Groups[1].Value, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var at = new DateTimeOffset(local, m.ReceivedAt.Offset);
        // A date misread (a wrong locale, a mangled header) is no anchor: after the mail came, or a year before it.
        return at > m.ReceivedAt.AddDays(1) || at < m.ReceivedAt.AddYears(-1) ? null : at;
    }

    /// <summary>
    /// The cleaner's body for an empty forward: <see cref="Note"/>, then a line with the forwarded header's "From:" value
    /// (<paramref name="author"/>, when there was one), then the text. The pipeline takes the author line out before the
    /// mail is queued (<see cref="WithoutOwnForward"/>), so the model never sees it.
    /// </summary>
    public static string Body(DateTime? sentAt, string? author, string text) =>
        Note(sentAt) + (string.IsNullOrWhiteSpace(author) ? "" : "\n" + AuthorLead + author.Trim() + "]") + "\n\n" + text;

    /// <summary>
    /// What the pipeline queues for a read mail. An empty forward loses its author line, and its body is emptied, as it
    /// was before empty forwards were read, when the owner may have written it: the mail is from the owner (an owner
    /// address, or with none set the owner's name or an alias), or the forwarded message is (by its header's address or
    /// name). So the owner's own text, forwarded back or quoted under an empty "RE: FW:", never comes back as an ask.
    /// </summary>
    public static SourceMessage WithoutOwnForward(SourceMessage m, CoreOptions options)
    {
        if (!Is(m)) return m;
        var author = AuthorLine().Match(m.Body);
        var own = TaskService.SentByOwner(m, options) || IsOwnerName(m.From, options)
            || author.Success && IsOwnerHeader(author.Groups[1].Value, options);
        return own ? m with { Body = "" } : author.Success ? m with { Body = m.Body.Remove(author.Index, author.Length) } : m;
    }

    /// <summary>A header's "From:" value ("Rivera, Alex &lt;alex@x.example&gt;", "Alex Rivera [mailto:…]") that is the owner's.</summary>
    private static bool IsOwnerHeader(string from, CoreOptions options)
    {
        var address = HeaderAddress().Match(from);
        if (address.Success && ContactKeys.NormalizeAddress(address.Value) is { } a
            && (options.OwnerAddresses.Count > 0 ? options.OwnerAddresses : options.LastOwnerAddresses)
                .Any(o => ContactKeys.NormalizeAddress(o) == a)) return true;
        return IsOwnerName(Bracketed().Replace(from, " ").Replace("\"", " ").Replace("'", " "), options);
    }

    private static bool IsOwnerName(string? name, CoreOptions options) =>
        ContactKeys.NormalizeName(name ?? "") is { } n
        && new[] { options.OwnerName }.Concat(options.OwnerAliases).Any(o => ContactKeys.NormalizeName(o ?? "") == n);

    private const string AuthorLead = "[Forwarded message from: ";

    [GeneratedRegex(@"(?<=\A[^\n]*)\n\[Forwarded message from: ([^\n]*)\](?=\n)")]
    private static partial Regex AuthorLine();

    [GeneratedRegex(@"[^\s<>\[\]:""']+@[^\s<>\[\]""']+\.\w+")]
    private static partial Regex HeaderAddress();

    [GeneratedRegex(@"<[^>]*>|\[[^\]]*\]")]
    private static partial Regex Bracketed();

    [GeneratedRegex(@"^\s*(?:(?:\[[^\]\n]{1,40}\]|(?:RE|AW)\s*:)\s*)*(?:FWD?|WG|TR)\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForwardSubject();

    [GeneratedRegex(@"^\[The sender forwarded this without a comment\.(?: It was first sent on (\d{4}-\d{2}-\d{2} \d{2}:\d{2})\.)?\]")]
    private static partial Regex NoteLine();
}
