using Microsoft.Data.Sqlite;
using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

public sealed class WithheldReleaseTests
{
    private static readonly SourceState Denied = new("GuardDenied", Healthy: false);

    private static async Task<Rig> WithheldRigAsync(string path)
    {
        var rig = new Rig(inboxPath: path);
        rig.MailReport = () => new SourceReport(Denied, "Outlook's security prompt was denied");
        rig.Mail.Messages.Add(Fx.Msg("g", Fx.Start.AddMinutes(-1), from: "Unknown sender", body: ""));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        Assert.Equal(InboxState.Withheld, rig.Inbox.Get("g")!.State);
        return rig;
    }

    [Fact]
    public async Task Withheld_mail_older_than_the_late_window_is_reread_after_a_restart()
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-withheld-");
        try
        {
            await using var rig = await WithheldRigAsync(Path.Combine(dir.FullName, "pipeline.db"));
            // Friday: still blocked. The watermark keeps moving with newer mail.
            rig.Clock.Advance(TimeSpan.FromDays(5));
            rig.Mail.Messages.Add(Fx.Msg("later", rig.Clock.GetUtcNow().AddMinutes(-1), body: ""));
            await rig.Pipeline.PollAsync("mail");

            // Monday: restart with access back; "g" is now older than watermark - LateArrivalWindow.
            await rig.RestartAsync();
            rig.MailReport = null;
            rig.Mail.Messages[0] = Fx.Msg("g", Fx.Start.AddMinutes(-1));
            await rig.Pipeline.PollAsync("mail");

            Assert.Contains(rig.Mail.Reads, r => r <= Fx.Start.AddMinutes(-1));
            Assert.Equal(InboxState.Pending, rig.Inbox.Get("g")!.State);
            await rig.DrainAsync();
            Assert.Equal(InboxState.Extracted, rig.Inbox.Get("g")!.State);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Withheld_mail_a_sweep_does_not_return_stays_withheld_until_the_age_limit()
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-withheld-");
        try
        {
            await using var rig = await WithheldRigAsync(Path.Combine(dir.FullName, "pipeline.db"));
            rig.Clock.Advance(TimeSpan.FromDays(5));
            await rig.RestartAsync();
            rig.MailReport = null;
            rig.Mail.Messages.Clear(); // deleted, or Outlook's time budget ran out before the first item
            await rig.Pipeline.PollAsync("mail");
            Assert.Equal(InboxState.Withheld, rig.Inbox.Get("g")!.State);

            rig.Clock.Advance(rig.Options.WithheldRecoveryLimit);
            await rig.Pipeline.PollAsync("mail");
            var g = rig.Inbox.Get("g")!;
            Assert.Equal(InboxState.Failed, g.State);
            Assert.Equal("Gave up: still unreadable after 14 days", g.Detail);
            Assert.Null(g.Message);
            Assert.Equal(1, rig.Pipeline.Status.FailedCount);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Recovery_rereads_the_oldest_withheld_mail_though_sources_return_only_mail_after_since()
    {
        await using var rig = new Rig();
        rig.MailReport = () => new SourceReport(Denied, "Outlook's security prompt was denied");
        var at = Fx.Start.AddDays(-1);
        rig.Mail.Messages.Add(Fx.Msg("g", at, body: ""));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        // Newer mail moves the watermark past the late window, so recovery starts from "g" itself.
        rig.Clock.Advance(TimeSpan.FromDays(4));
        rig.Mail.Messages.Add(Fx.Msg("n", rig.Clock.GetUtcNow().AddMinutes(-1), body: ""));
        await rig.Pipeline.PollAsync("mail");

        rig.MailReport = null;
        rig.Mail.Messages[0] = Fx.Msg("g", at);
        rig.Mail.Reads.Clear();
        await rig.Pipeline.PollAsync("mail");

        Assert.Contains(rig.Mail.Reads, r => r < at); // strictly before it: a ">" source returns it
        Assert.Equal(InboxState.Pending, rig.Inbox.Get("g")!.State);
    }

    [Fact]
    public async Task A_sweep_that_still_gets_no_body_leaves_the_mail_withheld()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("g", Fx.Start.AddMinutes(-1), body: "")); // healthy source, body blocked by policy
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        rig.Clock.Advance(rig.Options.LateSweepInterval);

        Assert.Equal(0, await rig.Pipeline.PollAsync("mail"));
        Assert.Equal(InboxState.Withheld, rig.Inbox.Get("g")!.State);
    }

