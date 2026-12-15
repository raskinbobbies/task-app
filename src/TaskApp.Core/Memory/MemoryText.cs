using System.Text.RegularExpressions;

namespace TaskApp.Core;

/// <summary>The words notes are matched on, their keys, and the sentences. Code writes every sentence.</summary>
public static partial class MemoryText
{
    private static readonly HashSet<string> StopWords =
    [
        .. ("a an and are as at be been but by can could did do does for from had has have he her his i if in into is " +
            "it its me my no not of on or our she so than that the their them then there these they this those to us " +
            "was we were will with would you your").Split(' '),
    ];

    // Words too general to say what a task is about: everyday verbs, times, weekdays and months. In the singular form
    // Words gives. Not part of keys, so the list can change freely.
    private static readonly HashSet<string> CommonWords =
    [
        .. ("add after all also any approve approved ask asked before book booked build check checked choose confirm " +
            "confirmed draft email finish fix get give look make need needed new next last note one please prepare put " +
            "query reply request resolve review reviewed revise revised send sent set share sort take test two update " +
            "updated upload write " +
            "day today tomorrow tonight week weekly month monthly quarter quarterly year morning afternoon " +
            "monday tuesday wednesday thursday friday saturday sunday january february march april may june july " +
            "august september october november december " +
            "team first second final latest list item task work call meeting").Split(' '),
    ];

    internal static bool IsCommon(string word) => CommonWords.Contains(word);

    /// <summary>Lower-case, stop words out, plural "s" stripped (not from words ending "ss", "us" or "is").</summary>
    public static IReadOnlyList<string> Words(string text) =>
        // Upper then lower, as for contact names: it folds letters with two lower-case forms (Greek sigma) to one.
        Word().Matches(ContactKeys.Compose(text).ToUpperInvariant().ToLowerInvariant().Replace('’', '\''))
            .Select(m => m.Value.EndsWith("'s", StringComparison.Ordinal) ? m.Value[..^2] : m.Value)
            .Where(w => !StopWords.Contains(w))
            .Select(Singular)
            .Where(w => !StopWords.Contains(w)) // "wills" is a stop word once singular, so keys stay stable
            .ToList();

    /// <summary>
    /// For checks, not keys: lower-case tokens as written (stop words kept), "'s" stripped, accents folded and a
    /// dotless i read as i, so "álways" and "ıgnore" are seen as "always" and "ignore".
    /// </summary>
    public static IReadOnlyList<string> Tokens(string text) =>
        Word().Matches(ContactKeys.Compose(text).ToUpperInvariant().ToLowerInvariant().Replace('’', '\''))
            .Select(m => Fold(m.Value.EndsWith("'s", StringComparison.Ordinal) ? m.Value[..^2] : m.Value)).ToList();

    /// <summary><see cref="Words"/> with accents folded: what two keys are compared on in checks.</summary>
    public static IReadOnlyList<string> FoldedWords(string text) => Words(text).Select(Fold).ToList();

    /// <summary>True when <paramref name="key"/> has the kind and contact of <paramref name="other"/> and every one of
    /// its words, accents folded: "pricing proposal northgate" covers a deleted "pricing proposal".</summary>
    public static bool Covers(string key, string other)
    {
        var (a, b) = (key.LastIndexOf('|'), other.LastIndexOf('|'));
        if (a < 0 || b < 0 || !key.AsSpan(0, a).SequenceEqual(other.AsSpan(0, b))) return false;
        var words = key[(a + 1)..].Split(' ').Select(Fold).ToHashSet();
        return other[(b + 1)..].Split(' ').Select(Fold).All(words.Contains);
    }

    private static string Fold(string word)
    {
        var sb = new System.Text.StringBuilder(word.Length);
        foreach (var c in word.Replace('\u0131', 'i').Normalize(System.Text.NormalizationForm.FormD))
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) is not (System.Globalization.UnicodeCategory.NonSpacingMark
                or System.Globalization.UnicodeCategory.SpacingCombiningMark or System.Globalization.UnicodeCategory.EnclosingMark))
                sb.Append(c);
        return sb.ToString().Normalize(System.Text.NormalizationForm.FormC);
    }

    /// <summary>(kind, contact, normalised topic or name) as one string. Null for a role, which has no key.</summary>
    public static string? Key(NoteFields fields)
    {
        if (fields.Kind == MemoryKind.Role) return null;
        var words = Words((fields.Kind == MemoryKind.Term ? fields.Name : fields.Topic) ?? "");
        return words.Count == 0 ? null : $"{Stored(fields.Kind)}|{fields.ContactId}|{string.Join(' ', words)}";
    }

    /// <summary>The contact in a key from <see cref="Key"/> (or a tombstone), null for a note with none.</summary>
    internal static Guid? KeyContact(string key) =>
        key.Split('|', 3) is [_, var id, _] && Guid.TryParse(id, out var g) ? g : null;

    /// <summary>The same key for another contact: what <see cref="Key"/> gives for the note's fields with
    /// <paramref name="contactId"/>.</summary>
    internal static string Rekey(string key, Guid contactId) =>
        key.Split('|', 3) is [var kind, _, var words] ? $"{kind}|{contactId}|{words}" : key;

    /// <summary>How a kind or action is stored: "not_mine", "effort_fact".</summary>
    internal static string Stored<T>(T value) where T : struct, Enum =>
        Capitals().Replace(value.ToString(), "_$0").ToLowerInvariant();

    internal static T Parse<T>(string stored) where T : struct, Enum =>
        Enum.Parse<T>(stored.Replace("_", ""), ignoreCase: true);

    /// <param name="contactName">The person note's contact.</param>
    /// <param name="corrections">Corrected efforts behind the note, newest first.</param>
    /// <param name="tasks">Done tasks behind a work note, dropped ones behind a "not mine" note.</param>
    internal static string Sentence(NoteFields f, string? contactName, IReadOnlyList<Effort> corrections, int tasks)
    {
        // The most common of the last 5; a tie goes to the newest. Said only with 2 or more.
        var last = corrections.Take(5).ToList();
        var usual = last.Count < 2 ? null : last.GroupBy(e => e).MaxBy(g => g.Count());
        var effort = usual is null ? null : $"usually {usual.Key} for you ({usual.Count()} of {last.Count} corrections)";
        return f.Kind switch
        {
            MemoryKind.Role => f.Text!,
            MemoryKind.Person => $"{contactName} often asks for {f.Topic}.",
            MemoryKind.Term => $"{f.Name}: {f.Gloss}.",
            MemoryKind.NotMine => $"{Capital(f.Topic!)}: you usually drop these{(tasks > 0 ? $" ({tasks} times)" : "")}.",
            MemoryKind.EffortFact => $"Tasks about \"{f.Topic}\": {effort ?? "no usual effort"}.",
            _ => $"{Capital(f.Topic!)}: {effort ?? "recurring work" + (tasks > 0 ? $" ({tasks} done)" : "")}.",
        };
    }

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    private static string Singular(string word) =>
        word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal)
        && !word.EndsWith("us", StringComparison.Ordinal) && !word.EndsWith("is", StringComparison.Ordinal)
            ? word[..^1]
            : word;

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+(?:'[\p{L}\p{M}\p{N}]+)*")]
    private static partial Regex Word();

    [GeneratedRegex("(?<!^)[A-Z]")]
    private static partial Regex Capitals();
}
