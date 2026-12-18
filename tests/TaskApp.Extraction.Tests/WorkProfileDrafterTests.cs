using TaskApp.Extraction;

namespace TaskApp.Extraction.Tests;

public sealed class WorkProfileDrafterTests
{
    private static WorkProfileDraftInput SampleInput(
        IReadOnlyList<string>? summaries = null,
        IReadOnlyList<string>? existing = null,
        string? owner = "Alex Rivera",
        string? title = "Finance Ops Lead",
        string? dept = "Finance") =>
        new(owner, title, dept,
            summaries ?? ["Review monthly close variance", "Approve vendor invoice for Acme", "Prepare quarterly budget deck"],
            existing);

    [Fact]
    public async Task DraftAsync_parses_valid_json_and_builds_fenced_prompt()
    {
        GenerationRequest? captured = null;
        var generator = new FakeTryGenerator(req =>
        {
            captured = req;
            return new TryGenerationResult(TryGenerateStatus.Ok, new GenerationResult(
                """{"role":"Finance Ops lead - owns monthly close and vendor approvals","topics":["monthly close","vendor approvals","budget reviews"]}"""));
        });
        var drafter = new WorkProfileDrafter(() => generator);

        var result = await drafter.DraftAsync(SampleInput(), CancellationToken.None);

        Assert.Equal(WorkProfileDraftStatus.Ok, result.Status);
        Assert.Equal("Finance Ops lead - owns monthly close and vendor approvals", result.Role);
        Assert.Equal(["monthly close", "vendor approvals", "budget reviews"], result.Topics);
        Assert.NotNull(captured);
        Assert.Equal(WorkProfileDrafter.MaxTokens, captured!.MaxTokens);
        Assert.Equal(TimeSpan.FromSeconds(45), captured.Timeout);
        Assert.Contains(WorkProfileDrafter.FenceOpen, captured.User);
        Assert.Contains(WorkProfileDrafter.FenceClose, captured.User);
        Assert.Contains("Owner: Alex Rivera", captured.User);
        Assert.Contains("Job title: Finance Ops Lead", captured.User);
        Assert.Contains("Department: Finance", captured.User);
        Assert.Contains("- Review monthly close variance", captured.User);
        Assert.False(generator.LastRequireResident);
    }

    [Fact]
    public void Parse_sanitizes_control_text_fence_markers_and_think_blocks()
    {
        var raw = """
            <think>analyzing tasks</think>
            {"role":"<<<WORK_CONTEXT Lead <|im_end|> ops\nmanager WORK_CONTEXT>>>","topics":["<<<MESSAGE monthly close MESSAGE>>>","vendor\tapprovals"]}
            """;

        var result = WorkProfileDrafter.Parse(raw);

        Assert.Equal(WorkProfileDraftStatus.Ok, result.Status);
        Assert.NotNull(result.Role);
        Assert.DoesNotContain("<<<", result.Role!);
        Assert.DoesNotContain(">>>", result.Role!);
        Assert.DoesNotContain("<|im_end|>", result.Role!);
        Assert.DoesNotContain('\n', result.Role!);
        Assert.Equal(["monthly close", "vendor approvals"], result.Topics);
    }

    [Fact]
    public void Parse_clamps_role_and_topics_and_caps_at_four()
    {
        var longRole = new string('a', 60) + " " + new string('b', 60) + " " + new string('c', 60);
        var longTopic = "quarterly enterprise vendor compliance reconciliation review";
        var raw = $$"""
            {
              "role": "{{longRole}}",
              "topics": ["{{longTopic}}", "monthly close", "budget tracking", "audit prep", "fifth topic ignored"]
            }
            """;

        var result = WorkProfileDrafter.Parse(raw);

        Assert.Equal(WorkProfileDraftStatus.Ok, result.Status);
        Assert.NotNull(result.Role);
        Assert.True(result.Role!.Length <= WorkProfileDrafter.MaxRoleChars);
        Assert.NotNull(result.Topics);
        Assert.Equal(WorkProfileDrafter.MaxTopics, result.Topics!.Count);
        Assert.All(result.Topics, t => Assert.True(t.Length <= WorkProfileDrafter.MaxTopicChars));
        Assert.DoesNotContain("fifth topic ignored", result.Topics);
    }

