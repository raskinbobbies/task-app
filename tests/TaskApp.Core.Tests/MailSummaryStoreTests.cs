using System.Reflection;
using Microsoft.Data.Sqlite;
using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>The model's one-sentence mail summaries kept by mail id (mail_summaries, v22).</summary>
public class MailSummaryStoreTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am);
    private readonly TaskService _svc;

    public MailSummaryStoreTests() => _svc = new TaskService(_store, new CoreOptions(), _clock);
    public void Dispose() => _store.Dispose();

    private long Count()
    {
        return _store.Atomic(() =>
        {
            using var cmd = _store.Command("SELECT COUNT(*) FROM mail_summaries;");
            return (long)cmd.ExecuteScalar()!;
        });
    }

    private string? CreatedAt(string mailId)
    {
        return _store.Atomic(() =>
        {
            using var cmd = _store.Command("SELECT created_at FROM mail_summaries WHERE mail_id = $id;", ("$id", mailId));
            return cmd.ExecuteScalar() as string;
        });
    }

    [Fact]
    public void Migration_v22_adds_the_mail_summaries_table()
    {
        var path = Path.Combine(Path.GetTempPath(), $"taskapp-summ22-{Guid.NewGuid():N}.db");
        var steps = (string[])typeof(TaskStore).GetField("Migrations", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        try
        {
            using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = string.Join('\n', steps.Take(21)) + "PRAGMA user_version = 21;";
                cmd.ExecuteNonQuery();
            }

            using (var store = TaskStore.Open(path))
            {
                Assert.Equal(22, TaskStore.LatestVersion);
                Assert.Equal(22, store.SchemaVersion);
                Assert.StartsWith("schema v21 -> v22 in ", store.MigrationNote);
                store.SetMailSummary("MAIL1", "Approve the quote.", Fx.Wed10am);
                Assert.Equal("Approve the quote.", store.GetMailSummary("MAIL1"));
            }

            using var check = new SqliteConnection($"Data Source={path};Pooling=False");
            check.Open();
            using var info = check.CreateCommand();
            info.CommandText = "SELECT group_concat(name, ',') FROM pragma_table_info('mail_summaries');";
            Assert.Equal("mail_id,summary,created_at", info.ExecuteScalar());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public void Round_trips_through_the_service_and_gives_null_for_blank_or_unknown_ids()
    {
        Assert.Null(_svc.GetMailSummary("MAIL1"));
        _svc.SetMailSummary("MAIL1", "Sign off the Q3 budget by Friday.");
        Assert.Equal("Sign off the Q3 budget by Friday.", _svc.GetMailSummary("MAIL1"));
        Assert.Null(_svc.GetMailSummary("MAIL2"));
        Assert.Null(_svc.GetMailSummary(""));
        Assert.Null(_svc.GetMailSummary("  "));
        Assert.Equal((string)TaskStore.Write(_clock.GetUtcNow()), CreatedAt("MAIL1"));
    }

    [Fact]
    public void Cleans_like_a_mail_gist_and_skips_blank_input()
    {
        _store.SetMailSummary("MAIL1", "  Two\r\nlines\t here  ", Fx.Wed10am);
        Assert.Equal("Two lines here", _store.GetMailSummary("MAIL1"));

        _store.SetMailSummary("MAIL2", new string('x', TaskStore.MaxMailGistLength + 50), Fx.Wed10am);
        var cut = _store.GetMailSummary("MAIL2")!;
        Assert.Equal(TaskStore.MaxMailGistLength, cut.Length);
        Assert.EndsWith("…", cut);

        _store.SetMailSummary("MAIL3", " \n ", Fx.Wed10am);
        _store.SetMailSummary(" ", "A summary.", Fx.Wed10am);
        Assert.Null(_store.GetMailSummary("MAIL3"));
        Assert.Equal(2, Count());
    }

    [Fact]
    public void Overwrite_replaces_the_summary_and_its_date()
    {
        _store.SetMailSummary("MAIL1", "First.", Fx.Wed10am);
        _store.SetMailSummary("MAIL1", "Second.", Fx.Wed10am.AddHours(3));
        Assert.Equal("Second.", _store.GetMailSummary("MAIL1"));
        Assert.Equal((string)TaskStore.Write(Fx.Wed10am.AddHours(3)), CreatedAt("MAIL1"));
        Assert.Equal(1, Count());
    }

    [Fact]
    public void Keeps_at_most_MaxMailSummaries_dropping_the_oldest()
    {
        var max = TaskStore.MaxMailSummaries;
        for (var i = 0; i < max + 5; i++)
            _store.SetMailSummary($"MAIL{i:D5}", $"Summary {i}.", Fx.Wed10am.AddMinutes(i));
        Assert.Equal(max, Count());
        for (var i = 0; i < 5; i++) Assert.Null(_store.GetMailSummary($"MAIL{i:D5}"));
        Assert.Equal("Summary 5.", _store.GetMailSummary("MAIL00005"));
        Assert.Equal($"Summary {max + 4}.", _store.GetMailSummary($"MAIL{max + 4:D5}"));

        // Overwriting an old one makes it new again, so the next prune drops another.
        _store.SetMailSummary("MAIL00005", "Refreshed.", Fx.Wed10am.AddDays(10));
        _store.SetMailSummary("MAILNEW", "Newest.", Fx.Wed10am.AddDays(11));
        Assert.Equal(max, Count());
        Assert.Equal("Refreshed.", _store.GetMailSummary("MAIL00005"));
        Assert.Null(_store.GetMailSummary("MAIL00006"));
    }
}
