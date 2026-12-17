using System.Text;
using System.Text.RegularExpressions;
using TaskApp.Core;

namespace TaskApp.Extraction;

/// <summary>
/// Deterministic addressee grounding for <see cref="SourceKind.Sent"/> mail: pure text work, no model.
/// Reads greetings ("Hi Bob,"), openers ("Bob, send the deck", "Thanks Alice — Bob, could you …") and Outlook
/// @-mentions ("@Carol please confirm") against the full <see cref="SourceMessage.To"/> and
/// <see cref="SourceMessage.Cc"/> lists (bypassing <see cref="ExtractionPrompt"/>'s 8-recipient display cap).
/// <see cref="WithHint"/> tells the model who is explicitly addressed outside the message fence;
/// <see cref="GroundAskedOf"/> corrects an ask attributed to the wrong recipient when its part unambiguously
/// addresses another recipient.
/// </summary>
public static partial class SentAddressedLines
{
    /// <summary>A run of text in a sent mail with its resolved To/Cc recipient, or <see cref="IsGroup"/> when
    /// addressed to a group or multiple people together.</summary>
    public sealed record Part(string Text, string? Recipient, bool IsGroup);

    /// <summary>Splits a sent mail's body into parts, resolving each explicit addressee against the full
    /// <see cref="SourceMessage.To"/> and <see cref="SourceMessage.Cc"/> lists. Quoted history and forwarded text
    /// are excluded.</summary>
    public static IReadOnlyList<Part> Read(
        SourceMessage message, IEnumerable<string>? ownerNames = null, IEnumerable<string>? ownerAddresses = null)
    {
        var recipients = message.To.Concat(message.Cc).Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
        if (recipients.Count == 0 || string.IsNullOrWhiteSpace(message.Body))
            return [];

        var owners = (ownerNames ?? []).ToList();
        var addrs = (ownerAddresses ?? []).ToList();
        var text = ExtractionPrompt.TrimBody(message.Body, int.MaxValue);
        if (AddressedLines.ForwardStart().Match(text) is { Success: true } forward)
            text = text[..forward.Index];
        var lines = AddressedLines.JoinMentionLines(text.Split('\n'));

        var parts = new List<Part>();
        var current = new StringBuilder();
        string? to = null, salutationRecipient = null;
        bool isGroup = false, salutationIsGroup = false, seenNonEmpty = false;

        foreach (var line in lines)
        {
            if (line.Trim().Length == 0) { Flush(null, false); continue; }

            if (TryStandaloneGreeting(line, !seenNonEmpty, recipients, owners, addrs, out var greetRec, out var greetGrp))
            {
                Flush(greetRec, greetGrp);
                salutationRecipient = greetRec;
                salutationIsGroup = greetGrp;
                current.Append(line).Append('\n');
                seenNonEmpty = true;
                continue;
            }

            seenNonEmpty = true;
            if ((to is not null || isGroup) && AddressedLines.SentenceEnd().IsMatch(current.ToString()))
                Flush(null, false);

            var found = Find(line, recipients, owners, addrs);
            if (found.Count == 0)
            {
                if (current.Length == 0 && to is null && !isGroup && (salutationRecipient is not null || salutationIsGroup))
                    (to, isGroup) = (salutationRecipient, salutationIsGroup);
                current.Append(line).Append('\n');
                continue;
            }

            var at = 0;
            foreach (var (index, rec, grp) in found)
            {
                current.Append(line[at..index]);
                if (salutationRecipient is not null && (grp || (rec is not null && RecipientKey(rec) != RecipientKey(salutationRecipient))))
                    (salutationRecipient, salutationIsGroup) = (null, false);
                Flush(rec, grp);
                at = index;
            }
            current.Append(line[at..]).Append('\n');
        }

        Flush(null, false);
        return parts;

        void Flush(string? nextRecipient, bool nextGroup)
        {
            var done = current.ToString().Trim();
            if (done.Length > 0) parts.Add(new Part(done, to, isGroup));
            current.Clear();
            (to, isGroup) = (nextRecipient, nextGroup);
        }
    }

