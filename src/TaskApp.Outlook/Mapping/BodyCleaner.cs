using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TaskApp.Core;

namespace TaskApp.Outlook.Mapping;

/// <summary>
/// Cheap plain-text cleanup: cuts quoted replies and trailing signatures so the extractor reads only the new text.
/// Heuristic by design; when unsure it keeps text rather than dropping it.
/// </summary>
public static partial class BodyCleaner
{
    public const int MaxLength = 6000;

    /// <summary>Incoming mail. Pinned byte for byte by <c>IncomingBodyCleanerPinTests</c>.</summary>
    public static string Clean(string? body)
    {
        if (string.IsNullOrEmpty(body)) return "";
        var lines = Lines(body);

        var cut = Enumerable.Range(0, lines.Count).FirstOrDefault(i => IsReplyStart(lines, i), -1);
        if (cut >= 0) lines.RemoveRange(cut, lines.Count - cut);
        lines.RemoveAll(l => l.StartsWith('>'));
        return Finish(lines);
    }

    /// <summary>The most an empty forward's forwarded text keeps (<see cref="Clean(string?, string?, CultureInfo?)"/>).</summary>
    public const int ForwardMaxLength = 1500;

    /// <summary>
    /// Incoming mail with its subject. As <see cref="Clean(string?)"/>, except for an empty forward (docs/EXTRACTION.md,
    /// "Empty forwards"): when the cut leaves nothing (or only a "Forwarded message" line) and the subject has a forward
    /// prefix (<see cref="EmptyForward.IsForwardSubject"/>), the first forwarded message is kept, without its header
    /// block, down to the next reply header and at most <see cref="ForwardMaxLength"/> characters, under
    /// <see cref="EmptyForward.Note"/> and the header's "From:" line (<see cref="EmptyForward.Body"/>; the pipeline takes
    /// that line out and checks it is not the owner). An empty reply ("RE:" alone) stays empty. <paramref name="culture"/>: how the
    /// header's "Sent:" date is written (Outlook writes it in the user's locale); the current culture when null.
    /// </summary>
    public static string Clean(string? body, string? subject, CultureInfo? culture = null)
    {
        var cleaned = Clean(body);
        if (string.IsNullOrEmpty(body) || !EmptyForward.IsForwardSubject(subject)
            || cleaned.Split('\n').Any(l => !IsBlank(l) && !IsForwardStart(l))) return cleaned;
        return FirstForwarded(Lines(body), culture ?? CultureInfo.CurrentCulture) ?? cleaned;
    }

    private static string? FirstForwarded(List<string> lines, CultureInfo culture)
    {
        var start = Enumerable.Range(0, lines.Count).FirstOrDefault(i => IsReplyStart(lines, i), -1);
        if (start < 0) return null;
        var end = HeaderEnd(lines, start);
        DateTime? sent = null;
        string? author = WroteAuthor(lines[start]);
        for (var i = start; i < end; i++)
        {
            if (sent is null && SentHeaderLine().Match(lines[i]) is { Success: true } h) sent = SentDate(lines[i][h.Length..], culture);
            if (author is null && SentFrom().Match(lines[i]) is { Success: true } f) author = lines[i][f.Length..].Trim();
        }
        // Only the first forwarded message: a forward of a thread stops at the next header, so old asks stay out.
        var next = Enumerable.Range(end, Math.Max(0, lines.Count - end))
            .FirstOrDefault(i => IsReplyStart(lines, i) || IsForwardStart(lines[i]), lines.Count);
        var text = Finish(lines[end..next].Where(l => !l.StartsWith('>')).ToList());
        if (text.Length == 0) return null;
        if (text.Length > ForwardMaxLength) text = text[..ForwardMaxLength].TrimEnd() + "…";
        return EmptyForward.Body(sent, author, text);
    }

