using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TaskApp.Core;

namespace TaskApp.Extraction;

/// <summary>
/// Who each part of a received mail is addressed to, when it names someone: an Outlook @-mention ("@Reyes, Ana",
/// "@Ana Reyes", "@Ana") or a "Daniel, could you …" opener. Pure text work, no model. The prompt uses it to tell the
/// model which named person is the owner (<see cref="Hint"/>); after the model answers, <see cref="ForSomeoneElse"/>
/// drops an ask taken from a part addressed to someone else.
/// A wrong drop silently loses the owner's own task, so a name is "someone else" only when none of its words could be
/// the owner's (same word, a nickname that starts the same, or the initials in an address like "na.haddad@"). Anything
/// in between is <see cref="Match.Unknown"/> and never drops an ask.
/// </summary>
public static partial class AddressedLines
{
    public enum Match { Owner, SomeoneElse, Unknown, Group }

    /// <summary>The person a part is addressed to, as written (without the "@").</summary>
    public sealed record Addressee(string Name, bool Mention, Match Match)
    {
        public bool IsOwner => Match == Match.Owner;
        public bool IsGroup => Match == Match.Group;
        public bool IsSomeoneElse => Match == Match.SomeoneElse;

        /// <summary>As the mail wrote it: "@Reyes, Ana" or "Daniel,".</summary>
        public string Written => Mention ? "@" + Name : Name + ",";
    }

    /// <summary>A run of text up to a blank line or the next addressee; <see cref="To"/> is null when it names nobody.</summary>
    public sealed record Part(string Text, Addressee? To);

    /// <summary>The text cut into parts. Owner names are the owner's name, aliases and address names; with none (or
    /// only the default "the owner") nothing can be told apart and every part comes back unaddressed. Quoted history
    /// and anything below a forward header are left out. <paramref name="people"/> are the mail's To and Cc entries
    /// (display names or addresses): an opener like "Daniel, could you" names someone else only when its words are one
    /// of them or a name @-mentioned in the mail, so "Monday, could you" or "Actually, could you" stays unknown.
    /// A part ends after an addressed line that finishes its sentence: the next line ("Also, please send the agenda")
    /// names nobody unless it names someone itself. It also ends at a line that opens with the owner's name or a group
    /// ("Alex - review the deck" under "@Daniel - send the list", with no full stops); that line is left unaddressed,
    /// which keeps its ask and adds nothing to the <see cref="Hint"/>.</summary>
    public static IReadOnlyList<Part> Read(string body, IEnumerable<string> ownerNames, IEnumerable<string>? people = null)
    {
        var owners = OwnerTokens(ownerNames);
        var text = ExtractionPrompt.TrimBody(body, int.MaxValue);
        if (ForwardStart().Match(text) is { Success: true } forward)
            text = text[..forward.Index];
        var lines = JoinMentionLines(text.Split('\n'));
        var known = OwnerTokens((people ?? []).Select(p => p.Contains('@') ? AddressName(p) : p)
            .Concat(lines.SelectMany(l => MentionAt().Matches(l).Select(m => MentionName(l, m.Index + 1).Name))));

        var parts = new List<Part>();
        var current = new StringBuilder();
        Addressee? to = null;
        foreach (var line in lines)
        {
            if (line.Trim().Length == 0)
            {
                Flush(null);
                continue;
            }
            if (to is not null && (SentenceEnd().IsMatch(current.ToString()) || OpensWithOwner(line, owners)))
                Flush(null);
            var at = 0;
            foreach (var (index, addressee) in owners.Count > 0 ? Find(line, owners, known) : [])
            {
                current.Append(line[at..index]);
                Flush(addressee);
                at = index;
            }
            current.Append(line[at..]).Append('\n');
        }
        Flush(null);
        return parts;

        void Flush(Addressee? next)
        {
            var done = current.ToString().Trim();
            if (done.Length > 0)
                parts.Add(new Part(done, to));
            current.Clear();
            to = next;
        }
    }

