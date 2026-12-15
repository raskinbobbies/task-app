namespace TaskApp.Core.Tests;

public sealed class UsageMeterTests
{
    private const long Gb = 1024L * 1024 * 1024;

    /// <summary>A clock and process the test moves by hand; the meter's timer fires only when the test says.</summary>
    private sealed class Rig : TimeProvider, IProcessStats
    {
        private TimeSpan _elapsed;      // monotonic time since the test began
        private TimeSpan _clockStep;    // how far someone has moved the wall clock (the meter must not care)
        private TimeSpan _cpu;
        private TimerStub? _timer;
        public long WorkingSet = 3 * Gb + Gb / 10; // 3.1
        public long Private = 2 * Gb + Gb * 8 / 10; // 2.8
        public bool ModelLoaded = true;
        public readonly List<string> Lines = [];
        public UsageMeter Meter;

        public Rig(int processors = 4, TimeSpan? window = null) =>
            Meter = new UsageMeter(this, this, Lines.Add, () => ModelLoaded, processors, window);

        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero) + _elapsed + _clockStep;
        public override long GetTimestamp() => _elapsed.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public TimeSpan ReadCpuTime() => _cpu;
        public MemorySample ReadMemory() => new(WorkingSet, Private);

        /// <summary>The wall clock is set forward or back (the time zone, an update from a time server).</summary>
        public void StepClock(TimeSpan by) => _clockStep += by;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _timer = new TimerStub(callback, state);

        /// <summary>Time passes; the process spends this much CPU in it.</summary>
        public void Pass(TimeSpan wall, TimeSpan cpu) { _elapsed += wall; _cpu += cpu; }

        public void EndWindow() => _timer!.Fire();

        private sealed class TimerStub(TimerCallback callback, object? state) : ITimer
        {
            public void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static TimeSpan Min(double m) => TimeSpan.FromMinutes(m);

    [Fact]
    public void Idle_only_window_has_the_documented_line_format()
    {
        var rig = new Rig();
        rig.Meter.Start();
        // 4 cores x 10 min = 2400 cpu-seconds; 0.4% of that is 9.6 s.
        rig.Pass(Min(10), TimeSpan.FromSeconds(9.6));
        rig.EndWindow();

        Assert.Equal(
            ["usage: 10 min, cpu 0.4% avg (idle 10 min at 0.4%, busy 0 s), ram 3.1 GB working set, 2.8 GB private, model loaded"],
            rig.Lines);
    }

    [Fact]
    public void Busy_spans_split_the_window_into_idle_and_busy_time()
    {
        var rig = new Rig();
        rig.Meter.Start();
        rig.Pass(Min(4.75), TimeSpan.FromSeconds(2.28)); // idle stretch: 2.28 / (570 * 4) = 0.1%
        rig.Meter.BeginBusy();
        rig.Pass(Min(0.5), TimeSpan.FromSeconds(7.44)); // 7.44 / (30 * 4) = 6.2%
        rig.Meter.EndBusy();
        rig.Pass(Min(4.75), TimeSpan.FromSeconds(0));
        rig.EndWindow();

        var line = Assert.Single(rig.Lines);
        Assert.StartsWith("usage: 10 min, cpu 0.4% avg (idle 9.5 min at 0.1%, busy 30 s at 6.2%), ", line);
    }

    [Fact]
    public void Split_is_exact_with_the_numbers_of_a_known_window()
    {
        var rig = new Rig(processors: 2);
        rig.Meter.Start();
        rig.Pass(Min(5), TimeSpan.FromSeconds(9.6)); // idle: 9.6 s over 960 cpu-s (8 idle min) = 1.0%
        rig.Meter.BeginBusy();
        rig.Pass(Min(2), TimeSpan.FromSeconds(120)); // busy: 120 s over 240 cpu-s = 50.0%
        rig.Meter.EndBusy();
        rig.Pass(Min(3), TimeSpan.FromSeconds(0));   // idle: no more CPU
        rig.EndWindow();

        // total 129.6 s over 1200 cpu-s = 10.8%
        Assert.Equal(
            "usage: 10 min, cpu 10.8% avg (idle 8 min at 1.0%, busy 2 min at 50.0%), ram 3.1 GB working set, 2.8 GB private, model loaded",
            Assert.Single(rig.Lines));
    }

