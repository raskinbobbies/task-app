using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

public sealed class PollTests
{
    [Fact]
    public async Task First_poll_reads_the_initial_lookback_and_queues_each_message_once()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("a", Fx.Start.AddHours(-1)));
        rig.Mail.Messages.Add(Fx.Msg("b", Fx.Start.AddMinutes(-30)));

        Assert.Equal(2, await rig.Pipeline.PollAsync("mail"));
        Assert.Equal(Fx.Start - rig.Options.InitialLookback - rig.Options.Overlap, rig.Mail.Reads[0]);
        Assert.Equal(Fx.Start.AddMinutes(-30), rig.Inbox.GetWatermark("mail"));
        Assert.Equal(2, rig.Pipeline.Status.QueueDepth);
    }

    [Fact]
    public async Task Next_poll_reads_from_watermark_minus_overlap_and_dedupes_the_overlap()
    {
        await using var rig = new Rig();
        var last = Fx.Msg("a", Fx.Start.AddMinutes(-5));
        rig.Mail.Messages.Add(last);
        await rig.Pipeline.PollAsync("mail");

        rig.Mail.Messages.Add(Fx.Msg("b", Fx.Start.AddMinutes(1)));
        rig.Clock.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(1, await rig.Pipeline.PollAsync("mail")); // "a" is in the overlap window but not re-queued
        Assert.Equal(last.ReceivedAt - rig.Options.Overlap, rig.Mail.Reads[^1]); // sweep not due yet: one read
        Assert.Equal(2, rig.Inbox.Count(InboxState.Pending));
    }

    [Fact]
    public async Task Watermark_stays_put_when_nothing_new_arrives()
    {
        await using var rig = new Rig();
        await rig.Pipeline.PollAsync("mail");
        var first = rig.Mail.Reads[0];
        rig.Clock.Advance(TimeSpan.FromHours(1));
        await rig.Pipeline.PollAsync("mail");
        Assert.Equal(first, rig.Mail.Reads[2]); // [1] is the first poll's late sweep
    }

    [Fact]
    public async Task A_throwing_source_reports_its_health_keeps_what_it_read_and_does_not_advance()
    {
        await using var rig = new Rig();
        rig.Calendar.Messages.Add(Fx.Msg("c1", Fx.Start.AddMinutes(-10), kind: SourceKind.Meeting));
        rig.Calendar.Messages.Add(Fx.Msg("c2", Fx.Start.AddMinutes(-5), kind: SourceKind.Meeting));
        rig.Calendar.Throw = new UnauthorizedAccessException("guard");
        rig.Calendar.ThrowAfter = 1;
        rig.Mail.Messages.Add(Fx.Msg("m1", Fx.Start.AddMinutes(-1)));

        Assert.Equal(1, await rig.Pipeline.PollAsync("calendar"));
        await rig.Pipeline.PollAsync("mail");

        var status = rig.Pipeline.Status;
        var cal = status.Sources.Single(s => s.Name == "calendar");
        Assert.Equal(SourceState.Blocked, cal.State);
        Assert.Equal("Outlook blocked access", cal.Message);
        Assert.Equal(SourceState.Ok, status.Sources.Single(s => s.Name == "mail").State);
        Assert.Equal(Fx.Start - rig.Options.InitialLookback, rig.Inbox.GetWatermark("calendar"));

        // Next poll succeeds: re-reads from the same point, queues only the one it missed, recovers to OK.
        rig.Calendar.Throw = null;
        Assert.Equal(1, await rig.Pipeline.PollAsync("calendar"));
        Assert.Equal(SourceState.Ok, rig.Pipeline.Status.Sources.Single(s => s.Name == "calendar").State);
    }

    [Fact]
    public async Task Unclassified_errors_report_Error_with_the_message()
    {
        await using var rig = new Rig();
        rig.Mail.Throw = new InvalidOperationException("Outlook is not running");
        await rig.Pipeline.PollAsync("mail");
        var mail = rig.Pipeline.Status.Sources.Single(s => s.Name == "mail");
        Assert.Equal((SourceState.Error, "Outlook is not running"), (mail.State, mail.Message));
    }
}

