using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Pipeline;
using TaskApp.Ui.Sync;
using TaskApp.Ui.Testing;

namespace TaskApp.Ui.Tests;

public sealed class WorkContextUiTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 3, 11, 9, 0, 0, TimeSpan.Zero);
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Start);
    private CoreGateway _core = null!;
    private MemoryStore _memory = null!;
    private TaskCategoryRunner? _runner;

    public Task InitializeAsync()
    {
        _core = new CoreGateway(new TaskService(_store, new CoreOptions(), _clock));
        _memory = new MemoryStore(_store, _clock);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_runner is not null) await _runner.StopAsync();
        _store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task TaskCategoryRunner_passes_memory_work_context_into_classifier_prompt()
    {
        _memory.Add(new NoteFields(MemoryKind.Role, Text: "EMEA Finance Lead"), MemoryOrigin.Owner);
        _memory.Add(new NoteFields(MemoryKind.Term, Name: "QBR", Gloss: "Quarterly Business Review"), MemoryOrigin.Owner);
        _memory.Add(new NoteFields(MemoryKind.Term, Name: "ORION", Gloss: "Unrelated tool"), MemoryOrigin.Owner);

        var finance = _core.Service.AddCategory("Finance");
        var msg = new SourceMessage("m-cat", SourceKind.Email, "Priya Shah", "priya@x.example",
            ["alex@x.example"], [], "QBR deck", "Please review QBR deck", Start, "conv-cat");
        var task = _core.Service.Ingest(msg, new ExtractedAsk("m-cat", true, "Review QBR deck", "Priya Shah", null, Effort.Quick, 0.9)).Task!;

        GenerationRequest? seen = null;
        var generator = new StubTryGenerator((req, _) =>
        {
            seen = req;
            return new(TryGenerateStatus.Ok, new("""{"category":"Finance"}"""));
        });
        var classifier = new TaskCategoryClassifier(() => generator, getWorkContext: () => WorkContext.From(_memory));
        _runner = new TaskCategoryRunner(_core, classifier, new AlwaysAllowPolicy());
        _runner.Start();
        Assert.True(_runner.Enqueue(task));

        await Patience.UntilAsync(() => _core.Service.Get(task.Id)!.CategoryId == finance.Id, "categorized with work context");
        Assert.NotNull(seen);
        Assert.Contains("Role: EMEA Finance Lead", seen!.System);
        Assert.Contains("QBR = Quarterly Business Review", seen.System);
        Assert.DoesNotContain("ORION", seen.System);
    }

    [Fact]
    public async Task MailPreviewViewModel_uses_owner_and_work_context_and_clears_cache_on_invalidation()
    {
        _memory.Add(new NoteFields(MemoryKind.Role, Text: "EMEA Finance Lead"), MemoryOrigin.Owner);
        _memory.Add(new NoteFields(MemoryKind.Term, Name: "QBR", Gloss: "Quarterly Business Review"), MemoryOrigin.Owner);

        var seenPrompts = new List<string>();
        var stubGen = new StubTryGenerator((req, _) =>
        {
            seenPrompts.Add(req.System);
            return new(TryGenerateStatus.Ok, new($"Summary #{seenPrompts.Count} for Alex."));
        });
        var summarizer = new MailSummaryGenerator(() => stubGen, getOwnerName: () => "Alex Rivera", getWorkContext: () => WorkContext.From(_memory));
        var longBody = "Hi Alex, please review the QBR numbers before Friday's executive sync and confirm whether the EMEA margin line is ready to publish to leadership. Thanks, Priya.";

        using var vm = new MailPreviewViewModel("test", _clock);
        vm.UsePreview(new FakePreview(new MailPreview("Priya Shah", Start, [longBody])));
        vm.UseSummarizer(summarizer);

        var taskId = Guid.NewGuid();
        vm.Load(taskId, "mail-1", subject: "QBR numbers", requester: "Priya Shah");
        await Patience.UntilAsync(() => vm.HasSummary, "first summary arrived");
        Assert.Single(seenPrompts);
        Assert.Contains("The reader is Alex Rivera.", seenPrompts[0]);
        Assert.Contains("Role: EMEA Finance Lead", seenPrompts[0]);
        Assert.Contains("QBR = Quarterly Business Review", seenPrompts[0]);

        // Clearing the summary cache allows updated owner/memory context to regenerate the summary.
        vm.ClearSummaryCache();
        vm.Clear();
        vm.Load(taskId, "mail-1", subject: "QBR numbers", requester: "Priya Shah");
        await Patience.UntilAsync(() => vm.SummaryText == "Summary #2 for Alex.", "regenerated after cache clear");
        Assert.Equal(2, seenPrompts.Count);
    }

    private sealed class AlwaysAllowPolicy : IRunPolicy
    {
        public RunDecision Evaluate() => RunDecision.Yes("test");
    }

    private sealed class FakePreview(MailPreview preview) : IMailPreview
    {
        public Task<MailPreview?> GetAsync(string entryId, CancellationToken cancellationToken) => Task.FromResult<MailPreview?>(preview);
    }

    private sealed class StubTryGenerator(Func<GenerationRequest, bool, TryGenerationResult> handle) : ITextGenerator, ITryTextGenerator
    {
        public Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken ct) => throw new InvalidOperationException();
        public Task<TryGenerationResult> TryGenerateAsync(GenerationRequest request, bool requireResident, CancellationToken ct) =>
            Task.FromResult(handle(request, requireResident));
    }
}
