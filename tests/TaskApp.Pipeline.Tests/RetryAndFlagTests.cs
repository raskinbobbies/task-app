using Microsoft.Data.Sqlite;
using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

public sealed class SkippedRetryTests
{
    [Fact]
    public async Task Try_again_rereads_skipped_messages_from_the_source()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("bad", Fx.Start.AddMinutes(-1), "Venue booking"));
        rig.Extractor.Handler = (m, _) => Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.Failed, [], "unreadable"));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        Assert.Equal("Venue booking", Assert.Single(rig.Pipeline.Status.Skipped!).Subject);
        Assert.Equal(0, await rig.Pipeline.PollAsync("mail")); // a plain poll leaves it failed

        rig.Extractor.Handler = (m, _) => Task.FromResult(Fx.Completed(m, 1));
        Assert.Equal(1, rig.Pipeline.RetryFailed());
        Assert.Equal((0, 1), (rig.Pipeline.Status.FailedCount, rig.Pipeline.Status.RetryingCount)); // still shown, as "trying again"
        Assert.Equal(1, await rig.Pipeline.PollAsync("mail")); // re-read with its body, although no sweep was due
        await rig.DrainAsync();

        Assert.Equal(InboxState.Extracted, rig.Inbox.Get("bad")!.State);
        Assert.Single(rig.TaskStore.All(TaskDirection.Owed));
        Assert.Equal(0, rig.Pipeline.RetryFailed()); // nothing left to retry
    }

    private static readonly Func<SourceMessage, CancellationToken, Task<ExtractionResult>> Unreadable =
        (m, _) => Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.Failed, [], "unreadable"));

    /// <summary>"bad" is skipped; any other message is read fine.</summary>
    private static Task<Rig> WithSkippedAsync(params SourceMessage[] others) => WithSkippedAsync((string?)null, others);

    private static async Task<Rig> WithSkippedAsync(string? inboxPath, params SourceMessage[] others) =>
        await WithSkippedAsync(new Rig(inboxPath: inboxPath), others);

    private static async Task<Rig> WithSkippedAsync(Rig rig, params SourceMessage[] others)
    {
        rig.Mail.Messages.Add(Fx.Msg("bad", Fx.Start.AddMinutes(-5), "Venue booking"));
        rig.Mail.Messages.AddRange(others);
        rig.Extractor.Handler = (m, ct) => m.SourceId == "bad" ? Unreadable(m, ct) : Task.FromResult(Fx.Completed(m, 1));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        Assert.Equal(InboxState.Failed, rig.Inbox.Get("bad")!.State);
        rig.Extractor.Handler = (m, _) => Task.FromResult(Fx.Completed(m, 1));
        return rig;
    }

    [Fact]
    public async Task A_retried_message_stays_visible_while_its_source_is_down_and_across_a_restart()
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-retrying-");
        try
        {
            await using var rig = await WithSkippedAsync(Path.Combine(dir.FullName, "pipeline.db"));
            Assert.Equal(1, rig.Pipeline.RetryFailed());

            rig.Mail.Throw = new InvalidOperationException("Outlook is closed");
            await rig.Pipeline.PollAsync("mail");
            await rig.Pipeline.PollAsync("mail");
            Assert.Equal((InboxState.Retrying, 0), (rig.Inbox.Get("bad")!.State, rig.Inbox.Get("bad")!.Attempts)); // a failed read isn't a miss

            await rig.RestartAsync();
            Assert.Equal((0, 1), (rig.Pipeline.Status.FailedCount, rig.Pipeline.Status.RetryingCount));
            await rig.Pipeline.PollAsync("mail"); // still down
            rig.Mail.Throw = null;
            rig.Clock.Advance(TimeSpan.FromMinutes(5));
            Assert.Equal(1, await rig.Pipeline.PollAsync("mail")); // the sweep is still pending
            // Found again: fewer tries than a new message, since it used its tries up once already.
            Assert.Equal((InboxState.Pending, rig.Options.MaxAttempts - rig.Options.RetriedTries),
                (rig.Inbox.Get("bad")!.State, rig.Inbox.Get("bad")!.Attempts));
            await rig.DrainAsync();
            Assert.Equal((InboxState.Extracted, 0), (rig.Inbox.Get("bad")!.State, rig.Pipeline.Status.RetryingCount));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_retried_message_the_sweep_reads_past_returns_to_skipped_as_gone()
    {
        await using var rig = await WithSkippedAsync(Fx.Msg("newer", Fx.Start.AddMinutes(-2)));
        Assert.Equal(1, rig.Pipeline.RetryFailed());
        rig.Mail.Messages.RemoveAll(m => m.SourceId == "bad"); // moved out of the Inbox

        Assert.Equal(0, await rig.Pipeline.PollAsync("mail"));

        var bad = rig.Inbox.Get("bad")!;
        Assert.Equal(InboxState.Failed, bad.State);
        Assert.StartsWith(InboxStore.GoneDetail, bad.Detail);
        var status = rig.Pipeline.Status;
        Assert.Equal((1, 0, 0), (status.FailedCount, status.RetryingCount, status.RetryableCount));
        Assert.False(Assert.Single(status.Skipped!).CanRetry);
        Assert.Equal(0, rig.Pipeline.RetryFailed()); // not tried again: it would only come back
        Assert.Equal(1, rig.Pipeline.ClearUnreadable());
        Assert.Equal((0, InboxState.FilteredOut), (rig.Pipeline.Status.FailedCount, rig.Inbox.Get("bad")!.State));
    }

    [Fact]
    public async Task A_retried_message_the_source_still_finds_by_id_isnt_gone()
    {
        // Moved to another folder while the sweep ran (or in a store that keeps the id): the sweep reads past it, but
        // Outlook still finds it by id, so it keeps waiting, misses uncounted, until a sweep returns it.
        await using var rig = await WithSkippedAsync(Fx.Msg("newer", Fx.Start.AddMinutes(-2)));
        Assert.Equal(1, rig.Pipeline.RetryFailed());
        var bad = rig.Mail.Messages.Single(m => m.SourceId == "bad");
        rig.Mail.Messages.Remove(bad);
        rig.MailProveGone = (_, _) => Task.FromResult<bool?>(false);

        for (var sweep = 0; sweep < rig.Options.RetrySweeps + 1; sweep++)
        {
            await rig.Pipeline.PollAsync("mail");
            rig.Clock.Advance(TimeSpan.FromMinutes(5));
        }
        Assert.Equal((InboxState.Retrying, 0), (rig.Inbox.Get("bad")!.State, rig.Inbox.Get("bad")!.Attempts));
        Assert.All(rig.GoneAsked, id => Assert.Equal("bad", id));
        Assert.Equal(rig.Options.RetrySweeps + 1, rig.GoneAsked.Count);

        rig.Mail.Messages.Add(bad); // the next sweep finds it where it now is
        Assert.Equal(1, await rig.Pipeline.PollAsync("mail"));
        Assert.Equal(InboxState.Pending, rig.Inbox.Get("bad")!.State);
    }

    [Fact]
    public async Task A_retried_message_the_source_says_isnt_found_is_gone()
    {
        await using var rig = await WithSkippedAsync(Fx.Msg("newer", Fx.Start.AddMinutes(-2)));
        Assert.Equal(1, rig.Pipeline.RetryFailed());
        rig.Mail.Messages.RemoveAll(m => m.SourceId == "bad");
        rig.MailProveGone = (_, _) => Task.FromResult<bool?>(true);

        await rig.Pipeline.PollAsync("mail");
        Assert.Equal(["bad"], rig.GoneAsked);
        Assert.Equal(InboxState.Failed, rig.Inbox.Get("bad")!.State);
        Assert.StartsWith(InboxStore.GoneDetail, rig.Inbox.Get("bad")!.Detail);
    }

    [Fact]
    public async Task Last_asked_stamps_go_once_the_source_has_no_retrying_rows()
    {
        await using var rig = await WithSkippedAsync(Fx.Msg("newer", Fx.Start.AddMinutes(-2)));
        Assert.Equal(1, rig.Pipeline.RetryFailed());
        rig.Mail.Messages.RemoveAll(m => m.SourceId == "bad");
        rig.MailProveGone = (_, _) => Task.FromResult<bool?>(true);

        await rig.Pipeline.PollAsync("mail"); // asked, then gone: the stamp was taken after this sweep's pruning
        Assert.Equal((InboxState.Failed, 1), (rig.Inbox.Get("bad")!.State, rig.Pipeline.GoneAskStamps("mail")));

        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        await rig.Pipeline.PollAsync("mail"); // no Retrying rows: nothing would prune it otherwise
        Assert.Equal(0, rig.Pipeline.GoneAskStamps("mail"));
    }

    [Theory]
    [InlineData("unknown")] // timeout, guard refusal, Outlook closed: the source answers null
    [InlineData("throws")]
    [InlineData("timeout")]
    public async Task A_by_id_check_that_proves_nothing_keeps_the_row_waiting(string kind)
    {
        await using var rig = await WithSkippedAsync(Fx.Msg("newer", Fx.Start.AddMinutes(-2)));
        Assert.Equal(1, rig.Pipeline.RetryFailed());
        rig.Mail.Messages.RemoveAll(m => m.SourceId == "bad");
        rig.MailProveGone = kind switch
        {
            "unknown" => (_, _) => Task.FromResult<bool?>(null),
            "throws" => (_, _) => throw new InvalidOperationException("Outlook closed"),
            _ => (_, _) => Task.FromException<bool?>(new TimeoutException()),
        };

        for (var sweep = 0; sweep < rig.Options.RetrySweeps + 1; sweep++)
        {
            await rig.Pipeline.PollAsync("mail");
            rig.Clock.Advance(TimeSpan.FromMinutes(5));
        }
        Assert.Equal(InboxState.Retrying, rig.Inbox.Get("bad")!.State);

        rig.MailProveGone = null; // Outlook answers again: not found
        await rig.Pipeline.PollAsync("mail");
        Assert.Equal(InboxState.Failed, rig.Inbox.Get("bad")!.State);
    }

    [Fact]
    public async Task A_source_without_a_by_id_proof_marks_the_row_gone_on_the_sweeps_proof_alone()
    {
        // The Sent source's path: no ProveGone hook, so the sweep's own proof is final, as before.
        await using var rig = await WithSkippedAsync(new Rig(proveGone: false), Fx.Msg("newer", Fx.Start.AddMinutes(-2)));
        Assert.Equal(1, rig.Pipeline.RetryFailed());
        rig.Mail.Messages.RemoveAll(m => m.SourceId == "bad");
        rig.MailProveGone = (_, _) => Task.FromResult<bool?>(false); // never installed: not asked

        await rig.Pipeline.PollAsync("mail");
        Assert.Empty(rig.GoneAsked);
        Assert.Equal(InboxState.Failed, rig.Inbox.Get("bad")!.State);
        Assert.StartsWith(InboxStore.GoneDetail, rig.Inbox.Get("bad")!.Detail);
    }

    [Fact]
    public async Task Rows_outlook_keeps_finding_take_turns_so_a_deleted_row_is_still_asked()
    {
        // Two older Try-again mails filed into Archive (found every time) fill the cap of 2; a newer one is deleted.
        await using var rig = new Rig(new PipelineOptions { GoneChecksPerSweep = 2 });
        rig.Mail.Messages.Add(Fx.Msg("archived1", Fx.Start.AddMinutes(-8), "Venue booking"));
        rig.Mail.Messages.Add(Fx.Msg("archived2", Fx.Start.AddMinutes(-7), "Catering order"));
        rig.Mail.Messages.Add(Fx.Msg("deleted", Fx.Start.AddMinutes(-6), "Room plan"));
        rig.Mail.Messages.Add(Fx.Msg("newer", Fx.Start.AddMinutes(-2)));
        rig.Extractor.Handler = (m, ct) => m.SourceId != "newer" ? Unreadable(m, ct) : Task.FromResult(Fx.Completed(m, 1));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        rig.Extractor.Handler = (m, _) => Task.FromResult(Fx.Completed(m, 1));
        Assert.Equal(3, rig.Pipeline.RetryFailed());
        rig.Mail.Messages.RemoveAll(m => m.SourceId != "newer");
        rig.MailProveGone = (id, _) => Task.FromResult<bool?>(id != "deleted"
            ? false // still in Archive
            : true); // not found

        await rig.Pipeline.PollAsync("mail");
        Assert.Equal(["archived1", "archived2"], rig.GoneAsked);
        Assert.Equal(InboxState.Retrying, rig.Inbox.Get("deleted")!.State);

        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        await rig.Pipeline.PollAsync("mail");
        Assert.Equal("deleted", rig.GoneAsked[2]); // never asked goes first
        Assert.Equal(InboxState.Failed, rig.Inbox.Get("deleted")!.State);
        Assert.Equal((InboxState.Retrying, InboxState.Retrying), (rig.Inbox.Get("archived1")!.State, rig.Inbox.Get("archived2")!.State));
    }

    [Fact]
    public async Task A_lookup_that_proves_nothing_stops_the_sweeps_asking()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("bad1", Fx.Start.AddMinutes(-6), "Venue booking"));
        rig.Mail.Messages.Add(Fx.Msg("bad2", Fx.Start.AddMinutes(-5), "Catering order"));
        rig.Mail.Messages.Add(Fx.Msg("newer", Fx.Start.AddMinutes(-2)));
        rig.Extractor.Handler = (m, ct) => m.SourceId.StartsWith("bad", StringComparison.Ordinal) ? Unreadable(m, ct) : Task.FromResult(Fx.Completed(m, 1));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        rig.Extractor.Handler = (m, _) => Task.FromResult(Fx.Completed(m, 1));
        Assert.Equal(2, rig.Pipeline.RetryFailed());
        rig.Mail.Messages.RemoveAll(m => m.SourceId.StartsWith("bad", StringComparison.Ordinal));
        rig.MailProveGone = (_, _) => Task.FromException<bool?>(new TimeoutException()); // Outlook hung

        await rig.Pipeline.PollAsync("mail");
        Assert.Equal(["bad1"], rig.GoneAsked);
        Assert.Equal((InboxState.Retrying, InboxState.Retrying), (rig.Inbox.Get("bad1")!.State, rig.Inbox.Get("bad2")!.State));
    }

    [Fact]
    public async Task A_sweep_asks_about_at_most_its_cap_of_rows_oldest_first()
    {
        await using var rig = new Rig(new PipelineOptions { GoneChecksPerSweep = 1 });
        rig.Mail.Messages.Add(Fx.Msg("bad1", Fx.Start.AddMinutes(-6), "Venue booking"));
        rig.Mail.Messages.Add(Fx.Msg("bad2", Fx.Start.AddMinutes(-5), "Catering order"));
        rig.Mail.Messages.Add(Fx.Msg("newer", Fx.Start.AddMinutes(-2)));
        rig.Extractor.Handler = (m, ct) => m.SourceId.StartsWith("bad", StringComparison.Ordinal) ? Unreadable(m, ct) : Task.FromResult(Fx.Completed(m, 1));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        rig.Extractor.Handler = (m, _) => Task.FromResult(Fx.Completed(m, 1));
        Assert.Equal(2, rig.Pipeline.RetryFailed());
        rig.Mail.Messages.RemoveAll(m => m.SourceId.StartsWith("bad", StringComparison.Ordinal));

        await rig.Pipeline.PollAsync("mail");
        Assert.Equal(["bad1"], rig.GoneAsked);
        Assert.Equal((InboxState.Failed, InboxState.Retrying), (rig.Inbox.Get("bad1")!.State, rig.Inbox.Get("bad2")!.State));

        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        await rig.Pipeline.PollAsync("mail");
        Assert.Equal(["bad1", "bad2"], rig.GoneAsked);
        Assert.Equal(InboxState.Failed, rig.Inbox.Get("bad2")!.State);
    }

    [Fact]
    public async Task A_retried_message_behind_the_source_horizon_isnt_gone_for_newer_mail_from_another_folder()
    {
        // Outlook reads the Inbox and its subfolders, and a sweep returns everything each one read: "bad" sits in a
        // subfolder cut at its cap (or resumed past it, failed, let go, unlisted), while the Inbox returned newer mail.
        // The source's horizon is before "bad": nothing proves it gone.
        await using var rig = await WithSkippedAsync(Fx.Msg("newer", Fx.Start.AddMinutes(-2)));
        Assert.Equal(1, rig.Pipeline.RetryFailed());
        var bad = rig.Mail.Messages.Single(m => m.SourceId == "bad");
        rig.Mail.Messages.Remove(bad); // in the part of the subfolder the sweep didn't reach
        rig.MailComplete = false;
        rig.MailHorizon = bad.ReceivedAt; // the least-read folder got this far: "bad" itself is not before it

        for (var sweep = 0; sweep < rig.Options.RetrySweeps + 2; sweep++)
        {
            await rig.Pipeline.PollAsync("mail");
            rig.Clock.Advance(TimeSpan.FromMinutes(5));
        }
        Assert.Equal((InboxState.Retrying, 0), (rig.Inbox.Get("bad")!.State, rig.Inbox.Get("bad")!.Attempts));

        rig.Mail.Messages.Add(bad); // a later sweep reaches it
        Assert.Equal(1, await rig.Pipeline.PollAsync("mail"));
        Assert.Equal(InboxState.Pending, rig.Inbox.Get("bad")!.State);
    }

    [Fact]
    public async Task A_complete_read_with_no_horizon_still_counts_no_misses_while_the_source_holds_a_horizon()
    {
        // "bad" is the newest mail, so only the three-sweep rule can give it up: not while a folder holds a horizon.
        await using var rig = await WithSkippedAsync();
        Assert.Equal(1, rig.Pipeline.RetryFailed());
        rig.Mail.Messages.RemoveAll(m => m.SourceId == "bad");
        rig.MailHorizon = Fx.Start.AddDays(-1);
        for (var sweep = 0; sweep < rig.Options.RetrySweeps + 1; sweep++) await rig.Pipeline.PollAsync("mail");
        Assert.Equal((InboxState.Retrying, 0), (rig.Inbox.Get("bad")!.State, rig.Inbox.Get("bad")!.Attempts));

        rig.MailHorizon = null; // every folder read through
        for (var sweep = 0; sweep < rig.Options.RetrySweeps; sweep++) await rig.Pipeline.PollAsync("mail");
        Assert.Equal(InboxState.Failed, rig.Inbox.Get("bad")!.State);
    }

    [Fact]
    public async Task An_inbox_read_cut_at_its_cap_proves_a_retried_message_gone_once_newer_mail_is_past_it_as_on_main()
    {
        // Inbox only, more mail since "bad" than the cap: the read is cut (not complete), its horizon is where it got
        // to, and newer mail before that point proves "bad" gone on the first sweep (main's rule, kept).
        await using var rig = await WithSkippedAsync(Fx.Msg("newer", Fx.Start.AddMinutes(-2)));
        Assert.Equal(1, rig.Pipeline.RetryFailed());
        rig.Mail.Messages.RemoveAll(m => m.SourceId == "bad"); // moved out of the Inbox
        rig.MailComplete = false;
        rig.MailHorizon = Fx.Start.AddMinutes(-1); // the cut: after "newer"

        await rig.Pipeline.PollAsync("mail");
        var bad = rig.Inbox.Get("bad")!;
        Assert.Equal(InboxState.Failed, bad.State);
        Assert.StartsWith(InboxStore.GoneDetail, bad.Detail);
    }

    [Fact]
    public async Task A_retried_message_no_sweep_returns_is_given_up_after_three_sweeps()
    {
        // Nothing newer came back, and a flagged mail doesn't count (Outlook adds flagged mail to every read).
        await using var rig = await WithSkippedAsync(Fx.Msg("flagged-newer", Fx.Start.AddMinutes(-2)));
        rig.Flagged.Add("flagged-newer");
        Assert.Equal(1, rig.Pipeline.RetryFailed());
        rig.Mail.Messages.RemoveAll(m => m.SourceId == "bad");

        for (var sweep = 1; sweep < rig.Options.RetrySweeps; sweep++)
        {
            await rig.Pipeline.PollAsync("mail");
            Assert.Equal((InboxState.Retrying, sweep), (rig.Inbox.Get("bad")!.State, rig.Inbox.Get("bad")!.Attempts));
            rig.Clock.Advance(TimeSpan.FromMinutes(5));
        }
        await rig.Pipeline.PollAsync("mail");
        Assert.Equal(InboxState.Failed, rig.Inbox.Get("bad")!.State);
        Assert.StartsWith(InboxStore.GoneDetail, rig.Inbox.Get("bad")!.Detail);
    }

    [Fact]
    public async Task A_sweep_that_gave_up_on_a_crowded_minute_counts_no_miss()
    {
        // Outlook's give-up read: everything it read is returned (so the newest mail shares "bad"'s minute and is not
        // newer than it), the rest of that minute was never read, and the source says the read is not complete.
        await using var rig = await WithSkippedAsync(Fx.Msg("same-minute", Fx.Start.AddMinutes(-5)));
        Assert.Equal(1, rig.Pipeline.RetryFailed());
        rig.Mail.Messages.RemoveAll(m => m.SourceId == "bad"); // in the unread rest of the minute
        rig.MailComplete = false;

        for (var sweep = 0; sweep < rig.Options.RetrySweeps + 2; sweep++)
        {
            await rig.Pipeline.PollAsync("mail");
            rig.Clock.Advance(TimeSpan.FromMinutes(5));
        }
        Assert.Equal((InboxState.Retrying, 0), (rig.Inbox.Get("bad")!.State, rig.Inbox.Get("bad")!.Attempts));

        rig.MailComplete = true; // a complete read that doesn't return it does count
        await rig.Pipeline.PollAsync("mail");
        Assert.Equal((InboxState.Retrying, 1), (rig.Inbox.Get("bad")!.State, rig.Inbox.Get("bad")!.Attempts));
    }

    [Fact]
    public async Task A_read_cut_short_never_marks_a_retried_message_gone()
    {
        // "bad" still exists, but every sweep stops at the item cap before reaching it, and says so.
        var early = Enumerable.Range(1, 3).Select(i => Fx.Msg($"early{i}", Fx.Start.AddMinutes(-30 + i))).ToArray();
        await using var rig = await WithSkippedAsync(early);
        Assert.Equal(1, rig.Pipeline.RetryFailed());
        (rig.Mail.Cap, rig.MailComplete) = (2, false);

        for (var sweep = 0; sweep < rig.Options.RetrySweeps + 2; sweep++)
        {
            await rig.Pipeline.PollAsync("mail");
            rig.Clock.Advance(TimeSpan.FromMinutes(5));
        }
        Assert.Equal((InboxState.Retrying, 0), (rig.Inbox.Get("bad")!.State, rig.Inbox.Get("bad")!.Attempts));

        (rig.Mail.Cap, rig.MailComplete) = (int.MaxValue, true);
        Assert.Equal(1, await rig.Pipeline.PollAsync("mail")); // the first read that reaches it finds it
        Assert.Equal(InboxState.Pending, rig.Inbox.Get("bad")!.State);
    }

    [Fact]
    public async Task With_the_source_down_for_long_a_retried_message_returns_to_skipped_with_Try_again()
    {
        await using var rig = await WithSkippedAsync();
        rig.Pipeline.RetryFailed();
        rig.Mail.Throw = new InvalidOperationException("Outlook is closed");

        await rig.Pipeline.PollAsync("mail");
        Assert.Equal(1, rig.Pipeline.Status.RetryingCount);
        rig.Clock.Advance(rig.Options.RetryWait + TimeSpan.FromMinutes(1));
        await rig.Pipeline.PollAsync("mail");

        var status = rig.Pipeline.Status;
        Assert.Equal((1, 0, 1), (status.FailedCount, status.RetryingCount, status.RetryableCount));
        Assert.Equal(1, rig.Pipeline.RetryFailed()); // the button works again
    }

    [Fact]
    public async Task A_retried_message_that_comes_back_without_its_body_is_withheld_not_gone()
    {
        await using var rig = await WithSkippedAsync(Fx.Msg("newer", Fx.Start.AddMinutes(-2)));
        rig.Pipeline.RetryFailed();
        var i = rig.Mail.Messages.FindIndex(m => m.SourceId == "bad");
        rig.Mail.Messages[i] = rig.Mail.Messages[i] with { Body = "" }; // the guard hides bodies now

        await rig.Pipeline.PollAsync("mail");

        Assert.Equal(InboxState.Withheld, rig.Inbox.Get("bad")!.State);
    }

    [Fact]
    public async Task Skipped_messages_past_the_recovery_limit_cant_be_tried_again_but_can_be_cleared()
    {
        await using var rig = await WithSkippedAsync();
        rig.Clock.Advance(rig.Options.WithheldRecoveryLimit + TimeSpan.FromDays(1));

        var status = rig.Pipeline.Status;
        Assert.Equal((1, 0), (status.FailedCount, status.RetryableCount));
        Assert.False(Assert.Single(status.Skipped!).CanRetry);
        Assert.Equal(0, rig.Pipeline.RetryFailed());
        Assert.Equal(InboxState.Failed, rig.Inbox.Get("bad")!.State);

        Assert.Equal(1, rig.Pipeline.ClearUnreadable());
        Assert.Equal(0, rig.Pipeline.Status.FailedCount);
        Assert.Equal(0, rig.Pipeline.ClearUnreadable());
    }

    [Fact]
    public async Task Clear_leaves_skipped_messages_that_can_still_be_tried_again()
    {
        await using var rig = await WithSkippedAsync();
        Assert.Equal(0, rig.Pipeline.ClearUnreadable());
        Assert.Equal((1, 1), (rig.Pipeline.Status.FailedCount, rig.Pipeline.Status.RetryableCount));
    }

    [Fact]
    public async Task Upgrading_requeues_messages_the_old_retry_limit_failed()
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-requeue-");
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
                    CREATE TABLE watermarks (source TEXT PRIMARY KEY, last_read TEXT NOT NULL, first_read TEXT);
                    INSERT INTO inbox (source_id, source, kind, sender, subject, received_at, state, attempts, detail, enqueued_at, updated_at)
                    VALUES
                      ('timeout', 'mail', 0, 'Sam Rivers', 'Quarterly deck', '2025-12-10T09:57:00.0000000Z', 4, 5,
                       'Gave up after 5 tries: timed out after 60 s', '2025-12-10T09:58:00.0000000Z', '2025-12-10T09:58:00.0000000Z'),
                      ('crash', 'mail', 0, 'Sam Rivers', 'Quarterly deck', '2025-12-10T09:58:00.0000000Z', 4, 5,
                       'Gave up after 5 tries: the app stopped while reading it', '2025-12-10T09:58:00.0000000Z', '2025-12-10T09:58:00.0000000Z'),
                      ('toolong', 'mail', 0, 'Sam Rivers', 'Quarterly deck', '2025-12-10T09:59:00.0000000Z', 4, 1,
                       'message too long for the model even after shortening', '2025-12-10T09:59:00.0000000Z', '2025-12-10T09:59:00.0000000Z');
                    PRAGMA user_version = 2;
                    """;
                cmd.ExecuteNonQuery();
            }

            await using var rig = new Rig(inboxPath: path);
            Assert.Equal((InboxState.Retrying, 0), (rig.Inbox.Get("timeout")!.State, rig.Inbox.Get("timeout")!.Attempts));
            Assert.Equal(1, rig.Pipeline.Status.RetryingCount);
            Assert.False(rig.Inbox.Get("timeout")!.SubjectTask);
            Assert.Equal(InboxState.Failed, rig.Inbox.Get("crash")!.State);
            Assert.Equal(InboxState.Failed, rig.Inbox.Get("toolong")!.State);

            foreach (var id in new[] { "timeout", "crash", "toolong" })
                rig.Mail.Messages.Add(Fx.Msg(id, rig.Inbox.Get(id)!.ReceivedAt));
            Assert.Equal(1, await rig.Pipeline.PollAsync("mail")); // the first good read fetches its body again
            await rig.DrainAsync();
            Assert.Equal(InboxState.Extracted, rig.Inbox.Get("timeout")!.State);
            Assert.Equal(["timeout"], rig.Extractor.Calls);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(recursive: true);
        }
    }
}

public sealed class FlagRaceTests
{
    private static ExtractionResult NoAsk(SourceMessage m) => new(m.SourceId, ExtractionStatus.Completed,
        [new ExtractedAsk(m.SourceId, false, null, null, null, Effort.Unknown, 0.9)]);

    [Fact]
    public async Task A_mail_flagged_while_the_model_reads_it_still_becomes_a_task()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("fyi", Fx.Start.AddMinutes(-1), "Notes from Tuesday"));
        await rig.Pipeline.PollAsync("mail");
        rig.Extractor.Handler = async (m, _) =>
        {
            rig.Flagged.Add("fyi"); // the owner flags it and a poll sees the flag, mid-extraction
            await rig.Pipeline.PollAsync("mail");
            return NoAsk(m);
        };
        await rig.DrainAsync();

        Assert.Equal("Notes from Tuesday", Assert.Single(rig.TaskStore.All(TaskDirection.Owed)).Summary);
        Assert.Equal((InboxState.Extracted, true), (rig.Inbox.Get("fyi")!.State, rig.Inbox.Get("fyi")!.Flagged));
        Assert.Single(rig.Extractor.Calls);
    }

    [Fact]
    public void Finishing_a_message_that_was_flagged_meanwhile_queues_it_again_with_its_body()
    {
        using var inbox = InboxStore.InMemory();
        var m = Fx.Msg("fyi", Fx.Start.AddMinutes(-1));
        inbox.Enqueue(m, "mail", flagged: false, Fx.Start);
        inbox.Enqueue(m, "mail", flagged: true, Fx.Start); // flagged after it was read as unflagged

        Assert.False(inbox.Finish("fyi", InboxState.FilteredOut, "newsletter", 0, Fx.Start, flagged: false));
        var e = inbox.Get("fyi")!;
        Assert.Equal((InboxState.Pending, true, "Flagged by owner"), (e.State, e.Flagged, e.Detail));
        Assert.NotNull(e.Message);

        Assert.True(inbox.Finish("fyi", InboxState.Extracted, "Created", 1, Fx.Start, flagged: true));
        Assert.Null(inbox.Get("fyi")!.Message);
    }

    [Theory]
    [InlineData("done")]
    [InlineData("drop")]
    [InlineData("notmine")]
    public async Task Flagging_the_mail_of_a_closed_task_reopens_it(string closedBy)
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("m", Fx.Start.AddMinutes(-1)));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        var id = Assert.Single(rig.TaskStore.All(TaskDirection.Owed)).Id;
        _ = closedBy switch { "done" => rig.Tasks.Done(id), "drop" => rig.Tasks.Drop(id), _ => rig.Tasks.NotMine(id) };

        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        rig.Flagged.Add("m");
        Assert.Equal(1, await rig.Pipeline.PollAsync("mail"));
        await rig.DrainAsync();

        var task = Assert.Single(rig.TaskStore.All(TaskDirection.Owed));
        Assert.Equal((id, TaskState.Active, false, null), (task.Id, task.State, task.NotMine, task.ClosedAt));
        Assert.Equal("Reopened", rig.Inbox.Get("m")!.Detail);
        Assert.Equal("Flagged again", rig.Tasks.Now().Top!.NudgeText);
    }

    [Fact]
    public async Task Flagging_a_mail_again_after_unflagging_it_reopens_its_task_again()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("m", Fx.Start.AddMinutes(-1)));
        rig.Flagged.Add("m");
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        var id = Assert.Single(rig.TaskStore.All(TaskDirection.Owed)).Id;
        rig.Tasks.Done(id);

        rig.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(0, await rig.Pipeline.PollAsync("mail")); // still flagged: nothing new
        rig.Flagged.Clear();
        Assert.Equal(0, await rig.Pipeline.PollAsync("mail")); // unflagged: the stored flag goes
        Assert.False(rig.Inbox.Get("m")!.Flagged);
        Assert.Equal(TaskState.Done, rig.TaskStore.Get(id)!.State);

        rig.Clock.Advance(TimeSpan.FromMinutes(2));
        rig.Flagged.Add("m");
        Assert.Equal(1, await rig.Pipeline.PollAsync("mail"));
        await rig.DrainAsync();
        Assert.Equal(TaskState.Active, rig.TaskStore.Get(id)!.State);
    }

    [Fact]
    public void A_read_that_cant_tell_whether_a_mail_is_flagged_leaves_its_flag_alone()
    {
        using var inbox = InboxStore.InMemory();
        var m = Fx.Msg("m", Fx.Start.AddMinutes(-1));
        inbox.Enqueue(m, "mail", flagged: true, Fx.Start);
        inbox.Finish("m", InboxState.Extracted, "Created", 1, Fx.Start, flagged: true);

        Assert.False(inbox.Enqueue(m, "mail", flagged: null, Fx.Start)); // the flagged read failed
        Assert.True(inbox.Get("m")!.Flagged);
        Assert.False(inbox.Enqueue(m, "mail", flagged: true, Fx.Start)); // so this isn't a new flag
        Assert.Equal(InboxState.Extracted, inbox.Get("m")!.State);

        inbox.Enqueue(m, "mail", flagged: false, Fx.Start);
        Assert.False(inbox.Get("m")!.Flagged);
    }

    [Fact]
    public void Unflagging_a_mail_still_in_the_queue_keeps_it_flagged_until_it_is_read()
    {
        using var inbox = InboxStore.InMemory();
        var m = Fx.Msg("m", Fx.Start.AddMinutes(-1));
        inbox.Enqueue(m, "mail", flagged: true, Fx.Start);
        inbox.Enqueue(m, "mail", flagged: false, Fx.Start);
        Assert.True(inbox.Get("m")!.Flagged);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_flagged_mail_the_model_cant_read_becomes_a_task_from_its_subject(bool flaggedMidRead)
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("m", Fx.Start.AddMinutes(-1), "Venue booking"));
        if (!flaggedMidRead) rig.Flagged.Add("m");
        await rig.Pipeline.PollAsync("mail");
        rig.Extractor.Handler = async (m, _) =>
        {
            if (flaggedMidRead)
            {
                rig.Flagged.Add("m");
                await rig.Pipeline.PollAsync("mail");
            }
            return new ExtractionResult(m.SourceId, ExtractionStatus.Failed, [], "unreadable");
        };
        await rig.DrainAsync();

        Assert.Equal("Venue booking", Assert.Single(rig.TaskStore.All(TaskDirection.Owed)).Summary);
        Assert.Equal(InboxState.Extracted, rig.Inbox.Get("m")!.State);
        Assert.Contains("unreadable", rig.Inbox.Get("m")!.Detail);
        Assert.Equal(0, rig.Pipeline.Status.FailedCount);
        Assert.Single(rig.Extractor.Calls);
    }
}