    /// <summary>
    /// One line for the user turn, outside the message fence, naming which addressee is the owner and which are
    /// other people; null unless parts name both the owner and someone else (so most messages get the same prompt). The
    /// names come from the mail, so only name words reach this line (letters, apostrophes, hyphens, at most 4 words
    /// and 40 characters each).
    /// </summary>
    public static string? Hint(IReadOnlyList<Part> parts, string owner)
    {
        var addressees = parts.Select(p => p.To).OfType<Addressee>().Where(a => a.IsOwner || a.IsSomeoneElse)
            .DistinctBy(a => a.Written, StringComparer.OrdinalIgnoreCase).Take(6).ToList();
        // Only when the owner is named too: then the model must tell the lines apart. With no owner line the hint made
        // the model drop a request to everyone (eval x05); an ask from another person's line is still dropped after.
        if (!addressees.Any(a => a.IsSomeoneElse) || !addressees.Any(a => a.IsOwner))
            return null;
        var sb = new StringBuilder("Addressed lines (read by the app from the message below): ");
        sb.AppendJoin(" ", addressees.Select(a =>
            $"\"{Cut(a.Written)}\" is {(a.IsOwner ? owner : $"someone else, not {owner}")}."));
        sb.Append($" A request on a line addressed to someone else is that person's, not an ask for {owner}.");
        return sb.ToString();
    }

    /// <summary>The owner's name and aliases as set, plus the name in each owner address ("ana.reyes2@…" gives "ana
    /// reyes", "na.haddad@…" gives "na haddad"), so a mention of the owner is still known when Settings has no name.</summary>
    public static IEnumerable<string> OwnerNames(ExtractorOptions options) =>
        (options.OwnerAliases ?? []).Prepend(options.OwnerName ?? "")
            .Concat((options.OwnerAddresses ?? []).Select(AddressName));

