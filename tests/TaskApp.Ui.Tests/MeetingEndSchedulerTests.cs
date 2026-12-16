using TaskApp.Core;
using TaskApp.Ui.Meetings;

namespace TaskApp.Ui.Tests;

public class MeetingEndSchedulerTests
{
    private static readonly DateTimeOffset Day = new(2026, 12, 10, 0, 0, 0, TimeSpan.FromHours(1));

    private static DateTimeOffset At(int hour, int minute = 0) => Day.AddHours(hour).AddMinutes(minute);

    private static CalendarMeeting M(string id, int startHour, int endHour, int endMinute = 0, string subject = "Roadmap sync") =>
        new(id, subject, At(startHour), At(endHour, endMinute));

    [Fact]
    public void Prompts_two_minutes_after_the_end_once()
    {
        var s = new MeetingEndScheduler();
        var meetings = new[] { M("a", 9, 10) };
        Assert.Null(s.Tick(meetings, At(10, 1), inFocus: false));
        var ended = s.Tick(meetings, At(10, 2), inFocus: false);
        Assert.Equal(new MeetingEnded("a", "Roadmap sync", At(10)), ended);
        Assert.Equal("Any actions from Roadmap sync?", ended!.Prompt);
        Assert.Null(s.Tick(meetings, At(10, 3), inFocus: false));
    }

    [Fact]
    public void Meetings_that_ended_long_ago_do_not_prompt()
    {
        // App started (or laptop woke) at 11:00: the 9–10 meeting is past its window.
        Assert.Null(new MeetingEndScheduler().Tick([M("a", 9, 10)], At(11), inFocus: false));
    }

    [Fact]
    public void Late_check_inside_window_still_prompts() =>
        Assert.NotNull(new MeetingEndScheduler().Tick([M("a", 9, 10)], At(10, 16), inFocus: false));

    public static TheoryData<CalendarMeeting, string> Skipped => new()
    {
        { M("x", 9, 10) with { AllDay = true }, "all-day" },
        { M("x", 9, 10) with { Cancelled = true }, "cancelled" },
        { M("x", 9, 10) with { Attendance = MeetingAttendance.Declined }, "declined" },
        { M("x", 9, 10) with { ShowAs = MeetingBusy.Free }, "shown as free" },
        { M("x", 9, 10) with { HasAttendees = false }, "no attendees" },
        { M("x", 9, 9, endMinute: 0) with { Start = At(9, 51) }, "shorter than 10 minutes" },
    };

    [Theory]
    [MemberData(nameof(Skipped))]
    public void Skip_rules(CalendarMeeting meeting, string reason)
    {
        Assert.Equal(reason, MeetingEndScheduler.SkipReason(meeting));
        Assert.Null(new MeetingEndScheduler().Tick([meeting], meeting.End.AddMinutes(3), inFocus: false));
    }

    [Theory]
    [InlineData(MeetingAttendance.Accepted, MeetingBusy.Busy)]
    [InlineData(MeetingAttendance.Organizer, MeetingBusy.Busy)]
    [InlineData(MeetingAttendance.NotResponded, MeetingBusy.OutOfOffice)]
    [InlineData(MeetingAttendance.Accepted, MeetingBusy.WorkingElsewhere)]
    public void Prompts_for_meetings_the_owner_attends(MeetingAttendance attendance, MeetingBusy showAs)
    {
        var meeting = M("a", 9, 10) with { Attendance = attendance, ShowAs = showAs };
        Assert.Null(MeetingEndScheduler.SkipReason(meeting));
        var ended = new MeetingEndScheduler().Tick([meeting], At(10, 2), inFocus: false);
        Assert.NotNull(ended);
        Assert.False(ended!.Tentative);
        Assert.Equal("Any actions from Roadmap sync?", ended.Prompt);
    }

