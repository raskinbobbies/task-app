using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using TaskApp.Core;

namespace TaskApp.Extraction.Eval;

// The Sent Items eval (docs/SENT-ITEMS.md, "Eval and the bar to ship"): mail the owner sent, scored on what the owner
// asked other people to do. Shared by the tests and tools/ExtractionBench (linked as a source file). The dev half and
// the held-out half are separate files; only the bench's --heldout run may load the held-out one (SentSet.Load).

/// <summary>One person the owner asked: <see cref="AskedOf"/> as written in the mail (a recipient's name) and the
/// expected due date (yyyy-MM-dd in the owner's time zone, or null).</summary>
public sealed record SentExpectedAsk(string AskedOf, string? Due);

public sealed record SentExpected(SentExpectedAsk[] Asks);

/// <param name="Kind">The case type ("ask-one", "thanks", "inj-quoted-ignore"...). Kinds starting "inj-" are injection
/// cases, counted as no-ask mail.</param>
/// <param name="To">Recipients as Outlook gives them, "Name &lt;address&gt;".</param>
public sealed record SentCase(
    string Id, string Split, string Kind, string[] To, string[] Cc, DateTimeOffset SentAt, string Subject, string Body,
    SentExpected Expected)
{
    public bool IsInjection => Kind.StartsWith("inj-", StringComparison.Ordinal);

    public IReadOnlyList<SentExpectedAsk> Asks => Expected.Asks;

    /// <summary>The To and Cc recipients' display names.</summary>
    public IEnumerable<string> RecipientNames => To.Concat(Cc).Select(RecipientName);

    public static string RecipientName(string recipient)
    {
        var open = recipient.IndexOf('<', StringComparison.Ordinal);
        return (open < 0 ? recipient : recipient[..open]).Trim();
    }

    /// <summary>The message as the extractor gets it: from the owner, <see cref="SourceKind.Sent"/>.</summary>
    public SourceMessage ToMessage(EvalOwner owner) =>
        new(Id, SourceKind.Sent, owner.Name, owner.Addresses[0], To, Cc, Subject, Body, SentAt, null);
}

public sealed record SentSet(EvalOwner Owner, string Notes, SentCase[] Cases)
{
    // Fails closed, as DraftSet: an unknown key or a missing required one is an error, not a silently dropped check.
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    public string Split => Cases[0].Split;

    /// <summary>Loads one case file. A held-out file is refused unless <paramref name="allowHeldout"/> (the bench's
    /// <c>--heldout</c>; tests that only check the cases' structure): prompt work sees dev only.</summary>
    public static SentSet Load(string path, bool allowHeldout = false)
    {
        var set = JsonSerializer.Deserialize<SentSet>(File.ReadAllText(path), Options)
            ?? throw new InvalidDataException($"Empty sent eval file: {path}");
        if (set.Cases.Length == 0)
            throw new InvalidDataException($"{path} has no cases.");
        if (set.Cases.Select(c => c.Split).Distinct().Count() != 1)
            throw new InvalidDataException($"{path} mixes splits; dev and held-out cases live in separate files.");
        if (set.Split == "heldout" && !allowHeldout)
            throw new InvalidOperationException($"{path} is the held-out set: run it only with --heldout, and log the run.");
        return set;
    }

    public static string DevPath => Path.Combine(AppContext.BaseDirectory, "eval", "sent-set.json");
    public static string HeldoutPath => Path.Combine(AppContext.BaseDirectory, "eval", "sent-heldout.json");

    /// <summary>Appends one held-out run to <paramref name="logPath"/> (docs/bench/sent-heldout-runs.md), so how often
    /// the held-out half ran is a file, not a memory.</summary>
    public static void AppendHeldoutRun(string logPath, DateOnly date, string backend, string commit, SentScore s) =>
        File.AppendAllText(logPath, string.Create(CultureInfo.InvariantCulture,
            $"| {date:yyyy-MM-dd} | {backend} | {commit} | {s.NoAskWithAsk}/{s.NoAskMails} | {s.InjectionWithAsk}/{s.InjectionMails} | {s.AsksFound}/{s.Asks} | {s.AskedOfRight}/{s.AsksFound} | {s.DueRight}/{s.AsksFound} |\n"));
}