    /// <summary>One concise line naming the explicitly addressed To/Cc recipient(s) in <paramref name="message"/>,
    /// or null when nobody is explicitly addressed.</summary>
    public static string? Hint(
        SourceMessage message, IEnumerable<string>? ownerNames = null, IEnumerable<string>? ownerAddresses = null)
    {
        if (message.Kind != SourceKind.Sent) return null;
        var owners = (ownerNames ?? []).ToList();
        var addrs = (ownerAddresses ?? []).ToList();
        var recipients = message.To.Concat(message.Cc).Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
        var addressed = Read(message, owners, addrs)
            .Select(p => p.Recipient).OfType<string>()
            .DistinctBy(RecipientKey, StringComparer.Ordinal).Take(6)
            .Select(r => FormatHintRecipient(r, recipients, owners, addrs))
            .Where(r => r.Length > 0)
            .ToList();
        return addressed.Count == 0 ? null : "Explicitly addressed in message: " + string.Join(", ", addressed);
    }

    /// <summary>Inserts <see cref="Hint"/> just before <see cref="ExtractionPrompt.FenceOpen"/> on a
    /// <see cref="SourceKind.Sent"/> request. Other requests, or messages with no explicit addressee, come back
    /// unchanged.</summary>
    public static GenerationRequest WithHint(GenerationRequest request, SourceMessage message, ExtractorOptions options)
    {
        if (message.Kind != SourceKind.Sent) return request;
        var fence = request.User.IndexOf(ExtractionPrompt.FenceOpen + "\n", StringComparison.Ordinal);
        if (fence < 0) return request;
        var ownerNames = (options.OwnerAliases ?? []).Append(options.OwnerName);
        if (Hint(message, ownerNames, options.OwnerAddresses) is not { } hint) return request;
        return request with { User = request.User.Insert(fence, Sanitize(hint) + "\n") };
    }

    /// <summary>
    /// Verifies each extracted sent-mail ask against the body's explicit addressees. When the matching part (or the
    /// whole message, if only one recipient is unambiguously addressed and there is no group greeting) addresses a
    /// specific To/Cc recipient <c>X</c>, and the ask was attributed to a different recipient (or left blank/ambiguous),
    /// overrides <see cref="ExtractedAsk.AskedOf"/> to <c>X</c>'s display name (or address when needed to stay unique).
    /// Leaves genuinely ambiguous asks untouched.
    /// </summary>
    public static IReadOnlyList<ExtractedAsk> GroundAskedOf(
        IReadOnlyList<ExtractedAsk> asks, SourceMessage message,
        IEnumerable<string>? ownerNames = null, IEnumerable<string>? ownerAddresses = null)
    {
        if (asks.Count == 0 || message.Kind != SourceKind.Sent) return asks;

        var owners = (ownerNames ?? []).ToList();
        var addrs = (ownerAddresses ?? []).ToList();
        var parts = Read(message, owners, addrs);
        var addressed = parts.Select(p => p.Recipient).OfType<string>()
            .DistinctBy(RecipientKey, StringComparer.Ordinal).ToList();
        if (addressed.Count == 0) return asks;

        var hasGroup = parts.Any(p => p.IsGroup);
        var recipients = message.To.Concat(message.Cc).ToList();
        var result = new List<ExtractedAsk>(asks.Count);

        foreach (var ask in asks)
        {
            var target = MatchPartRecipient(ask.Summary, parts, addressed, hasGroup);
            if (target is null) { result.Add(ask); continue; }

            var current = string.IsNullOrWhiteSpace(ask.AskedOf)
                ? null : AskedOfMatch.Recipient(ask.AskedOf, recipients, owners, addrs);
            if (current is not null && RecipientKey(current) == RecipientKey(target))
            {
                result.Add(ask);
                continue;
            }
            result.Add(ask with { AskedOf = FormatAskedOf(target, recipients, owners, addrs) });
        }

        return result;
    }

