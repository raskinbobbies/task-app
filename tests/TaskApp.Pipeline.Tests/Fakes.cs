using System.Runtime.CompilerServices;
using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

public sealed class FakeClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now.ToUniversalTime();
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>A source over a mutable list: returns every message received strictly after <c>since</c>, like Outlook.</summary>
public sealed class FakeSource : IMessageSource
{
    public List<SourceMessage> Messages { get; } = [];
    public List<DateTimeOffset> Reads { get; } = [];
    public Exception? Throw { get; set; }
    /// <summary>Like Outlook's item cap: at most this many, oldest first.</summary>
    public int Cap { get; set; } = int.MaxValue;
    /// <summary>Throw after yielding this many messages (with <see cref="Throw"/>).</summary>
    public int ThrowAfter { get; set; }

    public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(
        DateTimeOffset since, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Reads.Add(since);
        await Task.Yield();
        var yielded = 0;
        foreach (var m in Messages.Where(m => m.ReceivedAt > since).OrderBy(m => m.ReceivedAt).Take(Cap).ToList())
        {
            if (Throw is not null && yielded == ThrowAfter) throw Throw;
            yield return m;
            yielded++;
        }
        if (Throw is not null) throw Throw;
    }
}

/// <summary>An extractor scripted per message; by default every message is one confident ask.</summary>
public sealed class FakeExtractor : IAskExtractor, IExtractionStatsSource
{
    /// <summary>What <see cref="TakeStats"/> hands out for the next timing line; null: none.</summary>
    public ExtractionStats? Stats { get; set; }
    public ExtractionStats? TakeStats() { var s = Stats; Stats = null; return s; }

    public List<string> Calls { get; } = [];
    public Func<SourceMessage, CancellationToken, Task<ExtractionResult>> Handler { get; set; } =
        (m, _) => Task.FromResult(Fx.Completed(m, 1));

    public Task<ExtractionResult> ExtractAsync(SourceMessage message, CancellationToken cancellationToken)
    {
        lock (Calls) Calls.Add(message.SourceId);
        return Handler(message, cancellationToken);
    }
}

public sealed class FakePolicy : IRunPolicy
{
    public volatile bool Allowed = true;
    public RunDecision Evaluate() => Allowed ? RunDecision.Yes("test") : RunDecision.No("On battery");
}

public sealed class FakeConditions : ISystemConditions
{
    public bool OnAcPower { get; set; }
    public TimeSpan IdleFor { get; set; }
}

public sealed class DropNewsletters : IPreFilter
{
    public PreFilterDecision Evaluate(SourceMessage m) =>
        m.Subject.Contains("newsletter", StringComparison.OrdinalIgnoreCase)
            ? new(false, "newsletter")
            : new(true, "passed rules");
}

/// <summary>Fictional data.</summary>
public static class Fx
{
    public static readonly DateTimeOffset Start = new(2025, 12, 10, 10, 0, 0, TimeSpan.Zero);

    public static SourceMessage Msg(string id, DateTimeOffset at, string subject = "Quarterly deck",
        SourceKind kind = SourceKind.Email, string body = "Could you send the deck by Friday?",
        string from = "Sam Rivers", string to = "me@example.test") =>
        new(id, kind, from, "sam@example.test", [to], [], subject, body, at, $"conv-{id}");

    public static ExtractionResult Completed(SourceMessage m, int asks) =>
        new(m.SourceId, ExtractionStatus.Completed,
            Enumerable.Range(0, asks)
                .Select(i => new ExtractedAsk(m.SourceId, true, $"Ask {i + 1} from {m.Subject}", "Sam Rivers", null, Effort.Quick, 0.9))
                .ToList());
}