    [Fact]
    public void A_span_still_running_at_the_window_edge_is_cut_there_and_carries_on()
    {
        var rig = new Rig(processors: 1, window: Min(10));
        rig.Meter.Start();
        rig.Pass(Min(8), TimeSpan.Zero);
        rig.Meter.BeginBusy();
        rig.Pass(Min(2), TimeSpan.FromSeconds(10));
        rig.EndWindow();
        rig.Pass(Min(3), TimeSpan.FromSeconds(30));
        rig.Meter.EndBusy();
        rig.Pass(Min(7), TimeSpan.Zero);
        rig.EndWindow();

        Assert.Equal(2, rig.Lines.Count);
        Assert.Contains("idle 8 min at 0.0%, busy 2 min at 8.3%", rig.Lines[0]);
        Assert.Contains("idle 7 min at 0.0%, busy 3 min at 16.7%", rig.Lines[1]);
    }

    [Fact]
    public void Nested_spans_count_once_and_an_unmatched_end_is_ignored()
    {
        var rig = new Rig(processors: 1);
        rig.Meter.Start();
        rig.Meter.EndBusy(); // nothing started
        rig.Meter.BeginBusy();
        rig.Meter.BeginBusy(); // a model call inside a load
        rig.Pass(Min(1), TimeSpan.FromSeconds(6));
        rig.Meter.EndBusy();
        rig.Pass(Min(1), TimeSpan.FromSeconds(6));
        rig.Meter.EndBusy();
        rig.Pass(Min(8), TimeSpan.Zero);
        rig.EndWindow();

        Assert.Contains("idle 8 min at 0.0%, busy 2 min at 10.0%", Assert.Single(rig.Lines));
    }

    [Fact]
    public void Dispose_logs_the_partial_window_once_and_the_timer_stops()
    {
        var rig = new Rig { ModelLoaded = false };
        rig.Meter.Start();
        rig.Pass(Min(3.2), TimeSpan.FromSeconds(1));
        rig.Meter.Dispose();
        rig.Meter.Dispose();

        var line = Assert.Single(rig.Lines);
        Assert.StartsWith("usage: 3.2 min, ", line);
        Assert.EndsWith(", model not loaded", line);
    }

    [Fact]
    public void A_window_under_a_second_logs_nothing()
    {
        var rig = new Rig();
        rig.Meter.Start();
        rig.Pass(TimeSpan.FromMilliseconds(300), TimeSpan.Zero);
        rig.Meter.Dispose();

        Assert.Empty(rig.Lines);
    }

    [Fact]
    public void Each_window_starts_from_zero()
    {
        var rig = new Rig(processors: 1);
        rig.Meter.Start();
        rig.Meter.BeginBusy();
        rig.Pass(Min(10), TimeSpan.FromSeconds(60));
        rig.Meter.EndBusy();
        rig.EndWindow();
        rig.Pass(Min(10), TimeSpan.FromSeconds(6));
        rig.EndWindow();

        Assert.Contains("busy 10 min at 10.0%", rig.Lines[0]);
        Assert.Contains("cpu 1.0% avg (idle 10 min at 1.0%, busy 0 s)", rig.Lines[1]);
    }

    [Fact]
    public void Model_activity_reaches_the_meter_only_while_one_is_set()
    {
        var rig = new Rig(processors: 1);
        rig.Meter.Start();
        BusyActivity.Begin(); // no meter set: nothing happens
        BusyActivity.End();
        BusyActivity.Meter = rig.Meter;
        try
        {
            BusyActivity.Begin();
            rig.Pass(Min(10), TimeSpan.FromSeconds(60));
            BusyActivity.End();
        }
        finally { BusyActivity.Meter = null; }
        rig.EndWindow();

        Assert.Contains("busy 10 min at 10.0%", Assert.Single(rig.Lines));
    }

    [Fact]
    public void Short_busy_spans_print_seconds_and_keep_their_cpu_figure()
    {
        var rig = new Rig(processors: 1);
        rig.Meter.Start();
        rig.Pass(Min(9) + TimeSpan.FromSeconds(48), TimeSpan.Zero);
        rig.Meter.BeginBusy();
        rig.Pass(TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(0.744)); // 0.744 / 12 = 6.2%
        rig.Meter.EndBusy();
        rig.EndWindow();

        Assert.Contains("idle 9.8 min at 0.0%, busy 12 s at 6.2%", Assert.Single(rig.Lines));
    }