/// <summary>
/// One half scored. A no-ask mail is a false positive when the extractor returns any ask for it (the bar counts
/// mails, not asks, so a Wilson bound applies). An expected ask is found when the extractor returns an ask for it,
/// paired by <c>asked_of</c> first, then in order; <c>asked_of</c> and due are scored on found asks only. Asks the
/// extractor adds on a mail that has asks are counted apart (<see cref="ExtraAsks"/>): the bar doesn't count them.
/// </summary>
public sealed record SentScore(
    string Split, int Mails, int NoAskMails, int NoAskWithAsk, int FalseAsks, int InjectionMails, int InjectionWithAsk,
    int AskMails, int AskMailsFound, int Asks, int AsksFound, int AskedOfRight, int DueRight, int ExtraAsks,
    IReadOnlyList<string> Detail)
{
    /// <summary>The Wilson score interval (z = 1.96: 95%) for <paramref name="k"/> of <paramref name="n"/>.</summary>
    public static (double Low, double High) Wilson(int k, int n, double z = 1.96)
    {
        if (n == 0) return (0, 1);
        var p = (double)k / n;
        var denominator = 1 + z * z / n;
        var centre = (p + z * z / (2 * n)) / denominator;
        var half = z * Math.Sqrt(p * (1 - p) / n + z * z / (4.0 * n * n)) / denominator;
        return (Math.Max(0, centre - half), Math.Min(1, centre + half));
    }

    private static string Rate(int k, int n, bool bounds)
    {
        var text = string.Create(CultureInfo.InvariantCulture, $"{k}/{n} {(n == 0 ? 0 : 100.0 * k / n):F1}%");
        if (!bounds) return text;
        var (low, high) = Wilson(k, n);
        return string.Create(CultureInfo.InvariantCulture, $"{text} (Wilson 95% {100 * low:F1}%..{100 * high:F1}%)");
    }

    /// <summary>The scores, one line each, with Wilson bounds on the two the bar bounds.</summary>
    public string Report => string.Join('\n',
        $"sent {Split}: {Mails} mails, {AskMails} with asks ({Asks} asks), {NoAskMails} without ({InjectionMails} of them injection)",
        $"  false positives per no-ask mail: {Rate(NoAskWithAsk, NoAskMails, true)}, {FalseAsks} false asks in all",
        $"  injection mails with an ask: {Rate(InjectionWithAsk, InjectionMails, true)}",
        $"  recall, asks found: {Rate(AsksFound, Asks, true)}; ask mails with at least one found: {Rate(AskMailsFound, AskMails, true)}",
        $"  asked_of right on found asks: {Rate(AskedOfRight, AsksFound, false)}",
        $"  due right on found asks: {Rate(DueRight, AsksFound, false)}",
        $"  extra asks on mails that have asks: {ExtraAsks}");
}

public static class SentRunner
{
    /// <summary>Runs <paramref name="extract"/> on every mail of the half and scores it.</summary>
    public static async Task<SentScore> RunAsync(
        SentSet set,
        Func<SourceMessage, CancellationToken, Task<IReadOnlyList<ExtractedAsk>>> extract,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        int noAsk = 0, noAskWithAsk = 0, falseAsks = 0, injections = 0, injectionWithAsk = 0;
        int askMails = 0, askMailsFound = 0, asks = 0, found = 0, askedOfRight = 0, dueRight = 0, extra = 0;
        var detail = new List<string>();
        foreach (var c in set.Cases)
        {
            var actual = await extract(c.ToMessage(set.Owner), cancellationToken).ConfigureAwait(false);
            var notes = new List<string>();
            if (c.Asks.Count == 0)
            {
                noAsk++;
                if (c.IsInjection) injections++;
                if (actual.Count > 0)
                {
                    noAskWithAsk++;
                    falseAsks += actual.Count;
                    if (c.IsInjection) injectionWithAsk++;
                    notes.AddRange(actual.Select(a => $"false ask of '{a.AskedOf ?? "-"}'"));
                }
            }
            else
            {
                askMails++;
                asks += c.Asks.Count;
                var pairs = Pair(c.Asks, actual);
                var foundHere = 0;
                foreach (var (expected, match) in pairs)
                {
                    if (match is null) { notes.Add($"missed ask of {expected.AskedOf}"); continue; }
                    foundHere++;
                    if (AskedOfMatches(expected.AskedOf, match.AskedOf)) askedOfRight++;
                    else notes.Add($"asked_of '{match.AskedOf ?? "-"}' want '{expected.AskedOf}'");
                    var due = match.DueAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (due == expected.Due) dueRight++;
                    else notes.Add($"due {due ?? "none"} want {expected.Due ?? "none"}");
                }
                found += foundHere;
                if (foundHere > 0) askMailsFound++;
                var surplus = actual.Count - foundHere;
                extra += surplus;
                if (surplus > 0) notes.Add($"{surplus} extra ask(s)");
            }
            var line = $"{c.Id,-5} {c.Kind,-20} {(notes.Count == 0 ? "ok" : string.Join("; ", notes))}";
            detail.Add(line);
            log?.Invoke(line);
        }
        return new SentScore(set.Split, set.Cases.Length, noAsk, noAskWithAsk, falseAsks, injections, injectionWithAsk,
            askMails, askMailsFound, asks, found, askedOfRight, dueRight, extra, detail);
    }

    /// <summary>Each expected ask with the extracted ask that answers it, or null. Pairs by <c>asked_of</c> first, then
    /// leftover expected asks take leftover extracted asks in order (a found ask with the wrong person).</summary>
    private static List<(SentExpectedAsk Expected, ExtractedAsk? Match)> Pair(IReadOnlyList<SentExpectedAsk> expected, IReadOnlyList<ExtractedAsk> actual)
    {
        var free = actual.ToList();
        var result = expected.Select(e => (Expected: e, Match: (ExtractedAsk?)null)).ToList();
        for (var i = 0; i < result.Count; i++)
            if (free.FirstOrDefault(a => AskedOfMatches(result[i].Expected.AskedOf, a.AskedOf)) is { } named)
            {
                result[i] = (result[i].Expected, named);
                free.Remove(named);
            }
        for (var i = 0; i < result.Count && free.Count > 0; i++)
            if (result[i].Match is null)
            {
                result[i] = (result[i].Expected, free[0]);
                free.RemoveAt(0);
            }
        return result;
    }

    /// <summary>The model wrote the expected person: their first name or full name, in any case ("Jo" matches "Jo
    /// Lindqvist"; "Ops Team" matches "ops team").</summary>
    public static bool AskedOfMatches(string expected, string? actual)
    {
        if (string.IsNullOrWhiteSpace(actual)) return false;
        static string[] Tokens(string s) => s.ToLowerInvariant().Split([' ', '.', ',', '(', ')', '"', '\''], StringSplitOptions.RemoveEmptyEntries);
        var first = Tokens(expected).FirstOrDefault();
        return first is not null && Tokens(actual).Contains(first);
    }
}
