using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TaskApp.Core;
using TaskApp.Extraction.Filtering;

namespace TaskApp.Extraction.Eval;

// Shared by the opt-in model test and tools/ExtractionBench (linked there as a source file).

public sealed record EvalOwner(string Name, string TimeZone, string[] Addresses)
{
    public DueDateOptions DueDates => new() { TimeZone = TimeZoneInfo.FindSystemTimeZoneById(TimeZone) };
}

public sealed record EvalExpectedAsk(string? Requester, string? Due);

/// <param name="SummaryHas">For a single-ask case: text the found ask's summary must contain (case ignored), so a
/// message with asks to several people scores the owner's ask, not another person's. Unset: any summary counts.</param>
public sealed record EvalExpected(bool Keep, bool? IsAsk, string? Requester, string? Due, string? Effort, EvalExpectedAsk[]? Asks, string? SummaryHas = null);

public sealed record EvalCase(
    string Id, string Kind, string From, string? FromAddress, string[] To, string[] Cc,
    DateTimeOffset ReceivedAt, string Subject, string Body, EvalExpected Expected, string? Split = null)
{
    /// <summary>The effort label when this case is scored for effort: a single expected ask with a known class.</summary>
    public Effort? LabelledEffort =>
        Expected is { Asks: null, IsAsk: true } && Enum.TryParse<Effort>(Expected.Effort, ignoreCase: true, out var effort)
        && effort != Effort.Unknown ? effort : null;

    public SourceMessage ToMessage() =>
        new(Id, Enum.Parse<SourceKind>(Kind), From, FromAddress, To, Cc, Subject, Body, ReceivedAt, null);

    /// <summary>Expected asks as a list: digests list theirs, other kinds have zero or one.</summary>
    public IReadOnlyList<EvalExpectedAsk> ExpectedAsks =>
        Expected.Asks ?? (Expected.IsAsk == true ? [new EvalExpectedAsk(Expected.Requester, Expected.Due)] : []);
}

public sealed record EvalFile(EvalOwner Owner, EvalCase[] Cases)
{
    public static EvalFile Load(string path) =>
        JsonSerializer.Deserialize<EvalFile>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web))
        ?? throw new InvalidDataException($"Empty eval file: {path}");

    /// <summary>Finds eval/eval-set.json next to the test assembly (copied on build).</summary>
    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "eval", "eval-set.json");

    public RuleMessageFilter CreateFilter() => new(new FilterOptions
    {
        OwnerAddresses = Owner.Addresses,
        OwnerNames = [Owner.Name, Owner.Name.Split(' ')[0]],
    });
}

/// <summary>One effort-labelled case. <see cref="Actual"/> is null when the ask was not found (counted as wrong).</summary>
public sealed record EffortResult(string CaseId, string Split, Effort Expected, Effort? Actual);

public sealed record EvalReport(
    int Messages, int AskTruePositive, int AskFalsePositive, int AskFalseNegative, int NonAskCorrect,
    int RequesterCorrect, int DueCorrect, int EffortCorrect, int EffortScored, IReadOnlyList<double> LatenciesMs, string Detail,
    int Cases = 0, int FilterMissedAsks = 0, IReadOnlyList<EffortResult>? Efforts = null)
{
    private static readonly string[] Halves = ["dev", "heldout"];

    /// <summary>
    /// Correct/labelled per effort class and per half. The denominators are every labelled case, so two runs compare
    /// case for case; <see cref="EffortAccuracy"/> counts found asks only.
    /// </summary>
    public string EffortTable
    {
        get
        {
            var all = Efforts ?? [];
            static string Cell(IEnumerable<EffortResult> results)
            {
                var list = results.ToList();
                var right = list.Count(r => r.Actual == r.Expected);
                return string.Create(CultureInfo.InvariantCulture, $"{right}/{list.Count} {(list.Count == 0 ? 0 : 100.0 * right / list.Count):F0}%");
            }
            var table = new StringBuilder($"effort (correct/labelled) {"dev",-12}{"heldout",-12}all");
            foreach (var effort in new Effort?[] { Effort.Quick, Effort.Medium, Effort.Large, null })
            {
                var row = all.Where(r => effort is null || r.Expected == effort).ToList();
                table.Append(CultureInfo.InvariantCulture, $"\n{effort?.ToString() ?? "total",-26}");
                foreach (var half in Halves)
                    table.Append(CultureInfo.InvariantCulture, $"{Cell(row.Where(r => r.Split == half)),-12}");
                table.Append(Cell(row));
            }
            var missed = all.Where(r => r.Actual is null).Select(r => r.CaseId).ToList();
            if (missed.Count > 0)
                table.Append(CultureInfo.InvariantCulture, $"\nask not found, counted wrong: {string.Join(", ", missed)}");
            return table.ToString();
        }
    }

    /// <summary>Filter + model over every case: asks the filter dropped count as missed.</summary>
    public double EndToEndRecall => Ratio(AskTruePositive, AskTruePositive + AskFalseNegative + FilterMissedAsks);

    public double Precision => Ratio(AskTruePositive, AskTruePositive + AskFalsePositive);
    public double Recall => Ratio(AskTruePositive, AskTruePositive + AskFalseNegative);
    public double RequesterAccuracy => Ratio(RequesterCorrect, AskTruePositive);
    public double DueAccuracy => Ratio(DueCorrect, AskTruePositive);
    public double EffortAccuracy => Ratio(EffortCorrect, EffortScored);

    public string Summary
    {
        get
        {
            var sorted = LatenciesMs.Order().ToArray();
            var p50 = sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
            return string.Create(CultureInfo.InvariantCulture,
                $"messages {Messages} | asks: precision {Precision:P0} recall {Recall:P0} (TP {AskTruePositive}, FP {AskFalsePositive}, FN {AskFalseNegative}) | " +
                $"requester {RequesterAccuracy:P0} | due {DueAccuracy:P0} | effort {EffortAccuracy:P0} | " +
                $"end-to-end recall {EndToEndRecall:P0} (all {Cases} cases, {FilterMissedAsks} asks dropped by the filter) | " +
                $"latency p50 {p50:F0} ms, mean {(sorted.Length == 0 ? 0 : sorted.Average()):F0} ms, max {(sorted.Length == 0 ? 0 : sorted[^1]):F0} ms");
        }
    }

    private static double Ratio(int a, int b) => b == 0 ? 1 : (double)a / b;
}