    /// <summary>
    /// Who wrote the quote under an "On &lt;date&gt;, Alex Rivera &lt;alex@x.example&gt; wrote:" line (it has no "From:"):
    /// the name after the last comma before the address (or before "wrote:"), with the address. Null for any other line.
    /// </summary>
    private static string? WroteAuthor(string line)
    {
        if (OnWrote().Match(line) is not { Success: true }) return null;
        var text = line.Trim();
        text = text[3..text.LastIndexOf("wrote:", StringComparison.OrdinalIgnoreCase)].Trim();
        var open = text.IndexOf('<');
        var address = open >= 0 ? text[open..].Trim() : "";
        var before = (open >= 0 ? text[..open] : text).TrimEnd();
        var name = before[(before.LastIndexOf(',') + 1)..].Trim();
        return (name + " " + address).Trim() is { Length: > 0 } author ? author : null;
    }

    /// <summary>
    /// The first line under the header block that starts at <paramref name="start"/>: an "On … wrote:" line alone, else
    /// down to the first blank line (blank lines right under a rule don't count). Without a blank line within 16 lines,
    /// after the last line there that looks like a header ("To:", "Subject:").
    /// </summary>
    private static int HeaderEnd(List<string> lines, int start)
    {
        if (OnWrote().IsMatch(lines[start])) return start + 1;
        var i = start + 1;
        while (i < lines.Count && IsBlank(lines[i])) i++;
        var limit = Math.Min(lines.Count, start + 16);
        for (; i < limit; i++) if (IsBlank(lines[i])) return i;
        if (limit == lines.Count) return lines.Count;
        return Enumerable.Range(start, limit - start).Last(k => k == start || HeaderKey().IsMatch(lines[k])) + 1;
    }

    /// <summary>
    /// A header's "Sent:" value as a local time. An all-number date is read in <paramref name="culture"/> only, since
    /// "09/12/2026" reads two ways (<see cref="NumericSentDate"/>). A date with a month name ("Wednesday, December 9, 2026
    /// 3:14 PM", "Wed, Dec 9, 2026 at 3:14 PM") also in English, German or French. A weekday that doesn't
    /// match the date rejects the reading. Null when none reads it.
    /// </summary>
    private static DateTime? SentDate(string value, CultureInfo culture)
    {
        var text = value.Replace('\u202F', ' ').Replace(" at ", " ").Replace(" um ", " ").Replace(" à ", " ").Trim().TrimStart('*').Trim();
        if (NumericDate().Match(text) is { Success: true } numeric) return NumericSentDate(text, numeric, culture);
        IEnumerable<CultureInfo> cultures = text.Any(char.IsLetter) && !text.Contains('/')
            ? [culture, CultureInfo.InvariantCulture, new("en-US"), new("en-GB"), new("de-DE"), new("fr-FR")]
            : [culture];
        foreach (var c in cultures)
            if (System.DateTime.TryParse(text, c, DateTimeStyles.AllowWhiteSpaces, out var d)) return d;
        return null;
    }

    /// <summary>
    /// "Wed 09/12/2026 3:14 PM": read in <paramref name="culture"/> when its weekday (if any) matches. Otherwise only
    /// when exactly one order of the two numbers is a date on that weekday: a day over 12, or the weekday, settles it.
    /// </summary>
    private static DateTime? NumericSentDate(string text, Match date, CultureInfo culture)
    {
        DayOfWeek? weekday = null;
        var rest = Word().Replace(text, w =>
        {
            if (weekday is not null || DayName(w.Groups[1].Value, culture) is not { } day) return w.Value;
            weekday = day;
            return "";
        }).Trim(' ', ',', '(', ')');
        bool Fits(System.DateTime d) => weekday is null || d.DayOfWeek == weekday;
        if (System.DateTime.TryParse(rest, culture, DateTimeStyles.AllowWhiteSpaces, out var own) && Fits(own)) return own;

        var a = int.Parse(date.Groups["a"].Value, CultureInfo.InvariantCulture);
        var b = int.Parse(date.Groups["b"].Value, CultureInfo.InvariantCulture);
        var year = int.Parse(date.Groups["y"].Value, CultureInfo.InvariantCulture);
        if (year < 100) year += 2000;
        var readings = new[] { (Day: a, Month: b), (Day: b, Month: a) }.Distinct()
            .Where(r => r.Month is >= 1 and <= 12 && r.Day >= 1 && r.Day <= System.DateTime.DaysInMonth(year, r.Month))
            .Select(r => new System.DateTime(year, r.Month, r.Day)).Where(Fits).ToList();
        if (readings.Count != 1) return null;
        var iso = rest.Replace(date.Value, readings[0].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return System.DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var d) ? d : null;
    }