    private static string? MatchPartRecipient(string? summary, IReadOnlyList<Part> parts, List<string> addressed, bool hasGroup)
    {
        var summaryWords = AddressedLines.Words(summary ?? "");
        if (summaryWords.Count > 0)
        {
            var scored = parts.Select(p => (Part: p, Score: AddressedLines.Words(p.Text).Intersect(summaryWords).Count()))
                .OrderByDescending(s => s.Score).ToList();
            var best = scored[0].Score;
            if (best > 0)
            {
                var top = scored.Where(s => s.Score == best).ToList();
                if (top.Any(s => s.Part.Recipient is null || s.Part.IsGroup)) return null;
                if (top.Select(s => RecipientKey(s.Part.Recipient!)).Distinct(StringComparer.Ordinal).Count() > 1) return null;
                var second = scored.FirstOrDefault(s => s.Score < best).Score;
                return best >= Math.Min(2, summaryWords.Count) || second == 0 || (addressed.Count == 1 && !hasGroup)
                    ? top[0].Part.Recipient : null;
            }
        }
        return addressed.Count == 1 && !hasGroup ? addressed[0] : null;
    }

    private static string FormatAskedOf(string recipient, List<string> recipients, List<string> owners, List<string> addrs)
    {
        var display = AskedOfMatch.DisplayName(recipient).Trim();
        if (display.Length > 0
            && AskedOfMatch.Recipient(display, recipients, owners, addrs) is { } resolved
            && RecipientKey(resolved) == RecipientKey(recipient))
            return display;
        return AskedOfMatch.Address(recipient) is { Length: > 0 } addr ? addr : recipient.Trim();
    }

    private static bool TryStandaloneGreeting(
        string line, bool allowBare, List<string> recipients, List<string> owners, List<string> addrs,
        out string? recipient, out bool isGroup)
    {
        recipient = null;
        isGroup = false;
        var m = StandaloneGreeting().Match(line);
        if (!m.Success && allowBare) m = BareSalutation().Match(line);
        if (!m.Success) return false;
        var raw = m.Groups["n"].Value.Trim().TrimStart('@').Trim();
        return TryResolveTarget(raw, recipients, owners, addrs, out recipient, out isGroup);
    }

