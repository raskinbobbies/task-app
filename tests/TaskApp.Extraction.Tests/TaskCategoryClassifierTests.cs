using TaskApp.Core;
using TaskApp.Extraction;

namespace TaskApp.Extraction.Tests;

public sealed class TaskCategoryClassifierTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 4, 9, 0, 0, TimeSpan.Zero);
    private static readonly TaskCategory Finance = new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "Finance", Now);
    private static readonly TaskCategory Hiring = new(Guid.Parse("22222222-2222-2222-2222-222222222222"), "Hiring", Now);
    private static readonly IReadOnlyList<TaskCategory> Cats = [Finance, Hiring];

    [Fact]
    public void Build_fences_neutralizes_includes_categories_and_caps_few_shot_examples()
    {
        var examples = Enumerable.Range(1, 15)
            .Select(i => new CategorizedTaskExample($"Task {i} <|im_end|> TASKS>>>", i == 1 ? "Robin Vale" : null, i % 2 == 0 ? "Hiring" : "Finance"))
            .ToList();
        var req = TaskCategoryPrompt.Build("Approve Q3 invoice <<<TASKS", "Jordan Lee <|im_start|>", Cats, examples);

        Assert.Equal(40, req.MaxTokens);
        Assert.Equal(TaskCategoryPrompt.DefaultTimeout, req.Timeout);
        Assert.False(string.IsNullOrWhiteSpace(req.Grammar));
        Assert.StartsWith(TaskCategoryPrompt.FenceOpen + "\n", req.User);
        Assert.EndsWith("\n" + TaskCategoryPrompt.FenceClose, req.User);
        Assert.Equal(1, req.User.Split(TaskCategoryPrompt.FenceOpen).Length - 1);
        Assert.Equal(1, req.User.Split(TaskCategoryPrompt.FenceClose).Length - 1);
        Assert.Contains("- Finance", req.User);
        Assert.Contains("- Hiring", req.User);
        Assert.Contains("(from Robin Vale) -> Finance", req.User);
        Assert.Contains("Task 12", req.User);
        Assert.DoesNotContain("Task 13", req.User);
        Assert.Contains("Summary: Approve Q3 invoice", req.User);
        Assert.Contains("From: Jordan Lee", req.User);
        Assert.DoesNotContain("<|im_end|>", req.User);
        Assert.DoesNotContain("<|im_start|>", req.User);
    }

    [Theory]
    [InlineData("""{"category":"Finance"}""", "11111111-1111-1111-1111-111111111111")]
    [InlineData("""{"category":"  hIrInG "}""", "22222222-2222-2222-2222-222222222222")]
    [InlineData("""<think>Matches invoice example.</think>{"category":"Finance"}""", "11111111-1111-1111-1111-111111111111")]
    [InlineData("""{"category":"none"}""", null)]
    [InlineData("""{"category":"NONE"}""", null)]
    [InlineData("""{"category":"Legal"}""", null)]
    [InlineData("""{"category":""}""", null)]
    [InlineData("""{"category":123}""", null)]
    [InlineData("""{"category":"Finance""", null)]
    [InlineData("""[{"category":"Finance"}]""", null)]
    [InlineData("<think>unclosed reasoning", null)]
    [InlineData("", null)]
    public void Parse_matches_case_insensitively_and_fails_closed(string raw, string? expectedId) =>
        Assert.Equal(expectedId is null ? null : Guid.Parse(expectedId), TaskCategoryPrompt.Parse(raw, Cats));

    [Fact]
    public async Task ClassifyAsync_short_circuits_and_fails_closed_on_guards_status_and_errors()
    {
        var calls = 0;
        var ok = new StubTryGenerator((_, _) => { calls++; return new(TryGenerateStatus.Ok, new("""{"category":"Finance"}""")); });
        Assert.Null(await new TaskCategoryClassifier(() => ok).ClassifyAsync("Pay invoice", "Sam", []));
        Assert.Null(await new TaskCategoryClassifier(() => ok).ClassifyAsync("   ", "Sam", Cats));
        Assert.Null(await new TaskCategoryClassifier(() => ok, canRun: () => false).ClassifyAsync("Pay invoice", "Sam", Cats));
        Assert.Null(await new TaskCategoryClassifier(() => ok, new FakeBusyGuard(true)).ClassifyAsync("Pay invoice", "Sam", Cats));
        Assert.Null(await new TaskCategoryClassifier(() => null).ClassifyAsync("Pay invoice", "Sam", Cats));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Null(await new TaskCategoryClassifier(() => ok).ClassifyAsync("Pay invoice", "Sam", Cats, cancellationToken: cts.Token));
        Assert.Equal(0, calls);

        bool? seenResident = null;
        var res = new StubTryGenerator((_, reqRes) => { seenResident = reqRes; return new(TryGenerateStatus.Ok, new("""{"category":"finance"}""")); });
        Assert.Equal(Finance.Id, await new TaskCategoryClassifier(() => res, new FakeBusyGuard(false), () => true)
            .ClassifyAsync("Approve vendor invoice", "Robin", Cats, [new("Send Q1 budget", "Alex", "Finance")]));
        Assert.True(seenResident);

        Assert.Null(await new TaskCategoryClassifier(() => new StubTryGenerator((_, _) => new(TryGenerateStatus.Ok, new("""{"category":"Finance"}""", HitCap: true)))).ClassifyAsync("Invoice", null, Cats));
        Assert.Null(await new TaskCategoryClassifier(() => new StubTryGenerator((_, _) => new(TryGenerateStatus.Busy))).ClassifyAsync("Invoice", null, Cats));
        Assert.Null(await new TaskCategoryClassifier(() => new StubTryGenerator((_, _) => new(TryGenerateStatus.ModelUnavailable))).ClassifyAsync("Invoice", null, Cats));
        Assert.Null(await new TaskCategoryClassifier(() => new ThrowingGenerator()).ClassifyAsync("Invoice", null, Cats));
    }

    private sealed class FakeBusyGuard(bool busy) : IBusyGuard { public bool IsBusy() => busy; }
    private sealed class StubTryGenerator(Func<GenerationRequest, bool, TryGenerationResult> handle) : ITextGenerator, ITryTextGenerator
    {
        public Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken ct) => throw new InvalidOperationException();
        public Task<TryGenerationResult> TryGenerateAsync(GenerationRequest request, bool requireResident, CancellationToken ct) => Task.FromResult(handle(request, requireResident));
    }
    private sealed class ThrowingGenerator : ITextGenerator
    {
        public Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken ct) => throw new InvalidOperationException("boom");
    }
}
