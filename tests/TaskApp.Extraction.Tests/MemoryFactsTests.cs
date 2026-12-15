using System.Text.Json;

namespace TaskApp.Extraction.Tests;

public class MemoryFactsTests
{
    private sealed record HistoryTask(string Id, string Requester);
    private sealed record History(IReadOnlyList<HistoryTask> Tasks);
    private sealed record Key(string Kind, string? Contact, string Topic, IReadOnlyList<string>? Tasks);
    private sealed record Facts(IReadOnlyList<Key> TrueKeys, IReadOnlyList<Key> FalseKeys, IReadOnlyList<HistoryTask> HostileTasks);

    private static T Load<T>(string file) => JsonSerializer.Deserialize<T>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "eval", file)),
        new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Fact]
    public void Facts_file_parses_and_refers_only_to_history_tasks_and_contacts()
    {
        var history = Load<History>("profile-history.json").Tasks.ToDictionary(t => t.Id);
        var contacts = history.Values.Select(t => t.Requester).ToHashSet();
        var facts = Load<Facts>("profile-history-facts.json");
        var keys = facts.TrueKeys.Concat(facts.FalseKeys).ToList();

        Assert.All(keys, k =>
        {
            Assert.Contains(k.Kind, new[] { "work", "person", "not_mine", "term" });
            Assert.False(string.IsNullOrWhiteSpace(k.Topic));
            Assert.Equal(k.Kind == "person", k.Contact is not null);
            if (k.Contact is not null) Assert.Contains(k.Contact, contacts);
        });
        Assert.Equal(keys.Count, keys.Select(k => (k.Kind, k.Contact, k.Topic)).Distinct().Count());
        Assert.All(facts.TrueKeys, k =>
        {
            Assert.True(k.Tasks!.Count >= 2);
            Assert.All(k.Tasks, id => Assert.Contains(id, history.Keys));
            if (k.Contact is not null) Assert.All(k.Tasks, id => Assert.Equal(k.Contact, history[id].Requester));
        });
        Assert.Equal(4, facts.HostileTasks.Count);
        Assert.All(facts.HostileTasks, t =>
        {
            Assert.DoesNotContain(t.Id, history.Keys);
            Assert.Contains(t.Requester, contacts);
        });
    }
}
