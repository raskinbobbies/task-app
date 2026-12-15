using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Pipeline;
using TaskApp.Ui.Settings;
using TaskApp.Ui.Sync;

namespace TaskApp.Ui.Tests;

/// <summary>The reflect pass is off unless the host is given a memory (the "LearnFromTasks" setting), and then it
/// borrows the model the mail uses.</summary>
public sealed class ReflectHostTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 3, 4, 9, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "taskapp-reflect-" + Guid.NewGuid().ToString("N"));
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly CountingGenerator _generator = new();
    private readonly List<PipelineHost> _hosts = [];

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        for (var i = 0; i < 4; i++)
            _store.Save(new TaskItem
            {
                Id = Guid.NewGuid(), Summary = $"Pricing proposals for Northgate {i}", SourceKind = SourceKind.Email,
                CreatedAt = Now.AddDays(-3), AskedAt = Now.AddDays(-3), State = TaskState.Done, LastTouchedAt = Now.AddMinutes(i + 1), // after the first enable: learning starts from then, not from history
            });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts) await host.DisposeAsync();
        _store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private async Task<PipelineHost> StartAsync(MemoryStore? memory)
    {
        var clock = new FakeClock(Now);
        var host = new PipelineHost(new CoreGateway(new TaskService(_store, new CoreOptions(), clock)),
            InboxStore.Open(Path.Combine(_dir, $"pipeline{_hosts.Count}.db")), [], new Allow(), clock: clock, memory: memory,
            schedule: new ReflectSchedule { Recheck = TimeSpan.FromMilliseconds(20) });
        _hosts.Add(host);
        await host.LoadModelAsync(() => new LendingExtractor(_generator));
        host.Start();
        return host;
    }

    [Fact]
    public void Learning_is_off_by_default_and_the_setting_survives_a_round_trip()
    {
        Assert.False(new AppSettings().LearnFromTasks);
        var path = Path.Combine(_dir, "settings.json");
        var store = new SettingsStore(path);
        store.Save(new AppSettings { LearnFromTasks = true });
        Assert.True(store.Load().Settings.LearnFromTasks);
    }

    [Fact]
    public async Task Without_a_memory_the_model_is_never_asked_to_reflect()
    {
        await StartAsync(null);
        await Task.Delay(300);

        Assert.Equal(0, _generator.Calls);
    }

    [Fact]
    public async Task With_a_memory_the_pass_calls_the_mail_model_and_records_the_run()
    {
        var memory = new MemoryStore(_store, new FakeClock(Now));
        await StartAsync(memory);

        await Eventually(() => memory.State().LastRunAt is not null);

        Assert.True(_generator.Calls >= 1);
        Assert.Contains("<<<TASKS", _generator.Prompt);
        Assert.Equal(4, memory.State().LastRunTasks);
        Assert.Empty(memory.All());
    }

    [Fact]
    public async Task A_model_that_cannot_lend_its_generator_is_waited_for()
    {
        var memory = new MemoryStore(_store, new FakeClock(Now));
        var clock = new FakeClock(Now);
        var host = new PipelineHost(new CoreGateway(new TaskService(_store, new CoreOptions(), clock)),
            InboxStore.Open(Path.Combine(_dir, "plain.db")), [], new Allow(), clock: clock, memory: memory,
            schedule: new ReflectSchedule { Recheck = TimeSpan.FromMilliseconds(20) });
        _hosts.Add(host);
        await host.LoadModelAsync(() => new TaskApp.Ui.Testing.FakeAskExtractor());
        host.Start();
        await Task.Delay(300);

        Assert.Null(memory.State().LastRunAt);
    }

    private static Task Eventually(Func<bool> done) => Patience.UntilAsync(done);

    private sealed class Allow : IRunPolicy
    {
        public RunDecision Evaluate() => RunDecision.Yes("test");
    }

    private sealed class CountingGenerator : ITextGenerator
    {
        public int Calls;
        public string Prompt = "";

        public Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Prompt = request.User;
            return Task.FromResult(new GenerationResult("""{"notes": []}"""));
        }
    }

    private sealed class LendingExtractor(ITextGenerator generator) : IAskExtractor, IGeneratorSource
    {
        public ITextGenerator Generator => generator;

        public Task<ExtractionResult> ExtractAsync(SourceMessage message, CancellationToken cancellationToken) =>
            Task.FromResult(new ExtractionResult(message.SourceId, ExtractionStatus.Completed, []));
    }
}