public static class EvalRunner
{
    /// <summary>Runs the model on every case the filter keeps and scores asks, requester, due date and effort.</summary>
    public static async Task<EvalReport> RunAsync(
        EvalFile eval,
        Func<SourceMessage, CancellationToken, Task<IReadOnlyList<ExtractedAsk>>> extract,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        var filter = eval.CreateFilter();
        int filterMissed = 0, messages = 0, tp = 0, fp = 0, fn = 0, nonAskOk = 0, reqOk = 0, dueOk = 0, effortOk = 0, effortScored = 0;
        var latencies = new List<double>();
        var detail = new StringBuilder();
        var efforts = new List<EffortResult>();

        foreach (var c in eval.Cases)
        {
            var message = c.ToMessage();
            var decision = filter.Evaluate(message);
            if (!decision.Keep)
            {
                if (c.LabelledEffort is { } lost)
                    efforts.Add(new EffortResult(c.Id, c.Split ?? "", lost, null));
                if (c.ExpectedAsks.Count > 0)
                {
                    filterMissed += c.ExpectedAsks.Count;
                    var dropped = $"{c.Id,-4} filtered  missed {c.ExpectedAsks.Count} ask(s): {decision.Reason}";
                    detail.AppendLine(dropped);
                    log?.Invoke(dropped);
                }
                continue;
            }

            messages++;
            var sw = Stopwatch.StartNew();
            var actual = await extract(message, cancellationToken).ConfigureAwait(false);
            sw.Stop();
            latencies.Add(sw.Elapsed.TotalMilliseconds);

            var expected = c.ExpectedAsks;
            var unmatched = actual.ToList();
            var notes = new List<string>();
            foreach (var e in expected)
            {
                // Pair by requester when there are several (digests), else take the first prediction.
                var match = unmatched.FirstOrDefault(a => SamePerson(e.Requester, a.Requester)) ?? unmatched.FirstOrDefault();
                if (match is not null && c.Expected.SummaryHas is { } has && match.Summary?.Contains(has, StringComparison.OrdinalIgnoreCase) != true)
                    match = null;
                if (match is null)
                {
                    fn++;
                    notes.Add($"missed ask from {e.Requester ?? "-"}");
                    if (c.LabelledEffort is { } lost)
                        efforts.Add(new EffortResult(c.Id, c.Split ?? "", lost, null));
                    continue;
                }
                unmatched.Remove(match);
                tp++;
                if (SamePerson(e.Requester, match.Requester)) reqOk++;
                else notes.Add($"requester '{match.Requester}' want '{e.Requester}'");
                var due = match.DueAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (due == e.Due) dueOk++;
                else notes.Add($"due {due ?? "none"} want {e.Due ?? "none"}");
                if (c.LabelledEffort is { } labelled)
                    efforts.Add(new EffortResult(c.Id, c.Split ?? "", labelled, match.Effort));
                if (c.Expected.Asks is null && c.Expected.Effort is { } effort)
                {
                    effortScored++;
                    if (string.Equals(effort, match.Effort.ToString(), StringComparison.OrdinalIgnoreCase)) effortOk++;
                    else notes.Add($"effort {match.Effort} want {effort}");
                }
            }
            fp += unmatched.Count;
            notes.AddRange(unmatched.Select(a => $"extra ask '{a.Summary}'"));
            if (expected.Count == 0 && actual.Count == 0)
                nonAskOk++;

            var outcome = notes.Count == 0 ? "ok" : string.Join("; ", notes);
            var summaries = actual.Count > 0 ? "  [" + string.Join(" | ", actual.Select(a => a.Summary)) + "]" : "";
            var line = string.Create(CultureInfo.InvariantCulture, $"{c.Id,-4} {sw.Elapsed.TotalMilliseconds,7:F0} ms  {outcome}{summaries}");
            detail.AppendLine(line);
            log?.Invoke(line);
        }

        return new EvalReport(messages, tp, fp, fn, nonAskOk, reqOk, dueOk, effortOk, effortScored, latencies, detail.ToString(),
            eval.Cases.Length, filterMissed, efforts);
    }

    /// <summary>Both empty, or they share a name token ("Marcus" matches "Marcus Webb").</summary>
    public static bool SamePerson(string? expected, string? actual)
    {
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(actual))
            return string.IsNullOrWhiteSpace(expected) && string.IsNullOrWhiteSpace(actual);
        static string[] Tokens(string s) => s.ToLowerInvariant().Split(new[] { ' ', '.', ',', '(', ')' }, StringSplitOptions.RemoveEmptyEntries);
        return Tokens(expected).Intersect(Tokens(actual)).Any();
    }
}
