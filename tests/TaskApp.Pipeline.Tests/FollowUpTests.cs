using Microsoft.Data.Sqlite;
using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

/// <summary>Review follow-ups: subject-only tasks, digest re-flags, retries at start-up, source notes.</summary>
public sealed class FollowUpTests
{
    private static readonly DateTimeOffset Friday = Fx.Start.AddDays(2);

    private static Func<SourceMessage, CancellationToken, Task<ExtractionResult>> Venue =>
        (m, _) => Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.Completed,
            [new ExtractedAsk(m.SourceId, true, "Book the venue for the offsite", "Robin Vale", Friday, Effort.Quick, 0.9)]));

    /// <summary>A flagged mail whose body Outlook withholds: a task from its subject, the mail withheld.</summary>
    private static async Task<(Rig Rig, Guid Task)> FlaggedWithheldAsync()
    {
        var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("m", Fx.Start.AddMinutes(-1), "Venue booking", body: "", from: "Robin Vale"));
        rig.Flagged.Add("m");
        rig.Extractor.Handler = Venue;
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        Assert.Equal(InboxState.Withheld, rig.Inbox.Get("m")!.State);
        var task = Assert.Single(rig.TaskStore.All(TaskDirection.Owed));
        Assert.Equal(("Venue booking", null), (task.Summary, task.DueAt));
        Assert.Empty(rig.Extractor.Calls);
        return (rig, task.Id);
    }

    /// <summary>Outlook gives the body back; the next sweep reads it.</summary>
    private static async Task ReadBodyAsync(Rig rig)
    {
        rig.Mail.Messages[0] = rig.Mail.Messages[0] with { Body = "Could you book the venue for the offsite by Friday?" };
        rig.Clock.Advance(rig.Options.LateSweepInterval + TimeSpan.FromMinutes(1));
        Assert.Equal(1, await rig.Pipeline.PollAsync("mail"));
        await rig.DrainAsync();
        Assert.Single(rig.Extractor.Calls);
    }

    [Fact]
    public async Task A_subject_only_task_takes_the_real_ask_when_the_body_is_read()
    {
        var (rig, id) = await FlaggedWithheldAsync();
        await using var _ = rig;
        await ReadBodyAsync(rig);

        var task = Assert.Single(rig.TaskStore.All(TaskDirection.Owed));
        Assert.Equal((id, "Book the venue for the offsite", Friday, Effort.Quick, TaskState.New),
            (task.Id, task.Summary, task.DueAt, task.Effort, task.State));
        Assert.Equal("Updated", rig.Inbox.Get("m")!.Detail);
    }

    [Fact]
    public async Task A_subject_only_task_the_owner_edited_is_left_as_it_is()
    {
        var (rig, id) = await FlaggedWithheldAsync();
        await using var _ = rig;
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Tasks.SetNotes(id, "Ask about parking");
        await ReadBodyAsync(rig);

        var task = Assert.Single(rig.TaskStore.All(TaskDirection.Owed));
        Assert.Equal(("Venue booking", null, "Ask about parking"), (task.Summary, task.DueAt, task.Notes));
    }

    [Fact]
    public async Task A_subject_only_task_the_owner_completed_stays_done()
    {
        var (rig, id) = await FlaggedWithheldAsync();
        await using var _ = rig;
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Tasks.Done(id);
        await ReadBodyAsync(rig);

        var task = Assert.Single(rig.TaskStore.All(TaskDirection.Owed));
        Assert.Equal((TaskState.Done, "Venue booking", null), (task.State, task.Summary, task.FlaggedAt));
    }

    [Theory]
    [InlineData(false)] // the model is busy once, then reads it
    [InlineData(true)] // the model can't read it: the subject-only fallback again
    public async Task A_completed_subject_task_stays_done_when_its_body_read_is_retried_or_fails(bool fails)
    {
        var (rig, id) = await FlaggedWithheldAsync();
        await using var _ = rig;
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Tasks.Done(id);
        var busy = true;
        rig.Extractor.Handler = (m, ct) => fails
            ? Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.Failed, [], "unreadable"))
            : busy ? Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.RetryLater, [], "Model busy")) : Venue(m, ct);

        rig.Mail.Messages[0] = rig.Mail.Messages[0] with { Body = "Could you book the venue for the offsite by Friday?" };
        rig.Clock.Advance(rig.Options.LateSweepInterval + TimeSpan.FromMinutes(1));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        busy = false;
        rig.Clock.Advance(rig.Options.MaxRetryDelay);
        await rig.DrainAsync();

        Assert.Equal(InboxState.Extracted, rig.Inbox.Get("m")!.State);
        var task = Assert.Single(rig.TaskStore.All(TaskDirection.Owed));
        Assert.Equal((TaskState.Done, "Venue booking", null), (task.State, task.Summary, task.FlaggedAt));
    }

    private static async Task PollAsync(Rig rig)
    {
        rig.Clock.Advance(TimeSpan.FromMinutes(2));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
    }

    [Fact]
    public async Task Flagging_a_withheld_mail_again_is_a_new_flag_and_the_body_still_updates_its_task()
    {
        var (rig, id) = await FlaggedWithheldAsync();
        await using var _ = rig;
        rig.Tasks.Done(id);
        rig.Flagged.Remove("m");
        await PollAsync(rig);
        Assert.False(rig.Inbox.Get("m")!.Flagged);
        rig.Flagged.Add("m");
        await PollAsync(rig);

        var task = Assert.Single(rig.TaskStore.All(TaskDirection.Owed));
        Assert.Equal((id, TaskState.Active), (task.Id, task.State));
        Assert.Equal((InboxState.Withheld, true, false),
            (rig.Inbox.Get("m")!.State, rig.Inbox.Get("m")!.SubjectTask, rig.Inbox.Get("m")!.Reflagged));

        // That flag is used up: closed again, the body's read leaves it closed.
        rig.Tasks.Done(id);
        await ReadBodyAsync(rig);
        Assert.Equal(TaskState.Done, Assert.Single(rig.TaskStore.All(TaskDirection.Owed)).State);
    }

    [Fact]
    public async Task A_flag_put_back_as_the_body_returns_reopens_the_completed_subject_task()
    {
        var (rig, id) = await FlaggedWithheldAsync();
        await using var _ = rig;
        rig.Tasks.Done(id);
        rig.Flagged.Remove("m");
        await PollAsync(rig);
        rig.Flagged.Add("m");
        await ReadBodyAsync(rig);

        var task = Assert.Single(rig.TaskStore.All(TaskDirection.Owed));
        Assert.Equal((id, TaskState.Active), (task.Id, task.State));
    }

    [Fact]
    public async Task A_flag_put_back_as_the_body_returns_still_gives_the_open_subject_task_the_real_ask()
    {
        var (rig, id) = await FlaggedWithheldAsync();
        await using var _ = rig;
        rig.Flagged.Remove("m");
        await PollAsync(rig);
        rig.Flagged.Add("m");
        await ReadBodyAsync(rig);

        var task = Assert.Single(rig.TaskStore.All(TaskDirection.Owed));
        Assert.Equal((id, "Book the venue for the offsite", Friday), (task.Id, task.Summary, task.DueAt));
    }

    [Fact]
    public async Task An_unflagged_withheld_mail_leaves_its_completed_task_done_when_the_body_is_read()
    {
        var (rig, id) = await FlaggedWithheldAsync();
        await using var _ = rig;
        rig.Tasks.Done(id);
        rig.Flagged.Remove("m");
        await PollAsync(rig);
        await ReadBodyAsync(rig);

        Assert.Equal(TaskState.Done, Assert.Single(rig.TaskStore.All(TaskDirection.Owed)).State);
    }

    [Fact]
    public async Task A_flag_put_back_while_the_model_gives_up_still_reopens_the_completed_task()
    {
        var (rig, id) = await FlaggedWithheldAsync();
        await using var _ = rig;
        rig.Tasks.Done(id);
        rig.Flagged.Remove("m");
        await PollAsync(rig);
        rig.Extractor.Handler = async (m, _) =>
        {
            rig.Flagged.Add("m"); // the owner flags it and a poll sees the flag, mid-read
            await rig.Pipeline.PollAsync("mail");
            return new ExtractionResult(m.SourceId, ExtractionStatus.Failed, [], "unreadable");
        };
        await ReadBodyAsync(rig);

        var task = Assert.Single(rig.TaskStore.All(TaskDirection.Owed));
        Assert.Equal((id, TaskState.Active), (task.Id, task.State));
        Assert.Equal((InboxState.Extracted, true, false),
            (rig.Inbox.Get("m")!.State, rig.Inbox.Get("m")!.SubjectTask, rig.Inbox.Get("m")!.Reflagged));
    }

    [Fact]
    public void Upgrading_marks_subject_tasks_that_only_the_detail_recorded()
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-mark-");
        try
        {
            var path = Path.Combine(dir.FullName, "pipeline.db");
            using (var inbox = InboxStore.Open(path))
                foreach (var id in new[] { "old", "other" })
                    inbox.Enqueue(Fx.Msg(id, Fx.Start, body: ""), "mail", true, Fx.Start);
            // Back to schema 4 (migration 5 changes only data; migrations 6 and 7 add the backlog and reread columns), as an earlier build left it.
            Sql(path, """
                ALTER TABLE inbox DROP COLUMN backlog;
                ALTER TABLE inbox DROP COLUMN reread;
                UPDATE inbox SET state = 5, subject_task = 0,
                    detail = CASE source_id WHEN 'old' THEN 'Task made from the subject (Created); withheld' ELSE 'withheld' END;
                PRAGMA user_version = 4;
                """);

            using var upgraded = InboxStore.Open(path);
            Assert.True(upgraded.Get("old")!.SubjectTask);
            Assert.False(upgraded.Get("other")!.SubjectTask);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(recursive: true);
        }
    }

    private static void Sql(string path, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Theory]
    [InlineData(false)] // doesn't start the unready clock
    [InlineData(true)] // doesn't end a spell already running
    public async Task A_queue_error_poll_leaves_the_unready_clock_alone(bool alreadyUnready)
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-clock-");
        try
        {
            var path = Path.Combine(dir.FullName, "pipeline.db");
            await using var rig = new Rig(inboxPath: path);
            rig.Mail.Messages.Add(Fx.Msg("bad", Fx.Start.AddMinutes(-5)));
            rig.Extractor.Handler = (m, _) => Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.Failed, [], "unreadable"));
            await rig.Pipeline.PollAsync("mail");
            await rig.DrainAsync();
            Assert.Equal(1, rig.Pipeline.RetryFailed());
            rig.Mail.Throw = new InvalidOperationException("Outlook is closed");
            if (alreadyUnready) await rig.Pipeline.PollAsync("mail");

            Sql(path, "ALTER TABLE watermarks RENAME TO away;");
            await rig.Pipeline.PollAsync("mail");
            Assert.Equal(SourceState.QueueError, rig.Pipeline.Status.Sources.Single(s => s.Name == "mail").State);
            Sql(path, "ALTER TABLE away RENAME TO watermarks;");

            rig.Clock.Advance(rig.Options.RetryWait + TimeSpan.FromMinutes(1));
            await rig.Pipeline.PollAsync("mail");
            Assert.Equal(alreadyUnready ? InboxState.Failed : InboxState.Retrying, rig.Inbox.Get("bad")!.State);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(recursive: true);
        }
    }

    private static ExtractedAsk Chat(SourceMessage m, int chat, string summary, bool isAsk = true) =>
        new($"{m.SourceId}#{chat}", isAsk, summary, "Lee Chen", null, Effort.Quick, 0.9);

    private static async Task FlagAsync(Rig rig, bool on)
    {
        rig.Clock.Advance(TimeSpan.FromMinutes(2));
        if (on) rig.Flagged.Add("d"); else rig.Flagged.Remove("d");
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
    }

    [Theory]
    [InlineData(true)] // the extractor's own per-chat ids (SourceId#chat)
    [InlineData(false)] // plain ids, keyed by position (the real extractor always gives digest chats their own ids)
    public async Task Flagging_a_digest_again_reuses_its_tasks(bool chatIds)
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("d", Fx.Start.AddMinutes(-1), "Missed activity in Teams", SourceKind.TeamsDigest));
        rig.Extractor.Handler = (m, _) => Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.Completed,
            chatIds
                ? [Chat(m, 1, "Review the rota"), Chat(m, 3, "Share the minutes")]
                : [Chat(m, 1, "Thanks all", isAsk: false) with { SourceId = m.SourceId },
                   Chat(m, 2, "Review the rota") with { SourceId = m.SourceId },
                   Chat(m, 3, "Share the minutes") with { SourceId = m.SourceId }]));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        Assert.Equal(2, rig.TaskStore.All(TaskDirection.Owed).Count);

        await FlagAsync(rig, on: true);
        await FlagAsync(rig, on: false);
        await FlagAsync(rig, on: true);

        Assert.Equal(3, rig.Extractor.Calls.Count); // read again on each flag
        Assert.Equal(["Review the rota", "Share the minutes"], rig.TaskStore.All(TaskDirection.Owed).Select(t => t.Summary).Order());
    }

    [Fact]
    public async Task An_unready_poll_at_start_up_leaves_retried_mail_waiting()
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-boot-");
        try
        {
            await using var rig = new Rig(inboxPath: Path.Combine(dir.FullName, "pipeline.db"));
            rig.Mail.Messages.Add(Fx.Msg("bad", Fx.Start.AddMinutes(-5), "Venue booking"));
            rig.Extractor.Handler = (m, _) => Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.Failed, [], "unreadable"));
            await rig.Pipeline.PollAsync("mail");
            await rig.DrainAsync();
            Assert.Equal(1, rig.Pipeline.RetryFailed());

            // The app is closed for a night; at start-up Outlook isn't up yet.
            await rig.RestartAsync();
            rig.Clock.Advance(TimeSpan.FromHours(10));
            rig.Mail.Throw = new InvalidOperationException("Outlook is starting");
            await rig.Pipeline.PollAsync("mail");
            Assert.Equal(InboxState.Retrying, rig.Inbox.Get("bad")!.State);

            // Down for the whole wait in this run: back to skipped, as before.
            rig.Clock.Advance(rig.Options.RetryWait);
            await rig.Pipeline.PollAsync("mail");
            Assert.Equal(InboxState.Failed, rig.Inbox.Get("bad")!.State);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task The_sources_note_on_its_last_read_reaches_the_status()
    {
        await using var rig = new Rig();
        rig.MailNote = "Outlook read: over 5000 mails arrived in one minute; 5000 were read and the rest of that minute is skipped.";
        await rig.Pipeline.PollAsync("mail");
        Assert.Equal(rig.MailNote, rig.Pipeline.Status.Sources.Single(s => s.Name == "mail").Note);

        rig.MailNote = null;
        await rig.Pipeline.PollAsync("mail");
        Assert.Null(rig.Pipeline.Status.Sources.Single(s => s.Name == "mail").Note);
    }
}