    private static DayOfWeek? DayName(string word, CultureInfo culture)
    {
        bool Same(string name) => string.Equals(name.TrimEnd('.'), word, StringComparison.OrdinalIgnoreCase);
        foreach (var c in new[] { culture, CultureInfo.InvariantCulture, new("de-DE"), new("fr-FR") })
            for (var day = 0; day < 7; day++)
                if (Same(c.DateTimeFormat.DayNames[day]) || Same(c.DateTimeFormat.AbbreviatedDayNames[day])) return (DayOfWeek)day;
        return null;
    }

    /// <summary>
    /// Mail the owner sent (docs/SENT-ITEMS.md, "Context"): only the owner's own text above a quoted or forwarded block
    /// reaches the model, since text in that block was written by someone else and may name the recipients. The block
    /// starts at a forward line ("Forwarded message", "Begin forwarded message:"), a reply header ("Original Message",
    /// a "From:" + "Sent:"/"Date:" block, a "____" rule, an "On … wrote:" line; English and the common localised forms;
    /// with or without "&gt;"), or a "&gt;"-quoted line. An inline reply is kept whole (see <see cref="IsInlineReply"/>).
    /// <para><paramref name="plainText"/>: the mail was written as plain text (MailItem.BodyFormat). Only then does a
    /// "&gt;" in Outlook's plain Body come from the owner's mail client; in an HTML or RTF reply the quote carries no
    /// "&gt;", so any "&gt;" lines in it were typed by the quoted mail's author, and the "&gt;" inline rule is not used.
    /// Pass false when the format is unknown.</para>
    /// </summary>
    public static string CleanSent(string? body, bool plainText)
    {
        if (string.IsNullOrEmpty(body)) return "";
        var lines = Lines(body);
        var cut = SentCut(lines, plainText);
        if (cut >= 0) lines.RemoveRange(cut, lines.Count - cut);
        return Finish(lines);
    }

