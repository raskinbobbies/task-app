using Microsoft.Data.Sqlite;
using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

/// <summary>The worker loop when the queue can't be written or read (a full disk, a bad row): it waits, lives on and stops cleanly.</summary>
public sealed class WorkerLoopTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("taskapp-worker-").FullName;
    private string Db => Path.Combine(_dir, "pipeline.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private void Sql(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Db, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static async Task Eventually(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(25);
        Assert.True(done());
    }

    private static int Errors(Rig rig)
    {
        lock (rig.Logged) return rig.Logged.Count(l => l.Context == "pipeline worker");
    }

    [Fact]
    public async Task A_queue_that_cant_be_written_is_tried_once_per_recheck_not_in_a_spin()
    {
        await using var rig = new Rig(new PipelineOptions { WorkerRecheck = TimeSpan.FromMilliseconds(400) }, Db, realClock: true);
        rig.Inbox.Enqueue(Fx.Msg("a", DateTimeOffset.UtcNow.AddMinutes(-1)), "mail", null, DateTimeOffset.UtcNow);
        Sql("CREATE TRIGGER full BEFORE UPDATE ON inbox BEGIN SELECT RAISE(ABORT, 'database or disk is full'); END;");

        rig.Pipeline.Start();
        await Task.Delay(1000);
        Assert.InRange(Errors(rig), 1, 4);

        // There is room again: the same worker reads the mail.
        Sql("DROP TRIGGER full;");
        await Eventually(() => rig.Inbox.Get("a")?.State == InboxState.Extracted);
    }

    [Fact]
    public async Task A_failed_read_of_the_next_due_time_doesnt_end_the_worker_or_break_quitting()
    {
        await using var rig = new Rig(new PipelineOptions { WorkerRecheck = TimeSpan.FromMilliseconds(100) }, Db, realClock: true);
        rig.Inbox.Enqueue(Fx.Msg("a", DateTimeOffset.UtcNow.AddMinutes(-1)), "mail", null, DateTimeOffset.UtcNow);
        Sql("UPDATE inbox SET next_at = 'not a time';"); // never due, and EarliestDue can't read it

        rig.Pipeline.Start();
        await Eventually(() => Errors(rig) >= 2); // it lived through the first one

        Sql("UPDATE inbox SET next_at = '2020-01-01T00:00:00.0000000+00:00';");
        await Eventually(() => rig.Inbox.Get("a")?.State == InboxState.Extracted);

        Sql("UPDATE inbox SET state = 0, next_at = 'not a time';");
        var before = Errors(rig);
        rig.Pipeline.Nudge();
        await Eventually(() => Errors(rig) > before);
        await rig.Pipeline.StopAsync();
        await rig.Pipeline.DisposeAsync(); // neither throws
        Assert.False(rig.Pipeline.Status.Running);
    }
}
