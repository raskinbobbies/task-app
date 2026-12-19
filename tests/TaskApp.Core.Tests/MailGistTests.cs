using System.Reflection;
using Microsoft.Data.Sqlite;
using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>The cached model gist of a task's first mail (TaskItem.MailGist).</summary>
public class MailGistTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am.AddHours(1));
    private readonly TaskService _svc;

    public MailGistTests() => _svc = new TaskService(_store, new CoreOptions(), _clock);
    public void Dispose() => _store.Dispose();

    private TaskItem In(SourceMessage m) =>
        _svc.Ingest(m, new ExtractionResult(m.SourceId, ExtractionStatus.Completed, [Fx.Ask(m)])).Single().Task!;

    [Fact]
    public void Migration_v21_adds_a_nullable_mail_gist_column()
    {
        var path = Path.Combine(Path.GetTempPath(), $"taskapp-gist21-{Guid.NewGuid():N}.db");
        var steps = (string[])typeof(TaskStore).GetField("Migrations", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        try
        {
            using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = string.Join('\n', steps.Take(20)) + "PRAGMA user_version = 20;";
                cmd.ExecuteNonQuery();
            }

            using (var store = TaskStore.Open(path))
            {
                Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
                Assert.StartsWith($"schema v20 -> v{TaskStore.LatestVersion} in ", store.MigrationNote);
            }

            using var check = new SqliteConnection($"Data Source={path};Pooling=False");
            check.Open();
            using var info = check.CreateCommand();
            info.CommandText = "SELECT \"notnull\" FROM pragma_table_info('tasks') WHERE name = 'mail_gist';";
            Assert.Equal(0L, info.ExecuteScalar());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public void SetMailGist_keeps_one_line_and_reloads_without_touching_or_history()
    {
        var t = In(Fx.Msg());
        Assert.Null(_store.Get(t.Id)!.MailGist);
        var events = _svc.History(t.Id).Count;
        _clock.Advance(TimeSpan.FromHours(2));

        Assert.True(_svc.SetMailGist(t.Id, "  Jordan needs the Q3 deck\r\nby Friday.\t "));

        var got = _store.Get(t.Id)!;
        Assert.Equal("Jordan needs the Q3 deck by Friday.", got.MailGist);
        Assert.Equal(t.LastTouchedAt, got.LastTouchedAt);
        Assert.False(got.OwnerHasActed);
        Assert.Equal(events, _svc.History(t.Id).Count);
    }

    [Fact]
    public void SetMailGist_caps_at_300_characters()
    {
        var t = In(Fx.Msg());

        Assert.True(_svc.SetMailGist(t.Id, new string('x', 500)));

        var gist = _store.Get(t.Id)!.MailGist!;
        Assert.Equal(TaskStore.MaxMailGistLength, gist.Length);
        Assert.Equal(300, TaskStore.MaxMailGistLength);
        Assert.EndsWith("…", gist);
    }

    [Fact]
    public void SetMailGist_refuses_blank_text_a_missing_task_and_the_same_gist()
    {
        var t = In(Fx.Msg());

        Assert.False(_svc.SetMailGist(t.Id, "  \r\n "));
        Assert.False(_svc.SetMailGist(Guid.NewGuid(), "A gist."));
        Assert.True(_svc.SetMailGist(t.Id, "A gist."));
        Assert.False(_svc.SetMailGist(t.Id, " A gist. "));
        Assert.Equal("A gist.", _store.Get(t.Id)!.MailGist);
    }

    [Fact]
    public void Saving_an_older_copy_keeps_the_gist()
    {
        var t = In(Fx.Msg());
        _svc.SetMailGist(t.Id, "A gist.");

        _store.Save(t with { Notes = "From an old copy" }, TaskEventCause.Undo, _clock.GetUtcNow());

        Assert.Equal("A gist.", _store.Get(t.Id)!.MailGist);
    }
}
