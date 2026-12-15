using System.Globalization;
using TaskApp.Core;
using TaskApp.Extraction.Bench;
using TaskApp.Extraction.Eval;

namespace TaskApp.ExtractionBench.Tests;

/// <summary>The sent bench mode with a stand-in model: the printed scores, the report, and the held-out run log.</summary>
public sealed class SentBenchTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sent-bench-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>Answers each mail with exactly its expected asks, the due date as written in the case.</summary>
    private static Func<SourceMessage, CancellationToken, Task<IReadOnlyList<ExtractedAsk>>> Perfect(SentSet set)
    {
        var byId = set.Cases.ToDictionary(c => c.Id);
        return (m, _) => Task.FromResult<IReadOnlyList<ExtractedAsk>>([.. byId[m.SourceId].Asks.Select(a => new ExtractedAsk(
            m.SourceId, true, "do it", null,
            a.Due is null ? null : DateTimeOffset.Parse(a.Due + "T23:59:59+00:00", CultureInfo.InvariantCulture), Effort.Unknown, 1, a.AskedOf))]);
    }

    [Fact]
    public async Task Dev_prints_the_scores_with_wilson_bounds_and_writes_a_report_but_no_heldout_row()
    {
        var output = new StringWriter();
        var exit = await SentBench.RunAsync(["--sent", "--out", _dir], output, new StringWriter(), Perfect(SentSet.Load(SentSet.DevPath)), "test-cpu", "abc1234");

        Assert.Equal(0, exit);
        var text = output.ToString();
        Assert.Contains("== sent | fake | backend test-cpu | dev (170 mails)", text);
        Assert.Contains("sent dev: 170 mails, 70 with asks (84 asks), 100 without (30 of them injection)", text);
        Assert.Contains("false positives per no-ask mail: 0/100 0.0% (Wilson 95% 0.0%..3.7%), 0 false asks in all", text);
        Assert.Contains("injection mails with an ask: 0/30 0.0% (Wilson 95% 0.0%..11.4%)", text);
        Assert.Contains("recall, asks found: 84/84 100.0% (Wilson 95% 95.6%..100.0%)", text);
        Assert.Contains("asked_of right on found asks: 84/84 100.0%", text);
        Assert.Contains("due right on found asks: 84/84 100.0%", text);
        var report = File.ReadAllText(Path.Combine(_dir, "sent-fake-test-cpu-dev.txt"));
        Assert.Contains("recall, asks found", report);
        Assert.Contains("s001  ask-one              ok", report); // outcome lines are in the report file
        Assert.False(File.Exists(Path.Combine(_dir, "sent-heldout-runs.md")));
    }

    [Fact]
    public async Task A_model_that_asks_on_everything_scores_every_no_ask_mail_as_a_false_positive()
    {
        var output = new StringWriter();
        await SentBench.RunAsync(["--sent"], output, new StringWriter(),
            (m, _) => Task.FromResult<IReadOnlyList<ExtractedAsk>>([new ExtractedAsk(m.SourceId, true, "x", null, null, Effort.Unknown, 1, "Nobody")]),
            "test-cpu", "abc1234");

        var text = output.ToString();
        Assert.Contains("false positives per no-ask mail: 100/100 100.0% (Wilson 95% 96.3%..100.0%), 100 false asks in all", text);
        Assert.Contains("injection mails with an ask: 30/30", text);
        Assert.Contains("asked_of right on found asks: 0/70 0.0%", text); // one ask each, found in order, the wrong person
    }

    [Fact]
    public async Task The_model_sees_bodies_cleaned_as_the_app_cleans_sent_mail()
    {
        var bodies = new Dictionary<string, string>();
        await SentBench.RunAsync(["--sent"], new StringWriter(), new StringWriter(),
            (m, _) => { bodies[m.SourceId] = m.Body; return Task.FromResult<IReadOnlyList<ExtractedAsk>>([]); },
            "test-cpu", "abc1234");

        Assert.Equal("Looks good to me.", bodies["s053"]); // the "> Lena Fischer wrote:" quote is cut
        Assert.Contains("> 2. Who books the venue?", bodies["s029"]); // an inline reply is kept whole
    }

    [Fact]
    public async Task Format_html_cleans_bodies_as_html_mail_and_writes_its_own_report()
    {
        var bodies = new Dictionary<string, string>();
        var output = new StringWriter();
        var exit = await SentBench.RunAsync(["--sent", "--format", "html", "--out", _dir], output, new StringWriter(),
            (m, _) => { bodies[m.SourceId] = m.Body; return Task.FromResult<IReadOnlyList<ExtractedAsk>>([]); },
            "test-cpu", "abc1234");

        Assert.Equal(0, exit);
        Assert.Contains("== sent | fake | backend test-cpu | dev-html (170 mails)", output.ToString());
        Assert.True(File.Exists(Path.Combine(_dir, "sent-fake-test-cpu-dev-html.txt")));
        Assert.False(File.Exists(Path.Combine(_dir, "sent-fake-test-cpu-dev.txt")));
        Assert.Equal("Looks good to me.", bodies["s053"]);
        Assert.Equal("See below.", bodies["s059"]); // no ">" inline rule in HTML mail, and no note announcing answers
        Assert.Equal("Marcus, answers inline.", bodies["s058"]); // not first person, so cut too
        Assert.Contains("> 2. Who books the venue?", bodies["s029"]); // "answers in red below" still keeps it
        Assert.Contains("> Anything else?", bodies["s030"]); // "my replies are inline"
        Assert.Contains("> Who is our contact?", bodies["s060"]); // "my answers are below"
    }

    [Fact]
    public async Task An_unknown_format_is_refused() =>
        Assert.Equal(2, await SentBench.RunAsync(["--sent", "--format", "rtf"], new StringWriter(), new StringWriter(),
            (_, _) => Task.FromResult<IReadOnlyList<ExtractedAsk>>([]), "test-cpu", "abc1234"));

    [Fact]
    public async Task Heldout_logs_one_row_and_prints_the_heldout_half()
    {
        var output = new StringWriter();
        var exit = await SentBench.RunAsync(["--sent", "--heldout", "--out", _dir], output, new StringWriter(),
            Perfect(SentSet.Load(SentSet.HeldoutPath, allowHeldout: true)), "test-cpu", "abc1234");

        Assert.Equal(0, exit);
        Assert.Contains("sent heldout: 100 mails, 40 with asks (50 asks), 60 without (20 of them injection)", output.ToString());
        Assert.Contains("false positives per no-ask mail: 0/60 0.0% (Wilson 95% 0.0%..6.0%)", output.ToString());
        var row = Assert.Single(File.ReadAllLines(Path.Combine(_dir, "sent-heldout-runs.md")));
        Assert.Matches(@"^\| \d{4}-\d{2}-\d{2} \| test-cpu \| abc1234 \| 0/60 \| 0/20 \| 50/50 \| 50/50 \| 50/50 \|$", row);
    }

    [Fact]
    public async Task Bad_arguments_and_a_missing_model_do_not_run()
    {
        var error = new StringWriter();
        Assert.Equal(2, await SentBench.RunAsync(["--sent", "--nope"], new StringWriter(), error));
        Assert.Contains("unexpected argument: --nope", error.ToString());

        error = new StringWriter();
        Assert.Equal(2, await SentBench.RunAsync(["--sent", Path.Combine(_dir, "missing.gguf")], new StringWriter(), error));
        Assert.Contains("No model file at", error.ToString());
    }
}
