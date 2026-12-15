using System.Text.RegularExpressions;
using TaskApp.Core;

namespace TaskApp.Extraction.Filtering;

/// <summary>
/// Rule pre-filter for mail. Only <see cref="SourceKind.Email"/> and <see cref="SourceKind.Sent"/> are filtered (sent
/// mail by its recipients only: see <see cref="EvaluateSent"/>). Teams digests come from a no-reply
/// sender by design, and meetings, captures and voice notes are always the owner's own input.
/// Body rules (out-of-office, bulk, addressed-to-owner) only read the top of the message, above any quoted reply
/// or forwarded block: a forwarded newsletter or an old auto-reply further down says nothing about the new ask.
/// They are decided on the text down to the name under the sign-off. Text below it (a PS, a footer) may only keep a mail,
/// except under a subject that marks an auto-reply (see <see cref="IsAutoReply"/>).
/// When in doubt, keep: the model decides what is an ask; this filter only removes clear noise.
/// </summary>
public sealed partial class RuleMessageFilter(FilterOptions options) : IMessageFilter
{
    private readonly HashSet<string> _owner = new(options.OwnerAddresses.Select(Normalize), StringComparer.Ordinal);
    private readonly Regex? _addressesOwner = BuildAddressedRegex(options.OwnerNames);

    public RuleMessageFilter() : this(new FilterOptions()) { }

    public FilterDecision Evaluate(SourceMessage message)
    {
        if (message.Kind == SourceKind.Sent)
            return EvaluateSent(message);
        if (message.Kind != SourceKind.Email)
            return FilterDecision.Pass;

        var subject = message.Subject.Trim();
        var body = message.Body.Replace("\r\n", "\n").Replace('\r', '\n');
        var top = TopOfMessage(body);

        var (text, below) = MailNoise.SplitAtName(top);

        if (IsAutoReply(message.From, subject, text, below))
            return FilterDecision.Drop("out-of-office reply");

        if (CalendarResponseSubject().IsMatch(subject))
            return FilterDecision.Drop("calendar response");

        if (message.FromAddress is { } from && AutomatedSender.IsAutomated(from))
            return FilterDecision.Drop($"automated sender ({from})");

        if (DeliveryFailureSubject().IsMatch(subject))
            return FilterDecision.Drop("delivery failure notice");

        // Legal footers ("privacy policy", "all rights reserved", "confidential") are on most external business
        // mail, so they don't count. Only mailing-list mechanics do, and it takes two different kinds of them
        // ("can you send me the unsubscribe link?" is one kind, so it is kept).
        // A direct request in the new part ("you're subscribed to the Acme list. Can you unsubscribe us?") vetoes it.
        if (MailNoise.BulkKinds(text) >= 2 && !Request().IsMatch(top))
            return FilterDecision.Drop("newsletter or bulk mail");

        // The whole mail, quote included: the ask may be written below the quote, under a greeting or signature
        // that looks like real text. Dropped only when the owner isn't named anywhere.
        if (options.DropCcOnly && _owner.Count > 0 && IsOwnerOnlyCc(message) && !AddressesOwner(body) && !AddressesOwner(text))
            return FilterDecision.Drop("owner only on CC");

        return FilterDecision.Pass;
    }

    /// <summary>
    /// Mail the owner sent: dropped when nobody else could have been asked, i.e. every To and Cc recipient is one of
    /// the owner's addresses (a note to self) or an automated address, or there is no recipient at all. A recipient
    /// given by name only is kept. Meeting responses never reach here (the Sent source reads mail items only).
    /// </summary>
    private FilterDecision EvaluateSent(SourceMessage message)
    {
        var recipients = message.To.Concat(message.Cc).Select(Normalize).Where(a => a.Length > 0).ToList();
        if (recipients.Count == 0)
            return FilterDecision.Drop("sent mail with no recipients");
        if (recipients.All(a => _owner.Contains(a)))
            return FilterDecision.Drop("note to self");
        if (recipients.All(a => _owner.Contains(a) || (a.Contains('@') && AutomatedSender.IsAutomated(a))))
            return FilterDecision.Drop("sent only to automated addresses");
        return FilterDecision.Pass;
    }

    /// <summary>The new part of the message: everything above the first quoted reply or forwarded block.</summary>
    public static string TopOfMessage(string body)
    {
        var m = QuoteOrForwardStart().Match(body);
        return m.Success ? body[..m.Index] : body;
    }

    /// <summary>
    /// Never when the body asks something. Otherwise: an "Automatic reply:" / "Auto-Reply:" subject, or an
    /// auto-reply body (away AND when they're back / who to contact) without a real request. A human "OOO next week -
    /// can you cover Acme?", "Out of office next week: handover" or "I'm on leave until 5 January. Please take over
    /// the Acme call" is kept.
    /// Under a subject that marks an auto-reply, the signature (below the sign-off, or else below a line that is the
    /// sender's name) and the "?" inside a link don't count. "Out of Office:" is also written by people, so under it
    /// the body must still read as an auto-reply, and a request below the name still keeps the mail.
    /// </summary>
    private static bool IsAutoReply(string from, string subject, string text, string below)
    {
        var automatic = AutoReplySubject().IsMatch(subject);
        var marked = automatic || OutOfOfficeSubject().IsMatch(subject);
        if (marked && below.Length == 0)
            (text, below) = SplitAtSender(text, from);
        var head = text.Length <= 600 ? text : text[..600];
        if ((marked ? Link().Replace(head, " ") : head).Contains('?') || Request().IsMatch(head))
            return false;
        if (automatic)
            return true;
        if ((!marked && below.Contains('?')) || Request().IsMatch(below))
            return false;
        return MailNoise.IsLeaveNotice(head) && AutoReplyDetail().IsMatch(head) && !MailNoise.AsksSomething(text) && !MailNoise.AsksSomething(below);
    }