    private static string AddressName(string address) =>
        string.Join(' ', (address ?? "").Split('@')[0].Split(['.', '_', '-'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string(w.Where(char.IsLetter).ToArray())).Where(w => w.Length > 0));

    /// <summary>
    /// A received mail's request with the <see cref="Hint"/> line added to the user turn just before the message fence:
    /// made by the app, so it sits outside the fence with the "Received:" line. Other requests come back unchanged.
    /// (Added here rather than in <see cref="ExtractionPrompt"/>, which the draft-reply freeze pins.)
    /// </summary>
    public static GenerationRequest WithHint(GenerationRequest request, SourceMessage message, ExtractorOptions options)
    {
        if (message.Kind != SourceKind.Email)
            return request;
        var name = ExtractionPrompt.Neutralize((options.OwnerName ?? "").Replace('\r', ' ').Replace('\n', ' ')).Trim();
        var owner = name.Length is > 0 and <= ExtractionPrompt.MaxOwnerNameChars ? name : "the owner";
        var fence = request.User.IndexOf(ExtractionPrompt.FenceOpen + "\n", StringComparison.Ordinal);
        if (fence < 0 || Hint(Read(message.Body, OwnerNames(options), message.To.Concat(message.Cc)), owner) is not { } hint)
            return request;
        return request with { User = request.User.Insert(fence, ExtractionPrompt.Neutralize(hint) + "\n") };
    }

    /// <summary>
    /// True when <paramref name="summary"/> was taken from a part addressed to someone else: the part sharing the
    /// most words with it (at least two, or all of a one-word summary, and more than any other part) names a person who
    /// can't be the owner. A tie, a weak match or an unknown addressee keeps the ask.
    /// </summary>
    public static bool ForSomeoneElse(string? summary, IReadOnlyList<Part> parts)
    {
        if (string.IsNullOrWhiteSpace(summary) || !parts.Any(p => p.To?.IsSomeoneElse == true))
            return false;
        var words = Words(summary);
        if (words.Count == 0)
            return false;
        var scored = parts.Select(p => (Part: p, Score: Words(p.Text).Intersect(words).Count()))
            .OrderByDescending(s => s.Score).ToList();
        var best = scored[0];
        var enough = best.Score >= Math.Min(2, words.Count);
        var unique = scored.Count == 1 || scored[1].Score < best.Score;
        return enough && unique && best.Part.To?.IsSomeoneElse == true;
    }

    /// <summary>Where addressees start in one line. A mention addresses its person at the start of the line or of a
    /// sentence; elsewhere only when a request follows ("… and @Daniel, could you …"), so "thanks to @Daniel for the
    /// slides" names nobody. An opener needs a request word: "Daniel, could you", "Alex — please".
    /// Mentions with only connectors between them ("@Alex and @Daniel, could you") are one group. When a member is the
    /// owner, a group or unclear, the whole group is that one addressee: the request is the owner's too. So is a name
    /// without "@" next to them ("@Daniel and Alex, could you"), if it is the owner's.
    /// A list of names opening a line or sentence ("Alex and Daniel, could you", "for Alex, and @Daniel, …") is one
    /// addressee in the same way (<see cref="Listed"/>).</summary>
    private static IEnumerable<(int Index, Addressee To)> Find(string line, List<HashSet<string>> owners, List<HashSet<string>> known)
    {
        var found = new List<(int, Addressee)>();
        var mentions = Mentions(line);
        var sharedEnds = new List<int>();
        for (int i = 0, next; i < mentions.Count; i = next)
        {
            for (next = i + 1; next < mentions.Count && Connectors().IsMatch(line[mentions[next - 1].End..mentions[next].Index]);)
                next++;
            var group = mentions[i..next].Select(m => (m.Index, m.End, To: new Addressee(m.Name, true, Classify(m.Name, owners)))).ToList();
            var shared = group.Select(m => m.To).Append(OwnerBefore(line[..group[0].Index], owners)).Append(OwnerAfter(line[group[^1].End..], owners))
                .OfType<Addressee>().Where(a => !a.IsSomeoneElse).OrderBy(a => a.IsOwner ? 0 : a.IsGroup ? 1 : 2).FirstOrDefault();
            if (shared is not null)
            {
                group = [(group[0].Index, group[^1].End, shared)];
                sharedEnds.Add(group[0].End);
            }
            found.AddRange(group.Where(m => SentenceStart().IsMatch(line[..m.Index]) || RequestAfter().IsMatch(line[m.End..]))
                .Select(m => (m.Index, m.To)));
        }
        foreach (System.Text.RegularExpressions.Match m in Opener().Matches(line))
        {
            var words = m.Groups["n"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .SkipWhile(w => NotAName.Contains(Fold(w))).ToList();
            if (words.Count == 0 || words.Any(w => NotAName.Contains(Fold(w))))
                continue;
            var name = string.Join(' ', words);
            var match = Classify(name, owners);
            // "Monday, could you" or "Separately, please": a person only when the mail names them elsewhere.
            if (match == Match.SomeoneElse && !known.Any(k => Tokens(name).All(t => k.Any(w => Related(w, t)))))
                match = Match.Unknown;
            var at = m.Groups["n"].Index;
            if (match == Match.SomeoneElse
                && (OwnerBefore(line[..at], owners) is not null || sharedEnds.Any(e => e <= at && Connectors().IsMatch(line[e..at]))))
                continue;  // "@Alex; Daniel, please …": both were asked
            found.Add((m.Groups["n"].Index + m.Groups["n"].Length - name.Length, new Addressee(name, false, match)));
        }
        foreach (System.Text.RegularExpressions.Match m in ListOpener().Matches(line))
        {
            if (Listed(line, m, mentions, owners, known) is not { } to)
                continue;
            found.RemoveAll(f => f.Item1 >= m.Index && f.Item1 < m.Index + m.Length);
            found.Add((m.Index, to));
        }
        return found.OrderBy(f => f.Item1);
    }

    /// <summary>Who a list of names is for: the owner when one of them is, else a group word, else unclear when a name
    /// could be the owner's, else someone else. Null (read as before) when it is not clearly such a list: all "@" (each
    /// keeps its own addressee; the "First" of an "@Last, First" is part of the mention), "Hi Alex, @Daniel please" (a
    /// greeting, then a request), or a plain word that neither the mail names elsewhere nor could be the owner ("Monday
    /// and Tuesday, please").</summary>
    private static Addressee? Listed(string line, System.Text.RegularExpressions.Match m,
        List<(int Index, int End, string Name)> mentions, List<HashSet<string>> owners, List<HashSet<string>> known)
    {
        if (m.Groups["hi"].Success && m.Groups["j"].Captures.All(j => j.Value.Trim() == ","))
            return null;
        var names = m.Groups["n"].Captures.Select(c => (Capture: c,
                Mention: mentions.Any(at => c.Index >= at.Index && c.Index < at.End), Name: string.Join(' ',
                    c.Value.TrimStart('@').Split(' ', StringSplitOptions.RemoveEmptyEntries).SkipWhile(w => IsFiller(w, owners)))))
            .SkipWhile(n => n.Name.Length == 0).ToList();
        if (names.Count < 2 || names.All(n => n.Mention) || names.Any(n => n.Name.Length == 0))
            return null;
        var matches = names.Select(n => (n.Name, n.Mention, Match: Classify(n.Name, owners))).ToList();
        if (matches.FirstOrDefault(n => n.Match == Match.Owner) is { Name: { } owner })
            return new Addressee(owner, false, Match.Owner);
        if (matches.Any(n => !n.Mention && n.Match == Match.SomeoneElse
                && !known.Any(k => Tokens(n.Name).All(t => k.Any(w => Related(w, t))))))
            return null;
        var match = matches.Any(n => n.Match == Match.Group) ? Match.Group
            : matches.Any(n => n.Match == Match.Unknown) ? Match.Unknown : Match.SomeoneElse;
        var first = names[0].Capture;
        var written = line[(first.Index + first.Value.IndexOf(names[0].Name, StringComparison.Ordinal))..(names[^1].Capture.Index + names[^1].Capture.Length)];
        return new Addressee(written.Replace("@", ""), false, match);
    }

    internal static List<(int Index, int End, string Name)> Mentions(string line) =>
        MentionAt().Matches(line).Select(m => (m.Index, Name: MentionName(line, m.Index + 1)))
            .Where(m => m.Name.Name.Length > 0).Select(m => (m.Index, m.Name.End, m.Name.Name)).ToList();

    /// <summary>Puts a line holding only mentions together with a next line that starts with one ("@Alex", "@Daniel
    /// please …"), so they are read as one group.</summary>
    internal static List<string> JoinMentionLines(string[] lines)
    {
        var joined = new List<string>();
        foreach (var line in lines)
        {
            if (joined.Count > 0 && line.TrimStart().StartsWith('@') && OnlyMentions(joined[^1]))
                joined[^1] += "\n" + line;
            else
                joined.Add(line);
        }
        return joined;

        static bool OnlyMentions(string line)
        {
            var at = 0;
            foreach (var (index, end, _) in Mentions(line))
            {
                if (!Connectors().IsMatch(line[at..index]))
                    return false;
                at = end;
            }
            return at > 0 && Connectors().IsMatch(line[at..]);
        }
    }

    /// <summary>The owner named without "@" just before a mention: "Alex and @Daniel", or "Alex, @Daniel" at the start of
    /// the line (not "Hi Alex, @Daniel please …", a greeting and then Daniel's request).</summary>
    private static Addressee? OwnerBefore(string before, List<HashSet<string>> owners) => Plain(NameBefore().Match(before), owners);

    /// <summary>The owner named without "@" just after a mention: "@Daniel and Alex".</summary>
    private static Addressee? OwnerAfter(string after, List<HashSet<string>> owners) => Plain(NameAfter().Match(after), owners);

    private static Addressee? Plain(System.Text.RegularExpressions.Match m, List<HashSet<string>> owners) =>
        m.Success && !IsFiller(m.Groups["n"].Value, owners) && Classify(m.Groups["n"].Value, owners) == Match.Owner
            ? new Addressee(m.Groups["n"].Value, false, Match.Owner) : null;

    /// <summary>A word that isn't a name, unless it is exactly one of the owner's ("Will").</summary>
    private static bool IsFiller(string word, List<HashSet<string>> owners) =>
        (NotAName.Contains(Fold(word)) || StopWords.Contains(Fold(word))) && !owners.Any(o => o.Contains(Fold(word)));

    /// <summary>A line, or list item, that starts with the owner's name or a group word: with a capital ("Alex to
    /// review …") or with a separator after it ("alex - review …").</summary>
    private static bool OpensWithOwner(string line, List<HashSet<string>> owners)
    {
        var m = LineOpener().Match(line);
        var words = m.Groups["n"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .TakeWhile(w => m.Groups["sep"].Success || char.IsUpper(w[0])).ToList();
        if (words.Count == 0)
            return false;
        return Groups.Contains(Fold(words[0]))
            || !IsFiller(words[0], owners) && Enumerable.Range(1, words.Count).Any(n => Classify(string.Join(' ', words.Take(n)), owners) == Match.Owner);
    }

    /// <summary>The name after an "@": the first word, then capitalised words (an Outlook "Last, First Middle" has
    /// one comma, right after the first word), up to 4 words not counting initials. It stops at a request or
    /// sentence word, so "@Ana, Could you" is "Ana" and "@Ana Reyes Please review" is "Ana Reyes".</summary>
    private static (string Name, int End) MentionName(string line, int at)
    {
        var words = new List<string>();
        var end = at;
        var named = 0;
        foreach (System.Text.RegularExpressions.Match w in NameWord().Matches(line[at..]))
        {
            if (w.Index != end - at && !(words.Count > 0 && Gap().IsMatch(line[end..(at + w.Index)])))
                break;
            var gap = line[end..(at + w.Index)];
            if (words.Count > 0 && (gap.Contains(',') && words.Count > 1 || !char.IsUpper(w.Value[0])))
                break;
            if (StopWords.Contains(Fold(w.Value.TrimEnd('.'))) || NotAName.Contains(Fold(w.Value.TrimEnd('.'))) && words.Count > 0)
                break;
            if (words.Count > 0 && words[^1].EndsWith('.') && words[^1].TrimEnd('.').Trim(' ', ',').Length > 1)
                break;  // "@Daniel. Maria will …": the sentence ended
            var initial = w.Value.TrimEnd('.').Length == 1;
            if (!initial && named == 4)
                break;
            if (!initial) named++;
            words.Add((gap.Contains(',') ? ", " : words.Count > 0 ? " " : "") + w.Value);
            end = at + w.Index + w.Length;
        }
        return (string.Concat(words).TrimEnd('.'), end);
    }

    private static Match Classify(string name, List<HashSet<string>> owners)
    {
        var tokens = Tokens(name).Where(t => t.Length > 1).ToList();  // initials ("J.") say nothing
        if (tokens.Count == 0)
            return Match.Unknown;
        if (tokens.Count == 1 && Groups.Contains(tokens[0]))
            return Match.Group;
        if (owners.Any(o => Covers(o, tokens)))
            return Match.Owner;
        // Any word that could be the owner's makes it unknown: "@Chen, Ana" for Ana Reyes, "@Al" for Alexander.
        return tokens.Any(t => owners.Any(o => o.Any(w => Related(w, t)) || InitialsOf(o, tokens)))
            ? Match.Unknown : Match.SomeoneElse;
    }

    /// <summary>Every word of the name is one of the owner's (in any order, so "Haddad, Noor Amira" is "Noor Amira Haddad"),
    /// counting a nickname that starts the same ("Alex" for "Alexander") and initials ("na" for "Noor Amira").</summary>
    private static bool Covers(HashSet<string> owner, List<string> tokens)
    {
        var covered = new bool[tokens.Count];
        for (var i = 0; i < tokens.Count; i++)
            covered[i] = owner.Any(o => Related(o, tokens[i]));
        foreach (var o in owner.Where(o => o.Length is >= 2 and <= 3))
            for (var i = 0; i + o.Length <= tokens.Count; i++)
                if (Enumerable.Range(0, o.Length).All(k => tokens[i + k][0] == o[k]))
                    for (var k = 0; k < o.Length; k++) covered[i + k] = true;
        return covered.All(c => c);
    }

    private static bool InitialsOf(HashSet<string> owner, List<string> tokens) =>
        owner.Any(o => o.Length is >= 2 and <= 3 && string.Concat(tokens.Select(t => t[0])).Contains(o, StringComparison.Ordinal));

    /// <summary>Same word, one starting the other (2 letters at least: "Alex", "Alexander"), or a single-letter owner
    /// word from an address ("a.reyes@") and a name starting with it.</summary>
    private static bool Related(string owner, string word) =>
        owner == word
        || (Math.Min(owner.Length, word.Length) >= 2 && (owner.StartsWith(word, StringComparison.Ordinal) || word.StartsWith(owner, StringComparison.Ordinal)))
        || (owner.Length == 1 && word[0] == owner[0]);

    private static List<HashSet<string>> OwnerTokens(IEnumerable<string> names) =>
        names.Select(n => (n ?? "").Trim())
            .Where(n => n.Length > 0 && !n.Equals("the owner", StringComparison.OrdinalIgnoreCase))
            .Select(n => Tokens(n).ToHashSet()).Where(t => t.Count > 0).ToList();

    private static List<string> Tokens(string name) =>
        Fold(name).Split([' ', ',', '.', '@'], StringSplitOptions.RemoveEmptyEntries).ToList();

    /// <summary>Lower case without accents, so "José" matches "Jose".</summary>
    internal static string Fold(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(char.ToLowerInvariant(c));
        return sb.ToString().Normalize(NormalizationForm.FormC).Replace('’', '\'');
    }

    /// <summary>Content words, folded, with a plural "s" dropped ("venues" matches "venue").</summary>
    internal static HashSet<string> Words(string text) =>
        WordPattern().Matches(Fold(text)).Select(m => m.Value).Where(w => w.Length >= 3 && !SummaryStopWords.Contains(w))
            .Select(w => w.Length > 3 && w.EndsWith('s') && !w.EndsWith("ss") ? w[..^1] : w).ToHashSet();

    private static string Cut(string s) => s.Length <= 40 ? s : s[..40].TrimEnd();

    internal static readonly HashSet<string> Groups =
        ["all", "team", "everyone", "everybody", "here", "channel", "folks", "both", "guys", "people"];

    /// <summary>Capitalised words that start a line or follow an "@" but aren't a person ("Thanks, could you …").</summary>
    internal static readonly HashSet<string> NotAName =
    [
        "thanks", "thank", "ok", "okay", "sorry", "also", "so", "and", "but", "yes", "no", "great", "sure", "perfect",
        "again", "then", "now", "otherwise", "finally", "meanwhile", "regards", "cheers", "well", "oh", "btw", "ps",
        "additionally", "lastly", "first", "second", "next", "plus", "today", "tomorrow", "please", "hi", "hello", "hey",
        "dear", "morning", "good", "afternoon", "all", "team", "everyone", "folks", "guys", "both", "fyi", "note",
    ];

    /// <summary>Words that end a mention's name: a request or the start of a sentence after it.</summary>
    private static readonly HashSet<string> StopWords =
    [
        "could", "can", "would", "will", "please", "pls", "kindly", "do", "did", "are", "is", "have", "has", "let",
        "just", "i", "we", "you", "thanks", "thank", "fyi", "re", "for", "and", "or", "to", "the", "a", "an", "as",
        "if", "when", "this", "that", "here", "there", "what", "who", "how", "why", "maybe", "also", "quick", "hope",
    ];

    private static readonly HashSet<string> SummaryStopWords =
    [
        "the", "and", "for", "with", "from", "you", "your", "please", "could", "can", "would", "will", "this", "that",
        "these", "those", "our", "about", "into", "when", "get", "also", "kindly", "pls", "me", "us", "need", "needs",
    ];

    /// <summary>The "@" of a mention, not inside an address.</summary>
    [GeneratedRegex(@"(?<![\w.@-])@(?=\p{L})")]
    private static partial Regex MentionAt();

    [GeneratedRegex(@"\p{L}[\p{L}\p{M}'’-]*\.?")]
    private static partial Regex NameWord();

    [GeneratedRegex(@"^\s*,?\s*$")]
    private static partial Regex Gap();

    /// <summary>Text before a position that leaves it at the start of a line or sentence (after an optional "Hi").</summary>
    [GeneratedRegex(@"(^|\n|[.;!?]\s)\s*((?i:hi|hello|hey|dear)\s+)?$")]
    private static partial Regex SentenceStart();

    [GeneratedRegex(@"^\s*[,:\-—–]?\s*(?i:could|can|would|please|pls|kindly)\b")]
    internal static partial Regex RequestAfter();

    /// <summary>"Daniel, could you …", "Ana Reyes: please …", "Alex — please …" at the start of a line or sentence.</summary>
    [GeneratedRegex(@"(?<=^\s*(?:(?i:hi|hello|hey|dear)\s+)?|[.;!?]\s+)(?<n>\p{Lu}[\p{L}\p{M}'’-]+(?:\s+\p{Lu}[\p{L}\p{M}'’-]+){0,2})\s*(?:[,:]|\s[-—–])\s*(?i:could|can|would|please|pls|kindly)\b")]
    private static partial Regex Opener();

    /// <summary>Two or more names, "@" or not, joined by ",", "&" or "and" at the start of a line or sentence, then a
    /// request. Without a closing "," ":" or dash only after an "@" name, as for a single one.</summary>
    [GeneratedRegex(@"(?<=^\s*|[.;!?]\s+)(?:(?<hi>(?i:hi|hello|hey|dear))\s+)?(?:(?i:(?:action|aufgabe)\s+)?(?i:for|für)\s+)?(?<n>@?\p{Lu}[\p{L}\p{M}'’-]*(?: \p{Lu}[\p{L}\p{M}'’-]*){0,2})(?:(?<j>\s*,\s*(?:(?i:and|und)\s+|&\s*)?|\s*[&/+]\s*|\s+(?i:and|und)\s+)(?<n>@?\p{Lu}[\p{L}\p{M}'’-]*(?: \p{Lu}[\p{L}\p{M}'’-]*){0,2}))+(?:\s*[,:]|\s+[-—–]|(?<=@[\p{L}\p{M}'’ -]+))\s*(?i:could|can|would|please|pls|kindly)\b")]
    private static partial Regex ListOpener();

    /// <summary>All that may stand between two names of one group, a department in brackets included.</summary>
    [GeneratedRegex(@"^(?:[\s,;/&+]|\b(?i:and|or|und|oder|sowie)\b|\([^()@]{0,40}\))*$")]
    internal static partial Regex Connectors();

    // Not a name after a preposition mid-sentence: "I've sent the notes to Alex, and @Daniel, could you …" asks Daniel.
    // "for" isn't one of them: "Action for Alex and @Daniel: please …" asks both.
    [GeneratedRegex(@"(?:^\s*(?<n>\p{Lu}[\p{L}\p{M}'’-]+)\s*[,;]|(?<![\p{L}\p{M}'’@-])(?<![\p{L}\p{N},)]\s+(?i:to|with|from|by|an|mit|von)\s+(?:\p{Lu}[\p{L}\p{M}'’-]+\s+){0,2})(?<n>\p{Lu}[\p{L}\p{M}'’-]+),?\s*(?:[/&+]|\s(?i:and|or|und|oder|sowie)\s))\s*$")]
    internal static partial Regex NameBefore();

    [GeneratedRegex(@"^\s*(?:\([^()@]{0,40}\)\s*)?(?:(?:[,;/&+]\s*|(?i:and|or|und|oder|sowie)\s+)+@?|@)(?<n>\p{Lu}[\p{L}\p{M}'’-]+)")]
    internal static partial Regex NameAfter();

    [GeneratedRegex(@"^\s*(?:(?:[-*•·–—]|\d{1,2}[.)])\s*)?(?<n>\p{L}[\p{L}\p{M}'’-]*(?: \p{L}[\p{L}\p{M}'’-]*){0,2})(?<sep>\s*[,:]|\s+[-–—])?")]
    private static partial Regex LineOpener();

    [GeneratedRegex(@"[.!?]\s*$")]
    internal static partial Regex SentenceEnd();

    [GeneratedRegex(@"^(-{2,}\s*Forwarded message|Begin forwarded message:)", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    internal static partial Regex ForwardStart();

    [GeneratedRegex(@"[\p{L}\p{N}']+")]
    private static partial Regex WordPattern();
}
