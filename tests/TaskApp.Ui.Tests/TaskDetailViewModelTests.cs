using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

public class TaskTimelineTests
{
    private static readonly FakeClock Clock = new(Harness.Wed10am);
    private static DateTimeOffset Local(int day, int hour, int minute) => new(2025, 12, day, hour, minute, 0, TimeSpan.FromHours(1));
    private static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("o");

    private static TaskItem Task(SourceKind kind = SourceKind.Email) => new()
    {
        Id = Guid.NewGuid(), Summary = "Send the deck", SourceKind = kind, SourceIds = ["m1"],
        CreatedAt = Harness.Wed10am, AskedAt = Harness.Wed10am, LastTouchedAt = Harness.Wed10am,
    };

    private static TaskEvent Ev(TaskEventKind kind, TaskEventCause cause = TaskEventCause.Owner, string? old = null,
        string? @new = null, long seq = 1, DateTimeOffset? at = null, DateTimeOffset? sourceAt = null, string? sourceId = null,
        string? text = null) => new()
        {
            Seq = seq, TaskId = Guid.Empty, At = at ?? Local(10, 9, 0), Kind = kind, Cause = cause, Old = old, New = @new,
            SourceAt = sourceAt, SourceId = sourceId, Text = text,
        };

    private static string TextOf(TaskEvent e, SourceKind kind = SourceKind.Email) =>
        TaskTimeline.Build(Task(kind), [e], Clock, false).Single().Text;

    [Fact]
    public void A_Copilot_task_is_never_logged_as_kept_in_triage() =>
        Assert.Equal("Added to your tasks", TextOf(Ev(TaskEventKind.State, TaskEventCause.Owner, "new", "active"), SourceKind.Copilot));

    [Fact]
    public void A_Copilot_task_sent_back_to_triage_and_then_kept_says_so()
    {
        TaskEvent[] newestFirst =
        [
            Ev(TaskEventKind.State, TaskEventCause.Owner, "new", "active", seq: 3),
            Ev(TaskEventKind.State, TaskEventCause.Undo, "active", "new", seq: 2),
            Ev(TaskEventKind.State, TaskEventCause.Owner, "new", "active", seq: 1),
        ];

        var lines = TaskTimeline.Build(Task(SourceKind.Copilot), newestFirst, Clock, false).Select(l => l.Text);

        Assert.Equal(["Kept in triage", "Undone: back to triage", "Added to your tasks"], lines);
    }

    [Fact]
    public void A_keep_after_a_flag_reopened_a_Copilot_task_is_not_its_adding()
    {
        TaskEvent[] newestFirst =
        [
            Ev(TaskEventKind.State, TaskEventCause.Owner, "new", "active", seq: 3),
            Ev(TaskEventKind.Reopened, TaskEventCause.Mail, "done", "active", seq: 2),
            Ev(TaskEventKind.State, TaskEventCause.Owner, "new", "active", seq: 1),
        ];

        var lines = TaskTimeline.Build(Task(SourceKind.Copilot), newestFirst, Clock, false).Select(l => l.Text);

        Assert.Equal(["Kept in triage", "Reopened by a new flag (was done)", "Added to your tasks"], lines);
    }

    [Theory]
    [InlineData(TaskEventKind.State, TaskEventCause.Owner, "active", "new", "Back to triage")]
    [InlineData(TaskEventKind.State, TaskEventCause.Owner, "new", "active", "Kept in triage")]
    [InlineData(TaskEventKind.State, TaskEventCause.Owner, "snoozed", "active", "Back to active")]
    [InlineData(TaskEventKind.State, TaskEventCause.Sweep, "snoozed", "active", "Woke from snooze")]
    [InlineData(TaskEventKind.State, TaskEventCause.Owner, "active", "snoozed", "Snoozed")]
    [InlineData(TaskEventKind.State, TaskEventCause.Owner, "active", "done", "Done")]
    [InlineData(TaskEventKind.State, TaskEventCause.Owner, "active", "dropped", "Dropped")]
    [InlineData(TaskEventKind.State, TaskEventCause.Owner, "active", "not_mine", "Not for me")]
    [InlineData(TaskEventKind.Reopened, TaskEventCause.Mail, "done", "active", "Reopened by a new flag (was done)")]
    [InlineData(TaskEventKind.Reopened, TaskEventCause.Mail, null, null, "Reopened by a new flag")]
    [InlineData(TaskEventKind.Effort, TaskEventCause.Owner, "medium", "large", "Effort changed from Medium to Large")]
    [InlineData(TaskEventKind.Effort, TaskEventCause.Mail, "unknown", "quick", "Effort set to Quick")]
    [InlineData(TaskEventKind.Effort, TaskEventCause.Mail, "quick", "unknown", "Effort cleared (was Quick)")]
    [InlineData(TaskEventKind.Effort, TaskEventCause.Mail, "unknown", "unknown", "Effort cleared")]
    [InlineData(TaskEventKind.Summary, TaskEventCause.Mail, "Deck", "Send the deck", "Summary changed to “Send the deck”")]
    [InlineData(TaskEventKind.Requester, TaskEventCause.Mail, "Sam", "Priya Nair", "Requester changed from Sam to Priya Nair")]
    [InlineData(TaskEventKind.Requester, TaskEventCause.Mail, null, "Priya Nair", "Requester set to Priya Nair")]
    [InlineData(TaskEventKind.Notes, TaskEventCause.Owner, null, "a note", "Note changed")]
    [InlineData(TaskEventKind.Progress, TaskEventCause.Owner, "none", "in_progress", "Status: In progress")]
    [InlineData(TaskEventKind.Progress, TaskEventCause.Owner, "none", "waiting", "Status: Waiting on someone")]
    [InlineData(TaskEventKind.Progress, TaskEventCause.Owner, "waiting", "none", "Status cleared")]
    [InlineData(TaskEventKind.Progress, TaskEventCause.Mail, "waiting", "none", "Status cleared by a new mail")]
    [InlineData(TaskEventKind.Direction, TaskEventCause.Mail, "owed", "waiting", "Now waiting for a reply")]
    [InlineData(TaskEventKind.Direction, TaskEventCause.Owner, "waiting", "owed", "Now yours to do")]
    [InlineData(TaskEventKind.Chase, TaskEventCause.Mail, null, null, "No chase planned")]
    [InlineData(TaskEventKind.Chases, TaskEventCause.Owner, "0", "1", "Chased once with no reply")]
    [InlineData(TaskEventKind.Chases, TaskEventCause.Sweep, "1", "2", "Chased 2 times with no reply")]
    [InlineData(TaskEventKind.Chases, TaskEventCause.Owner, "2", "0", "Chase count reset")]
    [InlineData(TaskEventKind.Answered, TaskEventCause.Mail, null, "2025-12-10T09:40:00.0000000+00:00", "New reply on this thread")]
    [InlineData(TaskEventKind.Answered, TaskEventCause.Owner, "2025-12-10T09:40:00.0000000+00:00", null, "Asked again; earlier reply set aside")]
    [InlineData(TaskEventKind.Replied, TaskEventCause.Mail, null, null, "You replied")]
    [InlineData(TaskEventKind.Chases, TaskEventCause.Undo, "2", "1", "Undone: chase count back to 1")]
    [InlineData(TaskEventKind.Chases, TaskEventCause.Undo, "1", "0", "Undone: chase count reset")]
    public void Each_kind_and_cause_has_its_own_words(TaskEventKind kind, TaskEventCause cause, string? old, string? @new, string expected) =>
        Assert.Equal(expected, TextOf(Ev(kind, cause, old, @new)));