/// <summary>A pipeline wired to fakes, with in-memory stores unless a path is given.</summary>
public sealed class Rig : IAsyncDisposable
{
    public FakeClock Clock { get; } = new(Fx.Start);
    public FakeSource Mail { get; } = new();
    public FakeSource Calendar { get; } = new();
    /// <summary>The source behind an <c>extra</c> source, if the test registers one.</summary>
    public FakeSource Other { get; } = new();
    public FakeExtractor Extractor { get; } = new();
    public FakePolicy Policy { get; } = new();
    public TaskStore TaskStore { get; }
    public TaskService Tasks { get; }
    public InboxStore Inbox { get; private set; }
    public IngestPipeline Pipeline { get; private set; }
    public PipelineOptions Options { get; }
    /// <summary>What the mail source reports after a read that didn't throw (degraded reads).</summary>
    public Func<SourceReport?>? MailReport { get; set; }
    /// <summary>Mail ids the owner has flagged in the source.</summary>
    public HashSet<string> Flagged { get; } = [];
    /// <summary>What the mail source says about its last read (false: cut short by a cap or a time budget).</summary>
    public bool MailComplete { get; set; } = true;
    /// <summary>The mail source's proof horizon for its last read (null: it read everything through).</summary>
    public DateTimeOffset? MailHorizon { get; set; }
    /// <summary>
    /// The mail source's by-id gone proof (<see cref="PipelineSource.ProveGone"/>). Unset, every lookup says "not found",
    /// so every other test checks that the sweep's own proof is unchanged when Outlook finds nothing.
    /// </summary>
    public Func<string, CancellationToken, Task<bool?>>? MailProveGone { get; set; }
    /// <summary>The ids <see cref="MailProveGone"/> was asked about, in order.</summary>
    public List<string> GoneAsked { get; } = [];
    /// <summary>The mail source's note on its last read.</summary>
    public string? MailNote { get; set; }
    /// <summary>What the pipeline logged.</summary>
    public List<(string Context, Exception Error)> Logged { get; } = [];
    /// <summary>The info lines (timing lines) the pipeline logged.</summary>
    public List<string> Infos { get; } = [];
    /// <summary>Makes the info log throw, as a broken log file would.</summary>
    public bool ThrowOnInfo { get; set; }
    private readonly string? _inboxPath;
    private readonly bool _useClock;
    private readonly Func<Rig, PipelineSource>? _extra;
    private readonly bool _proveGone;

    /// <param name="extra">A third source to register beside mail and calendar (e.g. one with the source hooks).</param>
    /// <param name="proveGone">False: the mail source has no by-id gone proof (as the Sent source).</param>
    public Rig(PipelineOptions? options = null, string? inboxPath = null, bool realClock = false,
        Func<Rig, PipelineSource>? extra = null, bool proveGone = true)
    {
        _extra = extra;
        _proveGone = proveGone;
        Options = options ?? new PipelineOptions();
        _inboxPath = inboxPath;
        _useClock = !realClock;
        TaskStore = TaskStore.InMemory();
        Tasks = new TaskService(TaskStore, new CoreOptions(), Clock);
        Inbox = OpenInbox();
        Pipeline = Build();
    }

    private InboxStore OpenInbox() => _inboxPath is null ? InboxStore.InMemory() : InboxStore.Open(_inboxPath);

    private IngestPipeline Build() => new(Inbox, Tasks, Extractor, Policy,
        [
            new PipelineSource("mail", Mail, TimeSpan.FromMilliseconds(50), Report: () => MailReport?.Invoke(),
                IsFlagged: m => Flagged.Contains(m.SourceId), ReadComplete: () => MailComplete, Note: () => MailNote,
                ReadHorizon: () => MailHorizon,
                ProveGone: !_proveGone ? null : (id, ct) =>
                {
                    lock (GoneAsked) GoneAsked.Add(id);
                    return MailProveGone?.Invoke(id, ct) ?? Task.FromResult<bool?>(true);
                }),
            new PipelineSource("calendar", Calendar, TimeSpan.FromMilliseconds(50),
                e => e is UnauthorizedAccessException ? new SourceReport(SourceState.Blocked, "Outlook blocked access") : null),
            .. _extra is null ? (PipelineSource[])[] : [_extra(this)],
        ],
        Options, new DropNewsletters(), _useClock ? Clock : null, (c, e) => { lock (Logged) Logged.Add((c, e)); },
        line =>
        {
            if (ThrowOnInfo) throw new IOException("log is read-only");
            lock (Infos) Infos.Add(line);
        });

    /// <summary>Simulates an app restart: drops the pipeline and reopens the inbox file.</summary>
    public async Task RestartAsync()
    {
        await Pipeline.DisposeAsync();
        Inbox.Dispose();
        Inbox = OpenInbox();
        Pipeline = Build();
    }

    /// <summary>Runs worker steps until nothing is due.</summary>
    public async Task<int> DrainAsync()
    {
        var n = 0;
        while (await Pipeline.ProcessNextAsync() == StepResult.Processed) n++;
        return n;
    }

    public async ValueTask DisposeAsync()
    {
        await Pipeline.DisposeAsync();
        Inbox.Dispose();
        TaskStore.Dispose();
    }
}
