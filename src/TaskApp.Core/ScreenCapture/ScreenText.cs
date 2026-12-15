using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TaskApp.Core.ScreenCapture;

/// <summary>One line OCR found, with its box in image pixels.</summary>
public sealed record OcrLine(string Text, double Left, double Top, double Height);

/// <summary>Cleaned screen text, ready for the owner to check before it becomes a <see cref="SourceMessage"/>.</summary>
/// <param name="From">The first sender seen ("Name  10:42 AM" or an Outlook From line), or empty.</param>
/// <param name="FromAddress">The sender's email address when the capture showed one.</param>
/// <param name="Body">Text with UI chrome removed and wrapped lines joined. Chat senders appear as "Name (10:42 AM): text", the owner as "Me (10:44 AM): text".</param>
public sealed record ScreenTextDraft(string From, string? FromAddress, string Body);

/// <summary>Pure logic that turns raw OCR output from a screen region into readable text.</summary>
public static partial class ScreenText
{
    /// <summary>Orders OCR lines top-to-bottom, then left-to-right. Lines on the same row are joined with two
    /// spaces (so "Name" and "10:42 AM" stay a sender line), and a vertical gap bigger than a line starts a new
    /// paragraph (a blank line).</summary>
    public static string JoinLines(IEnumerable<OcrLine> lines)
    {
        var rows = new List<List<OcrLine>>();
        foreach (var line in lines.Where(l => !string.IsNullOrWhiteSpace(l.Text)).OrderBy(l => l.Top))
        {
            var row = rows.LastOrDefault();
            if (row is not null && SameRow(row[0], line)) row.Add(line);
            else rows.Add([line]);
        }

        var text = new StringBuilder();
        double? previousBottom = null, previousHeight = null;
        foreach (var row in rows)
        {
            var top = row.Min(l => l.Top);
            var height = row.Max(l => l.Height);
            if (previousBottom is { } bottom && top - bottom > Math.Max(height, previousHeight ?? 0)) text.Append('\n');
            text.Append(string.Join("  ", row.OrderBy(l => l.Left).Select(l => l.Text.Trim()))).Append('\n');
            previousBottom = row.Max(l => l.Top + l.Height);
            previousHeight = height;
        }
        return text.ToString().TrimEnd('\n');
    }

    private static bool SameRow(OcrLine a, OcrLine b) =>
        Math.Abs(a.Top + a.Height / 2 - (b.Top + b.Height / 2)) < Math.Min(a.Height, b.Height) / 2;

    /// <summary>Cleans OCR text. Strips only what is unambiguously UI; everything else stays for the owner to edit.
    /// Returns null only when the capture has no words at all (empty, symbols, lone characters).</summary>
    /// <remarks>
    /// The owner edits the confirmation box, so a stray line costs a second and a lost date costs a missed deadline.
    /// Blanket rule: a line that contains a digit is never removed and its digits and words are never altered, with
    /// two exceptions: a chat sender line (it becomes the "Name (10:42 AM):" label, time kept) and a bare clock line
    /// equal to the adjacent header's own time. An emoji + count line ("👍 3") counts as emoji, not text.
    /// Stripped: (a) exact chrome phrases on a line of their own ("Reply", "Type a message", emoji reaction counts);
    /// (b) a bare clock line that repeats the time of the header next to it; (c) headers: a chat sender line, an Outlook
    /// From line, To/Cc lines, and the "Subject:" label (the subject text stays). A chat sender line is replaced by a
    /// "Name (time):" label, so its time is never lost even when the line wasn't really a sender.
    /// Never stripped: a line with a day or month name, a date, today/tomorrow/tonight, or a deadline word (due, by,
    /// deadline, before, until, EOD, COB, EOW, ASAP, noon, midday). A dated sender line still gives the sender but
    /// stays in the text.
    /// </remarks>
    public static ScreenTextDraft? Clean(string? ocrText)
    {
        if (string.IsNullOrWhiteSpace(ocrText)) return null;

        string from = string.Empty;
        string? address = null;
        var paragraphs = new List<List<string>> { new() };

        // Lines keep JoinLines' two-space column gap (the sender signal); Flat() is the single-spaced text.
        var lines = ocrText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(StripInlineChrome).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Length == 0)
            {
                if (paragraphs[^1].Count > 0) paragraphs.Add([]);
                continue;
            }
            var flat = SubjectLabel().Replace(Flat(line), string.Empty);
            if (flat.Length == 0) continue;
            var kept = IsProtected(flat);