    [Fact]
    public void A_chase_date_says_whether_the_owner_put_it_off_or_it_was_set_by_the_ask_or_a_comeback()
    {
        var at = Utc(Local(12, 17, 0));
        Assert.Equal("Still waiting: chase again on Fri 12 Dec", TextOf(Ev(TaskEventKind.Chase, TaskEventCause.Owner, null, at)));
        Assert.Equal("Chase again on Fri 12 Dec", TextOf(Ev(TaskEventKind.Chase, TaskEventCause.Mail, null, at)));
        Assert.Equal("Chase again on Fri 12 Dec", TextOf(Ev(TaskEventKind.Chase, TaskEventCause.Sweep, null, at)));
        Assert.Equal("Undone: chase again on Fri 12 Dec", TextOf(Ev(TaskEventKind.Chase, TaskEventCause.Undo, null, at)));
    }

    [Fact]
    public void Due_dates_say_set_moved_and_removed_in_local_days()
    {
        var (a, b) = (Utc(Local(12, 17, 0)), Utc(Local(15, 17, 0)));
        Assert.Equal("Due date set to Fri 12 Dec", TextOf(Ev(TaskEventKind.Due, TaskEventCause.Mail, null, a)));
        Assert.Equal("Due date moved from Fri 12 Dec to Mon 15 Dec", TextOf(Ev(TaskEventKind.Due, TaskEventCause.Mail, a, b)));
        Assert.Equal("Due date removed", TextOf(Ev(TaskEventKind.Due, TaskEventCause.Owner, a, null)));
    }

    [Fact]
    public void A_snooze_names_its_time_and_a_carry_over_its_day()
    {
        var until = Utc(Local(11, 9, 0));
        Assert.Equal("Snoozed until Thu 11 Dec 09:00", TextOf(Ev(TaskEventKind.Snooze, TaskEventCause.Owner, null, until)));
        Assert.Equal("Carried over to Thu 11 Dec", TextOf(Ev(TaskEventKind.Snooze, TaskEventCause.Sweep, null, until)));
    }

    [Theory]
    [InlineData(SourceKind.Email, "Created from mail", "Follow-up mail")]
    [InlineData(SourceKind.TeamsDigest, "Created from Teams", "Follow-up in Teams")]
    [InlineData(SourceKind.ManualCapture, "Created by typing it in", "Added to this task")]
    [InlineData(SourceKind.Voice, "Created from a voice note", "Added to this task")]
    [InlineData(SourceKind.Meeting, "Created from a meeting", "Added to this task")]
    [InlineData(SourceKind.ScreenCapture, "Created from a screen capture", "Added to this task")]
    [InlineData(SourceKind.Copilot, "Created from Copilot", "Added to this task")]
    public void Created_and_follow_up_lines_follow_the_task_kind_never_the_cause(SourceKind kind, string created, string followUp)
    {
        // Typed, voice, meeting and screen captures are written with cause "mail" (they come through ingest).
        Assert.Equal(created, TextOf(Ev(TaskEventKind.Created, TaskEventCause.Mail), kind));
        Assert.Equal(followUp, TextOf(Ev(TaskEventKind.SourceAdded, TaskEventCause.Mail), kind));
    }

    [Fact]
    public void An_undo_says_undone_and_keeps_the_rest()
    {
        Assert.Equal("Undone: done", TextOf(Ev(TaskEventKind.State, TaskEventCause.Undo, "active", "done")));
        Assert.Equal("Undone: status: Waiting on someone", TextOf(Ev(TaskEventKind.Progress, TaskEventCause.Undo, "none", "waiting")));
    }

    [Fact]
    public void A_comment_shows_its_text_and_can_be_deleted_system_lines_cannot()
    {
        var lines = TaskTimeline.Build(Task(), [Ev(TaskEventKind.Comment, text: "Called Sam", seq: 2), Ev(TaskEventKind.Notes, seq: 1)], Clock, false);
        Assert.Equal(("Called Sam", true, 2), (lines[0].Text, lines[0].CanDelete, (int)lines[0].Seq));
        Assert.False(lines[1].CanDelete);
    }

    [Fact]
    public void A_mail_sourced_comment_uses_source_at_gets_mail_id_and_stays_deletable()
    {
        var e = Ev(TaskEventKind.Comment, TaskEventCause.Mail, text: "Shared draft with Sam", seq: 7,
            at: Local(10, 9, 30), sourceAt: Local(9, 10, 2), sourceId: "sent-7#1");
        var line = TaskTimeline.Build(Task(), [e], Clock, true).Single();
        Assert.Equal(("Shared draft with Sam", "Yesterday 10:02", true, true, "sent-7"),
            (line.Text, line.When, line.IsComment, line.CanDelete, line.MailId));

        var noMail = TaskTimeline.Build(Task(), [e], Clock, false).Single();
        Assert.Null(noMail.MailId);

        var ownerComment = TaskTimeline.Build(Task(), [Ev(TaskEventKind.Comment, TaskEventCause.Owner, text: "Called Sam", sourceId: "sent-7")], Clock, true).Single();
        Assert.Null(ownerComment.MailId);

        var readOnlyLine = TaskTimeline.Build(Task(), [e], Clock, true, readOnly: true).Single();
        Assert.Equal((true, false, "sent-7"), (readOnlyLine.IsComment, readOnlyLine.CanDelete, readOnlyLine.MailId));
    }

    [Fact]
    public void A_replied_event_renders_as_you_replied_with_sent_time_and_mail_id()
    {
        var e = Ev(TaskEventKind.Replied, TaskEventCause.Mail, seq: 8,
            at: Local(10, 9, 30), sourceAt: Local(9, 14, 15), sourceId: "sent-8#0");

        var openable = TaskTimeline.Build(Task(), [e], Clock, canOpenMail: true).Single();
        Assert.Equal(("You replied", "Yesterday 14:15", "sent-8", true, false),
            (openable.Text, openable.When, openable.MailId, openable.HasMail, openable.IsComment));

        var cannotOpen = TaskTimeline.Build(Task(), [e], Clock, canOpenMail: false).Single();
        Assert.Equal(("You replied", "Yesterday 14:15", (string?)null, false),
            (cannotOpen.Text, cannotOpen.When, cannotOpen.MailId, cannotOpen.HasMail));

        var nonEmail = TaskTimeline.Build(Task(SourceKind.TeamsDigest), [e], Clock, canOpenMail: true).Single();
        Assert.Null(nonEmail.MailId);
    }

    [Fact]
    public void Times_are_relative_to_the_app_clock()
    {
        string When(DateTimeOffset at) => TaskText.When(at, Clock);
        Assert.Equal("Just now", When(Harness.Wed10am.AddSeconds(-20)));
        Assert.Equal("Just now", When(Harness.Wed10am.AddSeconds(40))); // a little ahead of the clock
        Assert.Equal("Today 10:03", When(Harness.Wed10am.AddMinutes(3))); // further ahead: the date, not "just now"
        Assert.Equal("12 min ago", When(Harness.Wed10am.AddMinutes(-12)));
        Assert.Equal("Today 08:30", When(Local(10, 8, 30)));
        Assert.Equal("Yesterday 10:02", When(Local(9, 10, 2)));
        Assert.Equal("Sat 10:02", When(Local(6, 10, 2)));
        Assert.Equal("Mon 1 Dec 10:02", When(Local(1, 10, 2)));
        Assert.Equal("Mon 29 Dec 2025 10:02", TaskText.When(new(2025, 12, 29, 10, 2, 0, TimeSpan.FromHours(1)), new FakeClock(new(2026, 1, 20, 10, 0, 0, TimeSpan.FromHours(1)))));
        // Moving the clock (TASK_NOW) moves every line.
        var later = new FakeClock(Harness.Wed10am.AddDays(2));
        Assert.Equal("Wed 10:02", TaskText.When(Local(10, 10, 2), later));
    }

    [Fact]
    public void A_mail_line_is_dated_by_when_the_mail_came_not_when_it_was_read()
    {
        var line = TaskTimeline.Build(Task(), [Ev(TaskEventKind.SourceAdded, TaskEventCause.Mail, at: Local(10, 9, 30), sourceAt: Local(9, 10, 2), sourceId: "m2")], Clock, true).Single();
        Assert.Equal(("Follow-up mail", "Yesterday 10:02", "m2"), (line.Text, line.When, line.MailId));
    }

