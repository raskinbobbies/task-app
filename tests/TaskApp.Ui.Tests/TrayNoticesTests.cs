namespace TaskApp.Ui.Tests;

public class TrayNoticesTests
{
    private static TrayNotice Warning(string title, string text = "Details.") => new(title, text, Warning: true);

    [Fact]
    public void Shows_one_at_a_time_in_order()
    {
        var q = new TrayNoticeQueue();
        var first = Warning("Task settings not loaded");
        var second = Warning("Task shortcut unavailable");
        var third = new TrayNotice("End of day", "Carry the rest to tomorrow.", Warning: false);
        Assert.Same(first, q.Add(first));
        Assert.Null(q.Add(second)); // waits: showing it now would replace the first
        Assert.Null(q.Add(third));
        Assert.Same(second, q.Next());
        Assert.Same(third, q.Next());
        Assert.Null(q.Next());
        Assert.Same(first, q.Add(first)); // nothing showing any more
    }

    [Fact]
    public void A_repeat_of_what_is_showing_or_waiting_is_dropped()
    {
        var q = new TrayNoticeQueue();
        Assert.NotNull(q.Add(Warning("Something went wrong")));
        Assert.Null(q.Add(Warning("Something went wrong")));
        Assert.Null(q.Add(Warning("Capture not saved")));
        Assert.Null(q.Add(Warning("Capture not saved")));
        Assert.Equal("Capture not saved", q.Next()?.Title);
        Assert.Null(q.Next());
    }

