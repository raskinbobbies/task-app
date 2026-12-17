using System.Collections.Concurrent;
using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Pipeline;
using TaskApp.Ui.Sync;
using TaskApp.Ui.Testing;

namespace TaskApp.Ui.Tests;

public sealed class TaskCategoryRunnerTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 3, 4, 9, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "taskapp-cat-run-" + Guid.NewGuid().ToString("N"));
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Start);
    private CoreGateway _core = null!;
    private PipelineHost? _host;
    private TaskCategoryRunner? _runner;
    private int _changes;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _core = new CoreGateway(new TaskService(_store, new CoreOptions(), _clock));
        _core.Changed += () => Interlocked.Increment(ref _changes);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_runner is not null) await _runner.StopAsync();
        if (_host is not null) await _host.DisposeAsync();
        _store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private TaskItem IngestTask(string id, string summary, string requester = "Robin Vale")
    {
        var msg = new SourceMessage(id, SourceKind.Email, requester, "robin@example.test",
            ["owner@example.test"], [], summary, summary, _clock.GetUtcNow(), $"conv-{id}");
        return _core.Service.Ingest(msg, new ExtractedAsk(id, true, summary, requester, null, Effort.Quick, 0.9)).Task!;
    }

    [Fact]
    public async Task Newly_ingested_uncategorized_task_is_auto_categorized_with_few_shot_examples_via_PipelineHost()
    {
        var finance = _core.Service.AddCategory("Finance");
        _core.Service.AddCategory("Hiring");
        _core.Service.SetCategory(IngestTask("m-prior", "Approve Q1 budget").Id, finance.Id);

        GenerationRequest? seenRequest = null;
        var generator = new StubTryGenerator((req, reqRes) =>
        {
            Assert.True(reqRes);
            seenRequest = req;
            return new(TryGenerateStatus.Ok, new("""{"category":"Finance"}"""));
        });
        _host = new PipelineHost(_core, InboxStore.Open(Path.Combine(_dir, "pipeline.db")), [], new TogglePolicy(true),
            clock: _clock, taskCategoryClassifier: new TaskCategoryClassifier(() => generator));
        _host.Start();
        var changesBefore = Volatile.Read(ref _changes);

        // Task ingested before the model loads is deferred (HasModel == false) and classified once LoadModelAsync finishes.
        var incoming = IngestTask("m-new", "Pay vendor invoice");
        await Task.Delay(50);
        Assert.Null(_core.Service.Get(incoming.Id)!.CategoryId);

        await _host.LoadModelAsync(() => new StubExtractor());
        await Patience.UntilAsync(() => _core.Service.Get(incoming.Id)!.CategoryId == finance.Id, "auto-categorized");
        Assert.True(Volatile.Read(ref _changes) > changesBefore);
        Assert.Contains("Approve Q1 budget", seenRequest!.User);
        Assert.Contains("Pay vendor invoice", seenRequest.User);
    }

    [Fact]
    public async Task Never_overwrites_an_already_categorized_task_even_when_user_tags_mid_flight()
    {
        var finance = _core.Service.AddCategory("Finance");
        var hiring = _core.Service.AddCategory("Hiring");
        var alreadyTagged = _core.Service.SetCategory(IngestTask("m-tagged", "Send offer letter").Id, hiring.Id);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var generator = new AsyncGenerator(async (_, _) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await release.Task;
            return new GenerationResult("""{"category":"Finance"}""");
        });
        _runner = new TaskCategoryRunner(_core, new TaskCategoryClassifier(() => generator), new TogglePolicy(true));
        _runner.Start();

        Assert.False(_runner.Enqueue(alreadyTagged));
        var racing = IngestTask("m-race", "Review contractor rate");
        Assert.True(_runner.Enqueue(racing));
        await started.Task.WaitAsync(Patience.HangGuard);

        _core.Service.SetCategory(racing.Id, hiring.Id);
        release.TrySetResult();

        await Patience.UntilAsync(() => _runner.Enqueue(racing.Id), "worker drained racing task");
        Assert.Equal(hiring.Id, _core.Service.Get(racing.Id)!.CategoryId);
        Assert.Equal(hiring.Id, _core.Service.Get(alreadyTagged.Id)!.CategoryId);
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task Defers_when_paused_and_processes_once_allowed_without_double_evaluating_policy()
    {
        var seen = new ConcurrentBag<string>();
        var generator = new StubTryGenerator((req, _) => { seen.Add(req.User); return new(TryGenerateStatus.ModelUnavailable); });
        var policy = new TogglePolicy(true);
        _runner = new TaskCategoryRunner(_core, new TaskCategoryClassifier(() => generator), policy, retryDelay: TimeSpan.FromMilliseconds(25));
        _runner.Start();

        var t1 = IngestTask("m-nocats", "Review slides");
        Assert.True(_runner.Enqueue(t1));
        await Patience.UntilAsync(() => _runner.Enqueue(t1), "drained with no categories");
        Assert.Empty(seen);

        policy.Allowed = false;
        _core.Service.AddCategory("Finance");
        var t2 = IngestTask("m-paused", "Approve invoice");
        Assert.True(_runner.Enqueue(t2));
        await Task.Delay(80);
        Assert.Empty(seen);
        Assert.False(_runner.Enqueue(t2)); // still deferred in queue, not discarded

        policy.Allowed = true;
        _runner.Trigger();
        await Patience.UntilAsync(() => seen.Any(u => u.Contains("Approve invoice", StringComparison.Ordinal)), "deferred task ran once allowed");
        Assert.Null(_core.Service.Get(t2.Id)!.CategoryId);

        // StopAsync is idempotent and disposes internal signal cleanly.
        await _runner.StopAsync();
        await _runner.StopAsync();
    }

    private sealed class StubExtractor : IAskExtractor
    {
        public Task<ExtractionResult> ExtractAsync(SourceMessage message, CancellationToken cancellationToken) =>
            Task.FromResult(new ExtractionResult(message.SourceId, ExtractionStatus.Completed, []));
    }

    private sealed class TogglePolicy(bool allowed) : IRunPolicy
    {
        public volatile bool Allowed = allowed;
        public RunDecision Evaluate() => Allowed ? RunDecision.Yes("test") : RunDecision.No("battery");
    }
    private sealed class StubTryGenerator(Func<GenerationRequest, bool, TryGenerationResult> handle) : ITextGenerator, ITryTextGenerator
    {
        public Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken ct) => throw new InvalidOperationException();
        public Task<TryGenerationResult> TryGenerateAsync(GenerationRequest request, bool requireResident, CancellationToken ct) => Task.FromResult(handle(request, requireResident));
    }
    private sealed class AsyncGenerator(Func<GenerationRequest, CancellationToken, Task<GenerationResult>> handle) : ITextGenerator
    {
        public Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken ct) => handle(request, ct);
    }
}