    /// <summary>The first line of the block to cut from sent mail, or -1 when there is none or it is an inline reply.</summary>
    internal static int SentCut(List<string> lines, bool plainText)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (IsForwardStart(lines[i])) return i;
            if (IsQuoted(lines[i]) || IsSentReplyHeader(lines, i)) return IsInlineReply(lines, i, plainText) ? -1 : i;
        }
        return -1;
    }

    /// <summary>
    /// The rule that tells an inline reply from a quote under the owner's text.
    /// <para>"&gt;" quoting is only when the marker line is itself "&gt;"-quoted, or it is a "wrote:" line whose next
    /// non-blank line is. A quote whose own lines carry no "&gt;" (Outlook's plain text of an HTML quote) is unquoted,
    /// whatever "&gt;" lines its author put further down.</para>
    /// <para>With "&gt;" quoting it is inline only when a real owner line exists (<see cref="HasOwnerLine"/>). Unquoted
    /// (Outlook, whose inline answers differ only in colour, which plain text loses): only when the owner's text above
    /// says so in the first person ("my answers are inline", "answers in red"). A forward is never inline:
    /// <see cref="SentCut"/> cuts it before asking.</para>
    /// <para>Only a plain-text mail (<paramref name="plainText"/>) can have "&gt;" quoting: in an HTML, RTF or unknown-format
    /// mail every quote is unquoted, since there a "&gt;" line was typed by the quoted mail's author, who could otherwise
    /// make their own text pass for an inline reply.</para>
    /// </summary>
    private static bool IsInlineReply(List<string> lines, int start, bool plainText)
    {
        // A wrapped attribution is two lines ("On … <" and "addr> wrote:"): the second is part of the marker, not text.
        var wrapped = IsWrappedAttribution(lines, start);
        var next = lines.FindIndex(wrapped ? start + 2 : start + 1, l => l.Trim().Length > 0);
        var quoting = plainText && (IsQuoted(lines[start]) || next >= 0 && IsQuoted(lines[next]) && (wrapped || IsWroteLine(lines[start])));
        if (quoting) return HasOwnerLine(lines, IsQuoted(lines[start]) ? start : next);
        return lines.Take(start).Any(l => InlineNote().IsMatch(l));
    }

    /// <summary>
    /// Whether the owner wrote a line below the first quoted line (<paramref name="first"/>), before any forward. An
    /// owner paragraph starts at an unquoted line that a blank line separates from the "&gt;" line above it, or that sits
    /// directly under a "&gt;" line ending in "?" (an inline answer to a question). It must hold a sentence ending that
    /// isn't a sign-off, so a signature under the quote ("Alex Morgan | Example Ltd") doesn't count. Any other unquoted
    /// line under a "&gt;" line is taken for a quote line a client hard-wrapped without "&gt;", however many lines it runs.
    /// Known gap: a quoted line that ends in "?" exactly at the wrap width makes the wrapped text look like the owner's.
    /// </summary>
    private static bool HasOwnerLine(List<string> lines, int first)
    {
        var end = lines.FindIndex(first, IsForwardStart);
        if (end < 0) end = lines.Count;
        for (var k = first + 1; k < end; k++)
        {
            if (IsBlank(lines[k]) || IsQuoted(lines[k])) continue;
            var above = lines[k - 1];
            if (!IsBlank(above) && !(IsQuoted(above) && above.TrimEnd().EndsWith('?'))) continue;
            for (var j = k; j < end && !IsBlank(lines[j]) && !IsQuoted(lines[j]); j++)
                if (SentenceEnd().IsMatch(lines[j]) && !MailNoise.IsSignOff(lines[j]) && !MobileFooter().IsMatch(lines[j])) return true;
        }
        return false;
    }

    private static bool IsBlank(string line) => line.Trim().Length == 0;

    private static bool IsQuoted(string line) => line.TrimStart().StartsWith('>');

    private static bool IsForwardStart(string line) => ForwardLine().IsMatch(Unquote(line));

    private static bool IsWroteLine(string line) => IsAttribution(Unquote(line)) || NameWrote().IsMatch(Unquote(line));

    private static bool IsAttribution(string line) => SentOnWrote().IsMatch(line) || TurkishWrote().IsMatch(line) || JapaneseWrote().IsMatch(line);

    /// <summary>
    /// "On Thu, 3 Dec 2026 at 09:15, Sam Lee &lt;" wrapped before the address, the rest ("sam.lee@x.example&gt; wrote:") on
    /// the next line: an open "&lt;" at the end of the line, and the two lines together are an attribution.
    /// </summary>
    private static bool IsWrappedAttribution(List<string> lines, int i)
    {
        var line = Unquote(lines[i]).TrimEnd();
        if (!line.EndsWith('<') || i + 1 >= lines.Count) return false;
        return IsAttribution(line + Unquote(lines[i + 1]).Trim());
    }

    private static bool IsSentReplyHeader(List<string> lines, int i)
    {
        var line = Unquote(lines[i]);
        if (SentOriginalMessage().IsMatch(line) || UnderscoreRule().IsMatch(line) || IsAttribution(line) || IsWrappedAttribution(lines, i)) return true;
        // "Sam Lee wrote:" without "On …": only when a ">" line comes next, else it may be the owner's own sentence.
        if (NameWrote().IsMatch(line))
        {
            var next = lines.FindIndex(i + 1, l => l.Trim().Length > 0);
            return next >= 0 && IsQuoted(lines[next]);
        }
        // A header block, not "From: London" in a note: an address after "From:" with another header line below it,
        // or a "Sent:"/"Date:" line below it with a year (and a time, unless another header line is there too).
        if (SentFrom().Match(line) is not { Success: true } from) return false;
        var below = lines.Skip(i + 1).Take(4).Select(Unquote).ToList();
        if (Address().IsMatch(line[from.Length..]) && below.Any(l => SentHeaderLine().IsMatch(l) || OtherHeaderLine().IsMatch(l))) return true;
        // A dated "Sent:"/"Date:" line: a year and a time, or a year with another header line ("To:", "Subject:") too.
        var other = below.Any(l => OtherHeaderLine().IsMatch(l));
        return below.Any(l => SentHeaderLine().Match(l) is { Success: true } h
            && (DateTime().IsMatch(l[h.Length..]) || other && Year().IsMatch(l[h.Length..])));
    }

    private static string Unquote(string line) => QuotePrefix().Replace(line, "");

    private static List<string> Lines(string body)
    {
        var text = CidImage().Replace(body.Replace("\r\n", "\n").Replace('\r', '\n').Replace(' ', ' '), "");
        return text.Split('\n').Select(l => l.TrimEnd()).ToList();
    }

    private static string Finish(List<string> lines)
    {
        TrimSignature(lines);
        var sb = new StringBuilder();
        var blank = 0;
        foreach (var line in lines)
        {
            blank = line.Length == 0 ? blank + 1 : 0;
            if (blank > 1) continue;
            sb.Append(line).Append('\n');
        }
        var result = sb.ToString().Trim();
        return result.Length <= MaxLength ? result : result[..MaxLength] + "…";
    }

    private static bool IsReplyStart(List<string> lines, int i)
    {
        var line = lines[i];
        if (OriginalMessage().IsMatch(line) || OnWrote().IsMatch(line)) return true;
        if (UnderscoreRule().IsMatch(line)) return true;
        if (!line.StartsWith("From:", StringComparison.OrdinalIgnoreCase)) return false;
        // Outlook's reply header: "From:" followed within a few lines by "Sent:" or "Date:".
        return lines.Skip(i + 1).Take(4).Any(l => HeaderLine().IsMatch(l));
    }

    private static void TrimSignature(List<string> lines)
    {
        var dash = lines.FindLastIndex(l => l is "--" or "-- " || MobileFooter().IsMatch(l));
        if (dash >= 0) lines.RemoveRange(dash, lines.Count - dash);

        // "Kind regards," + name + a short block of contact lines: keep the sign-off and the name, drop the rest, except
        // what reads like the mail itself ("Thanks!" opening a list of requests, a "PS:" after the name).
        var keep = MailNoise.LinesToName(lines);
        if (keep >= lines.Count) return;
        var own = OwnTextBelow(lines, keep - 1);
        lines.RemoveRange(keep, lines.Count - keep);
        lines.AddRange(own);
    }

    /// <summary>
    /// The mail's own text below the name under a sign-off (<paramref name="name"/>): every line down to the last one that
    /// reads like prose and the lines it runs on to, without the footer lines in between. Empty for a plain signature.
    /// Only the start of a very long line is looked at, and it counts as prose unless that is a footer: the patterns would
    /// take minutes on a line of 100 KB.
    /// </summary>
    private static List<string> OwnTextBelow(List<string> lines, int name)
    {
        // A quote below in a form only the sent-mail cut knows ("Op … schreef …:") isn't the mail's own text.
        var starts = lines.Skip(name).Select(l => l.Length <= LongLine ? l : l[..LongLine]).ToList();
        var end = Enumerable.Range(0, starts.Count).FirstOrDefault(i => IsSentReplyHeader(starts, i), starts.Count);
        var below = Enumerable.Range(1, Math.Max(0, end - 1)).Where(i => !IsFooter(starts[i])).Select(i => lines[name + i]).ToList();
        if (!IsFooter(starts[0]) && IsProse(lines[name])) return below;  // not a name: "Thanks!" and then the mail
        var last = below.FindLastIndex(IsProse);
        if (last < 0) return [];
        var list = below[last].TrimEnd().EndsWith(':');
        while (last + 1 < below.Count && below[last + 1].Length > 0 && (list || SmallWord().IsMatch(below[last + 1]))) last++;
        return below[..(last + 1)];
    }

    private const int LongLine = 2000;

    private static bool IsFooter(string line) =>
        !Postscript().IsMatch(line)
        && (LegalFooter().IsMatch(line) || GermanFooter().IsMatch(line) || ServiceFooter().IsMatch(line) && !DirectQuestion().IsMatch(line));

    /// <summary>A line that is more than a name, job title, address or phone number: a bullet, a "PS", a request, or a
    /// sentence (two words or more up to a sentence ending). A title or address ending in an abbreviation ("Analyst, Fabrikam
    /// Pte. Ltd.", but not "Send the quote to Fabrikam Ltd.") doesn't count. Footer lines (<see cref="IsFooter"/>) are out already.</summary>
    private static bool IsProse(string line) =>
        line.Length > LongLine || Bullet().IsMatch(line) || Postscript().IsMatch(line) || RequestWord().IsMatch(line)
        || Sentence().IsMatch(line) && (!AbbreviationAtEnd().IsMatch(line) || SmallWord().IsMatch(line));

    [GeneratedRegex(@"^\s*([-*•·▪◦●–—]|\d{1,2}[.)]|[a-z][.)])\s+\S|^\s*o\t")] private static partial Regex Bullet();
    [GeneratedRegex(@"^\s*P\.?(P\.?)?S(\.|\s*[:,\-–—]|\s)", RegexOptions.IgnoreCase)] private static partial Regex Postscript();
    [GeneratedRegex(@"\b(please|pls|kindly|(can|could|would|will) you|need|let me know)\b", RegexOptions.IgnoreCase)] private static partial Regex RequestWord();
    [GeneratedRegex(@"\S\s+\S.*[.?!:][)""'’”]*\s*$")] private static partial Regex Sentence();
    [GeneratedRegex(@"(\b(Ltd|Inc|Co|Corp|LLC|Bhd|Sdn|Pte|Pty|GmbH|St|Rd|Ave|Blvd|Dept|Bldg|Jr|Sr)|(^|[\s.])\p{L})\.\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex AbbreviationAtEnd();
    [GeneratedRegex(@"(?<!\S)(?!(of|and|the|for|in|at|de)\b)\p{Ll}{2,}")] private static partial Regex SmallWord();
    [GeneratedRegex(@"\b(can|could|would|will) you\b", RegexOptions.IgnoreCase)] private static partial Regex DirectQuestion();
    [GeneratedRegex(@"\bintended (recipient|only)|consider the environment|\bthis (e-?mail|message|communication)\b[^.]*\b(confidential|privileged|proprietary|attachments|files transmitted|intended)\b|\b(e-?mail|message) (in error|by mistake)\b|\bunauthori[sz]ed (use|copying|disclosure|access|review|distribution|dissemination)\b|\bstrictly prohibited\b|\bregistered (in|office|number)\b|\bcompany (number|registration)\b|notify the sender|\bviews expressed\b", RegexOptions.IgnoreCase)]
    private static partial Regex LegalFooter();
    [GeneratedRegex(@"\bDiese (E-?Mail|Nachricht)\b[^.]*\b(vertraulich\w*|bestimmt|geschützt\w*|Anhänge)\b|\bvertrauliche Informationen\b|\b(richtige|beabsichtigte|vorgesehene)r? (Adressat|Empfänger)|\b(irrtümlich|versehentlich) (erhalten|zugesandt)|\binformieren Sie\b[^.]*\bAbsender\b|\b(unbefugte|unerlaubte)\w* (Weitergabe|Kopieren|Nutzung|Verwendung)|\bdenken Sie\b[^.]*\bUmwelt\b|\bSitz der Gesellschaft\b|\bGeschäftsführer(in|ung)?\s*:|\b(Amtsgericht|Handelsregister|Registergericht|USt-Id\w*)\b|\bmeine (Arbeitstage|Arbeitszeiten) sind\b|\b(folgen Sie (uns|mir) auf|besuchen Sie (uns auf|unsere (Web\w*|Seite|Homepage)))\b", RegexOptions.IgnoreCase)]
    private static partial Regex GermanFooter();
    // Asks nothing of the owner, unless the line also says "could you".
    [GeneratedRegex(@"\bmy (usual |normal |regular )?working (days|hours) are\b|^\W*need (any )?(help|support|assistance)\?|\b(follow|connect with) (us|me) on\b|\bvisit our (web ?site|support page|help cent(re|er)|home ?page|blog)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ServiceFooter();

    // The first number in the line, so a dotted time ("9 December 2026 15.14.30") is not taken for a date.
    [GeneratedRegex(@"(?<=^\D*)(?<a>\d{1,2})(?<s>[./-])(?<b>\d{1,2})\k<s>(?<y>(19|20)\d{2}|\d{2})(?!\d)")] private static partial Regex NumericDate();
    [GeneratedRegex(@"(\p{L}+)\.?,?")] private static partial Regex Word();
    [GeneratedRegex(@"\[cid:[^\]]*\]")] private static partial Regex CidImage();
    [GeneratedRegex(@"^\s*-{2,}\s*Original Message\s*-{2,}", RegexOptions.IgnoreCase)] private static partial Regex OriginalMessage();
    [GeneratedRegex(@"^\s*_{10,}\s*$")] private static partial Regex UnderscoreRule();
    [GeneratedRegex(@"^\s*On .{4,200} wrote:\s*$", RegexOptions.IgnoreCase)] private static partial Regex OnWrote();
    [GeneratedRegex(@"^\s*(Sent|Date):\s", RegexOptions.IgnoreCase)] private static partial Regex HeaderLine();
    [GeneratedRegex(@"^\s*(Sent from my \w+|Get Outlook for \w+)", RegexOptions.IgnoreCase)] private static partial Regex MobileFooter();

    // Sent mail only. Localised forms: German, French, Spanish, Italian, Dutch, Portuguese, Nordic, Polish (the
    // languages of ReplyRules' forward prefixes).
    [GeneratedRegex(@"^(\s*>)+\s?")] private static partial Regex QuotePrefix();
    [GeneratedRegex(@"^\s*(-{2,}\s*(Forwarded message|Weitergeleitete Nachricht|Message transf[ée]r[ée]|Mensaje reenviado|Messaggio inoltrato|Doorgestuurd bericht|Mensagem encaminhada|Videresendt melding|Vidarebefordrat meddelande|Wiadomo[śs][ćc] przekazana dalej|P[řr]eposlan[áa] zpr[áa]va|Y[öo]nlendirilen [İIi]leti|Y[öo]nlendirilmi[şs] [İIi]leti|転送されたメッセージ)\s*-*|Begin forwarded message:)", RegexOptions.IgnoreCase)]
    private static partial Regex ForwardLine();
    [GeneratedRegex(@"^\s*-{2,}\s*(Original Message|Urspr[üu]ngliche Nachricht|Message d'origine|Mensaje original|Messaggio originale|Oorspronkelijk bericht|Mensagem original|Opprinnelig melding|Ursprungligt meddelande|Oryginalna wiadomo[śs][ćc]|P[ůu]vodn[ií] zpr[áa]va|Orijinal [İIi]leti|Orijinal Mesaj|元のメッセージ|原文)\s*-{2,}", RegexOptions.IgnoreCase)]
    private static partial Regex SentOriginalMessage();
    // "On <date>, <name> wrote:" with a digit somewhere (a date or a time), so "On the call Lena wrote:" isn't one.
    // After the verb only "<address>" (German, French put the name after it), never free text.
    [GeneratedRegex(@"^\s*(On|Am|Le|El|Il|Op|Em|Den|Dne|På|W dniu)\s(?=.*\d).{4,200}\s(wrote|schrieb|a [ée]crit|escribi[óo]|ha scritto|schreef|escreveu|skrev|napisa[łl]\(a\)|napisa[łl]a?|napsal(\(a\)|a)?)(\s[^<>:]{0,60}<[^<>\s]+@[^<>\s]+>)?\s*:\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SentOnWrote();
    // Turkish ("3 Ara 2026 Per 09:15 tarihinde Ayse Demir <a@b> şunu yazdı:") and Japanese ("2026年12月3日(木) 9:15 Taro Tanaka <a@b>:",
    // or "… さんが書きました:"): no "On" or verb to key on, so a digit (a date) and the closing verb do it for Japanese, and "tarihinde" or an "<address>" for Turkish.
    [GeneratedRegex(@"^\s*(?=.*\d)(?=.*(tarihinde|<[^<>\s]+@[^<>\s]+>)).{4,200}\s(şunu\s+)?yazd[ıi]\s*:\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TurkishWrote();
    [GeneratedRegex(@"^\s*\d{4}\s?年\s?\d{1,2}\s?月\s?\d{1,2}\s?日.{0,200}(<[^<>\s]+@[^<>\s]+>|が書きました)\s*[:：]\s*$")]
    private static partial Regex JapaneseWrote();
    [GeneratedRegex(@"^\s*\S.{0,120}\s(wrote|schrieb|a [ée]crit|escribi[óo]|ha scritto|schreef|escreveu|skrev)\s*:\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex NameWrote();
    [GeneratedRegex(@"^\s*\*?(From|Von|De|Da|Van|Från|Fra|Od|Kimden|差出人)\s?:\*?\s", RegexOptions.IgnoreCase)] private static partial Regex SentFrom();
    [GeneratedRegex(@"\S+@\S+\.\w+")] private static partial Regex Address();
    [GeneratedRegex(@"^\s*\*?(To|Cc|Subject|An|Betreff|[ÀA]|Objet|Para|Asunto|Aan|Onderwerp|Oggetto|Assunto|Till|Ämne|Emne|Do|Temat|Komu|P[řr]edm[ěe]t|Kime|Konu|宛先|件名)\s?:\*?\s", RegexOptions.IgnoreCase)]
    private static partial Regex OtherHeaderLine();
    [GeneratedRegex(@"(?=.*\b(19|20)\d{2}\b).*\b\d{1,2}[:.]\d{2}\b")] private static partial Regex DateTime();
    [GeneratedRegex(@"\b(19|20)\d{2}\b")] private static partial Regex Year();
    [GeneratedRegex(@"[.?!]\s*$")] private static partial Regex SentenceEnd();
    [GeneratedRegex(@"^\s*\*?[\p{L}][\p{L} ]{0,29}\s?:\*?(\s|$)")] private static partial Regex HeaderKey();
    [GeneratedRegex(@"^\s*\*?(Sent|Date|Gesendet|Datum|Envoy[ée]|Enviado( el)?|Inviato|Data|Verzonden|Skickat|Sendt|Wys[łl]ano|Odesl[áa]no|G[öo]nderilen|G[öo]nderim Tarihi|送信日時)\s?:\*?\s", RegexOptions.IgnoreCase)]
    private static partial Regex SentHeaderLine();
    // First person only: "my answers are inline", "our replies are below", "answers in red", "I've replied inline".
    [GeneratedRegex(@"\b(my|our)\s+(answers|replies|comments|responses|notes)\s+are\s+(inline|below|in\s+(red|blue|green|bold))\b|\b(answers|replies|comments|responses)\s+(are\s+)?in\s+(red|blue|green|bold)\b|\bI('ve|\s+have)?\s+(answered|replied|commented)\s+(inline|below|in\s+(red|blue|green|bold))\b", RegexOptions.IgnoreCase)]
    private static partial Regex InlineNote();
}
