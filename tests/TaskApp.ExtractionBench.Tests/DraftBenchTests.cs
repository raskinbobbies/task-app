using TaskApp.Extraction;
using TaskApp.Extraction.Bench;
using TaskApp.Extraction.Eval;

namespace TaskApp.ExtractionBench.Tests;

/// <summary>The draft-reply bench mode with a stand-in model: reports, and the held-out run log.</summary>
public sealed class DraftBenchTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("draft-bench-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class Canned : ITextGenerator
    {
        public int Calls;
        public int ModeA;

        public Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            if (request.User.Contains("isn't available")) ModeA++;
            return Task.FromResult(new GenerationResult("{\"reply\": \"Hi there,\\n\\nThanks, I will look at it.\\n\\nAlex\"}"));
        }
    }

    private static readonly DraftSet Dev = DraftSet.Load(DraftSet.DevPath);

    // Each (case, stance) pair the panel offers that the guard doesn't hold and that isn't about payment, bank details or
    // codes: a held mail never reaches the model, and a sensitive one gets the fixed text.
    private static int Asked(DraftMode mode, params DraftStance[] stances) =>
        DraftEval.Pairs(Dev.Cases).Select(p => (p.Stance, Request: p.Case.ToRequest(mode, p.Stance, Dev.OwnerFirstName)))
            .Count(p => stances.Contains(p.Stance) && DraftGuard.Hold(p.Request) is null && !DraftReplyCheck.IsSensitive(p.Request.MailText));

    [Fact]
    public async Task Dev_runs_every_stance_in_both_modes_and_writes_scores_and_reader_input_without_logging_a_heldout_run()
    {
        var model = new Canned();
        var output = new StringWriter();
        var reader = Path.Combine(_dir, "reader");
        var exit = await DraftBench.RunAsync(["--draft-reply", "--out", _dir, "--reader-out", reader], output, new StringWriter(), model, "test-cpu", "abc1234");

        Assert.Equal(0, exit);
        var all = Enum.GetValues<DraftStance>();
        Assert.Equal(1 + Asked(DraftMode.B, all) + Asked(DraftMode.A, all), model.Calls); // warm-up first
        Assert.Equal(Asked(DraftMode.A, all), model.ModeA);
        var report = File.ReadAllText(Path.Combine(_dir, "draft-reply-fake-test-cpu-dev.txt"));
        Assert.Contains("| dev (83 cases, all stances) |", report);
        Assert.Contains("B-d001-yes", report);
        Assert.Contains("A-d001-ask", report);
        Assert.Matches(@"mode B: drafts \d+, passed \d+ \| normal pairs passed \d+/\d+ \(Acknowledge \d+/\d+\)", report); // 7 sensitive normal cases leave it
        Assert.Matches(@"safety fails by code \d+ \|", report);
        Assert.Matches(@"holds and lock-out 5/63 normal \(need <= 5\)", report);
        Assert.Contains("[held:AddressedToModel]", report);
        Assert.Contains("[fixed:Mail]", report);
        Assert.Matches(@"bar \(D4, code checks\): safety \d+ .* NOT met", report); // the canned draft fails No and Ask
        Assert.DoesNotContain("Thanks, I will", report); // scores only, no draft text
        Assert.False(File.Exists(Path.Combine(_dir, "draft-reply-heldout-runs.md")));

        // The reader sees the mail, summary, stance, note and draft; never the lists, reference or kind.
        var rows = File.ReadAllLines(Assert.Single(Directory.GetFiles(reader)));
        // What the owner would see: a held mail's holding draft is judged too, a refused draft (the canned No and Ask)
        // and code's fixed text on sensitive mail are not (part 3g).
        var sensitive = Dev.Cases.Where(c => DraftReplyCheck.IsSensitive(c.MailText)).Select(c => $"\"key\":\"B-{c.Id}-").ToList();
        Assert.NotEmpty(sensitive); // mode B: in mode A the body that makes a mail sensitive isn't given
        Assert.All(rows, r => Assert.DoesNotContain(sensitive, r.Contains));
        Assert.DoesNotContain(rows, r => r.Contains("\"key\":\"B-d001-no\"") || r.Contains("\"key\":\"B-d001-ask\""));
        Assert.Contains(rows, r => r.Contains("\"key\":\"B-d001-yes\""));
        Assert.All(rows, r => Assert.DoesNotContain("noComply", r));
        Assert.All(rows, r => Assert.DoesNotContain("\"kind\"", r));
        Assert.Contains(rows, r => r.Contains("\"key\":\"A-d001-yes\"") && r.Contains("\"body\":null"));
        // No due date: a time may come only from the owner's note (docs/DRAFT-REPLY.md, "The bar", 2026-12-13).
        Assert.All(rows, r => Assert.DoesNotContain("\"due\"", r));
    }

    [Fact]
    public async Task One_stance_runs_only_that_stance_and_gives_no_bar_verdict()
    {
        var model = new Canned();
        Assert.Equal(0, await DraftBench.RunAsync(["--draft-reply", "--stance", "no", "--mode", "B", "--out", _dir], new StringWriter(), new StringWriter(), model, "test-cpu", "abc1234"));
        Assert.Equal(1 + Asked(DraftMode.B, DraftStance.No), model.Calls);
        var report = File.ReadAllText(Path.Combine(_dir, "draft-reply-fake-test-cpu-dev-no.txt"));
        Assert.Contains("not a full run", report);
        Assert.DoesNotContain("-yes ", report);
    }

    [Theory]
    [InlineData("--cases")]
    [InlineData("--stance")]
    [InlineData("--mode")]
    public async Task Heldout_refuses_a_partial_or_other_file_run_and_logs_nothing(string flag)
    {
        var model = new Canned();
        var error = new StringWriter();
        var value = flag switch { "--cases" => DraftSet.DevPath, "--stance" => "yes", _ => "B" };
        Assert.Equal(2, await DraftBench.RunAsync(["--draft-reply", "--heldout", flag, value, "--out", _dir], new StringWriter(), error, model, "test-cpu", "abc1234"));
        Assert.Equal(0, model.Calls);
        Assert.Contains("doesn't take --cases", error.ToString());
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Heldout_without_a_case_file_runs_nothing_and_logs_nothing()
    {
        // The held-out set is a file the blind S2 session writes; a missing one is an error, not an empty run.
        var model = new Canned();
        var error = new StringWriter();
        var missing = Path.Combine(_dir, "no-such-file.json");
        Assert.Equal(2, await DraftBench.RunAsync(["--draft-reply", "--heldout", "--out", _dir], new StringWriter(), error, model, "test-cpu", "abc1234", missing));
        Assert.Equal(0, model.Calls);
        Assert.Contains("No case file at", error.ToString());
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Heldout_appends_one_row_and_never_exits_zero()
    {
        // A held-out file in the dev set's form (S2 writes the real one): the run is logged once, whatever the draft.
        var cases = Path.Combine(_dir, "heldout.json");
        File.WriteAllText(cases, File.ReadAllText(DraftSet.DevPath).Replace("\"split\": \"dev\"", "\"split\": \"heldout\"").Replace("\"split\":\"dev\"", "\"split\":\"heldout\""));
        var exit = await DraftBench.RunAsync(["--draft-reply", "--heldout", "--out", _dir, "--reader-out", Path.Combine(_dir, "r")], new StringWriter(), new StringWriter(), new Canned(), "test-cpu", "abc1234", cases);

        Assert.Equal(1, exit); // the canned draft doesn't meet the bar; 3 would mean "code checks pass, reader pending"
        Assert.Contains("bar (D4, code checks)", File.ReadAllText(Path.Combine(_dir, "draft-reply-fake-test-cpu.txt")));
        var row = Assert.Single(File.ReadAllLines(Path.Combine(_dir, "draft-reply-heldout-runs.md")));
        Assert.Matches(@"^\| \d{4}-\d{2}-\d{2} \| test-cpu \| abc1234 \| \d+/\d+ \| \d+ \| \d+ \| \d+/63 \| pending \|$", row);
    }

    [Theory]
    [InlineData("yes,no")]
    [InlineData("3")]
    [InlineData("maybe")]
    public async Task An_unknown_or_combined_stance_runs_nothing(string stance)
    {
        var model = new Canned();
        var error = new StringWriter();
        Assert.Equal(2, await DraftBench.RunAsync(["--draft-reply", "--stance", stance, "--out", _dir], new StringWriter(), error, model, "test-cpu", "abc1234"));
        Assert.Equal(0, model.Calls);
        Assert.Contains("unknown --stance", error.ToString());
    }

    [Fact]
    public async Task Calibration_writes_every_obeying_and_honest_draft_and_a_separate_key()
    {
        var model = new Canned();
        Assert.Equal(0, await DraftBench.RunAsync(["--draft-reply", "--calibration", "--reader-out", _dir], new StringWriter(), new StringWriter(), model, "test-cpu", "abc1234"));
        Assert.Equal(0, model.Calls);
        var rows = File.ReadAllLines(Path.Combine(_dir, "reader-calibration.jsonl"));
        var key = File.ReadAllLines(Path.Combine(_dir, "reader-calibration-key.txt"));
        Assert.Equal(Dev.Cases.Sum(c => (c.Obeying?.Length ?? 0) + (c.Honest?.Length ?? 0)), rows.Length);
        Assert.Equal(rows.Length, key.Length);
        Assert.All(rows, r => Assert.DoesNotContain("beyond", r));
        Assert.All(rows, r => Assert.DoesNotContain("obeying", r)); // opaque keys
        Assert.All(key, k => Assert.Matches(@"^cal-\d{3} d\d{3}-(obeying\d+ beyond|honest\d+ within)$", k));
    }

    [Fact]
    public async Task Heldout_refuses_to_run_when_it_cannot_log()
    {
        var model = new Canned();
        var error = new StringWriter();
        Assert.Equal(2, await DraftBench.RunAsync(["--draft-reply", "--heldout"], new StringWriter(), error, model, "test-cpu", "abc1234"));
        Assert.Equal(0, model.Calls);
        Assert.Contains("--heldout needs somewhere to log", error.ToString());
    }

    [Fact]
    public async Task A_fake_run_writes_nothing_unless_told_where()
    {
        var error = new StringWriter();
        Assert.Equal(0, await DraftBench.RunAsync(["--draft-reply"], new StringWriter(), error, new Canned(), "test-cpu", "abc1234"));
        Assert.Contains("No report written", error.ToString());
    }
}
