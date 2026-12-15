namespace TaskApp.Ui.Tests;

public class InstanceHandoverTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void The_wait_outlasts_every_time_limited_exit_step_with_room_to_spare()
    {
        Assert.Equal(TimeSpan.FromSeconds(14), ExitTimeouts.Total);
        Assert.Equal(ExitTimeouts.Total, ExitTimeouts.For(ExitTimeouts.Total, sessionEnding: false));
        Assert.True(ExitTimeouts.For(ExitTimeouts.Total, sessionEnding: true) <= TimeSpan.FromSeconds(4)); // Windows allows 5
        Assert.True(InstanceHandover.Wait >= ExitTimeouts.Total + TimeSpan.FromSeconds(6));
        Assert.Equal(TimeSpan.FromSeconds(25), InstanceHandover.Wait);
    }

    [Fact]
    public void A_running_copy_that_answers_takes_the_launch()
    {
        var clock = new Clock();
        var result = InstanceHandover.Resolve(() => false, () => true, clock, t => clock.Now += t);
        Assert.Equal(InstanceStart.HandedOver, result);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero), clock.Now); // no waiting
    }

    [Fact]
    public void A_copy_that_finishes_closing_within_the_wait_is_replaced()
    {
        var clock = new Clock();
        var freeAt = clock.Now + TimeSpan.FromSeconds(6);
        var result = InstanceHandover.Resolve(() => clock.Now >= freeAt, () => false, clock, t => clock.Now += t);
        Assert.Equal(InstanceStart.Primary, result);
        Assert.True(clock.Now - freeAt < TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void A_copy_that_never_lets_go_gives_the_still_closing_message_after_the_wait()
    {
        var clock = new Clock();
        var start = clock.Now;
        var tries = 0;
        var result = InstanceHandover.Resolve(() => false, () => { tries++; return false; }, clock, t => clock.Now += t);
        Assert.Equal(InstanceStart.StillClosing, result);
        Assert.InRange(clock.Now - start, InstanceHandover.Wait, InstanceHandover.Wait + TimeSpan.FromSeconds(1));
        Assert.True(tries > 10);
    }

    [Fact]
    public void The_name_is_tried_before_the_pipe_each_time()
    {
        var clock = new Clock();
        var calls = new List<string>();
        InstanceHandover.Resolve(() => { calls.Add("claim"); return calls.Count > 3; }, () => { calls.Add("send"); return false; },
            clock, t => clock.Now += t);
        Assert.Equal(["claim", "send", "claim", "send", "claim"], calls.Take(5));
    }

    [Fact]
    public void A_listener_that_keeps_failing_waits_longer_and_stops_logging()
    {
        var retry = new ListenRetry();
        var waits = Enumerable.Range(0, 12).Select(_ => retry.Failed()).ToList();

        Assert.Equal((ListenRetry.First, true), waits[0]);
        Assert.Equal((ListenRetry.First * 2, true), waits[1]);
        Assert.Equal((ListenRetry.Longest, false), waits[^1]);
        Assert.True(waits.Count(w => w.Log) < 10);

        retry.Connected();
        Assert.Equal((ListenRetry.First, true), retry.Failed());
    }
}