    [Fact]
    public void Only_email_tasks_get_an_open_in_outlook_id_and_only_when_outlook_can_be_asked()
    {
        var e = Ev(TaskEventKind.SourceAdded, TaskEventCause.Mail, sourceId: "m2#3");
        Assert.Equal("m2", TaskTimeline.Build(Task(), [e], Clock, true).Single().MailId);
        Assert.Null(TaskTimeline.Build(Task(), [e], Clock, false).Single().MailId);
        Assert.Null(TaskTimeline.Build(Task(SourceKind.TeamsDigest), [e], Clock, true).Single().MailId);
        // A backfilled follow-up with no mail id (the unnamed chaser) has nothing to open.
        Assert.Null(TaskTimeline.Build(Task(), [Ev(TaskEventKind.SourceAdded, TaskEventCause.Backfill)], Clock, true).Single(l => !l.IsMarker).MailId);
    }

    [Fact]
    public void A_backfilled_follow_up_with_no_time_shows_no_time_a_dated_one_shows_it()
    {
        var lines = TaskTimeline.Build(Task(), [
            Ev(TaskEventKind.SourceAdded, TaskEventCause.Backfill, seq: 3, at: Local(9, 9, 0), sourceAt: Local(8, 10, 2), sourceId: "c"),
            Ev(TaskEventKind.SourceAdded, TaskEventCause.Backfill, seq: 2, at: Local(9, 9, 0), sourceId: "b"),
            Ev(TaskEventKind.Created, TaskEventCause.Backfill, seq: 1, at: Local(9, 9, 0))], Clock, false);
        var follow = lines.Where(l => l.Text.StartsWith("Follow-up")).ToList();
        Assert.Equal(["Mon 10:02", ""], follow.Select(l => l.When));
        Assert.False(follow[1].HasWhen);
    }

    [Fact]
    public void The_marker_sits_above_the_backfilled_lines_and_names_the_first_live_line()
    {
        var lines = TaskTimeline.Build(Task(), [
            Ev(TaskEventKind.State, TaskEventCause.Owner, "active", "done", seq: 5, at: Local(10, 9, 0)),
            Ev(TaskEventKind.Notes, TaskEventCause.Owner, seq: 4, at: Local(9, 15, 0)),
            Ev(TaskEventKind.Created, TaskEventCause.Backfill, seq: 1, at: Local(2, 9, 0))], Clock, false);
        Assert.Equal(["Done", "Note changed", "History starts Tue 9 Dec", "Created from mail"], lines.Select(l => l.Text));
        Assert.True(lines[2].IsMarker);
        Assert.False(lines[2].HasWhen);
    }

    [Fact]
    public void The_marker_without_any_live_line_has_no_date_and_a_live_only_history_has_no_marker()
    {
        var backfilled = TaskTimeline.Build(Task(), [Ev(TaskEventKind.Created, TaskEventCause.Backfill)], Clock, false);
        Assert.Equal([TaskTimeline.MarkerNoDate, "Created from mail"], backfilled.Select(l => l.Text));
        Assert.DoesNotContain(TaskTimeline.Build(Task(), [Ev(TaskEventKind.Created, TaskEventCause.Mail)], Clock, false), l => l.IsMarker);
    }

    [Fact]
    public void A_future_time_is_just_now_only_within_a_minute_else_it_reads_as_a_date()
    {
        var now = Clock.GetUtcNow();
        Assert.Equal("Just now", TaskText.When(now.AddSeconds(30), Clock));
        Assert.Equal("Just now", TaskText.When(now.AddSeconds(-30), Clock));
        Assert.Equal("12 min ago", TaskText.When(now.AddMinutes(-12), Clock));
        Assert.Equal("Today 12:00", TaskText.When(now.AddHours(2), Clock));
        Assert.Equal("Fri 12 Dec 12:00", TaskText.When(now.AddDays(2).AddHours(2), Clock));
        Assert.DoesNotContain("Just now", TaskText.When(now.AddDays(2), Clock));
    }

    [Fact]
    public void A_comment_with_new_lines_has_a_one_line_delete_name()
    {
        var line = new TimelineLine(1, "First line\r\n\r\n  second\tline", "Today 09:00", IsComment: true);
        Assert.Equal("Delete the comment “First line second line”", line.DeleteName);
    }

    [Fact]
    public void A_system_line_reads_with_its_time_and_a_row_names_its_buttons()
    {
        Assert.Equal("Follow-up from Sam · Tue 10:02", new TimelineLine(1, "Follow-up from Sam", "Tue 10:02").Display);
        Assert.Equal("History starts Tue 9 Dec", new TimelineLine(0, "History starts Tue 9 Dec", "", IsMarker: true).Display);
        Assert.Equal("Details for Send the deck", new TaskRow(Guid.NewGuid(), "Send the deck", "").DetailsName);
    }

    [Fact]
    public void Rail_endpoints_mark_first_and_last_for_single_multi_and_marker_timelines()
    {
        Assert.Empty(TaskTimeline.Build(Task(), [], Clock, false));

        var single = TaskTimeline.Build(Task(), [Ev(TaskEventKind.Created, TaskEventCause.Mail, seq: 1)], Clock, false).Single();
        Assert.Equal((true, true, false), (single.IsFirst, single.IsLast, single.IsHighlight));

        var multi = TaskTimeline.Build(Task(), [
            Ev(TaskEventKind.Comment, TaskEventCause.Owner, text: "Called Sam", seq: 4, at: Local(10, 9, 30)),
            Ev(TaskEventKind.Replied, TaskEventCause.Mail, seq: 3, at: Local(10, 9, 0), sourceAt: Local(10, 8, 45), sourceId: "sent-3"),
            Ev(TaskEventKind.State, TaskEventCause.Owner, "new", "active", seq: 2, at: Local(9, 15, 0)),
            Ev(TaskEventKind.Created, TaskEventCause.Backfill, seq: 1, at: Local(2, 9, 0)),
        ], Clock, true);
        // [0] comment, [1] You replied, [2] Kept in triage, [3] History starts marker, [4] Created from mail
        Assert.Equal(5, multi.Count);
        Assert.Equal([true, false, false, false, false], multi.Select(l => l.IsFirst));
        Assert.Equal([false, false, false, false, true], multi.Select(l => l.IsLast));
        Assert.Equal([true, true, false, false, false], multi.Select(l => l.IsHighlight));
        Assert.True(multi[3].IsMarker);

        var backfillOnly = TaskTimeline.Build(Task(), [Ev(TaskEventKind.Created, TaskEventCause.Backfill, seq: 1)], Clock, false);
        Assert.Equal([(true, false, false), (false, true, false)], backfillOnly.Select(l => (l.IsFirst, l.IsLast, l.IsHighlight)));
    }

    [Fact]
    public void Highlight_covers_owner_and_mail_comments_and_replies_not_system_events_or_markers()
    {
        var lines = TaskTimeline.Build(Task(), [
            Ev(TaskEventKind.Comment, TaskEventCause.Owner, text: "Owner note", seq: 5),
            Ev(TaskEventKind.Comment, TaskEventCause.Mail, text: "Auto mail note", seq: 4, sourceId: "sent-4"),
            Ev(TaskEventKind.Replied, TaskEventCause.Mail, seq: 3, sourceId: "sent-3"),
            Ev(TaskEventKind.SourceAdded, TaskEventCause.Mail, seq: 2, sourceId: "m-2"),
            Ev(TaskEventKind.Progress, TaskEventCause.Owner, "none", "in_progress", seq: 1),
        ], Clock, canOpenMail: true);

        Assert.Equal([true, true, true, false, false], lines.Select(l => l.IsHighlight));
        Assert.All(lines, l => Assert.Equal($"{l.Text} · {l.When}", l.Display));
    }

