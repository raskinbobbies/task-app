using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Extraction.Bench;

namespace TaskApp.ExtractionBench.Tests;

/// <summary>
/// Deterministic Sent Items quality &amp; regression evaluation tests (no Qwen3-4B model loaded).
/// </summary>
public sealed class SentItemsEvalTests
{
    [Fact]
    public void Corpus_has_20_to_25_unique_fictional_example_com_cases()
    {
        Assert.InRange(SentItemsEvalCorpus.TotalCases, 20, 25);
        var ids = SentItemsEvalCorpus.GroundingCases.Select(c => c.Id)
            .Concat(SentItemsEvalCorpus.UpdateCases.Select(c => c.Id))
            .Concat(SentItemsEvalCorpus.ParseCases.Select(c => c.Id)).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.EndsWith("@example.com", SentItemsEvalCorpus.OwnerAddress, StringComparison.Ordinal);
        foreach (var c in SentItemsEvalCorpus.GroundingCases)
            Assert.All(c.To.Concat(c.Cc), r => Assert.EndsWith("@example.com>", r, StringComparison.Ordinal));
        foreach (var c in SentItemsEvalCorpus.UpdateCases)
            Assert.All(c.SentTo.Concat(c.SentCc), r => Assert.EndsWith("@example.com>", r, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Deterministic_eval_passes_100_percent_across_all_corpus_cases()
    {
        var report = await SentItemsEvalRunner.EvaluateDeterministicAsync();
        Assert.True(report.AllPassed, report.FormatReport(showAll: true));
        Assert.Equal(SentItemsEvalCorpus.GroundingCases.Count, report.GroundingPassed);
        Assert.Equal(SentItemsEvalCorpus.UpdateCases.Count, report.UpdatePassed);
        Assert.Equal(SentItemsEvalCorpus.ParseCases.Count, report.ParserPassed);
    }

    [Theory]
    [InlineData("Hi Alice, team, please review the budget.")]
    [InlineData("Hi Alice and team, please review the budget.")]
    [InlineData("Team, please review the budget.")]
    public void Group_greetings_mixing_group_word_and_name_are_marked_group_and_not_overridden(string body)
    {
        var msg = new SourceMessage("g-mix", SourceKind.Sent, SentItemsEvalCorpus.OwnerName, SentItemsEvalCorpus.OwnerAddress,
            ["Alice Park <alice.park@example.com>", "Bob Chen <bob.chen@example.com>"],
            [], "Budget", body, SentItemsEvalCorpus.BaseTime, "conv-mix");
        string[] owners = [SentItemsEvalCorpus.OwnerName], addrs = [SentItemsEvalCorpus.OwnerAddress];

        Assert.Contains(SentAddressedLines.Read(msg, owners, addrs), p => p.IsGroup);
        Assert.Null(SentAddressedLines.Hint(msg, owners, addrs));
        var grounded = SentAddressedLines.GroundAskedOf(
            [new("g-mix#1", true, "Review the budget", null, null, Effort.Unknown, 0.9, "Bob")], msg, owners, addrs);
        Assert.Equal("Bob", grounded[0].AskedOf);
    }

    [Fact]
    public void To_and_cc_dedup_resolves_duplicate_recipient_unambiguously()
    {
        string[] recipients = ["Alice Park <alice.park@example.com>", "Bob Chen <bob.chen@example.com>", "bob.chen@example.com"];
        Assert.Equal("Bob Chen <bob.chen@example.com>",
            AskedOfMatch.Recipient("Bob", recipients, [SentItemsEvalCorpus.OwnerName], [SentItemsEvalCorpus.OwnerAddress]));
    }

    [Fact]
    public async Task Cli_deterministic_mode_returns_zero_and_validates_arguments()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(0, await SentItemsEvalRunner.RunAsync(["--sent-quality", "--show"], output, error));
        Assert.Equal("", error.ToString());
        Assert.Contains($"== sent-quality | deterministic | {SentItemsEvalCorpus.TotalCases}/{SentItemsEvalCorpus.TotalCases} passed", output.ToString());

        var badErr = new StringWriter();
        Assert.Equal(2, await SentItemsEvalRunner.RunAsync(["--sent-quality", "--unknown"], new StringWriter(), badErr));
        Assert.Contains("unexpected argument: --unknown", badErr.ToString());

        var missingErr = new StringWriter();
        Assert.Equal(2, await SentItemsEvalRunner.RunAsync(["--sent-quality", "nonexistent-model.gguf"], new StringWriter(), missingErr));
        Assert.Contains("No model file at", missingErr.ToString());
    }
}