    [Fact]
    public void A_wall_clock_step_forward_or_back_does_not_change_a_window()
    {
        var rig = new Rig(processors: 1);
        rig.Meter.Start();
        rig.Meter.BeginBusy();
        rig.Pass(Min(2), TimeSpan.FromSeconds(12));
        rig.StepClock(TimeSpan.FromHours(24));    // set a day ahead mid-span
        rig.Meter.EndBusy();
        rig.Pass(Min(8), TimeSpan.Zero);
        rig.StepClock(TimeSpan.FromHours(-48));   // and two days back
        rig.EndWindow();
        rig.Pass(Min(10), TimeSpan.Zero);
        rig.EndWindow();

        Assert.Equal(2, rig.Lines.Count);
        Assert.Contains("usage: 10 min, cpu 2.0% avg (idle 8 min at 0.0%, busy 2 min at 10.0%)", rig.Lines[0]);
        Assert.StartsWith("usage: 10 min, cpu 0.0% avg", rig.Lines[1]);
    }

    [Fact]
    public void A_window_far_longer_than_the_window_length_is_reported_as_skipped()
    {
        var rig = new Rig(processors: 1);
        rig.Meter.Start();
        rig.Pass(TimeSpan.FromHours(8), TimeSpan.FromSeconds(30)); // the laptop slept; the timer fired on waking
        rig.EndWindow();
        rig.Pass(Min(10), TimeSpan.Zero);
        rig.EndWindow();

        Assert.Equal("usage: window of 480 min skipped (machine slept or Task was suspended)", rig.Lines[0]);
        Assert.StartsWith("usage: 10 min, cpu 0.0%", rig.Lines[1]); // the next window starts clean
    }

    [Fact]
    public void Reset_on_resume_drops_the_window_so_far_and_keeps_a_running_span()
    {
        var rig = new Rig(processors: 1);
        rig.Meter.Start();
        rig.Meter.BeginBusy();
        rig.Pass(TimeSpan.FromHours(8), TimeSpan.FromSeconds(30)); // asleep inside a model call
        rig.Meter.Reset();
        rig.Pass(Min(10), TimeSpan.FromSeconds(60));
        rig.EndWindow();

        Assert.Equal("usage: 10 min, cpu 10.0% avg (idle 0 s, busy 10 min at 10.0%), ram 3.1 GB working set, 2.8 GB private, model loaded",
            Assert.Single(rig.Lines));
    }

    [Fact]
    public void Nothing_is_logged_by_a_late_timer_after_dispose()
    {
        var rig = new Rig();
        rig.Meter.Start();
        rig.Pass(Min(10), TimeSpan.Zero);
        rig.Meter.Dispose();
        rig.Pass(Min(10), TimeSpan.Zero);
        rig.EndWindow(); // a timer callback already in flight when Dispose ran

        Assert.Single(rig.Lines);
    }

    [Fact]
    public void A_pipeline_span_counts_as_busy_like_a_model_call()
    {
        var rig = new Rig(processors: 1);
        rig.Meter.Start();
        BusyActivity.Meter = rig.Meter;
        try
        {
            using (BusyActivity.Span()) rig.Pass(Min(1), TimeSpan.FromSeconds(6));
        }
        finally { BusyActivity.Meter = null; }
        rig.Pass(Min(9), TimeSpan.Zero);
        rig.EndWindow();

        Assert.Contains("idle 9 min at 0.0%, busy 1 min at 10.0%", Assert.Single(rig.Lines));
    }

    [Fact]
    public void A_faulty_stats_source_never_throws_into_the_caller()
    {
        var meter = new UsageMeter(new Throwing(), TimeProvider.System, _ => { }, () => true);
        meter.BeginBusy();
        meter.EndBusy();
        meter.Dispose();
    }

    private sealed class Throwing : IProcessStats
    {
        public TimeSpan ReadCpuTime() => throw new InvalidOperationException("no access");
        public MemorySample ReadMemory() => throw new InvalidOperationException("no access");
    }
}