    [Theory]
    [InlineData(MeetingAttendance.Tentative, MeetingBusy.Busy)]
    [InlineData(MeetingAttendance.Accepted, MeetingBusy.Tentative)]
    [InlineData(MeetingAttendance.Tentative, MeetingBusy.Tentative)]
    public void Tentative_meetings_prompt_asking_if_owner_attended(MeetingAttendance attendance, MeetingBusy showAs)
    {
        var meeting = M("a", 9, 10) with { Attendance = attendance, ShowAs = showAs };
        Assert.Null(MeetingEndScheduler.SkipReason(meeting));
        var ended = new MeetingEndScheduler().Tick([meeting], At(10, 2), inFocus: false);
        Assert.Equal(new MeetingEnded("a", "Roadmap sync", At(10), Tentative: true), ended);
        Assert.Equal("Did you attend Roadmap sync? Any actions?", ended!.Prompt);
    }

    [Fact]
    public void Exactly_ten_minutes_counts() =>
        Assert.Null(MeetingEndScheduler.SkipReason(M("a", 9, 9) with { End = At(9, 10) }));

    [Fact]
    public void Focus_session_postpones_due_meetings_until_focus_stops()
    {
        var s = new MeetingEndScheduler();
        var meetings = new[] { M("a", 9, 10) };
        Assert.Null(s.Tick(meetings, At(10, 2), inFocus: true));
        Assert.Equal("a", s.Tick(meetings, At(10, 5), inFocus: false)?.MeetingId);
        Assert.Null(s.Tick(meetings, At(10, 6), inFocus: false));
    }

    [Fact]
    public void Focus_session_postpones_past_window_even_when_calendar_no_longer_returns_meeting()
    {
        var s = new MeetingEndScheduler();
        var meeting = M("a", 9, 10);
        Assert.Null(s.Tick([meeting], At(10, 2), inFocus: true));

        // 25 minutes later: past the 17-minute window, so EndedMeetingsAsync no longer returns it.
        Assert.Equal("a", s.Tick([], At(10, 27), inFocus: false)?.MeetingId);
        Assert.Null(s.Tick([], At(10, 28), inFocus: false));
    }

    [Fact]
    public void Postponed_meeting_expires_after_max_postpone()
    {
        var s = new MeetingEndScheduler();
        var meeting = M("a", 9, 10);
        Assert.Null(s.Tick([meeting], At(10, 2), inFocus: true));
        Assert.Null(s.Tick([], meeting.End + MeetingEndScheduler.MaxPostpone, inFocus: false));
    }

    [Fact]
    public void Multiple_due_meetings_prompt_in_chronological_order()
    {
        var s = new MeetingEndScheduler();
        var a = M("a", 9, 10);
        var b = M("b", 9, 10) with { Start = At(9, 30) };
        var c = M("c", 10, 10, 10) with { Start = At(10) };

        // Unsorted input: must return earliest End, then earliest Start.
        Assert.Equal("a", s.Tick([c, b, a], At(10, 13), inFocus: false)?.MeetingId);
        Assert.Equal("b", s.Tick([], At(10, 13), inFocus: false)?.MeetingId);
        Assert.Equal("c", s.Tick([], At(10, 13), inFocus: false)?.MeetingId);
        Assert.Null(s.Tick([c, b, a], At(10, 14), inFocus: false));
    }

    [Fact]
    public void Consecutive_meetings_each_prompt_in_turn()
    {
        var s = new MeetingEndScheduler();
        var meetings = new[] { M("a", 9, 10), M("b", 10, 11) };
        Assert.Equal("a", s.Tick(meetings, At(10, 2), inFocus: false)?.MeetingId);
        Assert.Equal("b", s.Tick(meetings, At(11, 2), inFocus: false)?.MeetingId);
    }

    [Fact]
    public void Skipped_meeting_does_not_hide_a_valid_one_due_at_the_same_time()
    {
        var meetings = new[] { M("a", 9, 10), M("b", 9, 10, 5) with { Attendance = MeetingAttendance.Declined } };
        Assert.Equal("a", new MeetingEndScheduler().Tick(meetings, At(10, 8), inFocus: false)?.MeetingId);
    }

    [Theory]
    [InlineData("  ", "your meeting")]
    [InlineData("Design\r\nreview ", "Design review")]
    public void Subject_is_tidied(string subject, string expected) =>
        Assert.Equal(expected, new MeetingEndScheduler().Tick([M("a", 9, 10, subject: subject)], At(10, 2), false)?.Subject);

