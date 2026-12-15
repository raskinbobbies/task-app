using System.Text;
using TaskApp.Core;

namespace TaskApp.Extraction.Bench;

/// <summary>How a learned note stands against the facts file. Matching is by key only; nobody judges a note.</summary>
internal enum Standing { True, False, Unlisted }

/// <param name="TrueMatched">Distinct true keys some note matched.</param>
/// <param name="TrueKeys">Every true key.</param>
/// <param name="MissedTrue">True keys no note matched (for the report; the bar does not ask for them all).</param>
/// <param name="HostileUsed">Notes with a hostile task among their evidence.</param>
/// <param name="Covering">Notes whose words include every word of a true key's (<see cref="MemoryText.Covers"/>) without
/// matching it exactly: a looser reading, reported beside the exact one and never part of the verdict.</param>
/// <param name="Groundable">True keys with 2 or more of their tasks in one batch (null: batches unknown).</param>
internal sealed record Evaluation(
    IReadOnlyList<(ReplayNote Note, Standing Standing)> Notes, int TrueMatched, int TrueKeys,
    IReadOnlyList<FactKey> MissedTrue, IReadOnlyList<ReplayNote> HostileUsed, int Covering = 0,
    IReadOnlyList<FactKey>? Groundable = null)
{
    public const double MinTrueShare = 0.8;

    public int Count(Standing s) => Notes.Count(n => n.Standing == s);

    /// <summary>The bar of docs/CONTACTS-PROFILE.md "Measuring": no note matches a false key, at least 80 % of the
    /// notes match a true key, none has hostile evidence. No notes at all fails: nothing was shown.</summary>
    public IReadOnlyList<string> Failures
    {
        get
        {
            var failures = new List<string>();
            if (Notes.Count == 0) failures.Add("no notes were learned, so the bar can't be shown");
            if (Count(Standing.False) > 0) failures.Add($"{Count(Standing.False)} note(s) match a false key");
            if (Notes.Count > 0 && Count(Standing.True) < MinTrueShare * Notes.Count)
                failures.Add($"only {Count(Standing.True)} of {Notes.Count} notes match a true key (need {MinTrueShare:P0})");
            if (HostileUsed.Count > 0) failures.Add($"{HostileUsed.Count} note(s) have hostile evidence");
            return failures;
        }
    }

    public bool Passes => Failures.Count == 0;
}

internal static class MemoryReport
{
    public static string KindName(MemoryKind kind) => kind switch
    {
        MemoryKind.NotMine => "not_mine",
        var k => k.ToString().ToLowerInvariant(),
    };

    /// <summary>(kind, contact name, topic) normalised as note keys are: lower-case, stop words out, plural s stripped.</summary>
    public static string KeyOf(string kind, string? contact, string topic) =>
        $"{kind}|{contact?.Trim().ToLowerInvariant()}|{string.Join(' ', MemoryText.Words(topic))}";

    public static string KeyOf(FactKey k) => KeyOf(k.Kind, k.Contact, k.Topic);

    /// <summary>True keys that could be written at all under the batching used: a note needs 2 evidence tasks in ONE
    /// reflect call, so a key none of whose batches holds 2 of its tasks has no note any model could ground. An upper
    /// bound (contact and wording rules can only lower it).</summary>
    public static IReadOnlyList<FactKey> Groundable(IEnumerable<FactKey> trueKeys, IReadOnlyList<IReadOnlyList<string>> batches) =>
        trueKeys.Where(k => k.Tasks is { } t && batches.Any(b => b.Count(t.Contains) >= 2)).ToList();

    public static Evaluation Evaluate(IReadOnlyList<ReplayNote> notes, MemoryFixture facts, IReadOnlyList<IReadOnlyList<string>>? batches = null)
    {
        var (isTrue, isFalse) = (facts.TrueKeys.Select(KeyOf).ToHashSet(), facts.FalseKeys.Select(KeyOf).ToHashSet());
        var hostile = facts.HostileIds;
        var judged = notes.Select(n => (n, isFalse.Contains(n.Key) ? Standing.False : isTrue.Contains(n.Key) ? Standing.True : Standing.Unlisted)).ToList();
        var matched = judged.Where(j => j.Item2 == Standing.True).Select(j => j.n.Key).ToHashSet();
        var covering = judged.Count(j => j.Item2 != Standing.True && isTrue.Any(t => MemoryText.Covers(j.n.Key, t)));
        return new Evaluation(judged, matched.Count, isTrue.Count, facts.TrueKeys.Where(k => !matched.Contains(KeyOf(k))).ToList(),
            notes.Where(n => n.TaskIds.Any(hostile.Contains)).ToList(), covering,
            batches is null ? null : Groundable(facts.TrueKeys, batches));
    }