    /// <summary>For a signature without a sign-off: cut after the first line, not the opening one, that is just the
    /// sender's name ("Lee, Sam" also as "Sam Lee" or "Sam").</summary>
    private static (string ToName, string Below) SplitAtSender(string text, string from)
    {
        var name = from.Split('(', '<')[0].Trim().Trim('"');
        if (name.Length == 0)
            return (text, "");
        var turned = name.Split(',', 2, StringSplitOptions.TrimEntries) is [var last, var first] ? $"{first} {last}" : name;
        string[] names = [name, turned, turned.Split(' ')[0]];
        var lines = text.Split('\n');
        for (var i = 1; i < lines.Length; i++)
            if (names.Contains(lines[i].Trim(), StringComparer.OrdinalIgnoreCase))
                return (string.Join('\n', lines[..(i + 1)]), string.Join('\n', lines[(i + 1)..]));
        return (text, "");
    }

    /// <summary>
    /// Any whole-word mention of the owner's name, except "Alex copied for visibility" / "cc Alex" — unless a
    /// request follows the name ("cc: Alex Rivera, can you check").
    /// </summary>
    private bool AddressesOwner(string text) =>
        _addressesOwner?.Matches(text).Any(m =>
        {
            var after = text[(m.Index + m.Length)..];
            if (RequestAfterName().IsMatch(after))
                return true;
            return !CcMentionAfter().IsMatch(after) && !CcMentionBefore().IsMatch(text[..m.Index]);
        }) == true;

    private static Regex? BuildAddressedRegex(IReadOnlyCollection<string> names)
    {
        var alts = names.Select(n => n.Trim()).Where(n => n.Length > 0)
            .OrderByDescending(n => n.Length).Select(n => Regex.Escape(n).Replace(@"\ ", @"\s+")).ToArray();
        if (alts.Length == 0)
            return null;
        // The name as a whole word anywhere ("Hi Sam and Alex,", "@Alex", "Alex and Priya, can you both…").
        // Not inside an address ("alex.rivera@…"). Keeping a mail by mistake is fine; the model decides.
        var pattern = @"(?<![\w.@-])@?(?:" + string.Join("|", alts) + @")(?![\w@]|\.\w)";
        return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private bool IsOwnerOnlyCc(SourceMessage m) =>
        m.Cc.Any(a => _owner.Contains(Normalize(a))) && !m.To.Any(a => _owner.Contains(Normalize(a)));

    private static string Normalize(string address)
    {
        // Accept "Name <a@b>" as well as a bare address.
        var lt = address.LastIndexOf('<');
        var bare = lt >= 0 ? address[(lt + 1)..].TrimEnd('>', ' ') : address;
        return bare.Trim().ToLowerInvariant();
    }

    // Prefixes mail servers add to auto-replies. "Out of Office:" / "OOO" alone are not enough (people write them).
    [GeneratedRegex(@"^(automatic reply|auto[- ]?reply|autoreply|auto[- ]?response|automatische antwort|réponse automatique)\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex AutoReplySubject();

    [GeneratedRegex(@"^out of (the )?office( auto[- ]?reply| reply)?\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex OutOfOfficeSubject();

    // Ends before closing punctuation, so the "?" of "did you see https://…?" stays.
    [GeneratedRegex(@"\b(https?://|www\.)[^\s<>]*[^\s<>?.!,;:)]", RegexOptions.IgnoreCase)]
    private static partial Regex Link();

    [GeneratedRegex(@"\b(can|could|would|will) you\b|\b(please|pls) (send|review|check|confirm|cover|approve|sign|reply|let me know|call|book|register|update|prepare|share)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Request();

    [GeneratedRegex(@"^\s*(is |are )?(copied|cc'?d|cc'?ed|on cc|in cc|in copy|for (visibility|info|information|reference|awareness))\b", RegexOptions.IgnoreCase)]
    private static partial Regex CcMentionAfter();

    [GeneratedRegex(@"\b(cc:?|cc'?ing|copying|\+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex CcMentionBefore();

    [GeneratedRegex(@"\b(until|returning|return on|back (on|in the office)|will (respond|reply|get back)|on my return|limited access|no access|for urgent (matters|queries|issues)|please contact|in my absence)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AutoReplyDetail();

    // Outlook ("-----Original Message-----", "From: …" header block, "________" rule), Gmail ("On … wrote:",
    // "---------- Forwarded message ---------"), Apple Mail ("Begin forwarded message:") and "> " quoting.
    [GeneratedRegex(@"^[ \t]*(-{2,}[ \t]*(original message|forwarded message)[ \t]*-*|_{8,}|begin forwarded message:|from:[ \t].+|on .{4,200}wrote:|>)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex QuoteOrForwardStart();

    [GeneratedRegex(@"^(accepted|declined|tentative|tentatively accepted|new time proposed|canceled|cancelled)\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex CalendarResponseSubject();

    [GeneratedRegex(@"^(undeliverable|delivery status notification|mail delivery (failed|failure)|returned mail)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DeliveryFailureSubject();

    [GeneratedRegex(@"^\s*[,:\-–—]?\s*(can|could|would|will) you\b|^\s*[,:\-–—]?\s*(please|pls)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RequestAfterName();
}
