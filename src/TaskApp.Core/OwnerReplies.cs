using System.Text.RegularExpressions;

namespace TaskApp.Core;

/// <summary>
/// One mail the owner sent, kept so a reply read before its task exists still counts (docs/SENT-ITEMS.md, "Owner
/// replies are kept, and matched both ways"). Holds no text but the recipient names, when they were read.
/// </summary>
/// <param name="EntryId">The Outlook entry id: the key, so reading the same item again changes nothing.</param>
/// <param name="ToText">The recipients' names, when they were read (not before the guarded read); else null.</param>
/// <param name="ReadAt">When Task read it.</param>
public sealed record OwnerReply(string EntryId, string ConversationId, DateTimeOffset SentAt, string? ToText, DateTimeOffset ReadAt);

/// <summary>The rules of F6 that look at one sent mail (docs/SENT-ITEMS.md, "F6: close on reply", rules 3 and 4).</summary>
public static class ReplyRules
{
    /// <summary>How long a stored reply is kept (by its sent time).</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromDays(30);

    // A forward prefix: "FW:", "Fwd:" and the localised ones Outlook writes (German WG, French TR, Spanish RV,
    // Portuguese ENC, Nordic VS and VB, Polish PD, Dutch DOORGESTUURD, German WEITERGELEITET, Italian "I" is left out: a
    // subject that starts "I:" is more often not a forward). Only the first word counts: "RE: FW: x" is a reply to a
    // forward. A French-style space before the colon is allowed. A miss is a lost offer, never a wrong close.
    private static readonly Regex ForwardPrefix = new(
        @"^\s*(?:FWD?|WG|TR|RV|ENC|VS|VB|PD|TRANS|DOORGESTUURD|WEITERGELEITET)\s*:",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromMilliseconds(50));

    /// <summary>Rule 3: the subject starts with a forward prefix, so the mail hands the ask on instead of answering it.</summary>
    public static bool IsForward(string? subject) => subject is not null && ForwardPrefix.IsMatch(subject);

    /// <summary>
    /// Rule 4, as far as the mail carries it: with <see cref="CoreOptions.OwnerAddresses"/> not empty and a sender
    /// address read, the sender must be one of them. No address read (the unguarded read gives none, and a person known
    /// only by name), or none configured, skips the rule, never fails it. The "on behalf of" half is in the same
    /// <c>From</c>: the Sent Items source puts the person represented there when the owner sent for someone else.
    /// </summary>
    public static bool FromOwner(SourceMessage sent, CoreOptions options) =>
        options.OwnerAddresses.Count == 0 || string.IsNullOrWhiteSpace(sent.FromAddress) ||
        options.OwnerAddresses.Contains(sent.FromAddress.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A recipient as a message lists it ("Sam Rivers &lt;sam@example.com&gt;", or a name or address alone) as the name
    /// to show ("Sam Rivers"); the address when there is no name.
    /// </summary>
    public static string RecipientName(string recipient)
    {
        var text = recipient.Trim();
        var open = text.LastIndexOf('<');
        if (open < 0 || !text.EndsWith('>')) return text;
        var name = text[..open].Trim().Trim('"', '\'').Trim();
        return name.Length > 0 ? name : text[(open + 1)..^1].Trim();
    }
}