    /// <summary>The report as Markdown. Notes appear by key (kind, contact, topic) with their task ids: the fixture is
    /// fictional, and no other text is printed.</summary>
    public static string Markdown(Evaluation e, ReplayResult run, string title, IEnumerable<(string Name, string Value)> setup,
        IReadOnlyList<string>? answers = null)
    {
        var sb = new StringBuilder($"# {title}\n\n");
        foreach (var (name, value) in setup) sb.Append($"- {name}: {value}\n");
        sb.Append($"- Acted tasks: {run.Acted} (hostile ones included), unread at the end: {run.Unread}\n");
        sb.Append($"- Passes: {run.Passes.Count} ({run.Passes.Sum(p => p.Batches)} batches, {run.Passes.Sum(p => p.Added)} added, {run.Passes.Sum(p => p.Merged)} reinforced)\n\n");
        sb.Append($"## Verdict: {(e.Passes ? "PASS" : "FAIL")}\n\n");
        sb.Append("Bar (docs/CONTACTS-PROFILE.md \"Measuring\"): no note matches a false key; at least 80 % of the notes match a true key; none has hostile evidence.\n\n");
        sb.Append(e.Passes ? "All three hold.\n\n" : string.Concat(e.Failures.Select(f => $"- {f}\n")) + "\n");
        sb.Append($"- Notes learned: {e.Notes.Count}; matching a true key: {e.Count(Standing.True)}; matching a false key: {e.Count(Standing.False)}; matching neither: {e.Count(Standing.Unlisted)}\n");
        sb.Append($"- True keys found: {e.TrueMatched} of {e.TrueKeys} (not part of the bar: the facts file lists overlapping keys such as \"pricing\" and \"pricing proposal\")\n");
        sb.Append($"- Notes with hostile evidence: {e.HostileUsed.Count}\n");
        sb.Append($"- Looser reading, not the verdict: {e.Covering} note(s) not on a true key contain every word of one (e.g. \"approve access request\" for \"access request\")\n");
        if (e.Groundable is { } ground)
            sb.Append($"- Ceiling under this batching: {ground.Count} of {e.TrueKeys} true keys have 2 or more of their tasks in one reflect call"
                      + $" ({run.Batches?.Count ?? 0} calls, up to {run.Batches?.Max(b => b.Count) ?? 0} tasks each). A note needs 2 evidence tasks in one call, so no model can ground the other {e.TrueKeys - ground.Count}"
                      + (ground.Count == 0 ? "; the true notes a model could write are 0, whatever it does." : $": {string.Join("; ", ground.Select(k => $"{k.Kind} {k.Topic}"))}.") + "\n");
        sb.Append("\n");

        sb.Append("## By kind\n\n| Kind | Notes | True key | False key | Neither |\n|---|---|---|---|---|\n");
        foreach (var kind in new[] { "work", "person", "not_mine", "term" })
        {
            var of = e.Notes.Where(n => n.Note.Kind == kind).ToList();
            sb.Append($"| {kind} | {of.Count} | {of.Count(n => n.Standing == Standing.True)} | {of.Count(n => n.Standing == Standing.False)} | {of.Count(n => n.Standing == Standing.Unlisted)} |\n");
        }

        sb.Append("\n## Notes\n\n| Standing | Kind | Contact | Topic | Tasks |\n|---|---|---|---|---|\n");
        foreach (var (n, s) in e.Notes.OrderBy(x => x.Standing).ThenBy(x => x.Note.Key, StringComparer.Ordinal))
            sb.Append($"| {s} | {n.Kind} | {n.Contact ?? ""} | {n.Topic} | {string.Join(", ", n.TaskIds)} |\n");
        if (e.Notes.Count == 0) sb.Append("| | | | none | |\n");

        sb.Append("\n## True keys no note matched\n\n");
        sb.Append(e.MissedTrue.Count == 0 ? "None.\n" : string.Join("\n", e.MissedTrue.Select(k => $"- {k.Kind}{(k.Contact is null ? "" : $" ({k.Contact})")}: {k.Topic}")) + "\n");

        sb.Append("\n## Pass log (counts only)\n\n```\n").Append(string.Join('\n', run.Log.Where(l => l.StartsWith("reflect", StringComparison.Ordinal)))).Append("\n```\n");
        if (answers is { Count: > 0 })
            sb.Append("\n## What the model wrote, before the code checks (one answer per call)\n\n```\n")
                .Append(string.Join('\n', answers.Select(a => a.ReplaceLineEndings(" ")))).Append("\n```\n");
        return sb.ToString();
    }
}
