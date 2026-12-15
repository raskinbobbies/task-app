using System.Text;
using System.Text.RegularExpressions;

namespace TaskApp.Core;

/// <summary>
/// Turns a mail's plain body into the lines triage shows: only the new text, with quoted history and the signature cut,
/// and Outlook's plain-text link targets ("Sam &lt;mailto:sam@…&gt;") dropped. Pure and cheap. When unsure it keeps text
/// rather than hiding it. Read once for the wide layout's mail panel; the narrow card shows <see cref="Narrow"/> of it.
/// </summary>
public static partial class MailPreviewText
{
    /// <summary>The narrow card: 6 lines and 400 characters in its 116 px.</summary>
    public const int MaxLines = 6;
    public const int MaxChars = 400;

    /// <summary>The wide layout's mail panel, which takes the window's height.</summary>
    public const int WideMaxLines = 15;
    public const int WideMaxChars = 1200;

    /// <summary>At most <see cref="WideMaxLines"/> non-blank lines (single blank lines between paragraphs are kept) and about
    /// <see cref="WideMaxChars"/> characters; the last line ends in "…" when text was cut. Empty for a null or blank body.</summary>
    public static IReadOnlyList<string> Clean(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return [];
        var text = CidImage().Replace(body.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\u00A0', ' '), "");
        var lines = LinkTarget().Replace(text, m => Unlink(text, m)).Split('\n').Select(l => l.TrimEnd()).ToList();

        for (var i = 0; i < lines.Count; i++)
            if (IsEnd(lines[i]) || IsReplyStart(lines, i)) { lines.RemoveRange(i, lines.Count - i); break; }

        CutSignOff(lines);
        return Limit(lines, WideMaxLines, WideMaxChars);
    }

    /// <summary>What the narrow card shows of <see cref="Clean"/>'s lines: at most <see cref="MaxLines"/> and about
    /// <see cref="MaxChars"/> characters, marked with "…" when cut.</summary>
    public static IReadOnlyList<string> Narrow(IReadOnlyList<string> lines) => Limit(lines, MaxLines, MaxChars);

    /// <summary>"Sam Lee &lt;mailto:sam@x&gt;", "Sam Lee [mailto:sam@x]" and "the agenda&lt;https://x&gt;" keep only their text; a
    /// target with no text right before it ("&lt;mailto:sam@x&gt;" at the start of a line, "here &lt;https://x&gt;") becomes the
    /// bare address or link.</summary>
    private static string Unlink(string text, Match m)
    {
        var before = m.Index > 0 ? text[m.Index - 1] : '\n';
        var hasText = char.IsLetterOrDigit(before) || before is ')' or '"' or '\'' or '.' or '…';
        return hasText ? "" : m.Groups["gap"].Value + m.Groups["target"].Value;
    }

    /// <summary>A line that ends the new text by itself: a signature marker, a quoted line, a mobile footer.</summary>
    private static bool IsEnd(string line) =>
        line is "--" or "-- " || line.TrimStart().StartsWith('>') || MobileFooter().IsMatch(line);

    private static bool IsReplyStart(List<string> lines, int i)
    {
        var line = lines[i];
        if (OriginalMessage().IsMatch(line) || OnWrote().IsMatch(line) || UnderscoreRule().IsMatch(line)) return true;
        // "On Thu, 3 Dec 2026 at 09:15, Sam Lee <" wrapped before the address, "sam@x.example> wrote:" on the next line.
        if (line.TrimEnd().EndsWith('<') && i + 1 < lines.Count && OnWrote().IsMatch(line + lines[i + 1].Trim())) return true;
        if (!FromLine().IsMatch(line)) return false;
        // Outlook's header block: "From:" with "Sent:", "Date:", "To:" or "Subject:" within the next few lines.
        return lines.Skip(i + 1).Take(4).Any(l => HeaderLine().IsMatch(l));
    }

    /// <summary>
    /// "Kind regards," + a name and a short contact block at the end: cut from the sign-off. Only when it is clearly the
    /// end (a few short lines follow, nothing that reads like more of the message) and some text comes before it.
    /// </summary>
    private static void CutSignOff(List<string> lines)
    {
        var at = lines.FindLastIndex(l => SignOff().IsMatch(l) || WeakSignOff().IsMatch(l));
        if (at <= 0 || !lines.Take(at).Any(l => l.Trim().Length > 0)) return;
        var after = lines.Skip(at + 1).Where(l => l.Trim().Length > 0).ToList();
        var most = WeakSignOff().IsMatch(lines[at]) ? 1 : 4; // "Thanks" + a name; "Kind regards" + a name and contact lines
        if (after.Count > most || after.Any(l => l.Length > 60 || SentenceEnd().IsMatch(l))) return;
        lines.RemoveRange(at, lines.Count - at);
    }

    private static List<string> Limit(IReadOnlyList<string> lines, int maxLines, int maxChars)
    {
        var result = new List<string>();
        var shown = 0;
        var chars = 0;
        var blank = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                blank = result.Count > 0; // never first, one at most between paragraphs
                continue;
            }
            if (shown == maxLines || chars >= maxChars) { Ellipsis(result); return result; }
            if (blank) { result.Add(string.Empty); blank = false; }
            if (chars + line.Length > maxChars)
            {
                result.Add(Shorten(line, maxChars - chars));
                return result;
            }
            result.Add(line);
            shown++;
            chars += line.Length;
        }
        return result;
    }

    private static void Ellipsis(List<string> result)
    {
        while (result.Count > 0 && result[^1].Length == 0) result.RemoveAt(result.Count - 1);
        if (result.Count > 0 && !result[^1].EndsWith('…')) result[^1] += "…";
    }

    /// <summary>The first <paramref name="room"/> characters of the line at a word end where there is one, never inside a
    /// surrogate pair, with "…".</summary>
    private static string Shorten(string line, int room)
    {
        var end = Math.Clamp(room, 0, line.Length);
        if (end > 0 && end < line.Length && char.IsHighSurrogate(line[end - 1])) end--;
        var space = line.LastIndexOf(' ', Math.Max(end - 1, 0), end);
        if (space > end - 30 && space > 0) end = space;
        var sb = new StringBuilder(line[..end].TrimEnd());
        return sb.Append('…').ToString();
    }

    [GeneratedRegex(@"\[cid:[^\]]*\]")] private static partial Regex CidImage();
    // A mailto may have one space or tab before it (a name, then its address); Outlook writes a web link's target right
    // after its text, so one after a space is a link someone typed and stays (without its brackets).
    [GeneratedRegex(@"(?<gap>[ \t]?)(?:<mailto:(?<target>[^<>\s]+)>|\[mailto:(?<target>[^\[\]\s]+)\])|<(?<target>https?://[^<>\s]+)>", RegexOptions.IgnoreCase)]
    private static partial Regex LinkTarget();
    [GeneratedRegex(@"^\s*-{2,}\s*Original Message\s*-{2,}", RegexOptions.IgnoreCase)] private static partial Regex OriginalMessage();
    [GeneratedRegex(@"^\s*_{10,}\s*$")] private static partial Regex UnderscoreRule();
    [GeneratedRegex(@"^\s*(On|Am)\s.{4,200}\s(wrote|schrieb)(\s[^<>:]{0,60}(<[^<>\s]+@[^<>\s]+>)?)?\s*:\s*$", RegexOptions.IgnoreCase)] private static partial Regex OnWrote();
    [GeneratedRegex(@"^\s*\*?(From|Von):\*?\s", RegexOptions.IgnoreCase)] private static partial Regex FromLine();
    [GeneratedRegex(@"^\s*\*?(Sent|Date|To|Cc|Subject|Gesendet|Datum|An|Betreff):\*?\s", RegexOptions.IgnoreCase)] private static partial Regex HeaderLine();
    [GeneratedRegex(@"^\s*(Sent from my \w+|Get Outlook for \w+)", RegexOptions.IgnoreCase)] private static partial Regex MobileFooter();
    [GeneratedRegex(@"^\s*(Kind regards|Best regards|Warm regards|Regards|Best wishes|Sincerely|Mit freundlichen Gr[üu][ßs]en|Viele Gr[üu][ßs]e|Beste Gr[üu][ßs]e)[,.!]?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SignOff();
    // Short closers that are also ordinary words: a sign-off only when nothing but a name follows.
    [GeneratedRegex(@"^\s*(Best|Thanks|Thank you|Many thanks|Cheers|Danke|Gr[üu][ßs]e)[,.!]?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex WeakSignOff();
    [GeneratedRegex(@"[.?!:]\s*$")] private static partial Regex SentenceEnd();
}