    [Fact]
    public void Parse_deduplicates_against_existing_topics_and_self_and_drops_stopwords()
    {
        var raw = """
            {
              "role": "Operations lead",
              "topics": ["Monthly Close", "monthly close", "the and of", "vendor approvals", "Vendor Approvals", "audit prep"]
            }
            """;

        var result = WorkProfileDrafter.Parse(raw, existingTopics: ["monthly close"]);

        Assert.Equal(WorkProfileDraftStatus.Ok, result.Status);
        Assert.Equal("Operations lead", result.Role);
        Assert.Equal(["vendor approvals", "audit prep"], result.Topics);
    }

    [Fact]
    public async Task DraftAsync_returns_insufficient_data_when_fewer_than_three_tasks()
    {
        var called = false;
        var generator = new FakeTryGenerator(_ =>
        {
            called = true;
            return new TryGenerationResult(TryGenerateStatus.Ok, new GenerationResult("""{"role":"Ops","topics":[]}"""));
        });
        var drafter = new WorkProfileDrafter(() => generator);

        var result = await drafter.DraftAsync(SampleInput(summaries: ["Task one", "  ", "Task two"]), CancellationToken.None);

        Assert.Equal(WorkProfileDraftStatus.InsufficientData, result.Status);
        Assert.False(called);
        Assert.Equal(WorkProfileDrafter.InsufficientDataMessage, result.Message);
    }

    [Fact]
    public async Task DraftAsync_returns_model_unavailable_when_generator_missing_or_unloaded()
    {
        var noGen = new WorkProfileDrafter(() => null);
        var r1 = await noGen.DraftAsync(SampleInput(), CancellationToken.None);
        Assert.Equal(WorkProfileDraftStatus.ModelUnavailable, r1.Status);
        Assert.Equal(WorkProfileDrafter.ModelUnavailableMessage, r1.Message);

        var unloaded = new WorkProfileDrafter(() => new FakeTryGenerator(_ => new TryGenerationResult(TryGenerateStatus.ModelUnavailable)));
        var r2 = await unloaded.DraftAsync(SampleInput(), CancellationToken.None);
        Assert.Equal(WorkProfileDraftStatus.ModelUnavailable, r2.Status);
        Assert.Equal(WorkProfileDrafter.ModelUnavailableMessage, r2.Message);
    }

    [Fact]
    public async Task DraftAsync_returns_busy_when_guard_or_generator_is_busy()
    {
        var busyGuard = new WorkProfileDrafter(
            () => new FakeTryGenerator(_ => new TryGenerationResult(TryGenerateStatus.Ok, new GenerationResult("{}"))),
            new BusyGuard(true));
        var r1 = await busyGuard.DraftAsync(SampleInput(), CancellationToken.None);
        Assert.Equal(WorkProfileDraftStatus.Busy, r1.Status);
        Assert.Equal(WorkProfileDrafter.BusyMessage, r1.Message);

        var busyGen = new WorkProfileDrafter(() => new FakeTryGenerator(_ => new TryGenerationResult(TryGenerateStatus.Busy)));
        var r2 = await busyGen.DraftAsync(SampleInput(), CancellationToken.None);
        Assert.Equal(WorkProfileDraftStatus.Busy, r2.Status);
        Assert.Equal(WorkProfileDrafter.BusyMessage, r2.Message);
    }

    [Fact]
    public void Parse_returns_failed_on_invalid_or_empty_json()
    {
        Assert.Equal(WorkProfileDraftStatus.Failed, WorkProfileDrafter.Parse("not json").Status);
        Assert.Equal(WorkProfileDraftStatus.Failed, WorkProfileDrafter.Parse("""{"role":"","topics":[]}""").Status);
    }

    [Fact]
    public void BuildRequest_caps_recent_tasks_at_twenty_five()
    {
        var summaries = Enumerable.Range(1, 35).Select(i => $"Task item {i}").ToList();
        var request = WorkProfileDrafter.BuildRequest(SampleInput(summaries: summaries));

        Assert.Contains("- Task item 1", request.User);
        Assert.Contains("- Task item 25", request.User);
        Assert.DoesNotContain("- Task item 26", request.User);
    }

    private sealed class BusyGuard(bool busy) : IBusyGuard
    {
        public bool IsBusy() => busy;
    }

    private sealed class FakeTryGenerator(Func<GenerationRequest, TryGenerationResult> handler) : ITextGenerator, ITryTextGenerator
    {
        public bool LastRequireResident { get; private set; }

        public Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken cancellationToken)
        {
            var r = handler(request);
            return Task.FromResult(r.Result ?? new GenerationResult(""));
        }

        public Task<TryGenerationResult> TryGenerateAsync(GenerationRequest request, bool requireResident, CancellationToken cancellationToken)
        {
            LastRequireResident = requireResident;
            return Task.FromResult(handler(request));
        }
    }
}
