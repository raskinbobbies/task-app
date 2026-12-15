using System.Runtime.InteropServices;
using TaskApp.Ui.Copilot;

namespace TaskApp.Ui.Tests;

/// <summary>The retry logic alone, on a fake clock; the real clipboard is never touched.</summary>
public class BusyClipboardTests
{
    private sealed class Clock : TimeProvider
    {
        public TimeSpan Now { get; set; }
        public override long GetTimestamp() => Now.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    /// <summary>Runs a call that takes <paramref name="callMs"/> and fails until try number <paramref name="worksOn"/>.</summary>
    private static (bool Worked, int Tries, TimeSpan Took) Run(int callMs, int worksOn)
    {
        var clock = new Clock();
        var tries = 0;
        var worked = true;
        try
        {
            BusyClipboard.Retry(() =>
            {
                clock.Now += TimeSpan.FromMilliseconds(callMs);
                return ++tries >= worksOn ? "text" : throw new COMException("busy", unchecked((int)0x800401D0));
            }, clock, pause => clock.Now += pause);
        }
        catch (COMException) { worked = false; }
        return (worked, tries, clock.Now);
    }

    [Fact]
    public void A_clipboard_free_again_after_a_moment_works() => Assert.Equal((true, 3), (Run(1, 3).Worked, Run(1, 3).Tries));

    [Theory]
    [InlineData(1000)] // WPF's own retries used the second up
    [InlineData(600)]
    public void A_call_that_already_waited_is_not_repeated(int callMs) => Assert.Equal((false, 1), (Run(callMs, 9).Worked, Run(callMs, 9).Tries));

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(300)]
    [InlineData(1000)]
    public void A_busy_clipboard_gives_up_within_about_a_second(int callMs)
    {
        var run = Run(callMs, int.MaxValue);
        Assert.False(run.Worked);
        Assert.InRange(run.Took, TimeSpan.Zero, BusyClipboard.Budget);
    }

    [Fact]
    public void Any_other_failure_is_thrown_at_once()
    {
        var tries = 0;
        Assert.Throws<InvalidOperationException>(() => BusyClipboard.Retry<string>(() => { tries++; throw new InvalidOperationException(); }));
        Assert.Equal(1, tries);
    }
}