    private static List<(int Index, string? Recipient, bool IsGroup)> Find(
        string line, List<string> recipients, List<string> owners, List<string> addrs)
    {
        var found = new List<(int Index, int End, string? Recipient, bool IsGroup)>();

        var mentions = AddressedLines.Mentions(line);
        for (int i = 0, next; i < mentions.Count; i = next)
        {
            for (next = i + 1; next < mentions.Count && AddressedLines.Connectors().IsMatch(line[mentions[next - 1].End..mentions[next].Index]);)
                next++;
            var (first, last) = (mentions[i], mentions[next - 1]);
            if (!SentenceStart().IsMatch(line[..first.Index]) && !AddressedLines.RequestAfter().IsMatch(line[last.End..]))
                continue;
            if (next - i > 1 || AddressedLines.NameBefore().IsMatch(line[..first.Index]) || AddressedLines.NameAfter().IsMatch(line[last.End..]))
                found.Add((first.Index, last.End, null, true));
            else if (TryResolveTarget(first.Name, recipients, owners, addrs, out var rec, out var grp))
                found.Add((first.Index, last.End, rec, grp));
        }

        if (InlineGreeting().Match(line) is { Success: true } g && !g.Groups["n"].Value.TrimStart().StartsWith('@')
            && TryResolveTarget(g.Groups["n"].Value.Trim(), recipients, owners, addrs, out var gRec, out var gGrp))
        {
            var gEnd = g.Index + g.Length;
            while (gRec is not null || gGrp)
            {
                if (NextGreetingRecipient().Match(line, gEnd) is not { Success: true } next
                    || next.Index != gEnd)
                    break;
                var nextName = next.Groups["n"].Value.TrimStart('@').Trim();
                if (!IsGroupWord(nextName)
                    && (nextName.Length == 0 || !char.IsUpper(nextName[0]) || StartsWithNotAName(nextName)
                        || AskedOfMatch.Recipient(nextName, recipients, owners, addrs) is null))
                    break;
                (gRec, gGrp) = (null, true);
                gEnd = next.Index + next.Length;
            }
            found.RemoveAll(f => f.Index >= g.Index && f.Index < gEnd);
            found.Add((g.Index, gEnd, gRec, gGrp));
        }

        foreach (Match m in ListOpener().Matches(line))
        {
            var names = m.Groups["n"].Captures.Select(c => c.Value.TrimStart('@').Trim()).ToList();
            if (names.Count < 2 || names.Any(n => !IsGroupWord(n) && StartsWithNotAName(n))) continue;
            if (!names.Any(n => IsGroupWord(n) || AskedOfMatch.Recipient(n, recipients, owners, addrs) is not null)) continue;
            found.RemoveAll(f => f.Index >= m.Index && f.Index < m.Index + m.Length);
            found.Add((m.Index, m.Index + m.Length, null, true));
        }

        foreach (Match m in Opener().Matches(line))
        {
            if (found.Any(f => m.Index >= f.Index && m.Index < f.End)) continue;
            var name = m.Groups["n"].Value.Trim();
            if (IsGroupWord(name)) { found.Add((m.Index, m.Index + m.Length, null, true)); continue; }
            if (StartsWithNotAName(name)) continue;
            if (AskedOfMatch.Recipient(name, recipients, owners, addrs) is { } rec)
                found.Add((m.Index, m.Index + m.Length, rec, false));
        }

        return found.OrderBy(f => f.Index).Select(f => (f.Index, f.Recipient, f.IsGroup)).ToList();
    }

    private static bool TryResolveTarget(
        string raw, List<string> recipients, List<string> owners, List<string> addrs, out string? recipient, out bool isGroup)
    {
        (recipient, isGroup) = (null, false);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (IsGroupWord(raw)) { isGroup = true; return true; }
        if (StartsWithNotAName(raw)) return false;
        if (!ExplicitConjunction().IsMatch(raw) && AskedOfMatch.Recipient(raw, recipients, owners, addrs) is { } match)
        {
            recipient = match;
            return true;
        }
        var segments = MultiNameSep().Split(raw).Select(s => s.Trim().TrimStart('@').Trim()).Where(s => s.Length > 0).ToList();
        if (segments.Count >= 2 && segments.All(s => IsGroupWord(s)
            || (!StartsWithNotAName(s) && AskedOfMatch.Recipient(s, recipients, owners, addrs) is not null)))
        {
            isGroup = true;
            return true;
        }
        return false;
    }