public sealed class WorkerTests
{
    [Fact]
    public async Task Extracts_ingests_and_never_reprocesses()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("a", Fx.Start.AddMinutes(-2)));
        await rig.Pipeline.PollAsync("mail");

        Assert.Equal(1, await rig.DrainAsync());
        var entry = rig.Inbox.Get("a")!;
        Assert.Equal(InboxState.Extracted, entry.State);
        Assert.Null(entry.Message); // body not kept once done
        Assert.Single(rig.TaskStore.All(TaskDirection.Owed));
        Assert.NotNull(rig.Pipeline.Status.LastRunAt);

        await rig.Pipeline.PollAsync("mail"); // overlap returns "a" again
        Assert.Equal(0, await rig.DrainAsync());
        Assert.Single(rig.Extractor.Calls);
    }

    [Fact]
    public async Task Digest_with_several_asks_makes_one_task_each()
    {
        await using var rig = new Rig();
        var digest = Fx.Msg("digest-1", Fx.Start.AddMinutes(-1), "Missed activity in Teams", SourceKind.TeamsDigest);
        rig.Mail.Messages.Add(digest);
        rig.Extractor.Handler = (m, _) => Task.FromResult(Fx.Completed(m, 3));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();

        Assert.Equal(3, rig.TaskStore.All(TaskDirection.Owed).Count);
        Assert.NotNull(rig.TaskStore.FindBySourceId(TaskService.AskKey("digest-1", 2)));
        Assert.Equal("Created, Created, Created", rig.Inbox.Get("digest-1")!.Detail);
    }

    [Fact]
    public async Task Filtered_messages_never_reach_the_extractor()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("n", Fx.Start.AddMinutes(-1), "Weekly newsletter"));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();

        var entry = rig.Inbox.Get("n")!;
        Assert.Equal((InboxState.FilteredOut, "newsletter"), (entry.State, entry.Detail));
        Assert.Empty(rig.Extractor.Calls);
    }

    [Fact]
    public async Task A_message_that_alone_keeps_missing_backs_off_then_is_skipped_at_the_cap()
    {
        await using var rig = new Rig(new PipelineOptions
        {
            MaxAttempts = 4, RetryBaseDelay = TimeSpan.FromMinutes(1), MaxRetryDelay = TimeSpan.FromMinutes(4),
        });
        rig.Mail.Messages.Add(Fx.Msg("a", Fx.Start.AddMinutes(-1)));
        rig.Extractor.Handler = (m, _) => Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.RetryLater, [], IngestPipeline.ThisMessage + "timed out"));
        await rig.Pipeline.PollAsync("mail");

        // The first miss could be the model's fault; each one straight after it counts against the message.
        foreach (var (retry, counted, delayMinutes) in new[] { (1, 0, 1), (2, 1, 2), (3, 2, 4), (4, 3, 4) })
        {
            Assert.Equal(StepResult.Processed, await rig.Pipeline.ProcessNextAsync());
            var e = rig.Inbox.Get("a")!;
            Assert.Equal((InboxState.RetryLater, counted, retry, "timed out"), (e.State, e.Attempts, e.Retries, e.Detail));
            Assert.Equal(rig.Clock.GetUtcNow().AddMinutes(delayMinutes), e.NextAttemptAt);
            Assert.NotNull(e.Message); // body kept

            Assert.Equal(StepResult.Paused, await rig.Pipeline.ProcessNextAsync()); // the queue is held for a minute
            Assert.Equal(IngestPipeline.ModelHold, rig.Pipeline.Status.PausedReason);
            rig.Clock.Advance(TimeSpan.FromMinutes(delayMinutes) - TimeSpan.FromSeconds(1));
            Assert.NotEqual(StepResult.Processed, await rig.Pipeline.ProcessNextAsync()); // not due yet
            rig.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(StepResult.Processed, await rig.Pipeline.ProcessNextAsync());
        var failed = Assert.Single(rig.Pipeline.Failed);
        Assert.Equal((InboxState.Failed, "Gave up after 4 tries: timed out"), (failed.State, failed.Detail));
        Assert.Equal("Quarterly deck", Assert.Single(rig.Pipeline.Status.Skipped!).Subject); // listed, with Try again
        Assert.Equal(5, rig.Extractor.Calls.Count);
    }

    [Fact]
    public async Task Model_trouble_holds_the_whole_backlog_instead_of_failing_it()
    {
        await using var rig = new Rig();
        for (var i = 0; i < 6; i++) rig.Mail.Messages.Add(Fx.Msg($"m{i}", Fx.Start.AddMinutes(-10 + i)));
        rig.Extractor.Handler = (m, _) => Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.RetryLater, [], "timed out after 60 s"));
        await rig.Pipeline.PollAsync("mail");

        // Two hours of a model that only times out: one try per hold, holds doubling up to the cap.
        for (var minute = 0; minute < 120; minute++)
        {
            await rig.Pipeline.ProcessNextAsync();
            rig.Clock.Advance(TimeSpan.FromMinutes(1));
        }
        Assert.Equal(8, rig.Extractor.Calls.Count); // at 0, 1, 3, 7, 15, 31, 61 and 91 min: not one per message per minute
        Assert.Equal((6, 0), (rig.Pipeline.Status.QueueDepth, rig.Pipeline.Status.FailedCount));
        Assert.All(rig.Inbox.List(InboxState.RetryLater), e => Assert.Equal(0, e.Attempts)); // no attempt burned
        Assert.All(rig.Inbox.List(InboxState.Pending, InboxState.RetryLater), e => Assert.NotNull(e.Message));

        // The model is back (a load calls ResumeNow): everything is read, nothing was lost.
        rig.Extractor.Handler = (m, _) => Task.FromResult(Fx.Completed(m, 1));
        rig.Pipeline.ResumeNow();
        rig.Clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(6, await rig.DrainAsync());
        Assert.Equal(6, rig.TaskStore.All(TaskDirection.Owed).Count);
    }

    [Fact]
    public async Task A_busy_model_never_counts_against_the_one_message_waiting_for_it()
    {
        // Not marked as this message's own trouble (queued behind other work, no model): it waits, however long.
        await using var rig = new Rig(new PipelineOptions { MaxAttempts = 2 });
        rig.Mail.Messages.Add(Fx.Msg("a", Fx.Start.AddMinutes(-1)));
        rig.Extractor.Handler = (m, _) => Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.RetryLater, [], "model busy"));
        await rig.Pipeline.PollAsync("mail");

        for (var round = 1; round <= 8; round++)
        {
            Assert.Equal(StepResult.Processed, await rig.Pipeline.ProcessNextAsync());
            rig.Clock.Advance(rig.Options.MaxRetryDelay);
        }

        var e = rig.Inbox.Get("a")!;
        Assert.Equal((InboxState.RetryLater, 0, 8), (e.State, e.Attempts, e.Retries));
    }

    [Fact]
    public async Task A_message_that_times_out_while_the_model_reads_others_is_skipped_and_can_be_tried_again()
    {
        await using var rig = new Rig(new PipelineOptions { MaxAttempts = 3 });
        rig.Mail.Messages.Add(Fx.Msg("slow", Fx.Start.AddMinutes(-1), "Venue booking"));
        rig.Extractor.Handler = (m, _) => Task.FromResult(m.SourceId == "slow"
            ? new ExtractionResult(m.SourceId, ExtractionStatus.RetryLater, [], IngestPipeline.ThisMessage + "timed out after 60 s")
            : Fx.Completed(m, 1));

        for (var round = 0; round < 4; round++)
        {
            rig.Mail.Messages.Add(Fx.Msg($"ok{round}", rig.Clock.GetUtcNow().AddSeconds(-1), $"Ask {round}"));
            await rig.Pipeline.PollAsync("mail");
            await rig.DrainAsync(); // "slow" times out and holds the queue
            Assert.Equal(StepResult.Paused, await rig.Pipeline.ProcessNextAsync());
            rig.Clock.Advance(TimeSpan.FromMinutes(1)); // one base delay: an answer in between resets the hold
            Assert.Equal(StepResult.Processed, await rig.Pipeline.ProcessNextAsync()); // the other mail is read
            Assert.Equal(InboxState.Extracted, rig.Inbox.Get($"ok{round}")!.State);
            if (round < 3)
                Assert.Equal((InboxState.RetryLater, round), (rig.Inbox.Get("slow")!.State, rig.Inbox.Get("slow")!.Attempts));
            rig.Clock.Advance(TimeSpan.FromMinutes(30));
        }

        var slow = rig.Inbox.Get("slow")!; // the first miss wasn't counted; the three after an answer were
        Assert.Equal((InboxState.Failed, "Gave up after 3 tries: timed out after 60 s"), (slow.State, slow.Detail));
        Assert.Equal("Venue booking", Assert.Single(rig.Pipeline.Status.Skipped!).Subject);
        Assert.Equal(4, rig.TaskStore.All(TaskDirection.Owed).Count);

        Assert.Equal(1, rig.Pipeline.RetryFailed()); // "Try again" from the skipped list
        Assert.Equal(InboxState.Retrying, rig.Inbox.Get("slow")!.State);
    }

    [Fact]
    public async Task A_throwing_extractor_still_counts_attempts_and_fails_at_the_cap()
    {
        await using var rig = new Rig(new PipelineOptions { MaxAttempts = 3 });
        rig.Mail.Messages.Add(Fx.Msg("a", Fx.Start.AddMinutes(-1)));
        rig.Extractor.Handler = (_, _) => throw new InvalidOperationException("bug");
        await rig.Pipeline.PollAsync("mail");
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(StepResult.Processed, await rig.Pipeline.ProcessNextAsync());
            rig.Clock.Advance(TimeSpan.FromHours(1));
        }
        var failed = Assert.Single(rig.Pipeline.Failed);
        Assert.Equal("Gave up after 3 tries: bug", failed.Detail);
        Assert.Null(failed.Message); // body purged once terminal
        var skipped = Assert.Single(rig.Pipeline.Status.Skipped!);
        Assert.Equal(("Sam Rivers", "Quarterly deck"), (skipped.From, skipped.Subject));
    }

    [Fact]
    public async Task Backoff_is_capped_at_the_max_delay()
    {
        await using var rig = new Rig(new PipelineOptions
        {
            MaxAttempts = 10, RetryBaseDelay = TimeSpan.FromMinutes(30), MaxRetryDelay = TimeSpan.FromHours(1),
        });
        rig.Mail.Messages.Add(Fx.Msg("a", Fx.Start.AddMinutes(-1)));
        rig.Extractor.Handler = (m, _) => Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.RetryLater, []));
        await rig.Pipeline.PollAsync("mail");
        for (var i = 0; i < 3; i++)
        {
            await rig.Pipeline.ProcessNextAsync();
            rig.Clock.Advance(TimeSpan.FromHours(1));
        }
        var e = rig.Inbox.Get("a")!;
        Assert.Equal(rig.Clock.GetUtcNow(), e.NextAttemptAt); // 30m, 1h, then 1h (not 2h)
    }

    [Fact]
    public async Task Failed_extraction_is_failed_at_once_and_a_throwing_extractor_is_retried()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("bad", Fx.Start.AddMinutes(-2)));
        rig.Mail.Messages.Add(Fx.Msg("boom", Fx.Start.AddMinutes(-1)));
        rig.Extractor.Handler = (m, _) => m.SourceId == "bad"
            ? Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.Failed, [], "unreadable"))
            : throw new InvalidOperationException("bug");
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();

        Assert.Equal((InboxState.Failed, "unreadable"), (rig.Inbox.Get("bad")!.State, rig.Inbox.Get("bad")!.Detail));
        Assert.Equal((InboxState.RetryLater, "bug"), (rig.Inbox.Get("boom")!.State, rig.Inbox.Get("boom")!.Detail));
    }

    [Fact]
    public async Task Policy_pauses_the_worker_and_reports_why_but_polling_continues()
    {
        await using var rig = new Rig();
        var changes = 0;
        rig.Pipeline.Changed += (_, _) => changes++;
        rig.Policy.Allowed = false;
        rig.Mail.Messages.Add(Fx.Msg("a", Fx.Start.AddMinutes(-1)));

        Assert.Equal(1, await rig.Pipeline.PollAsync("mail"));
        Assert.Equal(StepResult.Paused, await rig.Pipeline.ProcessNextAsync());
        Assert.Equal(StepResult.Paused, await rig.Pipeline.ProcessNextAsync());
        Assert.Equal("On battery", rig.Pipeline.Status.PausedReason);
        Assert.Equal(3, changes); // poll starts, poll ends, pause; repeated pauses don't spam the UI
        Assert.Empty(rig.Extractor.Calls);

        rig.Policy.Allowed = true;
        Assert.Equal(StepResult.Processed, await rig.Pipeline.ProcessNextAsync());
        Assert.Null(rig.Pipeline.Status.PausedReason);
    }

    [Fact]
    public async Task Restart_keeps_queue_watermarks_and_retry_state()
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-pipeline-");
        try
        {
            await using var rig = new Rig(inboxPath: Path.Combine(dir.FullName, "pipeline.db"));
            rig.Mail.Messages.Add(Fx.Msg("done", Fx.Start.AddMinutes(-3)));
            rig.Mail.Messages.Add(Fx.Msg("retry", Fx.Start.AddMinutes(-2)));
            rig.Mail.Messages.Add(Fx.Msg("waiting", Fx.Start.AddMinutes(-1)));
            await rig.Pipeline.PollAsync("mail");
            rig.Extractor.Handler = (m, _) => Task.FromResult(m.SourceId == "retry"
                ? new ExtractionResult(m.SourceId, ExtractionStatus.RetryLater, [])
                : Fx.Completed(m, 1));
            await rig.Pipeline.ProcessNextAsync(); // done
            await rig.Pipeline.ProcessNextAsync(); // retry -> RetryLater(1)

            await rig.RestartAsync();

            Assert.Equal(Fx.Start.AddMinutes(-1), rig.Inbox.GetWatermark("mail"));
            Assert.Equal((0, 1), (rig.Inbox.Get("retry")!.Attempts, rig.Inbox.Get("retry")!.Retries));
            Assert.Equal("waiting", rig.Inbox.NextDue(rig.Clock.GetUtcNow())!.Message!.SourceId); // body survived

            await rig.Pipeline.PollAsync("mail"); // overlap re-reads all three
            rig.Clock.Advance(TimeSpan.FromMinutes(5));
            Assert.Equal(2, await rig.DrainAsync());
            Assert.Equal(["done", "retry", "waiting", "retry"], rig.Extractor.Calls); // "done" never ran again
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}

