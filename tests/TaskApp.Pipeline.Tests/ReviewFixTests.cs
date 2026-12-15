using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

public sealed class CrashLoopTests
{
    [Fact]
    public async Task The_attempt_is_recorded_and_pushed_back_before_the_extractor_runs()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("a", Fx.Start.AddMinutes(-1)));
        await rig.Pipeline.PollAsync("mail");
        InboxEntry? during = null;
        rig.Extractor.Handler = (m, _) =>
        {
            during = rig.Inbox.Get(m.SourceId);
            return Task.FromResult(Fx.Completed(m, 1));
        };
        await rig.Pipeline.ProcessNextAsync();

        Assert.Equal(1, during!.Attempts);
        Assert.True(during.NextAttemptAt > rig.Clock.GetUtcNow()); // a crash now leaves it behind the others
    }

    [Fact]
    public async Task A_message_that_kills_the_app_every_time_fails_at_the_cap_and_does_not_block_others()
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-crash-");
        try
        {
            await using var rig = new Rig(new PipelineOptions { MaxAttempts = 3 }, inboxPath: Path.Combine(dir.FullName, "pipeline.db"));
            rig.Mail.Messages.Add(Fx.Msg("poison", Fx.Start.AddMinutes(-2)));
            rig.Mail.Messages.Add(Fx.Msg("fine", Fx.Start.AddMinutes(-1)));
            await rig.Pipeline.PollAsync("mail");

            for (var crash = 1; crash <= 3; crash++)
            {
                // The extractor never returns: the "process" dies mid-extraction and the app restarts.
                rig.Extractor.Handler = (m, _) => m.SourceId == "poison"
                    ? new TaskCompletionSource<ExtractionResult>().Task
                    : Task.FromResult(Fx.Completed(m, 1));
                _ = rig.Pipeline.ProcessNextAsync(); // abandoned, like a crashed process
                await rig.RestartAsync();
                Assert.Equal(crash, rig.Inbox.Get("poison")!.Attempts);
                if (crash == 1)
                {
                    Assert.Equal(StepResult.Processed, await rig.Pipeline.ProcessNextAsync()); // "fine" goes first
                    Assert.Equal(InboxState.Extracted, rig.Inbox.Get("fine")!.State);
                }
                rig.Clock.Advance(TimeSpan.FromHours(1));
            }

            Assert.Equal(StepResult.Processed, await rig.Pipeline.ProcessNextAsync());
            var poison = rig.Inbox.Get("poison")!;
            Assert.Equal(InboxState.Failed, poison.State);
            Assert.Contains("the app stopped while reading it", poison.Detail);
            Assert.Equal(3, rig.Extractor.Calls.Count(id => id == "poison"));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}

public sealed class LateArrivalTests
{
    [Fact]
    public async Task Mail_landing_with_an_older_time_than_the_watermark_is_picked_up_by_the_sweep()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("new", Fx.Start.AddMinutes(-1)));
        await rig.Pipeline.PollAsync("mail");

        // Moved in from Junk: received two days ago, long before the watermark.
        rig.Mail.Messages.Add(Fx.Msg("from-junk", Fx.Start.AddDays(-2)));
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(0, await rig.Pipeline.PollAsync("mail")); // sweep not due yet
        rig.Clock.Advance(rig.Options.LateSweepInterval);
        Assert.Equal(1, await rig.Pipeline.PollAsync("mail"));
        Assert.NotNull(rig.Inbox.Get("from-junk"));
    }

    [Fact]
    public async Task A_full_item_cap_of_already_seen_mail_cannot_stall_new_mail()
    {
        await using var rig = new Rig();
        rig.Mail.Cap = 3; // oldest first, like a capped folder read
        for (var i = 0; i < 5; i++) rig.Mail.Messages.Add(Fx.Msg($"old{i}", Fx.Start.AddHours(-30 + i)));
        rig.Mail.Messages.Add(Fx.Msg("recent", Fx.Start.AddMinutes(-1)));
        await rig.Pipeline.PollAsync("mail");
        await rig.Pipeline.PollAsync("mail");
        await rig.Pipeline.PollAsync("mail"); // the watermark walks forward in capped steps

        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        rig.Mail.Messages.Add(Fx.Msg("newest", rig.Clock.GetUtcNow()));
        Assert.True(await rig.Pipeline.PollAsync("mail") >= 1);
        Assert.NotNull(rig.Inbox.Get("newest"));
    }

    [Fact]
    public async Task A_future_timestamp_does_not_push_the_watermark_past_now()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("skewed", Fx.Start.AddDays(1)));
        await rig.Pipeline.PollAsync("mail");
        Assert.Equal(Fx.Start, rig.Inbox.GetWatermark("mail"));
    }
}