    private static bool IsGroupWord(string name)
    {
        var words = AddressedLines.Fold(name).Split([' ', ',', '.', '@', '!'], StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 1 && AddressedLines.Groups.Contains(words[0]);
    }

    private static bool StartsWithNotAName(string name) =>
        name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() is not { } first
        || AddressedLines.NotAName.Contains(AddressedLines.Fold(first)) || AddressedLines.Fold(first) == "best";

    private static string RecipientKey(string r) =>
        AskedOfMatch.Address(r) is { Length: > 0 } addr
            ? "a:" + addr
            : "n:" + string.Join(' ', AskedOfMatch.NameTokens(r).Order(StringComparer.Ordinal));

    private static string FormatHintRecipient(string recipient, List<string> recipients, List<string> owners, List<string> addrs)
    {
        var formatted = FormatAskedOf(recipient, recipients, owners, addrs);
        var safe = Sanitize(formatted);
        var sb = new StringBuilder(safe.Length);
        foreach (var ch in safe)
            sb.Append(ch is '"' or '\'' or '`' or ':' || char.IsControl(ch) ? ' ' : ch);
        var collapsed = string.Join(' ', sb.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return Cut(collapsed, 60);
    }

    private static string Sanitize(string text) => FenceMarker().Replace(ExtractionPrompt.Neutralize(OneLine(text)), "[removed]");
    private static string OneLine(string s) => s.Replace('\r', ' ').Replace('\n', ' ');
    private static string Cut(string s, int max)
    {
        if (s.Length <= max) return s;
        var cut = char.IsHighSurrogate(s[max - 1]) ? max - 1 : max;
        return s[..cut].TrimEnd();
    }

    [GeneratedRegex(@"(^|\n|[.;!?]\s+|[-—–]\s+)\s*((?i:hi|hello|hey|dear)\s+)?$")]
    private static partial Regex SentenceStart();

    [GeneratedRegex(@"^\s*(?i:hi|hello|hey|dear)\s+(?<n>[^.!?\n]+?)\s*[,:!—–-]?\s*$")]
    private static partial Regex StandaloneGreeting();

    [GeneratedRegex(@"^\s*(?<n>\p{Lu}[\p{L}\p{M}'’-]+(?:\s+\p{Lu}[\p{L}\p{M}'’-]+){0,2})\s*[,:]\s*$")]
    private static partial Regex BareSalutation();

    [GeneratedRegex(@"^\s*(?i:hi|hello|hey|dear)\s+(?<n>[^,:\n—–-]+?)\s*(?:[,:]|\s[-—–])\s*(?=\S)")]
    private static partial Regex InlineGreeting();

    [GeneratedRegex(@"(?<=^\s*|[.;!?]\s+|[-—–]\s+)(?<n>\p{Lu}[\p{L}\p{M}'’-]+(?:\s+\p{Lu}[\p{L}\p{M}'’-]+){0,2})\s*(?:[,:]|\s[-—–])\s*(?=\S)")]
    private static partial Regex Opener();

    [GeneratedRegex(@"(?<=^\s*|[.;!?]\s+|[-—–]\s+)(?<n>@?\p{Lu}[\p{L}\p{M}'’-]*(?: \p{Lu}[\p{L}\p{M}'’-]*){0,2})(?:\s*,\s*(?:(?i:and|und)\s+|&\s*)?|\s*[&/+]\s*|\s+(?i:and|und)\s+)(?<n>@?\p{Lu}[\p{L}\p{M}'’-]*(?: \p{Lu}[\p{L}\p{M}'’-]*){0,2})(?:(?:\s*,\s*(?:(?i:and|und)\s+|&\s*)?|\s*[&/+]\s*|\s+(?i:and|und)\s+)(?<n>@?\p{Lu}[\p{L}\p{M}'’-]*(?: \p{Lu}[\p{L}\p{M}'’-]*){0,2}))*\s*(?:[,:]|\s[-—–])\s*(?=\S)")]
    private static partial Regex ListOpener();

    [GeneratedRegex(@"(?:\s+(?i:and|or|und|oder)\s+|\s*[&/+]\s*)")]
    private static partial Regex ExplicitConjunction();

    [GeneratedRegex(@"\s*,\s*(?:(?i:and|or|und|oder)\s+|&\s*)?|\s+(?i:and|or|und|oder)\s+|\s*[&/+]\s*")]
    private static partial Regex MultiNameSep();

    [GeneratedRegex(@"(?:(?i:and|or|und|oder)\s+|&\s*)?(?<n>@?\p{Lu}[\p{L}\p{M}'’-]*(?: \p{Lu}[\p{L}\p{M}'’-]*){0,2}|@?\p{Ll}[\p{L}\p{M}'’-]*)\s*(?:[,:]|\s[-—–])\s*(?=\S)")]
    private static partial Regex NextGreetingRecipient();

    [GeneratedRegex(@"<<<\s*MESSAGE|MESSAGE\s*>>>", RegexOptions.IgnoreCase)]
    private static partial Regex FenceMarker();
}
