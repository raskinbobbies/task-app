using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

/// <summary>The per-source hooks Sent Items uses (docs/SENT-ITEMS.md, P1): Extract, OnRead, InitialLookback, priority.</summary>
public sealed class SourceHookTests
{
    private const string Outbox = "outbox";

    /// <summary>A rig with a third source, <see cref="Outbox"/>, over <see cref="Rig.Other"/>.</summary>
    private static Rig With(List<string> seen, bool extract = true, TimeSpan? lookback = null,
        Func<SourceMessage, bool>? fail = null, string? inboxPath = null, Func<bool>? extracting = null) =>
        new(inboxPath: inboxPath, extra: r => new PipelineSource(Outbox, r.Other, TimeSpan.FromMilliseconds(50),
            Extract: extracting?.Invoke() ?? extract, InitialLookback: lookback,
            OnRead: m =>
            {
                lock (seen) seen.Add(m.SourceId);
                if (fail?.Invoke(m) == true) throw new InvalidOperationException("reply table locked");
            }));

    // ---- OnRead ----

    [Fact]
    public async Task OnRead_sees_every_polled_item_before_the_prefilter_and_again_on_the_overlap()
    {
        var seen = new List<string>();
        await using var rig = With(seen);
        rig.Other.Messages.Add(Fx.Msg("o1", Fx.Start.AddMinutes(-5)));
        rig.Other.Messages.Add(Fx.Msg("o2", Fx.Start.AddMinutes(-3), subject: "Weekly newsletter"));

        Assert.Equal(2, await rig.Pipeline.PollAsync(Outbox));
        Assert.Equal(["o1", "o2"], seen.Distinct());
        Assert.Empty(rig.Extractor.Calls); // the model hasn't run yet

        await rig.DrainAsync();
        Assert.Equal(InboxState.FilteredOut, rig.Inbox.Get("o2")!.State); // the pre-filter dropped what OnRead saw
        Assert.Equal(["o1"], rig.Extractor.Calls);

        // The next poll's overlap returns both again: OnRead gets the repeats, the queue doesn't.
        seen.Clear();
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(0, await rig.Pipeline.PollAsync(Outbox));
        Assert.Equal(["o1", "o2"], seen);
    }

    [Fact]
    public async Task OnRead_sees_a_late_arrival_that_only_the_sweep_returns()
    {
        var seen = new List<string>();
        await using var rig = With(seen);
        rig.Other.Messages.Add(Fx.Msg("o1", Fx.Start.AddMinutes(-5)));
        await rig.Pipeline.PollAsync(Outbox);

        // Received well behind the watermark (held offline), so the poll's read can't return it.
        rig.Other.Messages.Add(Fx.Msg("late", Fx.Start.AddHours(-3)));
        rig.Clock.Advance(rig.Options.LateSweepInterval + TimeSpan.FromMinutes(1));
        seen.Clear();

        Assert.Equal(1, await rig.Pipeline.PollAsync(Outbox));
        Assert.Equal(2, rig.Other.Reads.Count - 2); // this poll: the read and the sweep
        Assert.Equal(["o1", "late", "o1"], seen); // read: o1 (overlap); sweep: late, o1
        Assert.NotNull(rig.Inbox.Get("late"));
    }

    [Fact]
    public async Task A_throwing_OnRead_keeps_the_item_moves_the_watermark_and_is_called_again_by_the_sweep()
    {
        var seen = new List<string>();
        var broken = true;
        await using var rig = With(seen, fail: m => broken && m.SourceId == "bad");
        rig.Other.Messages.Add(Fx.Msg("bad", Fx.Start.AddMinutes(-5)));
        rig.Other.Messages.Add(Fx.Msg("good", Fx.Start.AddMinutes(-3)));

        Assert.Equal(2, await rig.Pipeline.PollAsync(Outbox)); // the poll doesn't throw
        var status = rig.Pipeline.Status.Sources.Single(s => s.Name == Outbox);
        Assert.Equal(SourceState.Ok, status.State);
        Assert.NotNull(rig.Inbox.Get("bad")); // still queued for the model
        Assert.Equal(Fx.Start.AddMinutes(-3), rig.Inbox.GetWatermark(Outbox)); // past "bad", as usual
        Assert.Single(rig.Logged, l => l.Context == $"{Outbox} read callback");
        Assert.StartsWith(IngestPipeline.OnReadFailing, status.Note);

        // Once the callback works again, the next sweep hands it over even after it left the overlap.
        broken = false;
        seen.Clear();
        rig.Clock.Advance(rig.Options.LateSweepInterval + TimeSpan.FromMinutes(1));
        rig.Other.Messages.Add(Fx.Msg("new", rig.Clock.GetUtcNow().AddMinutes(-1)));
        await rig.Pipeline.PollAsync(Outbox);
        rig.Clock.Advance(rig.Options.LateSweepInterval + TimeSpan.FromMinutes(1));
        await rig.Pipeline.PollAsync(Outbox);
        Assert.Contains("bad", seen);
    }

