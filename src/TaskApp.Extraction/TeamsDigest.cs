using System.Text.RegularExpressions;
using TaskApp.Core;

namespace TaskApp.Extraction;

/// <summary>One chat message inside a Teams digest email.</summary>
/// <param name="Index">1-based position in the digest; the ask id is "&lt;SourceId&gt;#&lt;Index&gt;".</param>
/// <param name="Sender">Who wrote it, as written in the header ("Priya Shah").</param>
/// <param name="Header">The whole header line ("Priya Shah mentioned you in Finance Ops &gt; General").</param>
/// <param name="Text">The message text under the header.</param>
public sealed record DigestChat(int Index, string Sender, string Header, string Text);

/// <summary>
/// Splits a Teams "you have new messages" digest into its chat messages, so each one is extracted on its own and
/// one long or confusing message can't crowd the others out of a single capped generation.
/// </summary>
public static partial class TeamsDigest
{
    /// <summary>
    /// The chat messages in order, or an empty list when the body can't be split with confidence (the caller then
    /// reads the digest whole, so nothing is dropped). A digest the Outlook source parsed
    /// (<see cref="TeamsDigestText"/>) is read back as written, one entry per message, however many there are: the
    /// whole-read path trims the text and caps the asks, so a big digest sent there would lose messages. Each message
    /// is its own generation and the model is free for other work between them. Any other text (a plain-text
    /// digest, an unrecognised layout) is split only at whole lines that look like a digest header.
    /// </summary>
    public static IReadOnlyList<DigestChat> Split(string body)
    {
        body = body.Replace("\r\n", "\n").Replace('\r', '\n'); // a lone \r is a line break too
        if (TeamsDigestText.TryParse(body, out var parsed))
            return parsed.SelectMany(c => c.Messages.Select(m => (c.Title, m)))
                .Select((x, i) => new DigestChat(i + 1, x.m.Sender, $"{x.m.Sender} in {x.Title} ({x.m.Time})", x.m.Text)).ToList();

        var lines = body.Split('\n');
        var chats = new List<DigestChat>();
        string? sender = null, header = null;
        var text = new List<string>();

        void Flush()
        {
            if (header is null)
                return;
            while (text.Count > 0 && (string.IsNullOrWhiteSpace(text[^1]) || Footer().IsMatch(text[^1])))
                text.RemoveAt(text.Count - 1);
            chats.Add(new DigestChat(chats.Count + 1, sender!, header, string.Join('\n', text).Trim()));
            text.Clear();
        }

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            var m = Header().Match(line);
            if (m.Success && !NotAName.Contains(m.Groups["first"].Value))
            {
                Flush();
                sender = m.Groups["who"].Value.Trim();
                header = line;
            }
            else if (header is not null)
            {
                text.Add(line);
            }
            else if (line.Length > 0 && !Intro().IsMatch(line))
            {
                return []; // text before the first header would be dropped: don't split, the digest is read whole
            }
        }
        Flush();
        return chats;
    }

    // Function words that start a sentence and are nobody's name ("Thanks Priya shared…", "Has Jordan replied…").
    // Kept short on purpose: Will, Hope, May and the like are given names.
    private static readonly HashSet<string> NotAName = new(StringComparer.OrdinalIgnoreCase)
    {
        "Thanks", "Thank", "Has", "Nobody", "Someone", "Somebody", "Everyone", "Anyone", "Please", "Also", "And", "But", "If",
        "When", "Then", "The", "An", "Chat", "Note",
    };

    // The digest's own first line, which carries no message.
    [GeneratedRegex(@"^(Catch up on what you missed|You have new (messages|activity).*|Teams notification \(layout not recognised\):)$", RegexOptions.IgnoreCase)]
    private static partial Regex Intro();

    // A header is a whole line "<Name> <verb phrase>[ in <place>]": 1-4 capitalised name tokens at the line start (plus
    // an optional tag such as "(External)"), the verb right after the name, then only the digest's known shapes, and
    // no sentence punctuation at the end. Case-sensitive, so "i posted it" and "priya shared…" are message text.
    [GeneratedRegex(@"^(?<who>(?<first>\p{Lu}[\p{L}\p{M}'’.-]+)(?<more>(?: \p{Lu}[\p{L}\p{M}'’.-]+){0,3})(?: \([^()]{1,30}\))?) " +
        @"(?:(?:sent you a message|sent a message|messaged you|mentioned you|tagged you)(?: in \S.*)?" +
        @"|(?:replied|posted|reacted|commented|shared|liked)(?: [^.?!]*?)? (?:in \S.*|(?:to |on )?your \S.*))(?<![.?!…,;:])$")]
    private static partial Regex Header();

    [GeneratedRegex(@"^(open|go to|reply in|view in)\s+(microsoft\s+)?teams\b", RegexOptions.IgnoreCase)]
    private static partial Regex Footer();
}
