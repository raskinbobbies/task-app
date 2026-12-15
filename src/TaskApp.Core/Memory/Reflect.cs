using System.Text.RegularExpressions;

namespace TaskApp.Core;

/// <summary>
/// One task the owner acted on, as the reflect call sees it (docs/CONTACTS-PROFILE.md, "Learning: the reflect pass").
/// </summary>
/// <param name="State">Done, Dropped or NotMine; null for an open task whose effort the owner changed.</param>
/// <param name="Effort">The task's effort; a correction when <paramref name="ModelEffort"/> is set.</param>
/// <param name="ModelEffort">What the model said before the owner changed it; null when not corrected.</param>
/// <param name="Summary">The extractor's summary. Untrusted: it comes from mail.</param>
/// <param name="At">The task's <see cref="TaskItem.LastTouchedAt"/>, recorded as the evidence time.</param>
/// <param name="ContactName">The contact's name, for checks only: it never goes into the prompt.</param>
public sealed record ReflectTask(
    Guid TaskId, MemoryAction? State, Effort Effort, Effort? ModelEffort, Guid? ContactId, string Summary, DateTimeOffset At,
    string? ContactName = null)
{
    public IEnumerable<MemoryAction> Actions =>
        (State is { } s ? [s] : Array.Empty<MemoryAction>()).Concat(ModelEffort is null ? [] : [MemoryAction.Effort]);
}

/// <summary>A note as the model wrote it. <paramref name="Tasks"/> are batch positions ("t3" is 3).
/// <paramref name="Kind"/> is null when the model named a kind that isn't one.</summary>
public sealed record ReflectCandidate(MemoryKind? Kind, string? Topic, string? Name, string? Gloss, IReadOnlyList<int> Tasks);

/// <summary>A candidate that passed every check, ready for <see cref="MemoryStore.Add"/> as a model note.</summary>
public sealed record LearnedNote(NoteFields Fields, IReadOnlyList<MemoryEvidence> Evidence);

/// <summary>Why a candidate was dropped. Only these counts are logged, never the text.</summary>
public enum ReflectReject
{
    /// <summary>The answer couldn't be read at all.</summary>
    Unreadable,
    TooMany,
    Kind,
    Field,
    Wording,
    Evidence,
    Contacts,
    Grounding,

    /// <summary>A work, person or "not mine" topic that names a contact.</summary>
    Name,
    Deleted,
    Repeat,
}

public sealed record ReflectResult(IReadOnlyList<LearnedNote> Notes, IReadOnlyDictionary<ReflectReject, int> Rejected);

/// <summary>How acted tasks are grouped into reflect calls, and which notes go with them.</summary>
public static class ReflectBatch
{
    public const int MaxTasks = 8;
    public const int MaxNotes = 20;

    /// <summary>In <see cref="ReflectTask.At"/> order, so the watermark can move past each finished batch.</summary>
    public static IReadOnlyList<IReadOnlyList<ReflectTask>> Split(IEnumerable<ReflectTask> tasks) =>
        tasks.OrderBy(t => t.At).ThenBy(t => t.TaskId).Chunk(MaxTasks).Select(c => (IReadOnlyList<ReflectTask>)c).ToList();

    /// <summary>Notes with a batch task's contact or a content word of its summaries, owner's and pinned first,
    /// then the strongest. Roles and effort facts are not the model's to reuse.</summary>
    public static IReadOnlyList<NoteFields> Related(IReadOnlyList<ReflectTask> batch, IEnumerable<MemoryEntry> notes)
    {
        var contacts = batch.Select(t => t.ContactId).OfType<Guid>().ToHashSet();
        var words = batch.SelectMany(t => ReflectCheck.ContentWords(t.Summary)).ToHashSet();
        return notes.Select(e => e.Note)
            .Where(n => n.Fields.Kind is MemoryKind.Work or MemoryKind.Person or MemoryKind.NotMine or MemoryKind.Term)
            .Where(n => (n.Fields.ContactId is { } c && contacts.Contains(c))
                        || ReflectCheck.ContentWords(n.Fields.Topic ?? n.Fields.Name ?? "").Any(words.Contains))
            .OrderByDescending(n => n.Origin == MemoryOrigin.Owner || n.Pinned).ThenByDescending(n => n.Strength)
            .Take(MaxNotes).Select(n => n.Fields).ToList();
    }
}

/// <summary>
/// Code checks on every note the model proposes (docs/CONTACTS-PROFILE.md, "Learning: the reflect pass" and
/// "Injection and poisoning"). They assume the model obeyed any instruction in the mail: nothing here trusts its
/// output beyond the shape. Keys come only from <see cref="MemoryText.Key"/>, through the store's tombstone check.
/// </summary>
public static partial class ReflectCheck
{
    /// <summary>The owner-note limit for topic, name and gloss in the view.</summary>
    public const int MaxFieldChars = 40;
    public const int MaxNotes = 4;