    [Fact]
    public void Startup_problems_become_one_balloon()
    {
        Assert.Null(TrayNoticeQueue.Combine([], "task.log"));
        var one = Warning("Task settings not loaded");
        Assert.Same(one, TrayNoticeQueue.Combine([one], "task.log"));

        var many = TrayNoticeQueue.Combine(
            [one, Warning("Task shortcut unavailable", "Ctrl+Alt+Space is in use."), Warning("Task shortcut unavailable", "Ctrl+Alt+V is in use.")],
            "task.log")!;
        Assert.True(many.Warning);
        Assert.Equal("Task started with 2 problems", many.Title);
        Assert.Equal("Task settings not loaded\nTask shortcut unavailable\nDetails are in task.log.", many.Text);

        var sameKind = TrayNoticeQueue.Combine(
            [Warning("Task shortcut unavailable", "Ctrl+Alt+Space is in use."), Warning("Task shortcut unavailable", "Ctrl+Alt+V is in use.")],
            "task.log")!;
        Assert.Equal("Task shortcut unavailable", sameKind.Title);
        Assert.Equal("Ctrl+Alt+Space is in use.\nCtrl+Alt+V is in use.", sameKind.Text);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static Exception Thrown(Action act)
    {
        try { act(); }
        catch (Exception e) { return e; }
        throw new InvalidOperationException("did not throw");
    }

    private static void ClickHandler() => throw new InvalidOperationException("click failed");
    private static void MeetingTick() => throw new InvalidOperationException("calendar gone");

    [Fact]
    public void Tells_once_per_distinct_error()
    {
        var clock = new Clock();
        var guard = new CrashGuard(clock);
        Assert.Equal(CrashVerdict.FirstSeen, guard.Report(Thrown(ClickHandler)));
        clock.Now += TimeSpan.FromMinutes(5);
        Assert.Equal(CrashVerdict.Seen, guard.Report(Thrown(ClickHandler)));
        // Same type, thrown somewhere else: a different error.
        Assert.Equal(CrashVerdict.FirstSeen, guard.Report(Thrown(MeetingTick)));
    }

    [Fact]
    public void A_burst_is_fatal_but_spaced_errors_are_not()
    {
        var clock = new Clock();
        var guard = new CrashGuard(clock, burst: 3, burstWithin: TimeSpan.FromSeconds(30));
        for (var i = 0; i < 3; i++) Assert.NotEqual(CrashVerdict.Fatal, guard.Report(Thrown(ClickHandler)));
        Assert.Equal(CrashVerdict.Fatal, guard.Report(Thrown(ClickHandler))); // the fourth within 30 s

        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(CrashVerdict.Seen, guard.Report(Thrown(ClickHandler)));
    }

    [Fact]
    public void A_slow_loop_is_reported_as_repeating_once_then_muted()
    {
        var clock = new Clock();
        var guard = new CrashGuard(clock, repeats: 10, repeatsWithin: TimeSpan.FromMinutes(30));
        var verdicts = new List<CrashVerdict>();
        for (var i = 0; i < 12; i++)
        {
            verdicts.Add(guard.Report(Thrown(MeetingTick))); // every 30 s: never a burst
            clock.Now += TimeSpan.FromSeconds(30);
        }
        Assert.Equal(CrashVerdict.FirstSeen, verdicts[0]);
        Assert.All(verdicts.Skip(1).Take(8), v => Assert.Equal(CrashVerdict.Seen, v));
        Assert.Equal(CrashVerdict.Repeating, verdicts[9]);
        Assert.Equal([CrashVerdict.Muted, CrashVerdict.Muted], verdicts.Skip(10));
        // Another error is still reported.
        Assert.Equal(CrashVerdict.FirstSeen, guard.Report(Thrown(ClickHandler)));
    }

    [Fact]
    public void The_same_error_now_and_then_is_not_repeating()
    {
        var clock = new Clock();
        var guard = new CrashGuard(clock, repeats: 10, repeatsWithin: TimeSpan.FromMinutes(30));
        for (var i = 0; i < 30; i++)
        {
            Assert.NotEqual(CrashVerdict.Repeating, guard.Report(Thrown(ClickHandler)));
            clock.Now += TimeSpan.FromMinutes(5); // at most 7 in any 30 minutes
        }
    }

    [Fact]
    public void Out_of_memory_is_fatal()
    {
        Assert.Equal(CrashVerdict.Fatal, new CrashGuard(new Clock()).Report(new OutOfMemoryException()));
    }

    // Both throw from the same library frame (like every SqliteException from ThrowExceptionForRC).
    private static void ReadTasks() => int.Parse("not a number");
    private static void SaveCapture() => int.Parse("not a number either");

    [Fact]
    public void Errors_from_the_same_library_frame_are_told_apart_by_our_own_frame()
    {
        var read = Thrown(ReadTasks);
        var save = Thrown(SaveCapture);
        Assert.Equal(read.StackTrace!.Split('\n')[0], save.StackTrace!.Split('\n')[0]); // same top frame
        Assert.NotEqual(CrashGuard.Key(read), CrashGuard.Key(save));
        Assert.Contains(nameof(ReadTasks), CrashGuard.Key(read));

        var guard = new CrashGuard(new Clock());
        Assert.Equal(CrashVerdict.FirstSeen, guard.Report(read));
        Assert.Equal(CrashVerdict.FirstSeen, guard.Report(save));
    }

    [Fact]
    public void A_mute_expires()
    {
        var clock = new Clock();
        var guard = new CrashGuard(clock, repeats: 3, repeatsWithin: TimeSpan.FromMinutes(30), muteFor: TimeSpan.FromMinutes(30));
        for (var i = 0; i < 2; i++) { guard.Report(Thrown(MeetingTick)); clock.Now += TimeSpan.FromMinutes(1); }
        Assert.Equal(CrashVerdict.Repeating, guard.Report(Thrown(MeetingTick)));
        clock.Now += TimeSpan.FromMinutes(29);
        Assert.Equal(CrashVerdict.Muted, guard.Report(Thrown(MeetingTick)));
        clock.Now += TimeSpan.FromMinutes(2);
        // Counted from zero again; no second "first seen" balloon.
        Assert.Equal(CrashVerdict.Seen, guard.Report(Thrown(MeetingTick)));
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(CrashVerdict.Seen, guard.Report(Thrown(MeetingTick)));
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(CrashVerdict.Repeating, guard.Report(Thrown(MeetingTick)));
    }

    private sealed class Output : IErrorOutput
    {
        public List<string> Log { get; } = [];
        public List<TrayNotice> Balloons { get; } = [];
        public void LogError(string context, Exception exception) => Log.Add($"{context}: {exception.Message}");
        public void LogLine(string line) => Log.Add(line);
        public void Notify(TrayNotice notice) => Balloons.Add(notice);
    }

    [Fact]
    public void A_repeated_error_shows_one_balloon_and_is_logged_every_time()
    {
        var clock = new Clock();
        var output = new Output();
        var reporter = new ErrorReporter(new CrashGuard(clock, repeats: 3), output, "task.log");
        var verdicts = new List<CrashVerdict>();
        for (var i = 0; i < 6; i++)
        {
            verdicts.Add(reporter.Unhandled(Thrown(ReadTasks)));
            clock.Now += TimeSpan.FromMinutes(1);
        }
        Assert.Equal([CrashVerdict.FirstSeen, CrashVerdict.Seen, CrashVerdict.Repeating, CrashVerdict.Muted,
            CrashVerdict.Muted, CrashVerdict.Muted], verdicts);
        Assert.Equal(6, output.Log.Count(l => l.Contains("unhandled (dispatcher), still running")));
        Assert.Equal(["Something went wrong", "Something keeps going wrong"], output.Balloons.Select(b => b.Title));
    }

    [Fact]
    public void Only_a_repeating_error_stops_a_timer()
    {
        var clock = new Clock();
        var output = new Output();
        var reporter = new ErrorReporter(new CrashGuard(clock, burst: 1, repeats: 3), output, "task.log");
        // A muted error (muted by the UI path) doesn't stop the timer on its first failure there.
        for (var i = 0; i < 3; i++) { reporter.Unhandled(Thrown(MeetingTick)); clock.Now += TimeSpan.FromMinutes(1); }
        Assert.False(reporter.TimerFailed("Meeting prompts", Thrown(MeetingTick)));
        // A burst (fatal on the UI thread) doesn't stop it either.
        Assert.False(reporter.TimerFailed("Ritual reminders", Thrown(ClickHandler)));
        Assert.False(reporter.TimerFailed("Ritual reminders", new OutOfMemoryException()));
        Assert.All(output.Balloons, b => Assert.DoesNotContain("stopped", b.Title));

        for (var i = 0; i < 2; i++)
        {
            clock.Now += TimeSpan.FromMinutes(1);
            Assert.False(reporter.TimerFailed("Ritual reminders", Thrown(ClickHandler)));
        }
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.True(reporter.TimerFailed("Ritual reminders", Thrown(ClickHandler)));
        Assert.Equal("Ritual reminders stopped", output.Balloons[^1].Title);
    }
}
