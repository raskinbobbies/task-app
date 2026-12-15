using System.Text;
using System.Text.RegularExpressions;

namespace TaskApp.Core;

/// <summary>One message in a Teams digest chat. All fields are single-line.</summary>
public sealed record DigestMessage(string Sender, string Time, string Text);

/// <summary>One chat (or channel thread) in a Teams digest, with its messages in order.</summary>
public sealed record DigestConversation(string Title, IReadOnlyList<DigestMessage> Messages);

/// <summary>
/// The text form of a parsed Teams digest, as carried in <c>SourceMessage.Body</c>. The Outlook source writes it
/// (<see cref="Format"/>) and extraction reads it back (<see cref="TryParse"/>), so both sides share one definition
/// instead of each guessing the other's layout:
/// <code>
/// Teams missed activity: 1 chat(s), 1 message(s).
///
/// Chat: Budget review
/// - Alex Rivera (10:42 AM): Can you send the numbers by Friday?
/// </code>
/// </summary>
public static partial class TeamsDigestText
{
    public static string Format(IReadOnlyList<DigestConversation> chats)
    {
        var sb = new StringBuilder();
        sb.Append($"Teams missed activity: {chats.Count} chat(s), {chats.Sum(c => c.Messages.Count)} message(s).\n");
        foreach (var chat in chats)
        {
            sb.Append($"\nChat: {chat.Title}\n");
            foreach (var m in chat.Messages) sb.Append($"- {m.Sender} ({m.Time}): {m.Text}".TrimEnd()).Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Reads text written by <see cref="Format"/>. False unless every line fits and the counts in the first line
    /// match, so other text (a plain digest body, an unrecognised layout) is never half-read.
    /// </summary>
    public static bool TryParse(string? body, out IReadOnlyList<DigestConversation> chats)
    {
        chats = [];
        var lines = (body ?? "").Replace("\r\n", "\n").Split('\n');
        var first = Summary().Match(lines[0]);
        if (!first.Success) return false;
        var result = new List<(string Title, List<DigestMessage> Messages)>();
        foreach (var line in lines.Skip(1))
        {
            if (line.Length == 0) continue;
            if (line.StartsWith("Chat: ", StringComparison.Ordinal)) { result.Add((line[6..], [])); continue; }
            var m = Message().Match(line);
            if (!m.Success || result.Count == 0) return false;
            result[^1].Messages.Add(new DigestMessage(m.Groups["who"].Value, m.Groups["time"].Value, m.Groups["text"].Value));
        }
        if (result.Count == 0 || first.Groups[1].Value != result.Count.ToString()
            || first.Groups[2].Value != result.Sum(c => c.Messages.Count).ToString()) return false;
        chats = result.Select(c => new DigestConversation(c.Title, c.Messages)).ToList();
        return true;
    }

    [GeneratedRegex(@"^Teams missed activity: (\d+) chat\(s\), (\d+) message\(s\)\.$")]
    private static partial Regex Summary();

    // "- Name (time): text". The time is the first bracket with a digit that is followed by a colon, so a sender like
    // "Diego Morales (External)" keeps its bracket.
    [GeneratedRegex(@"^- (?<who>.+?) \((?<time>[^()]*\d[^()]*)\):(?: (?<text>.*))?$")]
    private static partial Regex Message();
}
