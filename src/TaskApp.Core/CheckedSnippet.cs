using System.Text.RegularExpressions;

namespace TaskApp.Core;

/// <summary>Condenses already cleaned preview lines for the checked list: a mail gateway's banners and the greeting go, what
/// the mail says stays. When unsure it keeps text.</summary>
public static partial class CheckedSnippet
{
    /// <summary>Words that greet people rather than say something, so "Hi there," is a greeting and "Hi there is a problem,"
    /// isn't.</summary>
    private static readonly HashSet<string> Addressees = new(StringComparer.OrdinalIgnoreCase)
    {
        "there", "all", "team", "everyone", "everybody", "both", "folks", "guys", "colleagues", "friends", "again", "and", "to", "you",
        "my", "dear", "sir", "madam", "zusammen", "alle", "und", "liebe", "lieber", "tous", "toutes", "et", "&",
    };

    public static string From(IReadOnlyList<string> lines, int maxChars = 240)
    {
        if (maxChars <= 0) return "";
        var parts = lines.Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => Spaces().Replace(l.Trim(), " ")).ToList();
        var start = 0; // greeting lines passed; banners are taken out, so no fallback can bring them back
        while (start < parts.Count && start < 3)
        {
            var line = Tag().Replace(parts[start], "");
            var tagged = line.Length < parts[start].Length;
            if (line.Length == 0 || IsBanner(line) || tagged && FromOutside().IsMatch(line))
            {
                parts.RemoveAt(start);
                continue;
            }
            parts[start] = line;
            if (line.Length > 60 || GreetingLength(line, inline: false) != line.Length) break;
            start++;
        }

        if (start == parts.Count) start = 0;
        else
        {
            var line = parts[start];
            var greeting = GreetingLength(line, inline: true);
            if (greeting > 0 && greeting <= 40 && greeting < line.Length)
            {
                var rest = line[greeting..].TrimStart();
                if (start == parts.Count - 1 && rest.TrimEnd('!', '.').Equals("thanks", StringComparison.OrdinalIgnoreCase))
                    start = 0; // A greeting and a courtesy alone are more useful intact.
                else if (rest.Any(char.IsLetterOrDigit))
                    parts[start] = char.IsAsciiLetterLower(rest[0]) ? char.ToUpperInvariant(rest[0]) + rest[1..] : rest;
            }
        }

        var text = string.Join(" ", parts.Skip(start));
        if (text.Length <= maxChars) return text;
        var end = maxChars - 1;
        if (end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end].TrimEnd() + "\u2026";
    }

    private static bool IsBanner(string line) =>
        Notice().IsMatch(line) || Caution().Match(line) is { Success: true } m && AboutOutsideMail().IsMatch(m.Groups["rest"].Value);

    /// <summary>How much of the line's start is a greeting, its comma included; 0 when it isn't one.</summary>
    private static int GreetingLength(string line, bool inline)
    {
        var match = Greeting().Match(line);
        if (!match.Success) return 0;
        var end = match.Groups["end"].Value;
        var words = match.Groups["word"].Captures.Select(c => c.Value).ToArray();
        if (words.Length == 0) return end == ":" ? 0 : match.Length;
        if (end.Length == 0) return 0;
        if (match.Groups["hi"].Value.Equals("dear", StringComparison.OrdinalIgnoreCase)) return !inline || words.Length <= 4 ? match.Length : 0;

        // "Hello Fresh: your box is late" and "Hello Fresh order shipped!" are not greetings.
        if (end == ":" || words.Length > (end == "!" ? 2 : 4)) return 0;
        var timeOfDay = match.Groups["hi"].Value.ToLowerInvariant() is "morning" or "afternoon"; // "Morning meeting, ..."
        var named = words.All(w => char.IsUpper(w[0]) || Addressees.Contains(w));
        return named || words.Length == 1 && !timeOfDay ? match.Length : 0; // one word: "hi john,"
    }

    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();

    /// <summary>The mark a mail gateway puts before the text; the rest of the line can be the mail's own.</summary>
    [GeneratedRegex(@"^(?:\[external(?: e-?mail)?\]\s*(?:[:\-\u2013]\s*)?)+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Tag();

    [GeneratedRegex(@"^from outside(?: (?:of )?(?:our|the|your) [\p{L} ]+)?[.!]?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FromOutside();

    /// <summary>Lines that are a gateway's by themselves.</summary>
    [GeneratedRegex(@"^(?:external (?:e-?mail|message|sender)[.!:]?$" +
        @"|this (?:e-?mail|message) (?:originated|came|was sent) from outside\b" +
        @"|you don['\u2019]t often get e-?mail from\b" +
        @"|(?:please )?(?:do not|don['\u2019]t) (?:click (?:on )?(?:any )?links?|open (?:any )?attachments?)(?: (?:or|and|unless)\b|[.,!\u2026]|$))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Notice();

    [GeneratedRegex(@"^(?:caution|warning|external (?:e-?mail|message|sender))\s*[:!.\-\u2013]\s*(?<rest>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Caution();

    /// <summary>What a "CAUTION:" line is about when a gateway wrote it.</summary>
    [GeneratedRegex(@"^(?:external|outside)[.!]?$|\bexternal (?:e-?mail|message|sender|source)|\b(?:from|sender) (?:is )?outside\b|\bunknown sender\b|\blinks?\b|\battachments?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AboutOutsideMail();

    [GeneratedRegex(@"^(?<hi>hi|hello|hey|dear|greetings|good morning|good afternoon|good evening|morning|afternoon|hallo|guten morgen|guten tag|bonjour|salut)" +
        @"(?: (?<word>&|(?:mr|mrs|ms|mx|dr|prof|\p{L})\.|[\p{L}\p{M}'\u2019/-]+))*(?<end>[,!:]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Greeting();
}
