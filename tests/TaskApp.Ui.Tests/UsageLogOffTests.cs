using TaskApp.Core;

namespace TaskApp.Ui.Tests;

[Collection(AppLogFileCollection.Name)]
public sealed class UsageLogOffTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "task-usage-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        AppLogFile.Off = false;
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class Stats : IProcessStats
    {
        public TimeSpan ReadCpuTime() => TimeSpan.Zero;
        public MemorySample ReadMemory() => new(1L << 30, 1L << 29);
    }

    /// <summary>Each read of the time is a minute later than the last, so a window is never under a second.</summary>
    private sealed class SteppingClock : TimeProvider
    {
        private readonly DateTimeOffset _now = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
        private long _ticks;
        public override DateTimeOffset GetUtcNow() => _now;
        public override long GetTimestamp() => _ticks += TimeSpan.FromMinutes(1).Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new NoTimer();

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static UsageMeter Meter(Stats stats, string log) =>
        new(stats, new SteppingClock(), line => AppLogFile.Append(log, line), () => true, processorCount: 4);

    [Fact]
    public void Usage_line_goes_to_the_log_when_it_is_on_and_not_when_it_is_off()
    {
        var on = Path.Combine(_dir, "on.log");
        var off = Path.Combine(_dir, "off.log");

        var meter = Meter(new Stats(), on);
        meter.Start();
        meter.Dispose();
        Assert.Contains(" usage: ", File.ReadAllText(on));

        AppLogFile.Off = true;
        var quiet = Meter(new Stats(), off);
        quiet.Start();
        quiet.Dispose();
        Assert.False(File.Exists(off));
    }
}
