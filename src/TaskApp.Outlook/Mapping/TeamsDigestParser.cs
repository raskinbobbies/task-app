using System.Net;
using System.Text.RegularExpressions;
using TaskApp.Core;

namespace TaskApp.Outlook.Mapping;

/// <summary>
/// Turns a Teams "missed activity" email into structured text the extractor can read (<see cref="TeamsDigestText"/>):
/// <code>
/// Chat: Budget review
/// - Alex Rivera (10:42 AM): Can you send the numbers by Friday?
/// </code>
/// Built against the FICTIONAL sample in tests/TaskApp.Outlook.Tests/Samples. Real digest HTML has not been checked
/// yet (owner action). The parser works on the visible text plus a little markup, so layout changes matter less:
/// a sender is a line followed by a time line, or name and time as separate inline elements on one line; a chat
/// starts at a bold/heading line and ends at "Reply in Teams" or the next heading. Without either, consecutive chats
/// merge into one. When no sender is found it falls back to the digest's plain text so no message is lost.
/// </summary>
public static partial class TeamsDigestParser
{
    public static bool IsDigest(string? senderSmtp) =>
        senderSmtp is not null && senderSmtp.Trim().EndsWith("@email.teams.microsoft.com", StringComparison.OrdinalIgnoreCase);

    public static string Parse(string html)
    {
        var lines = HtmlToLines(html);
        var chats = new List<(string Title, List<DigestMessage> Messages)>();
        List<DigestMessage>? current = null;
        string? pendingTitle = null;

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (Boilerplate().IsMatch(line.Text))
            {
                if (EndOfChat().IsMatch(line.Text)) current = null;
                continue;
            }
            if (TrySender(lines, i, out var sender, out var time, out var used))
            {
                if (current is null)
                {
                    current = [];
                    chats.Add((pendingTitle ?? "Chat", current));
                    pendingTitle = null;
                }
                var snippet = new List<string>();
                var j = i + used;
                for (; j < lines.Count && !lines[j].Header && !Boilerplate().IsMatch(lines[j].Text) && !TrySender(lines, j, out _, out _, out _); j++)
                    snippet.Add(lines[j].Text);
                current.Add(new DigestMessage(sender, time, string.Join(" ", snippet)));
                i = j - 1;
            }
            else if (line.Header || current is null)
            {
                // A bold/heading line starts a new chat even without a "Reply in Teams" line before it.
                current = null;
                pendingTitle = line.Text;
            }
        }

        if (chats.Count == 0)
            return "Teams notification (layout not recognised):\n"
                + BodyCleaner.Clean(string.Join("\n", lines.Select(l => l.Text).Where(t => !Boilerplate().IsMatch(t))));

