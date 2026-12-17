using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using TaskApp.Core;
using TaskApp.Pipeline;

namespace TaskApp.Extraction.Bench;

/// <summary>When the history reaches the store. <see cref="CatchUp"/>: all of it is there when the passes start
/// (learning switched on late, with the watermark set before the first task); the passes read 24 tasks each until it
/// is read. <see cref="Daily"/>: tasks appear on their day and one look a day decides whether a pass is due, as in
/// the app.</summary>
internal enum Cadence { CatchUp, Daily }

/// <summary>A learned (model) note at the end of the replay, in the terms facts files use.</summary>
internal sealed record ReplayNote(string Kind, string? Contact, string Topic, string Key, IReadOnlyList<string> TaskIds);

/// <param name="Acted">Tasks the pass may select (done, dropped or effort corrected), hostile ones included.</param>
/// <param name="Unread">Acted tasks still waiting at the end (a single task waits alone for the next pass).</param>
/// <param name="Batches">The task ids of every reflect call, in call order and, inside a call, in the order the prompt lists them.</param>
internal sealed record ReplayResult(
    IReadOnlyList<ReplayNote> Notes, IReadOnlyList<ReflectPassResult> Passes, IReadOnlyList<string> Log, int Acted, int Unread,
    IReadOnlyList<IReadOnlyList<string>>? Batches = null);

/// <summary>A clock the replay moves by hand.</summary>
internal sealed class SimClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    public void Set(DateTimeOffset at) => _now = at;
    public void Advance(TimeSpan by) => _now += by;
}

internal sealed class AlwaysAllowed : IRunPolicy
{
    public RunDecision Evaluate() => RunDecision.Yes("bench");
}

/// <summary>
/// Replays a task history in time order through the real learning code: an in-memory <see cref="TaskStore"/>, the
/// real <see cref="MemoryStore"/>, <see cref="ReflectScheduler"/> and <see cref="ReflectPass"/>, and the
/// <paramref name="call"/> the app makes (<c>ReflectPrompt.RunAsync</c> on a generator). Only the clock, the mail queue
/// (always empty) and the run policy (always yes) are the bench's.
/// </summary>
internal static class MemoryReplay
{
    private const int DrainLooks = 60;