            // A line with a deadline word is never a header ("Project Deadline  12/15 17:00" is not a sender).
            var header = HasDeadlineWord(flat) ? null : Header(lines, i);
            if (header is { } h)
            {
                var first = from.Length == 0 && h.Name.Length > 0;
                if (first) (from, address) = (h.Name, h.Mail);
                else if (address is null && h.Mail is not null && SameName(h.Name, from)) address = h.Mail;
                if (!kept)
                {
                    // A chat sender becomes "Name (10:42 AM):" so who said what, and when, stays in the text even
                    // when the line was wrongly taken for a sender ("Team Lunch  12:30").
                    if (h.Label is not null)
                    {
                        if (paragraphs[^1].Count > 0) paragraphs.Add([]);
                        paragraphs[^1].Add(h.Label);
                    }
                    continue;
                }
            }
            else if (!kept && (IsChrome(line) || (BareClock().IsMatch(flat) && RepeatsHeaderTime(lines, i, flat))))
            {
                continue;
            }
            paragraphs[^1].Add(flat);
        }

        var body = string.Join("\n\n", paragraphs.Where(p => p.Count > 0).Select(JoinWrapped)).Trim();
        if (body.Any(char.IsLetterOrDigit)) return new ScreenTextDraft(from, address, body);

        // Only headers or chrome were found: give the owner the text rather than an empty box.
        var original = string.Join("\n", lines.Where(l => l.Length > 0).Select(Flat)).Trim();
        return TwoLetters().IsMatch(original) ? new ScreenTextDraft(from, address, original) : null;
    }

    /// <summary>What the confirmation box starts with: <see cref="Clean"/>'s text with its lines and paragraphs joined
    /// by spaces, so a title wrapped over three lines arrives as one. A chat message ("Name (10:42 AM): …") keeps its
    /// own paragraph (<see cref="ScreenCaptureMessageFactory.Subject"/> skips the owner's by paragraph) and a bullet
    /// its own line.</summary>
    public static string ForEditing(string body)
    {
        var text = new StringBuilder();
        foreach (var line in body.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf("):", StringComparison.Ordinal);
            if (text.Length > 0)
                text.Append(colon >= 0 && IsSenderLabel(line[..(colon + 2)]) ? "\n\n" : IsBullet(line) ? "\n" : " ");
            text.Append(line);
        }
        return text.ToString();
    }

    /// <summary>True when line <paramref name="i"/> is a header <see cref="Clean"/> would take out of the text: a
    /// From/To/Cc line or a chat sender line ("Ana Lima  10:42 AM"). Never a line with a deadline word.</summary>
    public static bool IsHeaderLine(List<string> lines, int i) =>
        lines[i].Length > 0 && !HasDeadlineWord(Flat(lines[i])) && Header(lines, i) is not null;

    private readonly record struct HeaderLine(string Name, string? Mail, string? Label);

    /// <summary>Line <paramref name="i"/> as a header, or null. Headers: To/Cc lines, Outlook "From: Name &lt;mail&gt;"
    /// and "Name &lt;mail&gt;", and a chat sender. <c>Label</c> is "Name:" ("Me:" for the owner) for a chat sender.
    /// </summary>
    /// <remarks>A chat sender needs all of: start of capture or after a blank line, 2+ capitalised name words, a clock
    /// time, and JoinLines' two-space column gap ("Ana Lima  10:42 AM"). "You  10:42 AM" follows the same rules apart
    /// from the name.</remarks>
    private static HeaderLine? Header(List<string> lines, int i)
    {
        var line = lines[i];
        var flat = Flat(line);
        // To/Cc/From headers never hold a digit: "From: 3 to 5 I'm in meetings" is text.
        var hasDigit = flat.Any(char.IsDigit);
        if (!hasDigit && RecipientsLine().IsMatch(flat)) return new HeaderLine(string.Empty, null, null);

        var from = hasDigit ? Match.Empty : FromLine().Match(flat);
        if (from.Success)
        {
            var name = CleanName(from.Groups["name"].Value);
            var mail = from.Groups["mail"].Success ? from.Groups["mail"].Value : null;
            return new HeaderLine(name.Length == 0 && mail is not null ? mail : name, mail, null);
        }

        var atBoundary = i == 0 || lines[i - 1].Length == 0;
        if (!atBoundary) return null;
        var self = SelfLine().Match(line);
        if (self.Success) return new HeaderLine(string.Empty, null, $"Me ({Flat(self.Groups["stamp"].Value)}):");

        var sender = SenderLine().Match(line);
        if (!sender.Success) return null;
        var senderName = CleanName(sender.Groups["name"].Value);
        return IsChrome(senderName) ? null
            : new HeaderLine(senderName, null, $"{senderName} ({Flat(sender.Groups["stamp"].Value)}):");
    }

    /// <summary>True when a bare clock line repeats the time of the stripped header just above or below it
    /// ("Ana Lima  10:42 AM" then "10:42 AM"). Any other time stays.</summary>
    private static bool RepeatsHeaderTime(List<string> lines, int i, string clock) =>
        IsStrippedHeaderWithTime(lines, i - 1, clock) || IsStrippedHeaderWithTime(lines, i + 1, clock);

    private static bool IsStrippedHeaderWithTime(List<string> lines, int j, string clock)
    {
        if (j < 0 || j >= lines.Count || lines[j].Length == 0) return false;
        var flat = Flat(lines[j]);
        return !IsProtected(flat) && Header(lines, j) is not null &&
            ClockRegex.Matches(flat).Any(m => string.Equals(m.Value, clock, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A day or month name, today/tomorrow/tonight, a date, or a deadline word: never stripped.</summary>
    private static bool IsProtected(string flat) =>
        DayOrMonth().IsMatch(flat) || DateRegex.IsMatch(flat) || HasDeadlineWord(flat);

    /// <summary>A deadline word in the text itself: one inside an address or &lt;…&gt; ("asap@example.com") isn't one.</summary>
    private static bool HasDeadlineWord(string flat) => DeadlineWord().IsMatch(AddressOrBracket().Replace(flat, " "));

    /// <summary>Joins lines that are one wrapped sentence: the previous line doesn't end a sentence and the next
    /// starts in lower case (or the previous ends with a hyphen, which is kept unless it split a day, month or time word).</summary>
    private static string JoinWrapped(List<string> lines)
    {
        var text = new StringBuilder(lines[0]);
        for (var i = 1; i < lines.Count; i++)
        {
            var previous = lines[i - 1];
            var next = lines[i];
            var startsLower = char.IsLower(next[0]);
            if (SenderLabel().IsMatch(previous) && !IsBullet(next))
                text.Append(' '); // "Name:" then their message.
            else if (previous.EndsWith('-') && startsLower && previous.Length > 1 && char.IsLetter(previous[^2]))
            {
                // The hyphen stays ("first-" + "thing", "in-" + "house", "end-" + "of-day", "9am-" + "noon"): screens
                // wrap after a real hyphen far more often than they hyphenate a word. It goes only when the two halves
                // make a day, month or time word ("tomor-" + "row", "Decem-" + "ber 15"), keyed on the letters either
                // side of the hyphen ("(Wednes-" + "day)").
                var before = TrailingLetters().Match(previous[..^1]).Value;
                var after = LeadingLetters().Match(next).Value;
                if (WrappedWords.Contains(before + after)) text.Length--;
            }
            else if (startsLower && !".!?;:".Contains(previous[^1]) && !IsBullet(next))
                text.Append(' ');
            else
                text.Append('\n');
            text.Append(next);
        }
        return text.ToString();
    }

    /// <summary>Words that are never written with a hyphen, so a hyphen inside one came from the wrap.</summary>
    private static readonly HashSet<string> WrappedWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday",
        "january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november",
        "december", "tomorrow", "tonight", "today", "morning", "afternoon", "evening", "weekend", "deadline",
    };

    /// <summary>True for a "Name:" label this class puts before a later sender's message.</summary>
    public static bool IsSenderLabel(string text) => SenderLabel().IsMatch(text);

    private static bool IsBullet(string line) => line[0] is '-' or '•' or '*' || BulletNumber().IsMatch(line);

    /// <summary>Removes emoji and known reaction codes per column, keeping a two-space gap between columns. A line
    /// made only of emoji reaction counts ("👍 2", "👍 2  ❤️ 1", "(like) 2") is dropped; a count after anything else
    /// ("@ 5", "# 3", "→ 5") is text.</summary>
    private static string StripInlineChrome(string line)
    {
        var columns = ColumnGap().Split(line.Trim());
        if (columns.All(c => EmojiReactionCount().IsMatch(c.Trim()))) return string.Empty;
        return string.Join("  ", columns.Select(CleanColumn).Where(c => c.Length > 0));
    }

    private static string CleanColumn(string column)
    {
        column = TeamsEmojiCode().Replace(column, " ");
        column = new string(column.Where(c => !IsEmojiLike(c)).ToArray());
        return Spaces().Replace(column, " ").Trim().TrimEnd('·', '|').Trim();
    }

    private static string Flat(string line) => line.Replace("  ", " ");

    private static bool IsEmojiLike(char c) =>
        char.IsSurrogate(c) || c is '️' or '‍' || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.OtherSymbol;

    /// <summary>Unambiguous UI with no digit: every column is an exact chrome phrase ("Reply  Reply all  Forward"),
    /// or a lone symbol or character.</summary>
    private static bool IsChrome(string line)
    {
        // Never a line with a digit ("5" can finish "moved to Dec", "@ 9" is a shift start).
        if (line.Any(char.IsDigit)) return false;
        // A lone symbol or letter.
        if (line.Count(char.IsLetter) < 2) return true;
        // Exact phrases: "Send." is a message, "Send" is the button. Only a trailing ellipsis is ignored.
        return ColumnGap().Split(line).All(c => ChromePhrases.Contains(WithoutEllipsis(c.Trim())));
    }

    private static string WithoutEllipsis(string text) =>
        text.EndsWith("...", StringComparison.Ordinal) ? text[..^3] : text.TrimEnd('…');

    private static string CleanName(string name) => name.Trim().Trim('"', '\'', ',', ' ');

    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> ChromePhrases = new(StringComparer.OrdinalIgnoreCase)
    {
        "Type a message", "Type a new message", "Reply", "Replies", "Reply all", "Reply in thread", "Forward", "Send",
        "New conversation", "Start a new conversation", "Seen", "Edited", "Like", "Love", "Laugh", "Heart", "React",
        "Reactions", "See more", "See less", "Show more", "Show less", "Load more", "New messages", "Last read",
        "Add a comment", "Comment", "Assign to me", "Copy link", "More options", "Translate", "Delivered",
        "Collapse all", "Expand all", "Open in new window",
    };

    private static readonly string Day =
        "(?:Mon|Tue|Tues|Wed|Thu|Thur|Thurs|Fri|Sat|Sun)[a-z]*|Today|Yesterday";
    private const string Month =
        "(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Sept|Oct|Nov|Dec)[a-z]*";
    // Dots only with three parts (12.10.2026), so prices like "12.50" aren't dates.
    private const string Date = $@"\d{{1,4}}/\d{{1,2}}(?:/\d{{2,4}})?|\d{{1,2}}[.-]\d{{1,2}}[.-]\d{{2,4}}|\d{{1,2}} {Month}(?: \d{{4}})?|{Month} \d{{1,2}}(?:, \d{{4}})?";
    private const string Clock = @"\d{1,2}:\d{2}(?: ?[AaPp]\.?[Mm]\.?)?";
    // Whole tokens only, so "Nandakumar 10" isn't "Mar 10".
    private static readonly Regex DateRegex = new($@"\b(?:{Date})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private const string ParenCode = @"\((?:like|heart|laugh|smile|sad|angry|surprised|wink|cry|clap|fire|tick|cool)\)";
    // Only common shortcodes, so ":tomorrow:" or ":nine: 30" keep their words.
    private const string ShortCode =
        @":(?:smile|thumbsup|\+1|heart|joy|tada|pray|eyes|fire|ok_hand|wave|laughing|white_check_mark|slightly_smiling_face):";

    // Known codes standing alone (not glued to a letter or digit). "(yes)"/"(no)" are prose, not reactions.
    [GeneratedRegex($@"{ParenCode}|(?<![\p{{L}}\d]){ShortCode}(?![\p{{L}}\d])|\[emoji\]", RegexOptions.IgnoreCase)]
    private static partial Regex TeamsEmojiCode();

    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();

    [GeneratedRegex(@"^\d+[.)] ")] private static partial Regex BulletNumber();

    [GeneratedRegex(@"\s{2,}|\t")] private static partial Regex ColumnGap();

    // An address, anything in <…>, or a dotted token (a domain): never where a deadline word is looked for.
    [GeneratedRegex(@"<[^<>]*>|\S*@\S*|[\p{L}\d-]+(?:\.[\p{L}\d-]+)+")] private static partial Regex AddressOrBracket();

    [GeneratedRegex(@"\b(?:due|by|deadline|before|until|eod|cob|eow|asap|noon|midday)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DeadlineWord();

    // A reaction: an emoji (non-ASCII symbol) or known reaction code, then a count ("👍 2", "(like) 2"). Never ASCII
    // punctuation ("@ 5", "- 5", "$ 50") or an arrow ("→ 5"): those are text.
    [GeneratedRegex($@"^(?:{ParenCode}|{ShortCode}|(?:\p{{Cs}}|\p{{So}}|\uFE0F|\u200D)+)\s*\d{{1,3}}$", RegexOptions.IgnoreCase)]
    private static partial Regex EmojiReactionCount();

    [GeneratedRegex(@"\p{L}+$")] private static partial Regex TrailingLetters();

    [GeneratedRegex(@"^\p{L}+")] private static partial Regex LeadingLetters();

    [GeneratedRegex(@"^\p{Lu}[\p{L}'.-]*(?:,? \p{Lu}[\p{L}'.-]*){0,3}(?: \([^()]+\)){0,2}:$")] private static partial Regex SenderLabel();

    private const string NameWords = @"\p{Lu}[\p{L}'.-]*(?:,? \p{Lu}[\p{L}'.-]*){0,3}(?: \([\p{L} ]+\))?";
    private const string Mail = @"[^<>\s@,;]+@[^<>\s@,;]+\.[^<>\s,;]+";
    private const string Recipient = $@"""?(?:{NameWords})""?(?: ?<{Mail}>)?|<?{Mail}>?";

    // "To: Ana Lima; Sam Park <sam@example.com>": the rest is names or addresses and has no digit (checked by the
    // caller). "To: 5pm works for me" and "Cc: me on the note" are text.
    [GeneratedRegex($@"^(?i:To|Cc|Bcc)\s*:\s*(?:(?:{Recipient})(?:\s*[;,]\s*(?:{Recipient}))*[;,]?)?$")]
    private static partial Regex RecipientsLine();

    [GeneratedRegex(@"^Subject\s*:\s*", RegexOptions.IgnoreCase)] private static partial Regex SubjectLabel();

    [GeneratedRegex(@"\p{L}{2,}")] private static partial Regex TwoLetters();

    // "From: Name <mail>", "From: Name", "From: mail", or a name-shaped line (2–4 capitalised words) followed by <mail>
    // and nothing else; never with a digit (checked by the caller). "From: 2pm onwards I'm free" and a sentence that
    // mentions an address are text.
    [GeneratedRegex($@"^(?i:From)\s*:\s*(?:""?(?<name>{NameWords})""?\s*(?:<(?<mail>{Mail})>)?|<?(?<mail>{Mail})>?)$|^(?<name>\p{{Lu}}[\p{{L}}'.-]*(?:,? \p{{Lu}}[\p{{L}}'.-]*){{1,3}})\s*<(?<mail>{Mail})>$", RegexOptions.ExplicitCapture)]
    private static partial Regex FromLine();

    // A bare clock line, nothing else: "10:42 AM", "17:05".
    private static readonly Regex ClockRegex = new(Clock, RegexOptions.CultureInvariant);
    private static readonly Regex BareClockRegex = new($"^{Clock}$", RegexOptions.CultureInvariant);
    private static Regex BareClock() => BareClockRegex;

    private static readonly string ClockStamp = $@"(?:(?:{Day}),? )?(?:(?:{Date}),? )?(?:{Clock})";

    // "Ana Lima  10:42 AM", "Lima, Ana  Yesterday 4:05 PM", "Ana Lima (External)  12/10 10:42": 2–4 capitalised
    // name words, the column gap, then only a timestamp with a clock time (optionally "Edited").
    private static readonly Regex SenderLineRegex = new(
        $@"^(?<name>\p{{Lu}}[\p{{L}}'.-]*(?:,? (?!(?:{Day})\b)\p{{Lu}}[\p{{L}}'.-]*){{1,3}}(?: \([\p{{L}} ]+\))?),?  (?<stamp>{ClockStamp})(?: {{1,2}}Edited)?$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);
    private static Regex SenderLine() => SenderLineRegex;

    private static readonly Regex SelfLineRegex = new(
        $@"^(?:You|Me)  (?<stamp>{ClockStamp})(?: {{1,2}}Edited)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static Regex SelfLine() => SelfLineRegex;

    // Whole day and month names only, so "Marta" or "Monitor" don't count as dates. "Yesterday" isn't protected:
    // it is a timestamp word ("Lena Ortiz  Yesterday 4:05 PM"), not a due date.
    private const string DayOrMonthName =
        "Mon(?:day)?|Tue(?:s|sday)?|Wed(?:nesday)?|Thu(?:r|rs|rsday)?|Fri(?:day)?|Sat(?:urday)?|Sun(?:day)?|" +
        "Today|Tomorrow|Tonight|Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|June?|July?|" +
        "Aug(?:ust)?|Sep(?:t|tember)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?";
    private static readonly Regex DayOrMonthRegex = new(
        $@"\b(?:{DayOrMonthName})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static Regex DayOrMonth() => DayOrMonthRegex;
}