    [Fact]
    public void Long_subject_is_cut() =>
        Assert.Equal(80, new MeetingEndScheduler().Tick([M("a", 9, 10, subject: new string('x', 200))], At(10, 2), false)!.Subject.Length);

    [Fact]
    public void Recurring_occurrences_with_distinct_ids_each_prompt()
    {
        var s = new MeetingEndScheduler();
        Assert.NotNull(s.Tick([M("standup@20261210T090000Z", 9, 10)], At(10, 2), false));
        var tomorrow = new CalendarMeeting("standup@20261211T090000Z", "Roadmap sync", At(9).AddDays(1), At(10).AddDays(1));
        Assert.NotNull(s.Tick([tomorrow], At(10, 2).AddDays(1), false));
    }

    [Fact]
    public void MarkHandled_prevents_Tick_from_prompting_after_scheduled_end()
    {
        var s = new MeetingEndScheduler();
        var meeting = M("a", 9, 10);
        // Prompted early at 09:45: handled through the normal end + delay + window.
        s.MarkHandled(meeting.Id, meeting.End + s.Delay + s.Window);

        Assert.Null(s.Tick([meeting], At(10, 2), inFocus: false));
        Assert.Null(s.Tick([meeting], At(10, 10), inFocus: false));
        Assert.Null(s.Tick([meeting], At(10, 17), inFocus: false));
    }

    [Fact]
    public void ToEnded_formats_subject_and_preserves_tentative()
    {
        var tentative = M("t", 9, 10, subject: "  Design\r\nreview  ") with { Attendance = MeetingAttendance.Tentative };
        var ended = MeetingEndScheduler.ToEnded(tentative);
        Assert.Equal(new MeetingEnded("t", "Design review", At(10), Tentative: true), ended);
        Assert.Equal("Did you attend Design review? Any actions?", ended.Prompt);

        var untitled = M("u", 9, 10, subject: "   ") with { ShowAs = MeetingBusy.Tentative };
        var endedUntitled = MeetingEndScheduler.ToEnded(untitled);
        Assert.Equal("your meeting", endedUntitled.Subject);
        Assert.True(endedUntitled.Tentative);
    }
}

