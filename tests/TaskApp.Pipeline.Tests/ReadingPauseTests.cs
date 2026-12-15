using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

/// <summary>"Pause reading mail": no polls and no model runs while paused; nothing queued is lost; resume reads at once.</summary>
public sealed class ReadingPauseTests
{
    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 250 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }

    [Fact]
    public async Task A_paused_pipeline_reads_nothing_and_takes_no_message()
    {
        await using var rig = new Rig(realClock: true);
        rig.Pipeline.SetReadingPaused(true);
        rig.Mail.Messages.Add(Fx.Msg("a", DateTimeOffset.UtcNow.AddMinutes(-1)));
        rig.Pipeline.Start();

        await Task.Delay(400); // several 50 ms poll intervals
        Assert.Empty(rig.Mail.Reads);
        Assert.Empty(rig.Extractor.Calls);
        Assert.True(rig.Pipeline.ReadingPaused);
        Assert.Equal(IngestPipeline.OwnerPaused, rig.Pipeline.Status.PausedReason);
    }

    [Fact]
    public async Task Resume_reads_at_once_and_the_mail_that_arrived_meanwhile_is_not_lost()
    {
        // A long poll interval: only the resume can make the poll happen in time.
        await using var rig = new Rig(new PipelineOptions { WorkerRecheck = TimeSpan.FromMinutes(5) }, realClock: true);
        rig.Pipeline.SetReadingPaused(true);
        rig.Pipeline.Start();
        await Task.Delay(200);
        rig.Mail.Messages.Add(Fx.Msg("late", DateTimeOffset.UtcNow.AddSeconds(-30)));
        Assert.Empty(rig.Mail.Reads);

        rig.Pipeline.SetReadingPaused(false);
        await Eventually(() => rig.Inbox.Get("late")?.State == InboxState.Extracted);
        Assert.False(rig.Pipeline.Status.PausedReason == IngestPipeline.OwnerPaused);
    }

    [Fact]
    public async Task Mail_already_queued_stays_queued_while_paused_and_is_read_after_resume()
    {
        await using var rig = new Rig(new PipelineOptions { WorkerRecheck = TimeSpan.FromMinutes(5) }, realClock: true);
        rig.Policy.Allowed = false; // queued, not read
        rig.Mail.Messages.Add(Fx.Msg("a", DateTimeOffset.UtcNow.AddMinutes(-1)));
        rig.Pipeline.Start();
        await Eventually(() => rig.Pipeline.Status.QueueDepth == 1);

        rig.Pipeline.SetReadingPaused(true);
        rig.Policy.Allowed = true;
        rig.Pipeline.Nudge();
        await Task.Delay(300);
        Assert.Empty(rig.Extractor.Calls);
        Assert.Equal(1, rig.Pipeline.Status.QueueDepth);

        rig.Pipeline.SetReadingPaused(false);
        await Eventually(() => rig.Inbox.Get("a")?.State == InboxState.Extracted);
    }

    [Fact]
    public async Task Polling_is_reported_while_a_source_read_runs()
    {
        await using var rig = new Rig(realClock: true);
        var seen = new List<bool>();
        rig.Pipeline.Changed += (_, _) => { lock (seen) seen.Add(rig.Pipeline.Status.Polling); };
        rig.Mail.Messages.Add(Fx.Msg("a", DateTimeOffset.UtcNow.AddMinutes(-1)));

        await rig.Pipeline.PollAsync("mail");

        lock (seen) Assert.Contains(true, seen);
        Assert.False(rig.Pipeline.Status.Polling);
    }

    [Fact]
    public async Task PollAsync_called_directly_while_paused_reads_nothing()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("a", Fx.Start.AddMinutes(-1)));
        rig.Pipeline.SetReadingPaused(true);

        Assert.Equal(0, await rig.Pipeline.PollAsync("mail"));
        Assert.Empty(rig.Mail.Reads);
        Assert.Equal(0, rig.Pipeline.Status.QueueDepth);

        rig.Pipeline.SetReadingPaused(false);
        Assert.Equal(1, await rig.Pipeline.PollAsync("mail"));
    }

    [Fact]
    public async Task Read_older_mail_while_paused_reads_nothing_and_says_paused()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("old", Fx.Start.AddDays(-3)));
        rig.Pipeline.SetReadingPaused(true);

        var result = await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7));

        Assert.Equal(new ReadBackResult(0, ReadBackEnd.Paused, null), result);
        Assert.Empty(rig.Mail.Reads);
        Assert.Equal(0, rig.Pipeline.Status.QueueDepth);
    }

    [Fact]
    public async Task A_pause_during_a_poll_already_under_way_lets_it_finish_and_stops_the_next()
    {
        var gated = new GatedSource();
        await using var rig = new Rig(extra: _ => new PipelineSource("slow", gated, TimeSpan.FromHours(1)));
        var poll = rig.Pipeline.PollAsync("slow");
        await gated.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(rig.Pipeline.Status.Polling);

        rig.Pipeline.SetReadingPaused(true);
        Assert.True(rig.Pipeline.Status.Polling); // still reading: only the next one is held
        gated.Release.SetResult();
        await poll.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(rig.Pipeline.Status.Polling);
        var reads = gated.Reads;
        Assert.Equal(0, await rig.Pipeline.PollAsync("slow"));
        Assert.Equal(reads, gated.Reads);
    }

    private sealed class GatedSource : IMessageSource
    {
        public int Reads;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Reads);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            yield break;
        }
    }

    [Fact]
    public async Task Mail_waiting_out_a_back_off_is_queued_but_not_due()
    {
        await using var rig = new Rig();
        rig.Extractor.Handler = (m, _) => Task.FromResult(new ExtractionResult(
            m.SourceId, ExtractionStatus.RetryLater, [], IngestPipeline.ThisMessage + "timed out"));
        rig.Mail.Messages.Add(Fx.Msg("a", Fx.Start.AddMinutes(-1)));
        await rig.Pipeline.PollAsync("mail");
        Assert.Equal((1, 1), (rig.Pipeline.Status.QueueDepth, rig.Pipeline.Status.DueCount));

        await rig.Pipeline.ProcessNextAsync(); // the model times out: back to the queue, to try later
        Assert.Equal((1, 0), (rig.Pipeline.Status.QueueDepth, rig.Pipeline.Status.DueCount));

        rig.Clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal((1, 1), (rig.Pipeline.Status.QueueDepth, rig.Pipeline.Status.DueCount));
    }
}