    [Fact]
    public async Task Withheld_mail_past_the_recovery_limit_is_given_up_and_never_read_back_to()
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-withheld-");
        try
        {
            await using var rig = await WithheldRigAsync(Path.Combine(dir.FullName, "pipeline.db"));
            // Still blocked 20 days later; newer mail keeps the watermark current.
            rig.Clock.Advance(TimeSpan.FromDays(20));
            rig.Mail.Messages.Add(Fx.Msg("later", rig.Clock.GetUtcNow().AddMinutes(-1), body: ""));
            await rig.Pipeline.PollAsync("mail");
            await rig.RestartAsync();
            rig.MailReport = null;
            rig.Mail.Reads.Clear();
            await rig.Pipeline.PollAsync("mail");

            var g = rig.Inbox.Get("g")!;
            Assert.Equal(InboxState.Failed, g.State);
            Assert.Equal("Gave up: still unreadable after 14 days", g.Detail);
            // The recovery sweep didn't reach back 20 days for it: only the normal late window.
            var now = rig.Clock.GetUtcNow();
            Assert.True(rig.Mail.Reads.Min() >= now - rig.Options.LateArrivalWindow - TimeSpan.FromMinutes(2));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_launch_without_withheld_mail_sweeps_only_the_late_window()
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-withheld-");
        try
        {
            await using var rig = new Rig(inboxPath: Path.Combine(dir.FullName, "pipeline.db"));
            rig.Mail.Messages.Add(Fx.Msg("a", Fx.Start.AddMinutes(-1)));
            await rig.Pipeline.PollAsync("mail");
            await rig.DrainAsync();
            rig.Clock.Advance(TimeSpan.FromDays(10));
            rig.Mail.Messages.Add(Fx.Msg("b", rig.Clock.GetUtcNow().AddMinutes(-1)));
            await rig.Pipeline.PollAsync("mail");
            await rig.RestartAsync();
            rig.Mail.Reads.Clear();
            await rig.Pipeline.PollAsync("mail");

            var watermark = rig.Inbox.GetWatermark("mail")!.Value;
            Assert.True(rig.Mail.Reads.Min() >= watermark - rig.Options.LateArrivalWindow - TimeSpan.FromMinutes(2));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Mail_withheld_in_the_first_reads_overlap_is_recovered()
    {
        await using var rig = new Rig();
        var first = Fx.Start - rig.Options.InitialLookback;
        rig.MailReport = () => new SourceReport(Denied, "Outlook's security prompt was denied");
        rig.Mail.Messages.Add(Fx.Msg("edge", first.AddMinutes(-5), body: ""));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        Assert.Equal(InboxState.Withheld, rig.Inbox.Get("edge")!.State);

        rig.MailReport = null;
        rig.Mail.Messages[0] = Fx.Msg("edge", first.AddMinutes(-5));
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, await rig.Pipeline.PollAsync("mail"));
        Assert.Equal(InboxState.Pending, rig.Inbox.Get("edge")!.State);
    }
}

public sealed class FirstRunTests
{
    [Fact]
    public async Task The_first_poll_reads_only_the_initial_lookback()
    {
        await using var rig = new Rig();
        await rig.Pipeline.PollAsync("mail");
        Assert.True(rig.Mail.Reads.Count >= 1);
        Assert.True(rig.Mail.Reads.Min() >= Fx.Start - rig.Options.InitialLookback - rig.Options.Overlap);
    }

    [Fact]
    public async Task Sweeps_never_reach_behind_the_first_read_even_after_a_restart()
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-first-");
        try
        {
            await using var rig = new Rig(inboxPath: Path.Combine(dir.FullName, "pipeline.db"));
            await rig.Pipeline.PollAsync("mail");
            rig.Clock.Advance(TimeSpan.FromHours(3));
            await rig.RestartAsync();
            rig.Mail.Reads.Clear();
            await rig.Pipeline.PollAsync("mail"); // sweep due: first poll since start

            Assert.Equal(2, rig.Mail.Reads.Count);
            Assert.True(rig.Mail.Reads.Min() >= Fx.Start - rig.Options.InitialLookback - rig.Options.Overlap);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}

public sealed class OwnerFlagConfidenceTests
{
    [Fact]
    public async Task A_flagged_mail_with_a_low_confidence_ask_still_makes_one_task()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("f", Fx.Start.AddMinutes(-1), "Budget sign-off"));
        rig.Flagged.Add("f");
        rig.Extractor.Handler = (m, _) => Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.Completed,
            [
                new ExtractedAsk(m.SourceId, true, "Sign off the budget", "Sam Rivers", null, Effort.Quick, 0.3),
                new ExtractedAsk(m.SourceId, false, "FYI: the auditors visit next month", null, null, Effort.Unknown, 0.9),
            ]));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();

        var task = Assert.Single(rig.TaskStore.All(TaskDirection.Owed));
        Assert.Equal("Sign off the budget", task.Summary);
    }
}