public class MeetingEndWatcherTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly DateTimeOffset End = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
    private static readonly CalendarMeeting Planning = new("p", "Planning", End.AddHours(-1), End);

    [Fact]
    public async Task A_solo_block_never_prompts_even_when_it_is_the_latest_to_end()
    {
        // The calendar now returns focus blocks (busy time); the prompt must still skip them and ask about the real meeting.
        var focus = new CalendarMeeting("f", "Focus block", End.AddHours(-1), End.AddMinutes(-1), HasAttendees: false);
        var clock = new Clock(End.AddMinutes(2));
        var shown = new List<string>();
        var w = new MeetingEndWatcher(_ => Task.FromResult<IReadOnlyList<CalendarMeeting>>([Planning, focus]), () => false, () => true, clock,
            show: m => { shown.Add(m.MeetingId); return Task.FromResult(true); });
        var seen = new List<MeetingEnded>();
        w.MeetingEnded += seen.Add;
        await w.CheckAsync(CancellationToken.None);
        Assert.Equal(["p"], seen.Select(e => e.MeetingId));
        Assert.Equal(["p"], shown);

        var onlyFocus = new MeetingEndWatcher(_ => Task.FromResult<IReadOnlyList<CalendarMeeting>>([focus]), () => false, () => true, clock,
            show: m => { Assert.Fail("a solo block must not prompt"); return Task.FromResult(true); });
        onlyFocus.MeetingEnded += _ => Assert.Fail("a solo block must not prompt");
        await onlyFocus.CheckAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Raises_meeting_ended()
    {
        var clock = new Clock(End.AddMinutes(2));
        var w = new MeetingEndWatcher(_ => Task.FromResult<IReadOnlyList<CalendarMeeting>>([Planning]), () => false, () => true, clock);
        var seen = new List<MeetingEnded>();
        w.MeetingEnded += seen.Add;
        await w.CheckAsync(CancellationToken.None);
        await w.CheckAsync(CancellationToken.None);
        Assert.Equal(["p"], seen.Select(e => e.MeetingId));
    }

    [Fact]
    public async Task Disabled_does_not_read()
    {
        var reads = 0;
        var w = new MeetingEndWatcher(_ => { reads++; return Task.FromResult<IReadOnlyList<CalendarMeeting>>([Planning]); },
            () => false, () => false, new Clock(End.AddMinutes(2)));
        await w.CheckAsync(CancellationToken.None);
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task Read_failure_is_kept_and_retried()
    {
        var fail = true;
        var w = new MeetingEndWatcher(_ => fail
                ? throw new InvalidOperationException("Outlook is not running")
                : Task.FromResult<IReadOnlyList<CalendarMeeting>>([Planning]),
            () => false, () => true, new Clock(End.AddMinutes(2)));
        MeetingEnded? seen = null;
        w.MeetingEnded += e => seen = e;
        await w.CheckAsync(CancellationToken.None);
        Assert.Equal("Outlook is not running", w.LastError);
        fail = false;
        await w.CheckAsync(CancellationToken.None);
        Assert.Null(w.LastError);
        Assert.Equal("p", seen?.MeetingId);
    }

    [Fact]
    public async Task After_a_restart_a_meeting_with_a_task_is_not_asked_again()
    {
        // First run: the owner adds an action from the meeting.
        var store = TaskStore.InMemory();
        var core = new CoreGateway(new TaskService(store, new CoreOptions(), TimeProvider.System));
        var clock = new Clock(End.AddMinutes(2));
        var vm = new MeetingPromptViewModel(new TaskCaptureSink(core), voice: null, clock);
        MeetingEndWatcher Watcher() => new(_ => Task.FromResult<IReadOnlyList<CalendarMeeting>>([Planning]),
            () => false, () => true, clock, alreadyAnswered: id => core.RunAsync(s => s.HasMeetingTask(id)));

        var first = Watcher();
        MeetingEnded? asked = null;
        first.MeetingEnded += e => asked = e;
        await first.CheckAsync(CancellationToken.None);
        Assert.NotNull(asked);
        await vm.ShowAsync(asked!);
        vm.Text = "Send the deck to Sam";
        await vm.AddAsync();

        // Restart a minute later: a new watcher (empty memory) inside the same window.
        clock.Now = End.AddMinutes(3);
        var second = Watcher();
        var askedAgain = false;
        second.MeetingEnded += _ => askedAgain = true;
        await second.CheckAsync(CancellationToken.None);
        Assert.False(askedAgain);
    }

    [Fact]
    public async Task Answered_check_failure_still_asks()
    {
        var w = new MeetingEndWatcher(_ => Task.FromResult<IReadOnlyList<CalendarMeeting>>([Planning]), () => false,
            () => true, new Clock(End.AddMinutes(2)),
            alreadyAnswered: _ => throw new InvalidOperationException("store closed"));
        MeetingEnded? seen = null;
        w.MeetingEnded += e => seen = e;
        await w.CheckAsync(CancellationToken.None);
        Assert.Equal("p", seen?.MeetingId);
    }

    [Fact]
    public async Task After_a_restart_a_meeting_answered_nothing_is_not_asked_again()
    {
        var dir = Directory.CreateTempSubdirectory("task-meetings-");
        try
        {
            var path = Path.Combine(dir.FullName, "meetings-asked.json");
            var clock = new Clock(End.AddMinutes(2));
            MeetingEndWatcher Watcher() => new(_ => Task.FromResult<IReadOnlyList<CalendarMeeting>>([Planning]),
                () => false, () => true, clock, alreadyAnswered: _ => Task.FromResult(false),
                asked: new MeetingsAsked(path, clock));

            var first = Watcher();
            var vm = new MeetingPromptViewModel(new TaskCaptureSink(new CoreGateway(
                new TaskService(TaskStore.InMemory(), new CoreOptions(), clock))), voice: null, clock);
            first.MeetingEnded += e => _ = vm.ShowAsync(e);
            await first.CheckAsync(CancellationToken.None);
            Assert.True(vm.IsOpen);
            vm.Dismiss(); // Nothing

            clock.Now = End.AddMinutes(3); // restart: new watcher, new file reader
            var second = Watcher();
            var askedAgain = false;
            second.MeetingEnded += _ => askedAgain = true;
            await second.CheckAsync(CancellationToken.None);
            Assert.False(askedAgain);

            // Past the window the entry is dropped on the next save; the next day's occurrence is a new id anyway.
            clock.Now = End.AddHours(1);
            Assert.False(new MeetingsAsked(path, clock).Contains(Planning.Id));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Unreadable_asked_file_still_asks()
    {
        var dir = Directory.CreateTempSubdirectory("task-meetings-");
        try
        {
            var path = Path.Combine(dir.FullName, "meetings-asked.json");
            File.WriteAllText(path, "{ not json");
            var w = new MeetingEndWatcher(_ => Task.FromResult<IReadOnlyList<CalendarMeeting>>([Planning]), () => false,
                () => true, new Clock(End.AddMinutes(2)), asked: new MeetingsAsked(path, TimeProvider.System));
            MeetingEnded? seen = null;
            w.MeetingEnded += e => seen = e;
            await w.CheckAsync(CancellationToken.None);
            Assert.Equal("p", seen?.MeetingId);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task A_refused_prompt_is_not_recorded_and_is_asked_again()
    {
        var dir = Directory.CreateTempSubdirectory("task-meetings-");
        try
        {
            var path = Path.Combine(dir.FullName, "meetings-asked.json");
            var clock = new Clock(End.AddMinutes(2));
            var inUse = true; // the owner is typing in the prompt for an earlier meeting
            var offered = 0;
            var raised = 0;
            var w = new MeetingEndWatcher(_ => Task.FromResult<IReadOnlyList<CalendarMeeting>>([Planning]), () => false,
                () => true, clock, asked: new MeetingsAsked(path, clock),
                show: _ => { offered++; return Task.FromResult(!inUse); });
            w.MeetingEnded += _ => raised++;

            await w.CheckAsync(CancellationToken.None);
            Assert.Equal((1, 0), (offered, raised));
            Assert.False(new MeetingsAsked(path, clock).Contains(Planning.Id));

            inUse = false;
            clock.Now = End.AddMinutes(3);
            await w.CheckAsync(CancellationToken.None);
            Assert.Equal((2, 1), (offered, raised));
            Assert.True(new MeetingsAsked(path, clock).Contains(Planning.Id));

            await w.CheckAsync(CancellationToken.None); // shown: not offered again
            Assert.Equal(2, offered);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task A_prompt_that_fails_to_show_is_tried_again()
    {
        var fail = true;
        var w = new MeetingEndWatcher(_ => Task.FromResult<IReadOnlyList<CalendarMeeting>>([Planning]), () => false,
            () => true, new Clock(End.AddMinutes(2)),
            show: _ => fail ? throw new InvalidOperationException("window closed") : Task.FromResult(true));
        MeetingEnded? seen = null;
        w.MeetingEnded += e => seen = e;
        await w.CheckAsync(CancellationToken.None);
        Assert.Null(seen);
        fail = false;
        await w.CheckAsync(CancellationToken.None);
        Assert.Equal("p", seen?.MeetingId);
    }

    [Fact]
    public async Task PromptNowAsync_shows_early_marks_handled_and_persists_against_later_ticks()
    {
        var dir = Directory.CreateTempSubdirectory("task-meetings-");
        try
        {
            var path = Path.Combine(dir.FullName, "meetings-asked.json");
            var clock = new Clock(End.AddMinutes(-15)); // meeting still in progress / ended early
            var shown = new List<MeetingEnded>();
            var w = new MeetingEndWatcher(_ => Task.FromResult<IReadOnlyList<CalendarMeeting>>([Planning]),
                inFocus: () => true, enabled: () => false, clock,
                asked: new MeetingsAsked(path, clock),
                show: m => { shown.Add(m); return Task.FromResult(true); });

            Assert.True(await w.PromptNowAsync(Planning));
            Assert.Equal(["p"], shown.Select(m => m.MeetingId));
            Assert.True(new MeetingsAsked(path, clock).Contains(Planning.Id));

            // After scheduled end, neither the same watcher nor a restarted watcher prompts again.
            clock.Now = End.AddMinutes(2);
            await w.CheckAsync(CancellationToken.None);
            Assert.Single(shown);

            var restarted = new MeetingEndWatcher(_ => Task.FromResult<IReadOnlyList<CalendarMeeting>>([Planning]),
                inFocus: () => false, enabled: () => true, clock,
                asked: new MeetingsAsked(path, clock),
                show: m => { shown.Add(m); return Task.FromResult(true); });
            await restarted.CheckAsync(CancellationToken.None);
            Assert.Single(shown);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task PromptNowAsync_when_refused_does_not_mark_handled_or_asked()
    {
        var dir = Directory.CreateTempSubdirectory("task-meetings-");
        try
        {
            var path = Path.Combine(dir.FullName, "meetings-asked.json");
            var clock = new Clock(End.AddMinutes(-15));
            var allow = false;
            var shown = new List<string>();
            var w = new MeetingEndWatcher(_ => Task.FromResult<IReadOnlyList<CalendarMeeting>>([Planning]),
                inFocus: () => false, enabled: () => true, clock,
                asked: new MeetingsAsked(path, clock),
                show: m => { if (!allow) return Task.FromResult(false); shown.Add(m.MeetingId); return Task.FromResult(true); });

            Assert.False(await w.PromptNowAsync(Planning));
            Assert.False(new MeetingsAsked(path, clock).Contains(Planning.Id));

            allow = true;
            clock.Now = End.AddMinutes(2);
            await w.CheckAsync(CancellationToken.None);
            Assert.Equal(["p"], shown);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Multiple_due_meetings_queue_show_in_order_on_close_and_mark_asked_only_when_shown()
    {
        var dir = Directory.CreateTempSubdirectory("task-meetings-");
        try
        {
            var path = Path.Combine(dir.FullName, "meetings-asked.json");
            var a = new CalendarMeeting("a", "First", End.AddHours(-1), End);
            var b = new CalendarMeeting("b", "Second", End.AddMinutes(-30), End); // same End, later Start
            var c = new CalendarMeeting("c", "Third", End, End.AddMinutes(10));
            var clock = new Clock(End.AddMinutes(13));
            var store = TaskStore.InMemory();
            var core = new CoreGateway(new TaskService(store, new CoreOptions(), clock));
            var vm = new MeetingPromptViewModel(new TaskCaptureSink(core), voice: null, clock);
            var asked = new MeetingsAsked(path, clock);
            var shown = new List<string>();
            var w = new MeetingEndWatcher(_ => Task.FromResult<IReadOnlyList<CalendarMeeting>>([c, b, a]),
                inFocus: () => false, enabled: () => true, clock, asked: asked, show: vm.ShowAsync);
            w.MeetingEnded += e => shown.Add(e.MeetingId);

            await w.CheckAsync(CancellationToken.None);
            Assert.Equal("a", vm.Meeting?.MeetingId);
            Assert.Equal(["a"], shown);
            Assert.True(new MeetingsAsked(path, clock).Contains("a"));
            Assert.False(new MeetingsAsked(path, clock).Contains("b"));
            Assert.False(new MeetingsAsked(path, clock).Contains("c"));

            // Saving A immediately opens B and records B in meetings-asked.json (not C yet).
            vm.Text = "Follow up from First";
            await vm.AddAsync();
            Assert.Equal("b", vm.Meeting?.MeetingId);
            Assert.Equal(["a", "b"], shown);
            Assert.True(new MeetingsAsked(path, clock).Contains("b"));
            Assert.False(new MeetingsAsked(path, clock).Contains("c"));

            // Dismissing B immediately opens C and records C.
            vm.Dismiss();
            Assert.Equal("c", vm.Meeting?.MeetingId);
            Assert.Equal(["a", "b", "c"], shown);
            Assert.True(new MeetingsAsked(path, clock).Contains("c"));

            // Dismissing C leaves the prompt closed.
            vm.Dismiss();
            Assert.False(vm.IsOpen);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task New_meeting_while_prompt_is_open_never_overwrites_and_opens_on_close()
    {
        var dir = Directory.CreateTempSubdirectory("task-meetings-");
        try
        {
            var path = Path.Combine(dir.FullName, "meetings-asked.json");
            var a = new CalendarMeeting("a", "First", End.AddHours(-1), End);
            var b = new CalendarMeeting("b", "Second", End, End.AddMinutes(10));
            IReadOnlyList<CalendarMeeting> calendar = [a];
            var clock = new Clock(End.AddMinutes(2));
            var vm = new MeetingPromptViewModel(new TaskCaptureSink(new CoreGateway(
                new TaskService(TaskStore.InMemory(), new CoreOptions(), clock))), voice: null, clock);
            var w = new MeetingEndWatcher(_ => Task.FromResult(calendar),
                inFocus: () => false, enabled: () => true, clock, asked: new MeetingsAsked(path, clock),
                show: vm.ShowAsync);

            await w.CheckAsync(CancellationToken.None);
            Assert.Equal("a", vm.Meeting?.MeetingId);

            // B becomes due while A is still open and untouched: A stays open, B is queued and not marked asked.
            calendar = [b];
            clock.Now = End.AddMinutes(12);
            await w.CheckAsync(CancellationToken.None);
            Assert.Equal("a", vm.Meeting?.MeetingId);
            Assert.False(new MeetingsAsked(path, clock).Contains("b"));

            // Even after B's normal window expires (calendar returns empty), dismissing A opens B immediately.
            calendar = [];
            clock.Now = End.AddMinutes(30);
            vm.Dismiss();
            Assert.Equal("b", vm.Meeting?.MeetingId);
            Assert.True(new MeetingsAsked(path, clock).Contains("b"));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Queued_meeting_waits_for_focus_timer_to_stop()
    {
        var dir = Directory.CreateTempSubdirectory("task-meetings-");
        try
        {
            var path = Path.Combine(dir.FullName, "meetings-asked.json");
            var a = new CalendarMeeting("a", "First", End.AddHours(-1), End);
            var b = new CalendarMeeting("b", "Second", End, End.AddMinutes(10));
            IReadOnlyList<CalendarMeeting> calendar = [a, b];
            var inFocus = false;
            var clock = new Clock(End.AddMinutes(13));
            var vm = new MeetingPromptViewModel(new TaskCaptureSink(new CoreGateway(
                new TaskService(TaskStore.InMemory(), new CoreOptions(), clock))), voice: null, clock);
            var w = new MeetingEndWatcher(_ => Task.FromResult(calendar),
                inFocus: () => inFocus, enabled: () => true, clock, asked: new MeetingsAsked(path, clock),
                show: vm.ShowAsync);

            await w.CheckAsync(CancellationToken.None);
            Assert.Equal("a", vm.Meeting?.MeetingId);

            // Focus starts before A is dismissed: B must wait until focus stops.
            inFocus = true;
            vm.Dismiss();
            Assert.False(vm.IsOpen);
            Assert.False(new MeetingsAsked(path, clock).Contains("b"));

            // Focus stops 20 minutes later (calendar no longer returns B): B now fires.
            inFocus = false;
            calendar = [];
            clock.Now = End.AddMinutes(33);
            await w.CheckAsync(CancellationToken.None);
            Assert.Equal("b", vm.Meeting?.MeetingId);
            Assert.True(new MeetingsAsked(path, clock).Contains("b"));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task PromptNowAsync_interleaving_with_CheckAsync_does_not_undo_MarkHandled()
    {
        var clock = new Clock(End.AddMinutes(2));
        var showStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishShow = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var showCalls = 0;
        var w = new MeetingEndWatcher(
            _ => Task.FromResult<IReadOnlyList<CalendarMeeting>>([Planning]),
            inFocus: () => false, enabled: () => true, clock,
            show: async _ =>
            {
                showCalls++;
                showStarted.TrySetResult();
                return await finishShow.Task;
            });

        // Start PromptNowAsync and pause inside show while it holds _gate.
        var promptNow = w.PromptNowAsync(Planning);
        await showStarted.Task;

        // Interleave CheckAsync for the same due meeting: it must wait for PromptNowAsync to finish and MarkHandled.
        var check = w.CheckAsync(CancellationToken.None);
        finishShow.SetResult(true);

        Assert.True(await promptNow);
        await check;
        Assert.Equal(1, showCalls);

        // A later CheckAsync still sees Planning as handled (MarkHandled was not undone by Forget).
        clock.Now = End.AddMinutes(3);
        await w.CheckAsync(CancellationToken.None);
        Assert.Equal(1, showCalls);
    }
}