public sealed class LoopTests
{
    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }

    [Fact]
    public async Task Loops_poll_and_process_and_resume_when_nudged_after_a_pause()
    {
        await using var rig = new Rig(new PipelineOptions { WorkerRecheck = TimeSpan.FromMinutes(5) }, realClock: true);
        rig.Policy.Allowed = false;
        rig.Mail.Messages.Add(Fx.Msg("a", DateTimeOffset.UtcNow.AddMinutes(-1)));

        rig.Pipeline.Start();
        Assert.True(rig.Pipeline.Status.Running);
        await Eventually(() => rig.Pipeline.Status.PausedReason is not null && rig.Pipeline.Status.QueueDepth == 1);
        Assert.Empty(rig.Extractor.Calls);

        rig.Policy.Allowed = true;
        rig.Pipeline.Nudge(); // "run now": no need to wait for the 5-minute re-check
        await Eventually(() => rig.Inbox.Get("a")?.State == InboxState.Extracted);

        await rig.Pipeline.StopAsync();
        Assert.False(rig.Pipeline.Status.Running);
    }

    [Fact]
    public async Task Stop_drains_the_message_in_flight()
    {
        await using var rig = new Rig(realClock: true);
        var started = new TaskCompletionSource();
        rig.Extractor.Handler = async (m, _) =>
        {
            started.TrySetResult();
            await Task.Delay(200); // ignores cancellation: finishes within the drain window
            return Fx.Completed(m, 1);
        };
        rig.Mail.Messages.Add(Fx.Msg("a", DateTimeOffset.UtcNow.AddMinutes(-1)));
        rig.Pipeline.Start();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await rig.Pipeline.StopAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(InboxState.Extracted, rig.Inbox.Get("a")!.State);
    }

    [Fact]
    public async Task Stop_cancels_a_slow_message_after_the_drain_timeout_and_leaves_it_queued()
    {
        await using var rig = new Rig(realClock: true);
        var started = new TaskCompletionSource();
        rig.Extractor.Handler = async (m, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Fx.Completed(m, 1);
        };
        rig.Mail.Messages.Add(Fx.Msg("a", DateTimeOffset.UtcNow.AddMinutes(-1)));
        rig.Pipeline.Start();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await rig.Pipeline.StopAsync(TimeSpan.FromMilliseconds(100)).WaitAsync(TimeSpan.FromSeconds(5));
        var e = rig.Inbox.Get("a")!;
        Assert.Equal((InboxState.Pending, 0), (e.State, e.Attempts)); // not counted as an attempt
    }

    [Theory]
    [InlineData("answer", InboxState.Extracted, 1)]
    [InlineData("miss", InboxState.Pending, 0)]
    [InlineData("failed", InboxState.Pending, 0)]
    [InlineData("throw", InboxState.Pending, 0)]
    public async Task A_cancel_gives_the_try_back_while_the_call_still_runs(string ending, InboxState state, int attempts)
    {
        await using var rig = new Rig(realClock: true);
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        rig.Extractor.Handler = async (m, _) => // a call that can't be interrupted
        {
            started.TrySetResult();
            await release.Task;
            return ending switch
            {
                "answer" => Fx.Completed(m, 1),
                "miss" => new ExtractionResult(m.SourceId, ExtractionStatus.RetryLater, [], "this message: timed out"),
                "failed" => new ExtractionResult(m.SourceId, ExtractionStatus.Failed, [], "model gone"),
                _ => throw new InvalidOperationException("model gone"),
            };
        };
        rig.Mail.Messages.Add(Fx.Msg("a", DateTimeOffset.UtcNow.AddMinutes(-1)));
        rig.Pipeline.Start();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, rig.Inbox.Get("a")!.Attempts);

        var stopping = rig.Pipeline.StopAsync(TimeSpan.FromMilliseconds(50));
        Assert.True(SpinWait.SpinUntil(() => rig.Inbox.Get("a")!.Attempts == 0, TimeSpan.FromSeconds(5)));
        Assert.False(stopping.IsCompleted); // the process may end here

        release.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        var e = rig.Inbox.Get("a")!;
        Assert.Equal((state, attempts), (e.State, e.Attempts));
    }
}

public sealed class RunPolicyTests
{
    [Fact]
    public void Runs_on_power_or_after_run_now_and_stays_paused_when_idle_on_battery()
    {
        var clock = new FakeClock(Fx.Start);
        var sys = new FakeConditions { OnAcPower = false, IdleFor = TimeSpan.FromMinutes(2) };
        var policy = new ConditionsRunPolicy(sys, clock);

        Assert.Equal(RunDecision.No(ConditionsRunPolicy.OnBattery), policy.Evaluate());
        sys.IdleFor = TimeSpan.FromHours(2);
        Assert.Equal(RunDecision.No(ConditionsRunPolicy.OnBattery), policy.Evaluate());

        sys.IdleFor = TimeSpan.Zero;
        sys.OnAcPower = true;
        Assert.Equal(RunDecision.Yes("On power"), policy.Evaluate());

        sys.OnAcPower = false;
        policy.RunNow(TimeSpan.FromMinutes(10));
        Assert.Equal(RunDecision.Yes("Run now"), policy.Evaluate());
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(RunDecision.No(ConditionsRunPolicy.OnBattery), policy.Evaluate());
    }
}
