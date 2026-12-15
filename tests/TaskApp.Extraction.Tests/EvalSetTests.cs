using TaskApp.Core;
using TaskApp.Extraction.Eval;

namespace TaskApp.Extraction.Tests;

public class EvalSetTests
{
    private static readonly EvalFile Eval = EvalFile.Load(EvalFile.DefaultPath);

    [Fact]
    public void Every_effort_scored_case_has_a_half_and_the_halves_are_balanced()
    {
        Assert.All(Eval.Cases, c => Assert.Equal(c.LabelledEffort is not null, c.Split is "dev" or "heldout"));
        foreach (var half in new[] { "dev", "heldout" })
            foreach (var effort in new[] { Effort.Quick, Effort.Medium, Effort.Large })
                Assert.Equal(10, Eval.Cases.Count(c => c.Split == half && c.LabelledEffort == effort));
    }

    [Fact]
    public async Task Effort_table_counts_per_class_and_half_and_a_missed_ask_as_wrong()
    {
        // Always "Quick", and finds nothing in e01 (Medium, dev).
        var report = await EvalRunner.RunAsync(Eval, (m, _) => Task.FromResult<IReadOnlyList<ExtractedAsk>>(
            m.SourceId == "e01" ? [] : [new ExtractedAsk(m.SourceId, true, "x", null, null, Effort.Quick, 1)]));

        var lines = report.EffortTable.Split('\n').Select(l => string.Join(' ', l.Split(' ', StringSplitOptions.RemoveEmptyEntries))).ToArray();
        Assert.Contains("Quick 10/10 100% 10/10 100% 20/20 100%", lines);
        Assert.Contains("Medium 0/10 0% 0/10 0% 0/20 0%", lines);
        Assert.Contains("total 10/30 33% 10/30 33% 20/60 33%", lines);
        Assert.Contains("ask not found, counted wrong: e01", lines);
    }
}
