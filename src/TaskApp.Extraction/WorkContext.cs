using System.Text;
using System.Text.RegularExpressions;
using TaskApp.Core;

namespace TaskApp.Extraction;

/// <summary>A single work-memory note eligible for prompt injection.</summary>
/// <param name="Text">Compact, human-readable text describing the note.</param>
/// <param name="Confirmed">True when written by the owner or pinned by the owner.</param>
/// <param name="MatchKey">Optional text used to match against the current message (defaults to <paramref name="Text"/>).</param>
public sealed record WorkContextNote(string Text, bool Confirmed, string? MatchKey = null);

/// <summary>An internal acronym or domain term and its meaning.</summary>
public sealed record WorkContextTerm(string Name, string Gloss, bool Confirmed);

/// <summary>
/// Deterministic, token-budgeted snapshot of the owner's work memory for local Qwen prompts
/// (ask extraction, email preview summaries, and task category classification).
/// Outbound reply drafts (<see cref="DraftReplyPrompt"/>) never receive this context.
/// </summary>
public sealed partial record WorkContext(
    string? Role = null,
    IReadOnlyList<WorkContextNote>? UsuallyMine = null,
    IReadOnlyList<WorkContextNote>? UsuallyNotMine = null,
    IReadOnlyList<WorkContextTerm>? Terms = null,
    IReadOnlyList<WorkContextNote>? EffortFacts = null)
{
    /// <summary>Total character budget (~150 tokens) for the fenced extraction work-context block.</summary>
    public const int ExtractionMaxChars = 600;

    /// <summary>Character budget (~40 tokens) for compact Role + matched Terms in mail summaries.</summary>
    public const int SummaryMaxChars = 160;

    /// <summary>Character budget (~40 tokens) for compact Role + matched Terms in task categorization.</summary>
    public const int CategoryMaxChars = 160;

    public const string FenceOpen = "<<<WORK_CONTEXT";
    public const string FenceClose = "WORK_CONTEXT>>>";

    private const int MaxRoleChars = 140;
    private const int MaxNoteChars = 90;
    private const int MaxTermChars = 80;

    public static readonly WorkContext Empty = new();

    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Role)
        && (UsuallyMine is null || UsuallyMine.Count == 0)
        && (UsuallyNotMine is null || UsuallyNotMine.Count == 0)
        && (Terms is null || Terms.Count == 0)
        && (EffortFacts is null || EffortFacts.Count == 0);

    /// <summary>Builds a <see cref="WorkContext"/> from the active notes in <paramref name="store"/>.</summary>
    public static WorkContext From(MemoryStore store) => From(store.List());

    /// <summary>
    /// Builds a <see cref="WorkContext"/> from memory entries, enforcing provenance rules:
    /// owner-written and pinned notes always come first and override conflicting auto-learned notes;
    /// unconfirmed auto-learned <see cref="MemoryKind.NotMine"/> notes are never included.
    /// </summary>
    public static WorkContext From(IReadOnlyList<MemoryEntry> entries)
    {
        if (entries is null || entries.Count == 0) return Empty;

        var ordered = entries
            .OrderBy(e => e.Note.Origin == MemoryOrigin.Owner ? 0 : e.Note.Pinned ? 1 : 2)
            .ThenByDescending(e => e.Note.Strength)
            .ThenByDescending(e => e.Note.ConfirmedAt)
            .ToList();

        string? role = null;
        var notMine = new List<WorkContextNote>();
        var notMineWordSets = new List<HashSet<string>>();
        var seenNotMine = new HashSet<string>(StringComparer.Ordinal);

        // Pass 1: Role + confirmed NotMine (so confirmed NotMine can suppress conflicting auto-learned Work notes).
        foreach (var entry in ordered)
        {
            var note = entry.Note;
            var confirmed = note.Origin == MemoryOrigin.Owner || note.Pinned;
            switch (note.Fields.Kind)
            {
                case MemoryKind.Role when role is null && confirmed && !string.IsNullOrWhiteSpace(note.Fields.Text):
                    role = Clean(note.Fields.Text, MaxRoleChars);
                    break;

                case MemoryKind.NotMine when confirmed && !string.IsNullOrWhiteSpace(note.Fields.Topic):
                    var topic = Clean(note.Fields.Topic, MaxNoteChars);
                    if (topic.Length == 0) break;
                    var words = MemoryText.FoldedWords(topic);
                    if (words.Count == 0) break;
                    var key = string.Join(' ', words);
                    if (seenNotMine.Add(key))
                    {
                        notMine.Add(new WorkContextNote(topic, Confirmed: true, MatchKey: topic));
                        notMineWordSets.Add(words.ToHashSet(StringComparer.Ordinal));
                    }
                    break;
            }
        }

        var mine = new List<WorkContextNote>();
        var seenMine = new HashSet<string>(StringComparer.Ordinal);
        var terms = new List<WorkContextTerm>();
        var seenTerms = new HashSet<string>(StringComparer.Ordinal);
        var efforts = new List<WorkContextNote>();
        var seenEfforts = new HashSet<string>(StringComparer.Ordinal);

        // Pass 2: Work / Person, Terms, and EffortFacts.
        foreach (var entry in ordered)
        {
            var note = entry.Note;
            var confirmed = note.Origin == MemoryOrigin.Owner || note.Pinned;
            switch (note.Fields.Kind)
            {
                case MemoryKind.Work when !string.IsNullOrWhiteSpace(note.Fields.Topic):
                {
                    var topic = Clean(note.Fields.Topic, MaxNoteChars);
                    if (topic.Length == 0) break;
                    var words = MemoryText.FoldedWords(topic);
                    if (words.Count == 0) break;
                    if (!confirmed && ConflictsWith(words, notMineWordSets)) break;
                    var key = string.Join(' ', words);
                    if (!seenMine.Add(key)) break;
                    var effort = ExtractUsualEffort(entry.Sentence);
                    var text = effort is null ? topic : Clamp($"{topic} (usually {effort})", MaxNoteChars);
                    mine.Add(new WorkContextNote(text, confirmed, MatchKey: topic));
                    break;
                }

                case MemoryKind.Person when !string.IsNullOrWhiteSpace(note.Fields.Topic):
                {
                    var sentence = Clean(entry.Sentence.TrimEnd('.'), MaxNoteChars);
                    if (sentence.Length == 0) break;
                    var topicWords = MemoryText.FoldedWords(note.Fields.Topic);
                    if (!confirmed && topicWords.Count > 0 && ConflictsWith(topicWords, notMineWordSets)) break;
                    var key = string.Join(' ', MemoryText.FoldedWords(sentence));
                    if (key.Length == 0 || !seenMine.Add(key)) break;
                    mine.Add(new WorkContextNote(sentence, confirmed, MatchKey: sentence));
                    break;
                }

                case MemoryKind.Term when !string.IsNullOrWhiteSpace(note.Fields.Name) && !string.IsNullOrWhiteSpace(note.Fields.Gloss):
                {
                    var name = Clean(note.Fields.Name, 40);
                    var gloss = Clean(note.Fields.Gloss, MaxTermChars);
                    if (name.Length == 0 || gloss.Length == 0) break;
                    var key = string.Join(' ', MemoryText.Tokens(name));
                    if (key.Length == 0 || !seenTerms.Add(key)) break;
                    terms.Add(new WorkContextTerm(name, gloss, confirmed));
                    break;
                }

                case MemoryKind.EffortFact when !string.IsNullOrWhiteSpace(note.Fields.Topic):
                {
                    var topic = Clean(note.Fields.Topic, 50);
                    if (topic.Length == 0) break;
                    var key = string.Join(' ', MemoryText.FoldedWords(topic));
                    if (key.Length == 0 || !seenEfforts.Add(key)) break;
                    var effort = ExtractUsualEffort(entry.Sentence);
                    var text = effort is null ? Clean(entry.Sentence.TrimEnd('.'), MaxNoteChars) : Clamp($"{topic} (usually {effort})", MaxNoteChars);
                    if (text.Length > 0)
                        efforts.Add(new WorkContextNote(text, confirmed, MatchKey: topic));
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(role) && mine.Count == 0 && notMine.Count == 0 && terms.Count == 0 && efforts.Count == 0)
            return Empty;

        return new WorkContext(role, mine, notMine, terms, efforts);
    }

    /// <summary>
    /// Formats the fenced extraction work-context block for one message, capped strictly at <paramref name="maxChars"/>.
    /// Returns null when there is no relevant context to inject.
    /// </summary>
    public string? FormatForExtraction(string ownerName, string? subject, string? sender, string? body, int maxChars = ExtractionMaxChars)
    {
        if (IsEmpty || maxChars <= 0) return null;

        var owner = Clean(ownerName, ExtractionPrompt.MaxOwnerNameChars);
        if (owner.Length == 0) owner = "the owner";

        var messageText = JoinNonEmpty(subject, body);
        var matchText = JoinNonEmpty(sender, subject, body);
        var messageWords = MemoryText.FoldedWords(matchText).ToHashSet(StringComparer.Ordinal);

        var header = $"{FenceOpen}\nAbout {owner}:\n";
        var footer = $"Use this context to judge ambiguous asks and effort, but an explicit direct request to {owner} still counts as an ask.\n{FenceClose}";
        var available = maxChars - header.Length - footer.Length;
        if (available < 24) return null;

        var lines = new List<string>();
        var remaining = available;

        // 1. Role (1 line, always included if set).
        var cleanRole = Clean(Role, Math.Min(MaxRoleChars, Math.Max(0, remaining - "Role: \n".Length)));
        if (cleanRole.Length > 0)
        {
            var line = $"Role: {cleanRole}\n";
            if (line.Length <= remaining)
            {
                lines.Add(line);
                remaining -= line.Length;
            }
        }

        // Prepare candidate lists so we can budget fairly across sections.
        var matchedTerms = MatchTerms(Terms, messageText);
        var confirmedNotMine = (UsuallyNotMine ?? [])
            .Where(n => n.Confirmed && !string.IsNullOrWhiteSpace(n.Text))
            .OrderByDescending(n => MatchesWords(n, messageWords))
            .ToList();
        var mineOrdered = (UsuallyMine ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n.Text))
            .OrderByDescending(n => n.Confirmed)
            .ThenByDescending(n => MatchesWords(n, messageWords))
            .ToList();
        var matchedEfforts = (EffortFacts ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n.Text) && MatchesWords(n, messageWords))
            .OrderByDescending(n => n.Confirmed)
            .ToList();

        // Reserve room for UsuallyNotMine and matched Terms so a long UsuallyMine list never starves them.
        var reserveForNotMine = confirmedNotMine.Count > 0 ? Math.Min(110, remaining / 3) : 0;
        var reserveForTerms = matchedTerms.Count > 0 ? Math.Min(110, remaining / 3) : 0;

        // 2. UsuallyMine (owner/pinned first, matched first, then remaining up to budget).
        if (mineOrdered.Count > 0 && remaining > 24)
        {
            var mineBudget = Math.Min(remaining, Math.Max(40, remaining - reserveForNotMine - reserveForTerms));
            var line = BuildListLine($"Usually {owner}'s work: ", mineOrdered.Select(n => Clean(n.Text, MaxNoteChars)), mineBudget, maxItems: 5);
            if (line is not null && line.Length <= remaining)
            {
                lines.Add(line);
                remaining -= line.Length;
            }
        }

        // 3. UsuallyNotMine (confirmed only, matched first, then remaining up to budget).
        if (confirmedNotMine.Count > 0 && remaining > 24)
        {
            var notMineBudget = Math.Min(remaining, Math.Max(40, remaining - reserveForTerms));
            var line = BuildListLine($"Usually not {owner}'s work: ", confirmedNotMine.Select(n => Clean(n.Text, MaxNoteChars)), notMineBudget, maxItems: 4);
            if (line is not null && line.Length <= remaining)
            {
                lines.Add(line);
                remaining -= line.Length;
            }
        }

        // 4. Terms (ONLY terms appearing in the message subject/body).
        if (matchedTerms.Count > 0 && remaining > 16)
        {
            var line = BuildListLine("Terms: ", matchedTerms.Select(t => Clamp($"{Clean(t.Name, 40)} = {Clean(t.Gloss, MaxTermChars)}", MaxTermChars)), remaining, maxItems: 4);
            if (line is not null && line.Length <= remaining)
            {
                lines.Add(line);
                remaining -= line.Length;
            }
        }

        // 5. EffortFacts (ONLY matched to message, if budget remains).
        if (matchedEfforts.Count > 0 && remaining > 20)
        {
            var line = BuildListLine("Effort: ", matchedEfforts.Select(n => Clean(n.Text, MaxNoteChars)), remaining, maxItems: 3);
            if (line is not null && line.Length <= remaining)
            {
                lines.Add(line);
                remaining -= line.Length;
            }
        }

        if (lines.Count == 0) return null;

        var sb = new StringBuilder(maxChars);
        sb.Append(header);
        foreach (var line in lines) sb.Append(line);
        sb.Append(footer);
        return sb.ToString();
    }

    /// <summary>
    /// Formats a compact Role + message-matched Terms snippet (~40 tokens max) for mail summaries or task categorization.
    /// Returns null when neither Role nor any matched Term is present.
    /// </summary>
    public string? FormatCompact(string? text, int maxChars)
    {
        if (IsEmpty || maxChars <= 0) return null;

        var matchedTerms = MatchTerms(Terms, text ?? string.Empty);
        var parts = new List<string>();
        var remaining = maxChars;

        const string rolePrefix = "Role: ";
        var roleLimit = (matchedTerms.Count > 0 ? Math.Min(80, maxChars / 2) : maxChars) - rolePrefix.Length;
        var cleanRole = roleLimit > 0 ? Clean(Role, roleLimit) : string.Empty;
        if (cleanRole.Length > 0)
        {
            var rolePart = $"{rolePrefix}{cleanRole}";
            if (rolePart.Length <= remaining)
            {
                parts.Add(rolePart);
                remaining -= rolePart.Length;
            }
        }

        if (matchedTerms.Count > 0)
        {
            var sep = parts.Count > 0 ? "; " : "";
            var budget = remaining - sep.Length;
            if (budget > 12)
            {
                var termLine = BuildInlineList("Terms: ", matchedTerms.Select(t => Clamp($"{Clean(t.Name, 32)} = {Clean(t.Gloss, 60)}", 72)), budget, maxItems: 3);
                if (termLine is not null)
                    parts.Add(termLine);
            }
        }

        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    private static List<WorkContextTerm> MatchTerms(IReadOnlyList<WorkContextTerm>? terms, string messageText)
    {
        if (terms is null || terms.Count == 0 || string.IsNullOrWhiteSpace(messageText)) return [];
        var matched = new List<WorkContextTerm>();
        foreach (var term in terms.OrderByDescending(t => t.Confirmed))
        {
            var name = term.Name?.Trim();
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(term.Gloss)) continue;
            if (TermAppearsIn(name, messageText))
                matched.Add(term);
        }
        return matched;
    }

    internal static bool TermAppearsIn(string termName, string text)
    {
        if (string.IsNullOrWhiteSpace(termName) || string.IsNullOrWhiteSpace(text)) return false;
        var pattern = $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(termName.Trim())}(?![\p{{L}}\p{{N}}])";
        return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static bool MatchesWords(WorkContextNote note, HashSet<string> messageWords)
    {
        if (messageWords.Count == 0) return false;
        var words = MemoryText.FoldedWords(note.MatchKey ?? note.Text);
        return words.Count > 0 && words.Any(messageWords.Contains);
    }

    private static bool ConflictsWith(IReadOnlyList<string> words, List<HashSet<string>> notMineSets)
    {
        if (notMineSets.Count == 0) return false;
        var set = words.ToHashSet(StringComparer.Ordinal);
        return notMineSets.Any(nm => nm.IsSubsetOf(set) || set.IsSubsetOf(nm));
    }

    private static string? BuildListLine(string prefix, IEnumerable<string> items, int budget, int maxItems)
    {
        var body = BuildInlineList(prefix, items, budget - 1, maxItems); // -1 for trailing '\n'
        return body is null ? null : body + "\n";
    }

    private static string? BuildInlineList(string prefix, IEnumerable<string> items, int budget, int maxItems)
    {
        if (budget <= prefix.Length) return null;
        var sb = new StringBuilder(prefix);
        var count = 0;
        foreach (var raw in items)
        {
            if (count >= maxItems) break;
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var sep = count > 0 ? "; " : "";
            var needed = sep.Length + raw.Length;
            if (sb.Length + needed <= budget)
            {
                sb.Append(sep).Append(raw);
                count++;
            }
            else if (count == 0)
            {
                var room = budget - sb.Length;
                if (room >= 12)
                {
                    sb.Append(Clamp(raw, room));
                    count++;
                }
                break;
            }
            else
            {
                break;
            }
        }
        return count > 0 ? sb.ToString() : null;
    }

    private static string? ExtractUsualEffort(string? sentence)
    {
        if (string.IsNullOrWhiteSpace(sentence)) return null;
        var m = UsualEffort().Match(sentence);
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
    }

    private static string JoinNonEmpty(params string?[] parts) =>
        string.Join('\n', parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    internal static string Clean(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text) || maxChars <= 0) return string.Empty;
        var safe = AnyFenceMarker().Replace(ExtractionPrompt.Neutralize(text), "[removed]");
        var sb = new StringBuilder(safe.Length);
        foreach (var ch in safe) sb.Append(char.IsControl(ch) ? ' ' : ch);
        safe = string.Join(' ', sb.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();
        return safe.Length <= maxChars ? safe : Clamp(safe, maxChars);
    }

    private static string Clamp(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        if (maxChars <= 1) return text[..Math.Max(0, maxChars)];
        var end = maxChars - 1;
        if (end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
        var space = text.LastIndexOf(' ', end);
        var cut = space > maxChars / 2 ? space : end;
        if (cut > 0 && cut < text.Length && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut].TrimEnd('.', ',', ';', ':', '-', ' ') + "…";
    }

    [GeneratedRegex(@"usually\s+(quick|medium|large)\b", RegexOptions.IgnoreCase)]
    private static partial Regex UsualEffort();

    [GeneratedRegex(@"<<<\s*(?:MESSAGE|EMAIL|TASKS|WORK_CONTEXT)|(?:MESSAGE|EMAIL|TASKS|WORK_CONTEXT)\s*>>>", RegexOptions.IgnoreCase)]
    private static partial Regex AnyFenceMarker();
}
