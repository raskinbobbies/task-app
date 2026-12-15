using System.Text.RegularExpressions;

namespace TaskApp.Core;

/// <summary>
/// What in a mail isn't a request: the wording of leave notices and mailing footers, and where the signature starts. The
/// body cleaner (Outlook) and the mail filter (Extraction) share the signature split: the cleaner keeps some text below the
/// name under a sign-off, and the filter must never drop a mail because of that text.
/// </summary>
public static partial class MailNoise
{
    /// <summary>
    /// How many of the lines go down to the name under the last sign-off ("Kind regards," and the next line with text), or
    /// all of them without one. A sign-off counts only within the last 12 lines: "Thanks!" opening a long mail isn't one.
    /// </summary>
    public static int LinesToName(IReadOnlyList<string> lines) => LinesToName(lines, SignOff());

    /// <summary>
    /// The mail down to the name under its sign-off, and the text below that. Also splits at a German sign-off, which the
    /// cleaner doesn't cut at.
    /// </summary>
    public static (string ToName, string Below) SplitAtName(string text)
    {
        var lines = text.Split('\n');
        var count = LinesToName(lines, SignOff());
        if (count == lines.Length)
            count = LinesToName(lines, GermanSignOff());
        return (string.Join('\n', lines[..count]), string.Join('\n', lines[count..]));
    }

    private static int LinesToName(IReadOnlyList<string> lines, Regex signOff)
    {
        for (var i = lines.Count - 1; i >= Math.Max(0, lines.Count - 12); i--)
        {
            if (!signOff.IsMatch(lines[i]))
                continue;
            for (var name = i + 1; name < lines.Count; name++)
                if (!string.IsNullOrWhiteSpace(lines[name]))
                    return name + 1;
            return i + 1;
        }
        return lines.Count;
    }

    /// <summary>A line that is only a sign-off ("Kind regards,", "Thanks!").</summary>
    public static bool IsSignOff(string line) => SignOff().IsMatch(line);

    /// <summary>Says the writer is away ("I'm on leave", "I am out of the office").</summary>
    public static bool IsLeaveNotice(string text) => OutOfOfficeBody().IsMatch(text);

    /// <summary>How many kinds of mailing-list mechanics the text has. A mail is bulk only with two different kinds.</summary>
    public static int BulkKinds(string text) => BulkFamilies.Count(f => f.IsMatch(text));

    /// <summary>
    /// Any "please", "kindly", "I need" or "need you to" that isn't one of the lines auto-replies are made of: "please
    /// contact Lena", "for urgent matters please email …", "please expect a delay". Those to contact someone count as a
    /// request again when they name a day to do it by.
    /// </summary>
    public static bool AsksSomething(string text) =>
        text.Split('\n').SelectMany(l => SentenceBreak().Split(l)).Any(sentence => PoliteRequest().Matches(sentence).Any(m =>
        {
            var after = sentence[(m.Index + m.Length)..];
            if (StockLine().IsMatch(after))
                return false;
            var contact = ContactLine().IsMatch(after) || (ContactVerb().IsMatch(after) && ContactReason().IsMatch(sentence));
            return !contact || DayToDoItBy().IsMatch(after);
        }));

    [GeneratedRegex(@"^\s*(Kind regards|Best regards|Warm regards|Regards|Best|Thanks|Thank you|Many thanks|Cheers)[,.!]?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SignOff();

    [GeneratedRegex(@"^\s*((Mit )?(freundlichen|besten|herzlichen) Gr(ü|ue)(ß|ss)en|(Viele|Beste|Liebe|Herzliche|Freundliche|Schöne) Gr(ü|ue)(ß|ss)e|Gru(ß|ss)|(Vielen |Besten |Herzlichen )?Dank|Danke|MfG|VG|LG)[,.!]?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex GermanSignOff();

    [GeneratedRegex(@"\b(please|pls|kindly|I need|need you to)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PoliteRequest();

    [GeneratedRegex(@"(?<=[.!?;])\s+")]
    private static partial Regex SentenceBreak();

    // What follows "please" in an auto-reply, and in the footer under one, and asks the reader for nothing.
    [GeneratedRegex(@"^\W*((also )?(note|expect|be (aware|advised|patient|assured)|rest assured|bear with|excuse|accept (my|our)|feel free|allow (for|up|me|some|extra|additional|more|\d)|(do not|don't) (hesitate|reply|respond|expect)|consider the environment|think (before|of the environment)|notify the sender|delete (it|this))\b)", RegexOptions.IgnoreCase)]
    private static partial Regex StockLine();

    [GeneratedRegex(@"^\W*(contact|reach out|get in (touch|contact))\b", RegexOptions.IgnoreCase)]
    private static partial Regex ContactLine();

    // Only with a ContactReason in the sentence: "please email the deck to Lena" is a request.
    [GeneratedRegex(@"^\W*(e-?mail|mail|write to|message|text|call|phone|ring|dial|reach|speak|talk|refer|direct|forward|redirect|address)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ContactVerb();

    [GeneratedRegex(@"\b(urgent(ly)?|emergenc(y|ies)|immediate(ly)?|assistance|help|support|questions?|quer(y|ies)|[ei]nquir(y|ies)|in my absence|while I('m| am) (away|out|on leave)|if you (need|require|have)|in the meantime)\b|\S@\S", RegexOptions.IgnoreCase)]
    private static partial Regex ContactReason();

    [GeneratedRegex(@"\b(by|before|on) ((this|next) )?(mon|tues|wednes|thurs|fri|satur|sun)day\b|\b(by|before) (tomorrow|tonight|noon|eod|cob|the end of)\b|\b(today|tomorrow)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DayToDoItBy();

    [GeneratedRegex(@"\b(I am|I'm|I will be) (currently )?(out of (the )?office|on (annual |parental |sick )?leave|away from the office)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OutOfOfficeBody();

    private static readonly Regex[] BulkFamilies =
    [
        BulkBrowser(), BulkPreferences(), BulkReason(), Unsubscribe(),
    ];

    [GeneratedRegex(@"\bunsubscribe\b|to stop receiving (these|this|our)|no longer (wish|want) to receive", RegexOptions.IgnoreCase)]
    private static partial Regex Unsubscribe();

    [GeneratedRegex(@"view (this (email|message|newsletter) )?(in|on) (your |a )?(web )?browser|view (it )?online", RegexOptions.IgnoreCase)]
    private static partial Regex BulkBrowser();

    [GeneratedRegex(@"manage (your )?(email |subscription |notification )?preferences|update your (email |subscription )?preferences|email preferences|opt[- ]out of (these|future|marketing) emails", RegexOptions.IgnoreCase)]
    private static partial Regex BulkPreferences();

    [GeneratedRegex(@"you (are|were) receiving this (email|message|newsletter) because|you received this (email|message|newsletter) because|you('re| are) subscribed to|(sent|delivered) to [^ ]+@[^ ]+ because", RegexOptions.IgnoreCase)]
    private static partial Regex BulkReason();
}