    [Fact]
    public void Then_rows_for_a_waiting_task_keep_the_status()
    {
        Assert.Equal("Asked 3 days ago · Waiting on someone", NowViewModel.ThenHint("asked 3 days ago · Waiting on someone"));
        Assert.Equal("Due in 5 days · Waiting on someone", NowViewModel.ThenHint("Due in 5 days · asked 3 days ago · Waiting on someone"));
        Assert.Equal("Asked 3 days ago", NowViewModel.ThenHint("asked 3 days ago · In progress"));
    }

    [Fact]
    public void Since_names_the_day_a_status_was_set()
    {
        var now = Clock.GetUtcNow();
        Assert.Equal("today", TaskText.Since(now, Clock));
        Assert.Equal("yesterday", TaskText.Since(now.AddDays(-1), Clock));
        Assert.Equal("Sat", TaskText.Since(now.AddDays(-4), Clock));
        Assert.Equal("1 Nov", TaskText.Since(now.AddDays(-39), Clock));
        Assert.Equal("30 Nov", TaskText.Since(now.AddHours(-24 * 10), Clock));
        Assert.Equal("14 Dec", TaskText.Since(now.AddDays(4), Clock)); // ahead of the clock: the date, not "today"
        // Across a year boundary: a week or less is a weekday, older shows the year.
        var jan = new FakeClock(new(2026, 1, 3, 10, 0, 0, TimeSpan.FromHours(1)));
        Assert.Equal("Wed", TaskText.Since(new(2025, 12, 31, 10, 0, 0, TimeSpan.FromHours(1)), jan));
        Assert.Equal("20 Dec 2025", TaskText.Since(new(2025, 12, 20, 10, 0, 0, TimeSpan.FromHours(1)), jan));
        Assert.Equal("Waiting on someone · since Tue", TaskText.Card("waiting on someone", TaskProgress.Waiting, "Tue"));
        Assert.Equal("asked today · In progress · since yesterday", TaskText.Card("asked today", TaskProgress.InProgress, "yesterday"));
    }
}

public class TaskDetailViewModelTests : IDisposable
{
    private readonly Harness _h = new();
    private TaskDetailViewModel Vm() => new(_h.Core, _h.Clock);

    public void Dispose() => _h.Dispose();

    private sealed class Opener : IMailOpener
    {
        public List<string> Opened { get; } = [];
        public Task<MailOpenResult> OpenAsync(string entryId, CancellationToken cancellationToken)
        {
            Opened.Add(entryId);
            return Task.FromResult(MailOpenResult.NotRunning);
        }
    }

    [Fact]
    public async Task Picked_day_snoozes_until_local_morning_and_can_be_undone()
    {
        var item = _h.Add("Pick a day");
        var vm = Vm();
        await vm.OpenAsync(item.Id);
        Assert.Equal(new DateOnly(2025, 12, 11), vm.FirstPickableDay);
        await vm.SnoozeToDay(new DateOnly(2025, 12, 18));
        Assert.Equal(new DateTimeOffset(2025, 12, 18, 9, 0, 0, TimeSpan.FromHours(1)), _h.Service.Get(item.Id)!.SnoozedUntil);
        await vm.UndoCommand.ExecuteAsync();
        Assert.Equal(TaskState.Active, _h.Service.Get(item.Id)!.State);
        Assert.Null(_h.Service.Get(item.Id)!.SnoozedUntil);

        await vm.DoneCommand.ExecuteAsync();
        Assert.False(vm.CanFold);
        Assert.False(vm.CanScheduleMeeting);
        Assert.False(vm.CanMore);
    }

    [Fact]
    public async Task Shows_the_task_and_its_history_newest_first()
    {
        var task = _h.Add("Send the deck", daysAgo: 1);
        _h.Service.SetProgress(task.Id, TaskProgress.Waiting);
        var vm = Vm();

        await vm.OpenAsync(task.Id);

        Assert.Equal("Send the deck", vm.Summary);
        Assert.Equal("Sam Rivers · asked 1d ago", vm.Meta);
        Assert.Equal(["Status: Waiting on someone", "Created from mail · Sam Rivers"], vm.Lines.Select(l => l.Text));
        Assert.False(vm.IsEmpty);
        Assert.Equal([TaskProgress.None, TaskProgress.InProgress, TaskProgress.Waiting], vm.StatusChoices.Select(c => c.Progress));
        Assert.Equal([TaskProgress.Waiting], vm.StatusChoices.Where(c => c.IsCurrent).Select(c => c.Progress));
    }

    [Fact]
    public async Task Done_closes_the_task_on_its_page_and_Undo_reopens_it()
    {
        var task = _h.Add("Send the deck");
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        Assert.True(vm.CanDone);
        Assert.False(vm.HasUndo);

        await vm.DoneCommand.ExecuteAsync();

        Assert.Equal(TaskState.Done, _h.Store.Get(task.Id)!.State);
        Assert.Equal("Sam Rivers · asked today", vm.Meta);
        Assert.Equal("Done", vm.ClosedLabel);
        Assert.Equal("Done", vm.Lines[0].Text);
        Assert.False(vm.CanDone);
        Assert.True(vm.HasUndo);
        Assert.Equal("Done · ", vm.UndoText);

        await vm.UndoCommand.ExecuteAsync();

        Assert.Equal(TaskState.Active, _h.Store.Get(task.Id)!.State);
        Assert.True(vm.CanDone);
        Assert.False(vm.HasUndo);
        Assert.Null(vm.Status);
    }

    [Fact]
    public async Task Undo_after_a_change_elsewhere_changes_nothing_and_says_so()
    {
        var task = _h.Add("Send the deck");
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        await vm.DoneCommand.ExecuteAsync();
        _h.Service.Drop(task.Id); // another window closed it a different way

        await vm.UndoCommand.ExecuteAsync();

        Assert.Equal(TaskState.Dropped, _h.Store.Get(task.Id)!.State);
        Assert.Equal(WaitingActions.StaleUndoText, vm.Note);
    }

    [Fact]
    public async Task Undo_puts_back_a_snoozed_task_with_its_wake_time()
    {
        var wake = Harness.Wed10am.AddDays(2);
        var task = _h.Add("Send the deck", TaskState.Snoozed);
        _h.Store.Save(_h.Store.Get(task.Id)! with { SnoozedUntil = wake });
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        Assert.True(vm.CanDone);

        await vm.DoneCommand.ExecuteAsync();
        Assert.Equal(TaskState.Done, _h.Store.Get(task.Id)!.State);
        await vm.UndoCommand.ExecuteAsync();

        var back = _h.Store.Get(task.Id)!;
        Assert.Equal((TaskState.Snoozed, (DateTimeOffset?)wake), (back.State, back.SnoozedUntil));
        Assert.Null(back.ClosedAt);
    }

    [Fact]
    public async Task Undo_puts_back_an_in_progress_task_with_its_status()
    {
        var task = _h.Add("Send the deck");
        _h.Service.SetProgress(task.Id, TaskProgress.InProgress);
        var vm = Vm();
        await vm.OpenAsync(task.Id);

        await vm.DoneCommand.ExecuteAsync();
        await vm.UndoCommand.ExecuteAsync();

        var back = _h.Store.Get(task.Id)!;
        Assert.Equal((TaskState.Active, TaskProgress.InProgress), (back.State, back.Progress));
        Assert.Equal("Sam Rivers · asked today", vm.Meta);
        Assert.Equal([TaskProgress.InProgress], vm.StatusChoices.Where(c => c.IsCurrent).Select(c => c.Progress));
    }

    [Fact]
    public async Task A_second_Done_is_a_no_op()
    {
        var task = _h.Add("Send the deck");
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        await vm.DoneCommand.ExecuteAsync();
        var closed = _h.Store.Get(task.Id)!;
        var events = _h.Service.History(task.Id).Count;
        _h.Clock.Advance(TimeSpan.FromHours(1)); // a re-stamp would show

        await vm.DoneCommand.ExecuteAsync(); // the page now shows the closed task

        var after = _h.Store.Get(task.Id)!;
        Assert.Equal((closed.State, closed.ClosedAt, closed.LastTouchedAt), (after.State, after.ClosedAt, after.LastTouchedAt));
        Assert.Equal(events, _h.Service.History(task.Id).Count);
    }