        return TeamsDigestText.Format(chats.Select(c => new DigestConversation(c.Title, c.Messages)).ToList());
    }

    internal sealed record Line(string Raw, bool Header)
    {
        public string Text { get; } = Spaces().Replace(Raw.Replace(Sep, ' '), " ").Trim();
    }

    // Markers that survive tag stripping: bold/heading start and end, and inline element (span/td) boundaries.
    private const char BoldOpen = '\u0001', BoldClose = '\u0002', Sep = '\u0003';

    /// <summary>A sender is a line followed by a time line, or "name | time" as separate inline elements on one line.</summary>
    private static bool TrySender(List<Line> lines, int i, out string sender, out string time, out int used)
    {
        (sender, time, used) = ("", "", 0);
        if (TimeLine().IsMatch(lines[i].Text)) return false;
        if (i + 1 < lines.Count && TimeLine().IsMatch(lines[i + 1].Text))
        {
            (sender, time, used) = (lines[i].Text, lines[i + 1].Text, 2);
            return true;
        }
        var inline = InlineSender().Match(lines[i].Raw);
        if (!inline.Success) return false;
        (sender, time, used) = (new Line(inline.Groups["name"].Value, false).Text, inline.Groups["time"].Value, 1);
        return sender.Length > 0;
    }

    internal static List<Line> HtmlToLines(string html)
    {
        var text = Comment().Replace(HeadOrScript().Replace(html, ""), "");
        text = BoldStart().Replace(text, BoldOpen.ToString());
        text = BoldEnd().Replace(text, BoldClose.ToString());
        text = InlineEnd().Replace(text, Sep.ToString());
        text = BlockBreak().Replace(text, "\n");
        text = WebUtility.HtmlDecode(AnyTag().Replace(text, "")).Replace(' ', ' ');
        var lines = new List<Line>();
        foreach (var raw in text.Split('\n'))
        {
            var trimmed = raw.Trim(' ', '\t', '\r', Sep);
            var header = trimmed.Length > 2 && trimmed[0] == BoldOpen && trimmed[^1] == BoldClose && trimmed.Count(c => c == BoldOpen) == 1;
            var line = new Line(trimmed.Replace(BoldOpen.ToString(), "").Replace(BoldClose.ToString(), ""), header);
            if (line.Text.Length > 0) lines.Add(line);
        }
        return lines;
    }

    // Today/Yesterday/weekday, "Dec 10", "10 Dec", "10/12" (each optionally ", 2026" / "at"), then h:mm with optional am/pm.
    private const string Time =
        @"(?:(?:(?:Today|Yesterday|Mon|Tue|Wed|Thu|Fri|Sat|Sun)[a-z]*,?(?: at)?" +
        @"|(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[a-z]*\.? \d{1,2}(?:, \d{4})?,?(?: at)?" +
        @"|\d{1,2} (?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[a-z]*(?: \d{4})?,?(?: at)?" +
        @"|\d{1,2}/\d{1,2}(?:/\d{2,4})?,?(?: at)?)\s+)?\d{1,2}[:.]\d{2}(?:\s?[ap]\.?m\.?)?";

    [GeneratedRegex("^" + Time + "$", RegexOptions.IgnoreCase)] private static partial Regex TimeLine();
    [GeneratedRegex(@"^[\s\u0001\u0002\u0003]*(?<name>[^\u0003]+?)[\s\u0001\u0002]*\u0003[\s\u0001\u0002\u0003]*(?<time>" + Time + @")[\s\u0001\u0002\u0003]*$", RegexOptions.IgnoreCase)]
    private static partial Regex InlineSender();
    [GeneratedRegex(@"<(head|style|script)\b.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)] private static partial Regex HeadOrScript();
    // Plain comments and Outlook conditional blocks (<!--[if mso]>…<![endif]-->).
    [GeneratedRegex(@"<!--.*?-->|<!\[if[^\]]*\]>.*?<!\[endif\]>", RegexOptions.Singleline)] private static partial Regex Comment();
    [GeneratedRegex(@"<(b|strong|h[1-6])(\s[^>]*)?>", RegexOptions.IgnoreCase)] private static partial Regex BoldStart();
    [GeneratedRegex(@"</(b|strong|h[1-6])\s*>", RegexOptions.IgnoreCase)] private static partial Regex BoldEnd();
    [GeneratedRegex(@"</(span|a|font)\s*>", RegexOptions.IgnoreCase)] private static partial Regex InlineEnd();
    [GeneratedRegex(@"<br\s*/?>|</(p|div|tr|td|th|li|h\d|table)\s*>", RegexOptions.IgnoreCase)] private static partial Regex BlockBreak();
    [GeneratedRegex(@"<[^>]+>")] private static partial Regex AnyTag();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"^(Reply in Teams|Reply|Open Teams|Go to Teams|View in Teams|Open in Teams)$", RegexOptions.IgnoreCase)] private static partial Regex EndOfChat();
    [GeneratedRegex(@"^(Reply in Teams|Reply|Open Teams|Go to Teams|View in Teams|Open in Teams|Unsubscribe|Privacy Statement|Manage (email|notification).*|This (email|message) (was|is) sent.*|Microsoft Corporation.*|One Microsoft Way.*|Download (the )?Teams.*|Get the Teams app.*|iOS|Android)$", RegexOptions.IgnoreCase)]
    private static partial Regex Boilerplate();
}