    [Fact]
    public async Task A_throwing_OnRead_does_not_stop_the_poll_loop()
    {
        var seen = new List<string>();
        await using var rig = new Rig(realClock: true, extra: r => new PipelineSource(Outbox, r.Other,
            TimeSpan.FromMilliseconds(20), OnRead: m => { lock (seen) seen.Add(m.SourceId); throw new InvalidOperationException("boom"); }));
        rig.Other.Messages.Add(Fx.Msg("o1", DateTimeOffset.UtcNow.AddMinutes(-1)));

        rig.Pipeline.Start();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            lock (seen) if (seen.Count >= 3) break; // three polls, each threw
            await Task.Delay(20);
        }
        lock (seen) Assert.True(seen.Count >= 3, $"OnRead ran {seen.Count} times");
    }

    // ---- Extract ----

    [Fact]
    public async Task Extract_false_reads_and_watermarks_but_queues_nothing_for_the_model()
    {
        var seen = new List<string>();
        await using var rig = With(seen, extract: false);
        rig.Other.Messages.Add(Fx.Msg("o1", Fx.Start.AddMinutes(-5)));
        rig.Other.Messages.Add(Fx.Msg("o2", Fx.Start.AddMinutes(-2), body: "")); // body withheld: still no row

        Assert.Equal(0, await rig.Pipeline.PollAsync(Outbox));
        Assert.Equal(["o1", "o2"], seen.Distinct());
        Assert.Null(rig.Inbox.Get("o1"));
        Assert.Null(rig.Inbox.Get("o2"));
        Assert.Equal(Fx.Start.AddMinutes(-2), rig.Inbox.GetWatermark(Outbox));
        Assert.Equal(0, rig.Pipeline.Status.QueueDepth);
        Assert.Equal(0, rig.Pipeline.Status.WithheldCount);

        Assert.Equal(0, await rig.DrainAsync());
        Assert.Empty(rig.Extractor.Calls);
    }

    // ---- InitialLookback ----

    [Fact]
    public async Task InitialLookback_null_uses_the_global_option()
    {
        await using var rig = With([]);
        await rig.Pipeline.PollAsync(Outbox);
        Assert.Equal(Fx.Start - rig.Options.InitialLookback - rig.Options.Overlap, rig.Other.Reads[0]);
        Assert.Equal(Fx.Start - rig.Options.InitialLookback - rig.Options.Overlap, rig.Other.Reads[1]); // sweep
    }

    [Fact]
    public async Task InitialLookback_zero_reads_from_switch_on_in_the_poll_and_the_sweep()
    {
        var seen = new List<string>();
        await using var rig = With(seen, lookback: TimeSpan.Zero);
        rig.Other.Messages.Add(Fx.Msg("before", Fx.Start.AddMinutes(-1)));

        await rig.Pipeline.PollAsync(Outbox);
        Assert.Equal([Fx.Start, Fx.Start], rig.Other.Reads); // the read and the first sweep
        Assert.Equal(Fx.Start, rig.Inbox.GetWatermark(Outbox));
        Assert.Empty(seen);

        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        rig.Other.Messages.Add(Fx.Msg("after", Fx.Start.AddMinutes(2)));
        await rig.Pipeline.PollAsync(Outbox);
        Assert.Equal(Fx.Start, rig.Other.Reads[^1]); // the overlap doesn't reach behind switch-on
        Assert.Equal(["after"], seen);
    }

    [Fact]
    public async Task InitialLookback_value_is_exact_for_that_source_only()
    {
        await using var rig = With([], lookback: TimeSpan.FromHours(1));
        await rig.Pipeline.PollAsync(Outbox);
        await rig.Pipeline.PollAsync("mail");

        Assert.Equal([Fx.Start.AddHours(-1), Fx.Start.AddHours(-1)], rig.Other.Reads);
        Assert.Equal(Fx.Start - rig.Options.InitialLookback - rig.Options.Overlap, rig.Mail.Reads[0]);
    }

    // ---- Model priority ----

    [Fact]
    public async Task Due_mail_rows_go_to_the_model_before_other_sources_in_their_own_order()
    {
        await using var rig = With([]);
        // Other sources' rows are older and were queued first, so by due time alone they would go first.
        rig.Other.Messages.Add(Fx.Msg("o1", Fx.Start.AddHours(-2)));
        rig.Calendar.Messages.Add(Fx.Msg("c1", Fx.Start.AddHours(-3), kind: SourceKind.Meeting));
        await rig.Pipeline.PollAsync(Outbox);
        await rig.Pipeline.PollAsync("calendar");
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Mail.Messages.Add(Fx.Msg("m2", Fx.Start.AddMinutes(-1)));
        rig.Mail.Messages.Add(Fx.Msg("m1", Fx.Start.AddMinutes(-2)));
        await rig.Pipeline.PollAsync("mail");

        await rig.DrainAsync();
        Assert.Equal(["m1", "m2", "c1", "o1"], rig.Extractor.Calls);
    }

    [Fact]
    public async Task Another_source_is_taken_while_the_only_mail_row_waits_to_retry()
    {
        await using var rig = With([]);
        rig.Other.Messages.Add(Fx.Msg("o1", Fx.Start.AddHours(-2)));
        rig.Mail.Messages.Add(Fx.Msg("m1", Fx.Start.AddMinutes(-1)));
        await rig.Pipeline.PollAsync(Outbox);
        await rig.Pipeline.PollAsync("mail");
        rig.Extractor.Handler = (m, _) => m.SourceId == "m1"
            ? throw new InvalidOperationException("model crashed")
            : Task.FromResult(Fx.Completed(m, 1));

        Assert.Equal(StepResult.Processed, await rig.Pipeline.ProcessNextAsync()); // m1 fails, backs off
        Assert.Equal(StepResult.Processed, await rig.Pipeline.ProcessNextAsync()); // so o1 goes now
        Assert.Equal(["m1", "o1"], rig.Extractor.Calls);
        Assert.Equal(InboxState.RetryLater, rig.Inbox.Get("m1")!.State);
    }

    [Fact]
    public async Task A_failing_OnRead_is_logged_once_per_spell_noted_on_the_source_and_logged_again_on_recovery()
    {
        var broken = true;
        await using var rig = With([], fail: _ => broken);
        rig.Other.Messages.Add(Fx.Msg("o1", Fx.Start.AddMinutes(-5)));
        rig.Other.Messages.Add(Fx.Msg("o2", Fx.Start.AddMinutes(-3)));

        for (var i = 0; i < 3; i++)
        {
            await rig.Pipeline.PollAsync(Outbox); // poll and sweep each fail on both items
            rig.Clock.Advance(rig.Options.LateSweepInterval + TimeSpan.FromMinutes(1));
        }
        Assert.Single(rig.Logged);
        Assert.StartsWith(IngestPipeline.OnReadFailing, rig.Pipeline.Status.Sources.Single(s => s.Name == Outbox).Note);

        broken = false;
        await rig.Pipeline.PollAsync(Outbox);
        Assert.Null(rig.Pipeline.Status.Sources.Single(s => s.Name == Outbox).Note);
        Assert.Equal(2, rig.Logged.Count);
        Assert.Contains("Recovered after", rig.Logged[1].Error.Message);
    }

    [Fact]
    public async Task OnRead_gets_an_item_whose_body_was_withheld()
    {
        var seen = new List<string>();
        await using var rig = With(seen);
        rig.Other.Messages.Add(Fx.Msg("guarded", Fx.Start.AddMinutes(-5), body: ""));

        await rig.Pipeline.PollAsync(Outbox);
        Assert.Contains("guarded", seen);
    }

    [Fact]
    public async Task Extract_false_hands_a_late_item_from_the_sweep_to_OnRead_and_queues_nothing()
    {
        var seen = new List<string>();
        await using var rig = With(seen, extract: false);
        rig.Other.Messages.Add(Fx.Msg("o1", Fx.Start.AddMinutes(-5)));
        await rig.Pipeline.PollAsync(Outbox);

        rig.Other.Messages.Add(Fx.Msg("late", Fx.Start.AddHours(-3)));
        rig.Clock.Advance(rig.Options.LateSweepInterval + TimeSpan.FromMinutes(1));
        seen.Clear();
        Assert.Equal(0, await rig.Pipeline.PollAsync(Outbox));
        Assert.Contains("late", seen);
        Assert.Null(rig.Inbox.Get("late"));
        Assert.Equal(Fx.Start.AddMinutes(-5), rig.Inbox.GetWatermark(Outbox));
    }

    [Fact]
    public async Task Rows_queued_before_a_source_stopped_extracting_never_reach_the_model()
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-pipeline-");
        try
        {
            var extracting = true;
            await using var rig = With([], inboxPath: Path.Combine(dir.FullName, "pipeline.db"), extracting: () => extracting);
            rig.Other.Messages.Add(Fx.Msg("o1", Fx.Start.AddMinutes(-5)));
            Assert.Equal(1, await rig.Pipeline.PollAsync(Outbox));

            extracting = false;
            await rig.RestartAsync();
            Assert.Equal(1, await rig.DrainAsync());
            Assert.Empty(rig.Extractor.Calls);
            Assert.Equal((InboxState.FilteredOut, IngestPipeline.NotExtracted),
                (rig.Inbox.Get("o1")!.State, rig.Inbox.Get("o1")!.Detail));
            Assert.Equal(0, rig.Pipeline.Status.QueueDepth);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Zero_lookback_survives_reopening_the_queue_file()
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-pipeline-");
        try
        {
            var seen = new List<string>();
            await using var rig = With(seen, lookback: TimeSpan.Zero, inboxPath: Path.Combine(dir.FullName, "pipeline.db"));
            await rig.Pipeline.PollAsync(Outbox);

            await rig.RestartAsync();
            rig.Other.Messages.Add(Fx.Msg("before", Fx.Start.AddMinutes(-1)));
            rig.Clock.Advance(TimeSpan.FromMinutes(5));
            await rig.Pipeline.PollAsync(Outbox); // the read and a sweep (the sweep clock restarted)

            Assert.All(rig.Other.Reads, r => Assert.True(r >= Fx.Start, $"read from {r}"));
            Assert.Empty(seen);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ResetStart_skips_what_arrived_while_the_source_was_off_and_never_moves_back()
    {
        var seen = new List<string>();
        await using var rig = With(seen, lookback: TimeSpan.Zero);
        await rig.Pipeline.PollAsync(Outbox);

        // Switched off for two weeks; replies sent meanwhile must not reach OnRead when it is switched on again.
        rig.Clock.Advance(TimeSpan.FromDays(14));
        var on = rig.Clock.GetUtcNow();
        rig.Other.Messages.Add(Fx.Msg("gap", on.AddDays(-7)));
        rig.Other.Messages.Add(Fx.Msg("just-before", on.AddMinutes(-1)));
        rig.Pipeline.ResetStart(Outbox);
        Assert.Equal((on, on), (rig.Inbox.GetWatermark(Outbox), rig.Inbox.GetFirstRead(Outbox)));

        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        rig.Other.Messages.Add(Fx.Msg("after", on.AddMinutes(2)));
        await rig.Pipeline.PollAsync(Outbox);
        Assert.Equal(["after"], seen.Distinct());

        rig.Inbox.ResetStart(Outbox, Fx.Start); // never back
        Assert.Equal((on.AddMinutes(2), on), (rig.Inbox.GetWatermark(Outbox), rig.Inbox.GetFirstRead(Outbox)));
    }
}