    [Fact]
    public async Task Done_on_a_page_that_is_behind_leaves_a_task_closed_elsewhere_alone_and_offers_no_Undo()
    {
        var task = _h.Add("Send the deck");
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        _h.Service.Done(task.Id); // another window closed it; this page still shows it open
        var closed = _h.Store.Get(task.Id)!;
        var events = _h.Service.History(task.Id).Count;
        _h.Clock.Advance(TimeSpan.FromHours(1)); // a re-stamp would show

        await vm.DoneCommand.ExecuteAsync();

        var after = _h.Store.Get(task.Id)!;
        Assert.Equal((closed.State, closed.ClosedAt, closed.LastTouchedAt), (after.State, after.ClosedAt, after.LastTouchedAt)); // not re-stamped
        Assert.Equal(events, _h.Service.History(task.Id).Count);
        Assert.False(vm.HasUndo);
        Assert.False(vm.CanDone); // the refresh shows it closed
    }

    [Fact]
    public async Task A_closed_task_has_no_Done()
    {
        var task = _h.Add("Send the deck");
        _h.Service.Done(task.Id);
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        Assert.False(vm.CanDone);
        Assert.False(vm.DoneCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_missing_task_says_so()
    {
        var vm = Vm();
        await vm.OpenAsync(Guid.NewGuid());
        Assert.False(vm.HasTask);
        Assert.Equal(TaskDetailViewModel.GoneText, vm.Status);
        Assert.False(vm.HasError); // a quiet notice, not an error
        Assert.True(vm.HasNote);
    }

    [Fact]
    public async Task Add_is_off_for_blank_text_and_a_comment_goes_first_and_clears_the_box()
    {
        var task = _h.Add("Send the deck");
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        Assert.False(vm.AddCommentCommand.CanExecute(null));
        vm.CommentText = "   ";
        Assert.False(vm.AddCommentCommand.CanExecute(null));

        vm.CommentText = " Called Sam, deck is Friday ";
        Assert.True(vm.AddCommentCommand.CanExecute(null));
        await vm.AddCommentCommand.ExecuteAsync();

        Assert.Equal(string.Empty, vm.CommentText);
        var first = vm.Lines[0];
        Assert.Equal(("Called Sam, deck is Friday", true), (first.Text, first.IsComment));
        Assert.Equal("Just now", first.When);
        Assert.Equal(_h.Service.History(task.Id)[0].Seq, first.Seq);
    }

    [Fact]
    public async Task A_comment_can_be_added_to_a_closed_task_but_its_status_cannot_change()
    {
        var task = _h.Add("Send the deck");
        _h.Service.Done(task.Id);
        var vm = Vm();
        await vm.OpenAsync(task.Id);

        Assert.False(vm.CanSetStatus);
        Assert.False(vm.SetStatusCommand.CanExecute(null));
        Assert.Equal("Sam Rivers · asked today", vm.Meta);
        Assert.Equal("Done", vm.ClosedLabel);
        vm.CommentText = "Sent it Monday";
        await vm.AddCommentCommand.ExecuteAsync();
        Assert.Equal("Sent it Monday", vm.Lines[0].Text);
    }

    [Fact]
    public async Task A_failed_add_keeps_the_text_and_says_so()
    {
        var task = _h.Add("Send the deck");
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        vm.CommentText = "Keep me";
        _h.Clock.Broken = true;

        await vm.AddCommentCommand.ExecuteAsync();
        _h.Clock.Broken = false;

        Assert.Equal("Keep me", vm.CommentText);
        Assert.Equal(TaskDetailViewModel.CommentErrorText, vm.Status);
        Assert.DoesNotContain(vm.Lines, l => l.IsComment);
    }

    [Fact]
    public async Task Delete_removes_a_comment_for_good_and_ignores_system_lines()
    {
        var task = _h.Add("Send the deck");
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        vm.CommentText = "Oops";
        await vm.AddCommentCommand.ExecuteAsync();
        var comment = vm.Lines.Single(l => l.IsComment);

        await vm.DeleteCommentCommand.ExecuteAsync(vm.Lines.Single(l => !l.IsComment));
        Assert.Equal(2, vm.Lines.Count);
        await vm.DeleteCommentCommand.ExecuteAsync(comment);

        Assert.DoesNotContain(vm.Lines, l => l.IsComment);
        Assert.DoesNotContain(_h.Service.History(task.Id), e => e.Kind == TaskEventKind.Comment);
    }

    [Fact]
    public async Task Setting_the_status_calls_core_and_the_ticked_choice_clears_it()
    {
        var task = _h.Add("Send the deck");
        var vm = Vm();
        await vm.OpenAsync(task.Id);

        await vm.SetStatusCommand.ExecuteAsync(vm.StatusChoices.Single(c => c.Progress == TaskProgress.InProgress));
        Assert.Equal(TaskProgress.InProgress, _h.Service.Get(task.Id)!.Progress);
        Assert.Equal("Sam Rivers · asked today", vm.Meta);
        Assert.Equal("Status: In progress", vm.Lines[0].Text);
        Assert.Equal([TaskProgress.InProgress], vm.StatusChoices.Where(c => c.IsCurrent).Select(c => c.Progress));

        var lines = vm.Lines.Count;
        await vm.SetStatusCommand.ExecuteAsync(vm.StatusChoices.Single(c => c.IsCurrent)); // the ticked chip does nothing
        Assert.Equal((TaskProgress.InProgress, lines), (_h.Service.Get(task.Id)!.Progress, vm.Lines.Count));

        await vm.SetStatusCommand.ExecuteAsync(vm.StatusChoices.Single(c => c.Progress == TaskProgress.None)); // "No status" clears
        Assert.Equal(TaskProgress.None, _h.Service.Get(task.Id)!.Progress);
        Assert.Equal("Status cleared", vm.Lines[0].Text);

        await vm.SetStatusCommand.ExecuteAsync(vm.StatusChoices.Single(c => c.Progress == TaskProgress.Waiting));
        await vm.SetStatusCommand.ExecuteAsync(vm.StatusChoices.Single(c => c.Progress == TaskProgress.None));
        Assert.Equal(TaskProgress.None, _h.Service.Get(task.Id)!.Progress);
    }

    [Fact]
    public async Task Open_in_outlook_asks_the_opener_and_a_miss_shows_a_quiet_line()
    {
        var task = _h.Add("Send the deck", sourceId: "m1");
        var vm = Vm();
        var opener = new Opener();
        vm.UseMailOpener(opener);
        await vm.OpenAsync(task.Id);

        var mail = vm.Lines.Single(l => l.HasMail);
        await vm.OpenInOutlookCommand.ExecuteAsync(mail);

        Assert.Equal(["m1"], opener.Opened);
        Assert.Equal("Outlook isn't running.", vm.Status);
    }

    [Fact]
    public async Task Without_an_opener_no_line_has_a_mail_button()
    {
        var task = _h.Add("Send the deck", sourceId: "m1");
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        Assert.DoesNotContain(vm.Lines, l => l.HasMail);
    }

    [Fact]
    public async Task Opening_another_task_clears_the_box_and_lines()
    {
        var (a, b) = (_h.Add("One"), _h.Add("Two"));
        var vm = Vm();
        await vm.OpenAsync(a.Id);
        vm.CommentText = "draft";
        await vm.OpenAsync(b.Id);
        Assert.Equal(("Two", string.Empty), (vm.Summary, vm.CommentText));
    }

    [Fact]
    public async Task An_unsaved_update_is_kept_per_task_and_never_shown_on_another()
    {
        var (a, b) = (_h.Add("One"), _h.Add("Two"));
        var vm = Vm();
        await vm.OpenAsync(a.Id);
        vm.CommentText = "half of one";
        await vm.OpenAsync(b.Id);
        Assert.Equal(string.Empty, vm.CommentText);
        vm.CommentText = "half of two";

        await vm.OpenAsync(a.Id);
        Assert.Equal(("One", "half of one", true), (vm.Summary, vm.CommentText, vm.HasComment));
        await vm.OpenAsync(b.Id);
        Assert.Equal("half of two", vm.CommentText);
    }

    [Fact]
    public async Task An_added_or_cleared_update_does_not_come_back()
    {
        var (a, b) = (_h.Add("One"), _h.Add("Two"));
        var vm = Vm();
        await vm.OpenAsync(a.Id);
        vm.CommentText = "added";
        await vm.AddCommentCommand.ExecuteAsync();
        await vm.OpenAsync(b.Id);
        vm.CommentText = "cleared";
        vm.CommentText = string.Empty; // Esc
        await vm.OpenAsync(a.Id);
        Assert.Equal(string.Empty, vm.CommentText);
        await vm.OpenAsync(b.Id);
        Assert.Equal(string.Empty, vm.CommentText);
    }

    [Fact]
    public async Task A_save_that_ends_on_another_page_drops_only_its_own_draft()
    {
        var (a, b) = (_h.Add("One"), _h.Add("Two"));
        var vm = Vm();
        await vm.OpenAsync(b.Id);
        vm.CommentText = "same words";
        await vm.OpenAsync(a.Id);
        Task? opening = null;
        _h.Core.Changed += () => opening ??= vm.OpenAsync(b.Id); // before the save's caller continues

        vm.CommentText = "same words";
        await vm.AddCommentCommand.ExecuteAsync();
        await opening!;
        Assert.Equal((b.Id, "same words"), (vm.TaskId, vm.CommentText));
        await vm.OpenAsync(a.Id);
        Assert.Equal(string.Empty, vm.CommentText);
        Assert.Single(vm.Lines, l => l.IsComment);
    }

    [Fact]
    public async Task The_cards_say_asked_n_days_ago_next_to_the_status_never_waiting_twice()
    {
        Assert.Equal("from Sam · asked 3 days ago · Waiting on someone",
            TaskText.Card("from Sam · waiting 3 days · waiting on someone", TaskProgress.Waiting));
        Assert.Equal("asked 1 day ago · In progress", TaskText.Card("waiting 1 day", TaskProgress.InProgress));
        Assert.Equal("Snoozed until Mon 15 Dec · Waiting on someone", TaskText.Card("Snoozed until Mon 15 Dec", TaskProgress.Waiting));
        Assert.Equal("asked today", TaskText.Card("asked today", TaskProgress.None));

        var task = _h.Add("Send the deck", daysAgo: 3);
        _h.Service.SetProgress(task.Id, TaskProgress.Waiting);
        var now = new NowViewModel(_h.Core, _h.Clock);
        await now.RefreshAsync();
        Assert.Contains("asked 3d ago · Waiting on someone", now.Explanation);
        Assert.DoesNotContain("waiting 3", now.Explanation);

        var all = new AllTasksViewModel(_h.Core);
        await all.OpenAsync();
        Assert.Empty(all.Rows); // a task marked Waiting on someone lives in the "Waiting on" section
        Assert.Contains("asked 3d ago · Waiting on someone", all.OwnWaitingRows.Single().Explanation);
    }

    [Fact]
    public async Task Now_sets_the_status_from_its_menu_with_undo_and_opens_the_detail()
    {
        var task = _h.Add("Send the deck");
        var now = new NowViewModel(_h.Core, _h.Clock);
        await now.RefreshAsync();
        Guid? opened = null;
        now.DetailRequested += id => opened = id;

        await now.SetStatusCommand.ExecuteAsync(now.StatusChoices().Single(c => c.Progress == TaskProgress.Waiting));
        Assert.Equal(TaskProgress.Waiting, _h.Service.Get(task.Id)!.Progress);
        Assert.Equal("Status: Waiting on someone", now.UndoLabel);

        await now.UndoCommand.ExecuteAsync();
        Assert.Equal(TaskProgress.None, _h.Service.Get(task.Id)!.Progress);

        await now.SetStatusCommand.ExecuteAsync(now.StatusChoices().Single(c => c.Progress == TaskProgress.InProgress));
        Assert.Contains("In progress", now.Explanation);
        await now.SetStatusCommand.ExecuteAsync(now.StatusChoices().Single(c => c.IsCurrent)); // the ticked one does nothing
        Assert.Equal(TaskProgress.InProgress, _h.Service.Get(task.Id)!.Progress);
        await now.SetStatusCommand.ExecuteAsync(now.StatusChoices().Single(c => c.Progress == TaskProgress.None));
        Assert.Equal(TaskProgress.None, _h.Service.Get(task.Id)!.Progress);

        await now.OpenDetailCommand.ExecuteAsync();
        Assert.Equal(task.Id, opened);
    }

    [Fact]
    public async Task All_tasks_rows_open_the_detail_open_or_closed()
    {
        var open = _h.Add("Open one");
        var closed = _h.Add("Closed one");
        _h.Service.Done(closed.Id);
        var all = new AllTasksViewModel(_h.Core);
        var opened = new List<Guid>();
        all.DetailRequested += opened.Add;
        await all.OpenAsync();
        await all.SetHistoryAsync(true);

        await all.OpenDetailCommand.ExecuteAsync(all.Rows.Single());
        await all.OpenDetailCommand.ExecuteAsync(all.HistoryRows.Single());

        Assert.Equal([open.Id, closed.Id], opened);
    }

    [Fact]
    public async Task A_late_save_does_not_pull_the_page_back_to_the_first_task()
    {
        var (a, b) = (_h.Add("One"), _h.Add("Two"));
        var vm = Vm();
        await vm.OpenAsync(a.Id);
        vm.CommentText = "for one";
        await vm.AddCommentCommand.ExecuteAsync();
        var oldComment = vm.Lines.First(l => l.IsComment);

        // Core announces the change before the save's caller continues; the page is on task two by then.
        Task? opening = null;
        void Switch() { opening ??= vm.OpenAsync(b.Id); }
        _h.Core.Changed += Switch;

        vm.CommentText = "more for one";
        await vm.AddCommentCommand.ExecuteAsync();
        await opening!;
        Assert.Equal((b.Id, "Two"), (vm.TaskId, vm.Summary));
        Assert.DoesNotContain(vm.Lines, l => l.IsComment);

        opening = null;
        await vm.OpenAsync(a.Id);
        await vm.SetStatusCommand.ExecuteAsync(vm.StatusChoices.Single(c => c.Progress == TaskProgress.Waiting));
        await opening!;
        Assert.Equal(b.Id, vm.TaskId);
        Assert.Equal("Two", vm.Summary);

        opening = null;
        await vm.OpenAsync(a.Id);
        await vm.DeleteCommentCommand.ExecuteAsync(oldComment);
        await opening!;
        Assert.Equal(b.Id, vm.TaskId);
        Assert.False(vm.HasStatus);
        _h.Core.Changed -= Switch;
    }

    [Fact]
    public async Task A_failed_first_load_can_be_retried_and_a_good_load_ends_the_error()
    {
        var task = _h.Add("Send the deck");
        var vm = Vm();
        _h.Clock.Broken = true;
        await vm.OpenAsync(task.Id);
        _h.Clock.Broken = false;

        Assert.Equal(NowViewModel.LoadErrorText, vm.Status);
        Assert.True(vm.HasError);
        Assert.True(vm.CanRetry);
        Assert.True(vm.RetryCommand.CanExecute(null));

        await vm.RetryCommand.ExecuteAsync();

        Assert.Equal("Send the deck", vm.Summary);
        Assert.False(vm.HasStatus);
        Assert.False(vm.CanRetry);
    }

    [Fact]
    public async Task A_load_error_after_the_first_load_clears_on_the_next_good_refresh()
    {
        var task = _h.Add("Send the deck");
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        _h.Clock.Broken = true;
        await vm.RefreshAsync();
        _h.Clock.Broken = false;
        Assert.Equal(NowViewModel.LoadErrorText, vm.Status);
        Assert.False(vm.CanRetry); // the page is still showing the task

        await vm.RefreshAsync();
        Assert.False(vm.HasStatus);
    }

    [Fact]
    public async Task Undo_puts_a_deleted_comment_back_with_its_text_time_and_place()
    {
        var task = _h.Add("Send the deck");
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        foreach (var text in new[] { "First", "Second", "Third" })
        {
            vm.CommentText = text;
            await vm.AddCommentCommand.ExecuteAsync();
            _h.Clock.Advance(TimeSpan.FromMinutes(1));
        }
        _h.Clock.Advance(TimeSpan.FromDays(1)); // put back with its own time, not today's
        await vm.OpenAsync(task.Id);
        var before = vm.Lines.ToList();
        var stored = _h.Service.History(task.Id);

        await vm.DeleteCommentCommand.ExecuteAsync(vm.Lines.Single(l => l.Text == "Second"));
        Assert.True(vm.HasDeletedComment);
        Assert.DoesNotContain(vm.Lines, l => l.Text == "Second");

        await vm.RestoreCommentCommand.ExecuteAsync();

        Assert.False(vm.HasDeletedComment);
        Assert.Equal(before, vm.Lines);
        Assert.Equal(stored, _h.Service.History(task.Id));
    }

    [Fact]
    public async Task Deleting_a_comment_and_Done_each_keep_their_own_Undo()
    {
        var task = _h.Add("Send the deck");
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        vm.CommentText = "Oops";
        await vm.AddCommentCommand.ExecuteAsync();
        await vm.DoneCommand.ExecuteAsync();

        await vm.DeleteCommentCommand.ExecuteAsync(vm.Lines.Single(l => l.IsComment));
        Assert.True(vm.HasUndo);
        Assert.True(vm.HasDeletedComment);

        await vm.UndoCommand.ExecuteAsync();
        Assert.True(vm.HasDeletedComment);
        await vm.RestoreCommentCommand.ExecuteAsync();
        Assert.Contains(vm.Lines, l => l.Text == "Oops");
        Assert.True(vm.CanDone);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("add")]
    [InlineData("back")]
    [InlineData("open")]
    public async Task The_comment_Undo_ends_with_the_next_delete_an_added_update_or_leaving(string how)
    {
        var task = _h.Add("Send the deck");
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        foreach (var text in new[] { "First", "Second" })
        {
            vm.CommentText = text;
            await vm.AddCommentCommand.ExecuteAsync();
        }
        await vm.DeleteCommentCommand.ExecuteAsync(vm.Lines.Single(l => l.Text == "First"));

        if (how == "delete") await vm.DeleteCommentCommand.ExecuteAsync(vm.Lines.Single(l => l.Text == "Second"));
        if (how == "add")
        {
            vm.CommentText = "Third";
            await vm.AddCommentCommand.ExecuteAsync();
        }
        if (how == "back") await vm.CloseCommand.ExecuteAsync();
        if (how == "open") await vm.OpenAsync(task.Id);

        Assert.Equal(how == "delete", vm.HasDeletedComment);
        if (how != "delete") return;
        await vm.RestoreCommentCommand.ExecuteAsync();
        Assert.Contains(vm.Lines, l => l.Text == "Second"); // the last one deleted, not the first
        Assert.DoesNotContain(vm.Lines, l => l.Text == "First");
    }

    [Fact]
    public async Task A_failed_Add_keeps_the_comment_Undo()
    {
        var task = _h.Add("Send the deck");
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        vm.CommentText = "Sam says Friday";
        await vm.AddCommentCommand.ExecuteAsync();
        await vm.DeleteCommentCommand.ExecuteAsync(vm.Lines.Single(l => l.IsComment));

        vm.CommentText = "And Monday";
        _h.Clock.Broken = true;
        await vm.AddCommentCommand.ExecuteAsync();
        _h.Clock.Broken = false;

        Assert.Equal(TaskDetailViewModel.CommentErrorText, vm.Error);
        Assert.True(vm.HasDeletedComment);
        await vm.RestoreCommentCommand.ExecuteAsync();
        Assert.Contains(vm.Lines, l => l.Text == "Sam says Friday");
    }

    [Fact]
    public async Task Deleting_a_comment_that_is_already_gone_says_so_quietly()
    {
        var task = _h.Add("Send the deck");
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        vm.CommentText = "Oops";
        await vm.AddCommentCommand.ExecuteAsync();
        var comment = vm.Lines.Single(l => l.IsComment);

        await vm.DeleteCommentCommand.ExecuteAsync(comment);
        Assert.False(vm.HasStatus);
        await vm.OpenAsync(task.Id); // the first delete's Undo is gone
        await vm.DeleteCommentCommand.ExecuteAsync(comment);
        Assert.False(vm.HasDeletedComment);

        Assert.Equal(TaskDetailViewModel.CommentGoneText, vm.Status);
        Assert.False(vm.HasError);
        Assert.True(vm.HasNote);
    }

    [Fact]
    public async Task Begin_edit_puts_one_own_comment_in_edit_mode_and_Save_rewrites_it()
    {
        var task = _h.Add("Send the deck");
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        vm.CommentText = "Sam says Friday";
        await vm.AddCommentCommand.ExecuteAsync();
        vm.CommentText = "Venue booked";
        await vm.AddCommentCommand.ExecuteAsync();
        var system = vm.Lines.First(l => !l.IsComment);
        var friday = vm.Lines.Single(l => l.Text == "Sam says Friday");
        Assert.True(friday.CanEdit);
        Assert.False(system.CanEdit);

        await vm.BeginEditCommentCommand.ExecuteAsync(system); // system lines never edit
        Assert.False(vm.IsEditingComment);

        await vm.BeginEditCommentCommand.ExecuteAsync(friday);
        Assert.Equal(friday.Seq, vm.EditingCommentSeq);
        Assert.Equal("Sam says Friday", vm.EditingCommentText);
        Assert.Equal(friday.Seq, vm.Lines.Single(l => l.IsEditing).Seq);

        vm.EditingCommentText = "   ";
        Assert.False(vm.SaveEditCommentCommand.CanExecute(null));
        vm.EditingCommentText = "Sam says Monday";
        Assert.True(vm.SaveEditCommentCommand.CanExecute(null));
        await vm.SaveEditCommentCommand.ExecuteAsync();

        Assert.False(vm.IsEditingComment);
        Assert.Null(vm.EditingCommentSeq);
        Assert.DoesNotContain(vm.Lines, l => l.IsEditing);
        Assert.Contains(vm.Lines, l => l.Seq == friday.Seq && l.Text == "Sam says Monday");
        Assert.Contains(vm.Lines, l => l.Text == "Venue booked");
        Assert.Equal("Sam says Monday", _h.Service.History(task.Id).Single(e => e.Seq == friday.Seq).Text);
        Assert.False(vm.HasStatus);
    }

    [Fact]
    public async Task Cancel_edit_or_opening_another_task_leaves_edit_mode_without_saving()
    {
        var task = _h.Add("Send the deck");
        var other = _h.Add("Book the venue");
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        vm.CommentText = "Sam says Friday";
        await vm.AddCommentCommand.ExecuteAsync();
        var comment = vm.Lines.Single(l => l.IsComment);

        await vm.BeginEditCommentCommand.ExecuteAsync(comment);
        vm.EditingCommentText = "Changed my mind";
        await vm.CancelEditCommentCommand.ExecuteAsync();

        Assert.False(vm.IsEditingComment);
        Assert.Equal(string.Empty, vm.EditingCommentText);
        Assert.DoesNotContain(vm.Lines, l => l.IsEditing);
        Assert.Equal("Sam says Friday", _h.Service.History(task.Id).Single(e => e.Seq == comment.Seq).Text);

        await vm.BeginEditCommentCommand.ExecuteAsync(vm.Lines.Single(l => l.IsComment));
        Assert.True(vm.IsEditingComment);
        await vm.OpenAsync(other.Id);
        Assert.False(vm.IsEditingComment);
        await vm.OpenAsync(task.Id);
        Assert.False(vm.IsEditingComment);
        Assert.DoesNotContain(vm.Lines, l => l.IsEditing);
    }

    [Fact]
    public async Task Editing_a_comment_deleted_elsewhere_says_so_and_leaves_edit_mode()
    {
        var task = _h.Add("Send the deck");
        var vm = Vm();
        await vm.OpenAsync(task.Id);
        vm.CommentText = "Sam says Friday";
        await vm.AddCommentCommand.ExecuteAsync();
        var comment = vm.Lines.Single(l => l.IsComment);
        await vm.BeginEditCommentCommand.ExecuteAsync(comment);
        vm.EditingCommentText = "Sam says Monday";

        _h.Service.DeleteComment(task.Id, comment.Seq); // another window
        await vm.SaveEditCommentCommand.ExecuteAsync();

        Assert.False(vm.IsEditingComment);
        Assert.Equal(TaskDetailViewModel.CommentGoneText, vm.Status);
        Assert.DoesNotContain(vm.Lines, l => l.IsComment);
    }

    [Fact]
    public async Task The_now_card_says_since_when_the_status_was_set()
    {
        var task = _h.Add("Send the deck", daysAgo: 3);
        _h.Service.SetProgress(task.Id, TaskProgress.Waiting);
        _h.Clock.Advance(TimeSpan.FromDays(2));
        var now = new NowViewModel(_h.Core, _h.Clock);
        await now.RefreshAsync();
        Assert.Contains("Waiting on someone · since Wed", now.Explanation);

        _h.Clock.Advance(TimeSpan.FromDays(-1));
        await now.RefreshAsync();
        Assert.Contains("Waiting on someone · since yesterday", now.Explanation);
    }

    [Fact]
    public async Task Since_ignores_an_undo_and_names_the_day_the_status_was_really_set()
    {
        var task = _h.Add("Send the deck", daysAgo: 3);
        var waiting = _h.Service.SetProgress(task.Id, TaskProgress.Waiting); // Wed 10:00 in the harness clock
        var before = _h.Service.Get(task.Id)!;
        _h.Clock.Advance(TimeSpan.FromDays(2));
        _h.Service.Done(task.Id);
        _h.Service.Restore(before); // Undo: writes a fresh status line dated now
        Assert.Equal(TaskEventCause.Undo, _h.Service.History(task.Id).First(e => e.Kind == TaskEventKind.Progress).Cause);

        var now = new NowViewModel(_h.Core, _h.Clock);
        await now.RefreshAsync();
        Assert.Contains("Waiting on someone · since Wed", now.Explanation);
        Assert.DoesNotContain("since today", now.Explanation);
        Assert.NotNull(waiting);
    }

    [Fact]
    public async Task Task_following_done_shows_folded_earlier_history_read_only_and_back_returns()
    {
        // Harness.Wed10am is 2025-12-10 10:00+01:00; close the earlier task on 3 Dec 2025.
        var dec3 = new DateTimeOffset(2025, 12, 3, 14, 0, 0, TimeSpan.FromHours(1));
        _h.Clock.Advance(dec3.AddHours(-2) - Harness.Wed10am);
        var oldMsg = new SourceMessage("m-old", SourceKind.Email, "Sam Rivers", "sam@example.test", ["me@example.test"], [],
            "Q1 draft", "Send Q1 draft", dec3.AddHours(-2), "conv-1");
        var oldAsk = new ExtractedAsk("m-old", true, "Send Q1 draft", "Sam Rivers", null, Effort.Quick, 0.9);
        var earlier = _h.Service.Ingest(oldMsg, oldAsk).Task!;
        _h.Clock.Advance(TimeSpan.FromHours(1));
        _h.Service.AddComment(earlier.Id, "Sent draft v1");
        _h.Clock.Advance(TimeSpan.FromHours(1));
        _h.Service.Done(earlier.Id);

        _h.Clock.Advance(Harness.Wed10am - dec3);
        var newMsg = new SourceMessage("m-new", SourceKind.Email, "Sam Rivers", "sam@example.test", ["me@example.test"], [],
            "Re: Q1 draft", "Also send Q2", Harness.Wed10am, "conv-1");
        var newAsk = new ExtractedAsk("m-new", true, "Send Q2 draft", "Sam Rivers", null, Effort.Quick, 0.9);
        var current = _h.Service.Ingest(newMsg, newAsk).Task!;
        Assert.Equal(earlier.Id, current.FollowsTaskId);

        var closedCount = 0;
        var vm = new TaskDetailViewModel(_h.Core, _h.Clock);
        vm.Closed += () => closedCount++;
        await vm.OpenAsync(current.Id);

        Assert.True(vm.HasEarlier);
        Assert.False(vm.EarlierExpanded);
        Assert.Equal("Earlier: done 3 Dec", vm.EarlierTitle);
        Assert.Equal("Send Q1 draft", vm.EarlierSummary);
        Assert.Contains(vm.EarlierLines, l => l.Text == "Done");
        var earlierComment = Assert.Single(vm.EarlierLines, l => l.IsComment && l.Text == "Sent draft v1");
        Assert.False(earlierComment.CanDelete);

        // Read-only: attempting to delete an earlier task's comment does nothing.
        await vm.DeleteCommentCommand.ExecuteAsync(earlierComment);
        Assert.Contains(_h.Service.History(earlier.Id), e => e.Kind == TaskEventKind.Comment && e.Text == "Sent draft v1");

        // Opening the earlier task navigates there; Back returns to the new task without closing the page.
        await vm.OpenEarlierCommand.ExecuteAsync(null);
        Assert.Equal(earlier.Id, vm.TaskId);
        Assert.True(vm.CanGoBack);
        Assert.False(vm.HasEarlier);
        Assert.Equal(0, closedCount);

        await vm.CloseCommand.ExecuteAsync(null);
        Assert.Equal(current.Id, vm.TaskId);
        Assert.False(vm.CanGoBack);
        Assert.True(vm.HasEarlier);
        Assert.Equal(0, closedCount);

        // Second Back leaves the page.
        await vm.CloseCommand.ExecuteAsync(null);
        Assert.Equal(1, closedCount);
    }

    [Fact]
    public async Task ListMeta_DetailMeta_and_preview_headers_follow_unified_Part2_rules()
    {
        Assert.Equal("Due today · Sam Patel", TaskText.ListMeta("Due today · from Sam Patel · waiting 4 days", TaskProgress.None));
        Assert.Equal("Sam Patel · asked 4d ago", TaskText.ListMeta("from Sam Patel · waiting 4 days", TaskProgress.None));

        var owed = _h.Add("Send deck", daysAgo: 4, due: Harness.Wed10am);
        var vm = Vm();
        await vm.OpenAsync(owed.Id);
        Assert.Equal("Due today · Sam Rivers · asked 4d ago", vm.Meta);

        var waiting = new TaskItem
        {
            Id = Guid.NewGuid(),
            Direction = TaskDirection.Waiting,
            Summary = "Confirm dates",
            Requester = "Pat Lee",
            SourceKind = SourceKind.Email,
            SourceIds = ["sent-1"],
            State = TaskState.Active,
            CreatedAt = Harness.Wed10am.AddDays(-2),
            AskedAt = Harness.Wed10am.AddDays(-2),
            LastTouchedAt = Harness.Wed10am.AddDays(-2),
            DueAt = Harness.Wed10am,
        };
        _h.Store.Save(waiting);
        await vm.OpenAsync(waiting.Id);
        Assert.Equal("Due today · waiting on Pat Lee · asked 2d ago", vm.Meta);
        Assert.True(vm.ShowWaitingPill);
        Assert.Equal("Waiting", vm.WaitingPillLabel);
    }
}