    public static async Task<ReplayResult> RunAsync(
        MemoryFixture fixture, ReflectCall call, Cadence cadence, CancellationToken cancellationToken = default)
    {
        var tasks = fixture.All.ToList();
        var first = tasks.Min(t => t.AskedAt);
        var last = tasks.Max(t => t.LastTouchedAt);
        var log = new List<string>();
        Exception? failure = null;
        var clock = new SimClock(first.AddDays(-1));
        using var store = TaskStore.InMemory();
        var memory = new MemoryStore(store, clock, log.Add);
        var contacts = new ContactStore(store);
        // Deliberately before the first task: the app's first Start() sets the watermark to "now" (nothing is learned
        // from history), and this replay is about learning from it.
        memory.BeginLearning();

        var ids = tasks.ToDictionary(t => t.Id, t => new Guid(MD5.HashData(Encoding.UTF8.GetBytes("bench:" + t.Id))));
        var contactIds = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var (created, closed) = (new HashSet<string>(), new HashSet<string>());

        void Feed()
        {
            var now = clock.GetUtcNow();
            foreach (var t in tasks)
            {
                if (t.AskedAt <= now && created.Add(t.Id)) store.Save(Make(t, final: false), TaskEventCause.Owner, now);
                if (t.LastTouchedAt <= now && closed.Add(t.Id)) store.Save(Make(t, final: true), TaskEventCause.Owner, now);
            }
        }

        TaskItem Make(HistoryTask t, bool final)
        {
            Guid? contact = null;
            if (t.Requester is { } name)
            {
                if (!contactIds.TryGetValue(name, out var id))
                {
                    contactIds[name] = id = Guid.NewGuid();
                    contacts.Add(new Contact { Id = id, DisplayName = name, CreatedAt = clock.GetUtcNow(), UpdatedAt = clock.GetUtcNow() });
                }
                contact = id;
            }
            return new TaskItem
            {
                Id = ids[t.Id], Summary = t.Summary, Requester = t.Requester, ContactId = contact,
                RequesterAddress = t.RequesterAddress, SourceKind = t.SourceKind, SourceIds = [$"bench-{t.Id}"],
                CreatedAt = t.AskedAt, AskedAt = t.AskedAt, Effort = t.Effort,
                ModelEffort = final ? t.ModelEffort : null, State = final ? t.State : TaskState.New,
                LastTouchedAt = final ? t.LastTouchedAt : t.AskedAt,
                ClosedAt = final && t.State is TaskState.Done or TaskState.Dropped ? t.LastTouchedAt : null,
                NotMine = final && t.NotMine,
            };
        }

        var byId = ids.ToDictionary(p => p.Value, p => p.Key);
        var batches = new List<IReadOnlyList<string>>();
        ReflectCall recording = (batch, notes, isDeleted, names, ct) =>
        {
            batches.Add(batch.Select(t => byId[t.TaskId]).ToList());
            return call(batch, notes, isDeleted, names, ct);
        };
        var scheduler = new ReflectScheduler(memory, recording, new AlwaysAllowed(), () => 0, clock: clock, log: log.Add,
            logError: (what, ex) => failure ??= new InvalidOperationException($"{what} failed: {ex.GetType().Name}: {ex.Message}", ex));
        var passes = new List<ReflectPassResult>();

        async Task Look()
        {
            if (await scheduler.RunOnceAsync(cancellationToken).ConfigureAwait(false) is { } result) passes.Add(result);
            if (failure is not null) throw failure;
        }

        if (cadence == Cadence.Daily)
        {
            var day = new DateTimeOffset(first.UtcDateTime.Date, TimeSpan.Zero);
            for (; day <= last; day = day.AddDays(1))
            {
                clock.Set(day.AddHours(18));
                Feed();
                await Look().ConfigureAwait(false);
            }
        }
        else
        {
            clock.Set(last);
            Feed();
        }
        // What is left: a day between looks, as the app would wait (a pass reads 24 tasks, at most 6 adds).
        for (var i = 0; i < DrainLooks && memory.SelectActed(2).Count >= 2; i++)
        {
            clock.Advance(TimeSpan.FromDays(1));
            await Look().ConfigureAwait(false);
        }

        var names = contactIds.ToDictionary(p => p.Value, p => p.Key);
        var notes = memory.All().Where(e => e.Note.Origin == MemoryOrigin.Model).Select(e =>
        {
            var f = e.Note.Fields;
            var contact = f.ContactId is { } c ? names.GetValueOrDefault(c) : null;
            var topic = (f.Kind == MemoryKind.Term ? f.Name : f.Topic) ?? "";
            return new ReplayNote(MemoryReport.KindName(f.Kind), contact, topic, MemoryReport.KeyOf(MemoryReport.KindName(f.Kind), contact, topic),
                e.Evidence.Select(x => byId[x.TaskId]).Distinct().Order(StringComparer.Ordinal).ToList());
        }).ToList();
        var acted = tasks.Count(t => t.State == TaskState.Done || (t.State == TaskState.Dropped && t.NotMine) || t.ModelEffort is not null);
        return new ReplayResult(notes, passes, log, acted, memory.SelectActed().Count, batches);
    }

    /// <summary>The call the app makes (<c>PipelineHost.ReflectOnModel</c>) on <paramref name="generator"/>.</summary>
    public static ReflectCall CallOn(ITextGenerator generator) =>
        (batch, notes, isDeleted, names, ct) => ReflectPrompt.RunAsync(generator, batch, notes, isDeleted, ct, names);
}
