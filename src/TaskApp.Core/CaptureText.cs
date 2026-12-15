using System.Text.RegularExpressions;
using TaskApp.Core.ScreenCapture;

namespace TaskApp.Core;

/// <summary>
/// What a task keeps from text the owner captured (typed, pasted, from a meeting or from the screen): a one-line
/// summary, and the whole text as the task's note so nothing after the first line is lost.
/// </summary>
public static partial class CaptureText
{
    /// <summary>The longest summary, in characters (a longer line ends with "…").</summary>
    public const int SummaryLength = 80;

    /// <summary>The longest note, as for Outlook bodies. A longer one ends with <see cref="CutMarker"/>.</summary>
    public const int NotesLength = 6000;

    public const string CutMarker = "… (cut)";

    /// <summary>
    /// The title for text the owner typed: the first line that says something. Blank lines and greeting-only lines
    /// ("Hi Alex,", "Good morning") are skipped, and a leading bullet or greeting ("Hi Alex, can you…") is dropped.
    /// Falls back to the first non-blank line when every line is a greeting; cut to <see cref="SummaryLength"/>.
    /// </summary>
    public static string Summary(string? text)
    {
        var lines = (text ?? string.Empty).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        // Nothing but greetings: the first line as it was written ("Hi Alex, 👋" stays whole).
        return lines.FirstOrDefault(l => !IsGreeting(Unbullet(l))) is { } line
            ? Title(line)
            : Cut(lines.FirstOrDefault() ?? string.Empty, SummaryLength, "…");
    }

    /// <summary>
    /// The title for pasted text (a mail or a chat): header lines (From, To, Cc, Sent, Date, Subject) and chat sender
    /// lines ("Ana Lima  10:42 AM") are never the title, then as <see cref="Summary"/>. When nothing but a greeting
    /// follows the headers, the "Subject:" line's text is the title.
    /// </summary>
    public static string PastedSummary(string? text)
    {
        // A copied chat puts a tab between the name and the time; the header test expects the two-space column gap.
        var lines = (text ?? string.Empty).Replace("\r\n", "\n").Replace("\t", "  ").Split('\n').Select(l => l.TrimEnd()).ToList();
        var subject = lines.Select(l => SubjectLine().Match(l.Trim())).FirstOrDefault(m => m.Success)?.Groups[1].Value.Trim();
        // The same header test the screen capture uses, line by line (pasted lines are never re-joined).
        var rest = lines.Where((l, i) => !MailHeader().IsMatch(l.Trim()) && !ScreenText.IsHeaderLine(lines, i)).ToList();
        var title = Summary(string.Join("\n", rest));
        var saysSomething = title.Count(char.IsLetter) >= 3 && !IsGreeting(title);
        return saysSomething || string.IsNullOrEmpty(subject) ? (title.Length > 0 ? title : Summary(text)) : Title(subject);
    }

    /// <summary>One line as a title: no leading bullet or checkbox ("- ", "• ", "- [ ] "), no "RE:"/"FW:", no leading
    /// greeting, cut to length. Numbers stay ("15. Dec send report" is a date, not a list).</summary>
    public static string Title(string line)
    {
        line = ReplyPrefix().Replace(Unbullet(line.Trim()), string.Empty);
        var m = GreetingPrefix().Match(line);
        if (!m.Success) m = TimeGreetingPrefix().Match(line);
        if (m.Success && m.Groups["rest"].Value is var rest && rest.Any(char.IsLetter))
            line = char.ToUpperInvariant(rest[0]) + rest[1..];
        return Cut(line, SummaryLength, "…");
    }

    /// <summary>
    /// A line that only greets: a greeting word, then at most a name (one to three capitalised words) or
    /// team/all/everyone/there, then at most punctuation or an emoji. "Hey call Sam today." is not one. A time of day
    /// counts only alone or with a name and punctuation ("Morning!", "Morning Alex,"; not "Morning Standup" or
    /// "Evening: call the landlord"). "Thanks!", "Thank you," and "FYI" alone on a line are skipped the same way.
    /// </summary>
    public static bool IsGreeting(string line)
    {
        line = line.Trim();
        return GreetingOnly().IsMatch(line) || TimeGreetingOnly().IsMatch(line) || Filler().IsMatch(line);
    }

    /// <summary>
    /// The note to store for a captured text: the whole text (cut to <see cref="NotesLength"/>), or null when it
    /// says no more than the summary (a one-line capture), so the Now card never offers a note that repeats its title.
    /// </summary>
    public static string? Notes(string? text, string summary)
    {
        var body = (text ?? string.Empty).Replace("\r\n", "\n").Trim();
        summary = summary.Trim();
        // One line that is the title plus a bullet or greeting says no more either (unless the title was cut).
        var oneLine = !body.Contains('\n') && Unbullet(body).Length <= SummaryLength && Title(body) == summary;
        return body.Length == 0 || body == summary || oneLine ? null : Cut(body, NotesLength, CutMarker);
    }

    /// <summary>Cuts to <paramref name="max"/> characters including the marker, never through a surrogate pair.</summary>
    public static string Cut(string text, int max, string marker)
    {
        if (text.Length <= max) return text;
        var keep = max - marker.Length;
        if (char.IsHighSurrogate(text[keep - 1])) keep--;
        return text[..keep].TrimEnd() + marker;
    }

    private static string Unbullet(string line) => Bullet().Replace(line, string.Empty);

    private const string Word =
        @"(?i:hi|hiya|hello|hallo|hola|bonjour|hey|dear|greetings|good\s+(?:morning|afternoon|evening|day))\b";
    private const string TimeWord = @"^(?i:morning|afternoon|evening)\b";
    private const string Tail = @"[\s\p{P}\p{S}\p{Cs}\uFE0F\u200D]*$";
    private const string Who =
        @"(?:(?i:team|all|everyone|everybody|there|folks)\b|\p{Lu}[\p{L}'’.\-]*(?:\s+\p{Lu}[\p{L}'’.\-]*){0,2})";
    private const string Hello = "^" + Word + @"(?:\s*,?\s+" + Who + ")?";

    [GeneratedRegex(Hello + Tail, RegexOptions.CultureInvariant)]
    private static partial Regex GreetingOnly();

    [GeneratedRegex(TimeWord + @"(?:\s*[!.,]+|\s+" + Who + @"\s*[,!.]+)?" + Tail, RegexOptions.CultureInvariant)]
    private static partial Regex TimeGreetingOnly();

    [GeneratedRegex(TimeWord + @"(?:\s+" + Who + @")?\s*[,!]+\s+(?<rest>\S.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex TimeGreetingPrefix();

    [GeneratedRegex(@"^(?i:thanks|thank\s+you|thx|cheers|fyi)\b(?:\s+" + Who + ")?" + Tail, RegexOptions.CultureInvariant)]
    private static partial Regex Filler();

    [GeneratedRegex(@"^(?:(?:re|fw|fwd)\s*:\s*)+", RegexOptions.IgnoreCase)]
    private static partial Regex ReplyPrefix();

    [GeneratedRegex(Hello + @"\s*[,!:;.–—\-]+\s+(?<rest>\S.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex GreetingPrefix();

    [GeneratedRegex(@"^[-*•]\s+(?:\[[ xX]\]\s+)?")]
    private static partial Regex Bullet();

    [GeneratedRegex(@"^(?:from|to|cc|bcc|sent|date|subject|reply-to|importance)\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex MailHeader();

    [GeneratedRegex(@"^subject\s*:\s*(?:(?:re|fw|fwd)\s*:\s*)*(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex SubjectLine();
}