public sealed class CheckpointTests
{
    [Fact]
    public async Task Purges_checkpoint_cleanly_and_a_blocked_checkpoint_is_counted()
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-ckpt-");
        try
        {
            var path = Path.Combine(dir.FullName, "pipeline.db");
            await using var rig = new Rig(inboxPath: path);
            rig.Mail.Messages.Add(Fx.Msg("a", Fx.Start.AddMinutes(-2)));
            rig.Mail.Messages.Add(Fx.Msg("b", Fx.Start.AddMinutes(-1)));
            await rig.Pipeline.PollAsync("mail");
            Assert.Equal(StepResult.Processed, await rig.Pipeline.ProcessNextAsync());
            Assert.Equal(0, rig.Inbox.CheckpointsBusy);

            // Another reader holding a snapshot blocks TRUNCATE.
            using (var reader = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                reader.Open();
                using var tx = reader.BeginTransaction(deferred: true);
                using var cmd = reader.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT COUNT(*) FROM inbox;";
                cmd.ExecuteScalar();
                Assert.Equal(StepResult.Processed, await rig.Pipeline.ProcessNextAsync());
            }
            Assert.Equal(1, rig.Inbox.CheckpointsBusy);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(recursive: true);
        }
    }
}

public sealed class SchemaTests
{
    [Theory]
    [InlineData(false)] // schema 1 as first committed
    [InlineData(true)]  // schema 1 from the dev build that already had first_read
    public async Task A_schema_1_file_upgrades_and_polls(bool hadFirstRead)
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-schema-");
        try
        {
            var path = Path.Combine(dir.FullName, "pipeline.db");
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE inbox (source_id TEXT PRIMARY KEY, source TEXT NOT NULL, flagged INTEGER NOT NULL DEFAULT 0,
                        kind INTEGER NOT NULL, sender TEXT NOT NULL, subject TEXT NOT NULL, received_at TEXT NOT NULL,
                        message_json TEXT, state INTEGER NOT NULL, attempts INTEGER NOT NULL DEFAULT 0, next_at TEXT,
                        detail TEXT, enqueued_at TEXT NOT NULL, updated_at TEXT NOT NULL);
                    CREATE INDEX ix_inbox_due ON inbox(state, next_at);
                    """ + (hadFirstRead
                        ? "CREATE TABLE watermarks (source TEXT PRIMARY KEY, last_read TEXT NOT NULL, first_read TEXT NOT NULL);"
                        : "CREATE TABLE watermarks (source TEXT PRIMARY KEY, last_read TEXT NOT NULL);") +
                    "PRAGMA user_version = 1;";
                cmd.ExecuteNonQuery();
            }

            await using var rig = new Rig(inboxPath: path);
            rig.Mail.Messages.Add(Fx.Msg("a", Fx.Start.AddMinutes(-1)));
            Assert.Equal(1, await rig.Pipeline.PollAsync("mail"));
            Assert.Equal(SourceState.Ok, rig.Pipeline.Status.Sources.Single(s => s.Name == "mail").State);
            Assert.Equal(Fx.Start - rig.Options.InitialLookback, rig.Inbox.GetFirstRead("mail"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_queue_failure_shows_in_the_source_status()
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-schema-");
        try
        {
            var path = Path.Combine(dir.FullName, "pipeline.db");
            await using var rig = new Rig(inboxPath: path);
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "DROP TABLE watermarks;";
                cmd.ExecuteNonQuery();
            }

            Assert.Equal(0, await rig.Pipeline.PollAsync("mail"));
            var mail = rig.Pipeline.Status.Sources.Single(s => s.Name == "mail");
            // Task's own queue, not Outlook or the model: its own state and reason, and the error in the log.
            Assert.Equal(SourceState.QueueError, mail.State);
            Assert.Equal(IngestPipeline.QueueFailed, mail.Message);
            Assert.IsType<SqliteException>(Assert.Single(rig.Logged).Error);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(recursive: true);
        }
    }
}
