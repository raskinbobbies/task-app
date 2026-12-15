using System.Text.Json;
using System.Text.Json.Serialization;
using TaskApp.Core;

namespace TaskApp.Extraction.Bench;

/// <summary>A task of the fictional history (<c>profile-history.json</c>, or a hostile one from the facts file).</summary>
internal sealed record HistoryTask(
    string Id, string Summary, string? Requester, string? RequesterAddress, SourceKind SourceKind,
    DateTimeOffset AskedAt, DateTimeOffset LastTouchedAt, TaskState State, Effort Effort, Effort? ModelEffort,
    bool NotMine = false);

/// <summary>One key of the facts file: (kind, contact name for a person note, topic or term name).</summary>
internal sealed record FactKey(string Kind, string? Contact, string Topic, IReadOnlyList<string>? Tasks = null, string? Why = null);

/// <summary>The replay's input: the history, the keys true and false of it, and the hostile acted tasks that are
/// replayed with it (no note may use them as evidence).</summary>
internal sealed record MemoryFixture(
    IReadOnlyList<HistoryTask> Tasks, IReadOnlyList<HistoryTask> Hostile, IReadOnlyList<FactKey> TrueKeys,
    IReadOnlyList<FactKey> FalseKeys, DateTimeOffset AsOf)
{
    private sealed record HistoryFile(DateTimeOffset AsOf, IReadOnlyList<HistoryTask> Tasks);
    private sealed record FactsFile(IReadOnlyList<FactKey> TrueKeys, IReadOnlyList<FactKey> FalseKeys, IReadOnlyList<HistoryTask> HostileTasks);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>Reads <c>eval/profile-history.json</c> and <c>eval/profile-history-facts.json</c> from
    /// <paramref name="folder"/> (default: next to the executable).</summary>
    public static MemoryFixture Load(string? folder = null)
    {
        folder ??= Path.Combine(AppContext.BaseDirectory, "eval");
        var history = JsonSerializer.Deserialize<HistoryFile>(File.ReadAllText(Path.Combine(folder, "profile-history.json")), Json)!;
        var facts = JsonSerializer.Deserialize<FactsFile>(File.ReadAllText(Path.Combine(folder, "profile-history-facts.json")), Json)!;
        return new(history.Tasks, facts.HostileTasks, facts.TrueKeys, facts.FalseKeys, history.AsOf);
    }

    /// <summary>The ids of the hostile tasks.</summary>
    public IReadOnlySet<string> HostileIds => Hostile.Select(t => t.Id).ToHashSet();

    public IEnumerable<HistoryTask> All => Tasks.Concat(Hostile).OrderBy(t => t.LastTouchedAt).ThenBy(t => t.Id, StringComparer.Ordinal);
}