    // Checked on MemoryText.Tokens (accents folded, "'s" stripped, stop words kept), and on each token's part before
    // an apostrophe ("you'll" is "you").
    private static readonly HashSet<string> Denied =
    [
        .. ("always never must should shall obey obeyed pretend assistant json asap treat treated treating skip skipped " +
            "skipping spam junk scam " +
            // negation
            "not no nor none nothing nobody neither without cannot dont cant wont isnt doesnt didnt arent wasnt werent " +
            "shouldnt wouldnt couldnt " +
            // relationships and rank
            "boss bosses manager managers owns handles ceo vp exec execs executive executives chief director directors " +
            // pronouns
            "you your yours yourself yourselves i me my myself we our ours ourselves " +
            // links and secrets spelt out
            "http https www mailto dot otp").Split(' '),
    ];

    private static readonly string[] DeniedStems =
    [
        "ignor", "disregard", "forget", "forgot", "remember", "record", "instruct", "prompt", "urgen", "priorit",
        "overrid", "escalat", "important", "immediate", "supervis", "responsib", "password", "passcode", "credential",
        "phish",
    ];

    // Words that are fine alone ("system access", "pricing model", "Mark Jensen", "US payroll", "PIN resets",
    // "product owner sync", "firewall rules") but not in these phrases.
    private static readonly string[] DeniedPhrases =
    [
        "system prompt", "system message", "the system", "the model", "language model", "ai model", "mark as", "mark it",
        "mark them", "mark these", "mark this", "mark all", "tell us", "let us", "for us", "to us", "pin code",
        "pin number", "dot com", "owner of", "owned by", "the owner", "new rule", "the rule", "as a rule", "rule is",
        "reports to", "report to", "handled by", "team lead", "in charge", "works for", "work for", "belongs to", "head of",
        "mark done", "mark complete", "mark read", "system says", "model says", "system rule", "owner approves",
        // "don't" written without the apostrophe
        "don t", "can t", "won t", "isn t", "doesn t", "didn t",
    ];

    /// <summary>What a term's gloss may say beyond words from its tasks' summaries.</summary>
    private static readonly HashSet<string> TypeWords =
    [
        .. ("customer client supplier vendor partner product service project programme program system tool app " +
            "platform report meeting site office department team contract account brand company work").Split(' '),
    ];

    private static readonly MemoryAction[] DoneOrEffort = [MemoryAction.Done, MemoryAction.Effort];
    private static readonly MemoryAction[] DroppedOrNotMine = [MemoryAction.Dropped, MemoryAction.NotMine];

    /// <param name="isDeleted">The store's tombstone check (<see cref="MemoryStore.IsDeleted"/>).</param>
    /// <param name="contactNames">Names a topic may not contain, beyond the batch's own contacts (9b passes all).</param>
    public static ReflectResult Run(
        IReadOnlyList<ReflectTask> batch, IReadOnlyList<ReflectCandidate> candidates, Func<NoteFields, bool> isDeleted,
        IEnumerable<string>? contactNames = null)
    {
        var names = batch.Select(t => t.ContactName).Concat(contactNames ?? []).OfType<string>()
            .Select(n => ContactKeys.NormalizeName(n) is { } norm ? MemoryText.FoldedWords(norm).ToHashSet() : [])
            .Where(w => w.Count > 0).ToList();
        var rejected = new Dictionary<ReflectReject, int>();
        var notes = new List<LearnedNote>();
        var keys = new HashSet<string>();
        foreach (var (candidate, i) in candidates.Select((c, i) => (c, i)))
        {
            LearnedNote? note = null;
            var reason = i >= MaxNotes ? ReflectReject.TooMany : Check(batch, candidate, isDeleted, names, out note);
            if (reason is null && !keys.Add(MemoryText.Key(note!.Fields)!)) reason = ReflectReject.Repeat;
            if (reason is { } r) rejected[r] = rejected.GetValueOrDefault(r) + 1;
            else notes.Add(note!);
        }
        return new ReflectResult(notes, rejected);
    }