public sealed class FlagTests
{
    [Fact]
    public async Task Flagging_an_already_read_mail_requeues_it_as_an_owner_flagged_task_once()
    {
        await using var rig = new Rig();
        var m = Fx.Msg("fyi", Fx.Start.AddMinutes(-1), "Notes from Tuesday");
        rig.Mail.Messages.Add(m);
        rig.Extractor.Handler = (msg, _) => Task.FromResult(new ExtractionResult(msg.SourceId, ExtractionStatus.Completed,
            [new ExtractedAsk(msg.SourceId, false, null, null, null, Effort.Unknown, 0.9)]));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        Assert.Empty(rig.TaskStore.All(TaskDirection.Owed)); // the model saw no ask

        rig.Flagged.Add("fyi");
        Assert.Equal(1, await rig.Pipeline.PollAsync("mail"));
        var e = rig.Inbox.Get("fyi")!;
        Assert.Equal((InboxState.Pending, true, 0), (e.State, e.Flagged, e.Attempts));
        await rig.DrainAsync();

        var task = Assert.Single(rig.TaskStore.All(TaskDirection.Owed));
        Assert.Equal("Notes from Tuesday", task.Summary);
        Assert.Equal(0, await rig.Pipeline.PollAsync("mail")); // already flagged: not requeued again
        Assert.Equal(2, rig.Extractor.Calls.Count);
    }

    [Fact]
    public async Task A_flagged_mail_skips_the_noise_filter()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("n", Fx.Start.AddMinutes(-1), "Weekly newsletter: renew licence"));
        rig.Flagged.Add("n");
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        Assert.Equal(InboxState.Extracted, rig.Inbox.Get("n")!.State);
    }
}

public sealed class RecoveryTests
{
    [Fact]
    public async Task Mail_withheld_while_degraded_is_read_again_when_the_source_recovers()
    {
        await using var rig = new Rig();
        var denied = new SourceState("GuardDenied", Healthy: false);
        rig.MailReport = () => new SourceReport(denied, "Outlook's security prompt was denied");
        rig.Mail.Messages.Add(Fx.Msg("g", Fx.Start.AddMinutes(-1), from: "Unknown sender", body: ""));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        Assert.Equal(InboxState.Withheld, rig.Inbox.Get("g")!.State);

        // Access is back: the same mail now reads in full.
        rig.MailReport = null;
        rig.Mail.Messages[0] = Fx.Msg("g", Fx.Start.AddMinutes(-1));
        rig.Clock.Advance(TimeSpan.FromMinutes(5)); // well before the next scheduled sweep
        Assert.Equal(1, await rig.Pipeline.PollAsync("mail"));
        await rig.DrainAsync();

        Assert.Equal(InboxState.Extracted, rig.Inbox.Get("g")!.State);
        Assert.Single(rig.TaskStore.All(TaskDirection.Owed));
        Assert.Equal(0, rig.Pipeline.Status.FailedCount);
    }
}

public sealed class LifecycleTests
{
    [Fact]
    public async Task Stop_and_dispose_are_idempotent_in_any_order_and_nudge_after_dispose_is_a_no_op()
    {
        var rig = new Rig(realClock: true);
        rig.Pipeline.Start();
        var stop = rig.Pipeline.StopAsync();
        var dispose = rig.Pipeline.DisposeAsync().AsTask();
        await Task.WhenAll(stop, dispose, rig.Pipeline.StopAsync()).WaitAsync(TimeSpan.FromSeconds(5));
        await rig.Pipeline.DisposeAsync();
        await rig.Pipeline.StopAsync();
        rig.Pipeline.Nudge();
        rig.Pipeline.Nudge();
        Assert.Throws<ObjectDisposedException>(() => rig.Pipeline.Start());
        await rig.DisposeAsync();

        await using var never = new Rig();
        await never.Pipeline.StopAsync(); // never started
    }
}