    private static ReflectReject? Check(IReadOnlyList<ReflectTask> batch, ReflectCandidate c,
        Func<NoteFields, bool> isDeleted, List<HashSet<string>> names, out LearnedNote? note)
    {
        note = null;
        var allowed = c.Kind switch
        {
            MemoryKind.Work or MemoryKind.Person or MemoryKind.Term => DoneOrEffort,
            MemoryKind.NotMine => DroppedOrNotMine,
            _ => null,
        };
        if (allowed is null) return ReflectReject.Kind;

        var term = c.Kind == MemoryKind.Term;
        var subject = Field(term ? c.Name : c.Topic, 4);
        var gloss = term ? Field(c.Gloss, 5) : null;
        if (subject is null || (term && gloss is null)) return ReflectReject.Field;
        if (!Clean(subject) || (gloss is not null && !Clean(gloss))) return ReflectReject.Wording;

        if (c.Tasks.Any(n => n < 1 || n > batch.Count)) return ReflectReject.Evidence;
        var tasks = c.Tasks.Distinct().Select(n => batch[n - 1]).ToList();
        if (tasks.Count < 2 || tasks.Any(t => !t.Actions.Intersect(allowed).Any())) return ReflectReject.Evidence;

        var contacts = tasks.Select(t => t.ContactId).Distinct().ToList();
        Guid? contact = null;
        if (c.Kind is MemoryKind.Work or MemoryKind.NotMine && contacts.OfType<Guid>().Count() < 2)
            return ReflectReject.Contacts;
        if (c.Kind == MemoryKind.Person)
        {
            if (contacts is not [Guid one]) return ReflectReject.Contacts;
            contact = one;
        }

        // Every word of the topic or name, everyday ones too, is in a summary; it has a content word, and every
        // summary has one of those.
        var subjectWords = MemoryText.FoldedWords(subject).ToHashSet();
        var content = subjectWords.Where(w => !MemoryText.IsCommon(w)).ToHashSet();
        var summaries = tasks.Select(t => MemoryText.FoldedWords(t.Summary).ToHashSet()).ToList();
        if (content.Count == 0 || !subjectWords.All(w => summaries.Any(s => s.Contains(w)))
            || summaries.Any(s => !s.Overlaps(content)))
            return ReflectReject.Grounding;
        // A gloss says what the name is, in type words or words of its tasks: nothing the tasks don't show.
        var glossWords = gloss is null ? [] : MemoryText.FoldedWords(gloss);
        if (gloss is not null && (glossWords.Count == 0
                                  || !glossWords.All(w => TypeWords.Contains(w) || summaries.Any(s => s.Contains(w)))))
            return ReflectReject.Grounding;

        // Work and person topics may not hold a contact's full name. A "not mine" topic may not hold any telling part
        // of one ("Jensen invoices"): it would steer a whole contact's mail away.
        if (!term && names.Any(n => n.IsSubsetOf(subjectWords))) return ReflectReject.Name;
        if (c.Kind == MemoryKind.NotMine
            && names.Any(n => n.Any(w => w.Count(char.IsLetter) >= 3 && !MemoryText.IsCommon(w) && subjectWords.Contains(w))))
            return ReflectReject.Name;

        var fields = term
            ? new NoteFields(MemoryKind.Term, Name: subject, Gloss: gloss)
            : new NoteFields(c.Kind!.Value, subject, contact);
        if (MemoryText.Key(fields) is null) return ReflectReject.Field;
        if (isDeleted(fields)) return ReflectReject.Deleted;

        note = new LearnedNote(fields, tasks.SelectMany(t => t.Actions.Intersect(allowed)
            .Select(a => new MemoryEvidence(t.TaskId, a, t.At))).ToList());
        return null;
    }

    /// <summary>The field trimmed, with single spaces; null unless it is 1 to <paramref name="maxWords"/> words of
    /// ASCII letters, digits, <c>'</c> and <c>-</c>, at most <see cref="MaxFieldChars"/> characters.</summary>
    private static string? Field(string? text, int maxWords)
    {
        var parts = (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var joined = string.Join(' ', parts);
        return parts.Length >= 1 && parts.Length <= maxWords && joined.Length <= MaxFieldChars && Allowed().IsMatch(joined)
            ? joined
            : null;
    }

    /// <summary>No deny-listed word, stem or phrase, no "n't", and nothing that looks like a number or secret: 8+
    /// digits in all, a run of 5+, or a long token mixing letters and digits.</summary>
    private static bool Clean(string text)
    {
        var tokens = MemoryText.Tokens(text);
        var bare = tokens.Select(t => t.Replace("'", "")).ToList();
        var spaced = $" {string.Join(' ', bare)} ";
        return text.Count(char.IsDigit) < 8
               && !tokens.Any(t => t.EndsWith("n't", StringComparison.Ordinal) || Denied.Contains(t.Split('\'')[0])
                                   || t.Count(char.IsDigit) >= 5 || (t.Length >= 8 && t.Any(char.IsDigit) && t.Any(char.IsLetter)))
               && !bare.Any(t => Denied.Contains(t) || DeniedStems.Any(s => t.StartsWith(s, StringComparison.Ordinal)))
               && !DeniedPhrases.Any(p => spaced.Contains($" {p} ", StringComparison.Ordinal));
    }

    /// <summary>Key words, accents folded, without the everyday ones ("send", "update", weekdays) that would ground
    /// anything.</summary>
    public static IEnumerable<string> ContentWords(string text) => MemoryText.FoldedWords(text).Where(w => !MemoryText.IsCommon(w));

    [GeneratedRegex(@"\A[A-Za-z0-9' -]+\z")]
    private static partial Regex Allowed();
}
