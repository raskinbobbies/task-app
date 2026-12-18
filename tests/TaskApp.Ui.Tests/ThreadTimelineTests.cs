using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

/// <summary>The task's Outlook thread on the detail timeline: read live, put among the task's own lines by time.</summary>
public class ThreadTimelineTests
{
    private static readonly FakeClock Clock = new(Harness.Wed10am);
    private static DateTimeOffset Local(int day, int hour) => new(2025, 12, day, hour, 0, 0, TimeSpan.FromHours(1));

    private static TaskItem EmailTask() => new()
    {
        Id = Guid.NewGuid(), Summary = "Send the deck", SourceKind = SourceKind.Email, SourceIds = ["m1"],
        CreatedAt = Harness.Wed10am, AskedAt = Harness.Wed10am, LastTouchedAt = Harness.Wed10am,
    };

    private static TaskEvent Ev(TaskEventKind kind, long seq, DateTimeOffset at, TaskEventCause cause = TaskEventCause.Owner,
        string? sourceId = null, string? text = null) => new()
        {
            Seq = seq, TaskId = Guid.Empty, At = at, Kind = kind, Cause = cause, SourceAt = cause == TaskEventCause.Mail ? at : null,
            SourceId = sourceId, Text = text,
        };

    private static ThreadEmail Mail(string id, DateTimeOffset at, string sender = "Alex Rivera", bool sent = false, string? store = "store-1") =>
        new(id, store, sender, $"Re: Deck {id}", at, sent);

    [Fact]
    public void Thread_mails_go_between_the_task_lines_by_time_newest_first()
    {
        TaskEvent[] newestFirst =
        [
            Ev(TaskEventKind.Comment, 2, Local(9, 12), text: "Asked Priya for the numbers"),
            Ev(TaskEventKind.Created, 1, Local(8, 9), TaskEventCause.Mail, sourceId: "m1"),
        ];

        var lines = TaskTimeline.Build(EmailTask(), newestFirst, Clock, canOpenMail: true, threadEmails:
        [
            Mail("old", Local(7, 9)),
            Mail("m1", Local(8, 9)), // the task's own mail: it has its line and Open button already
            Mail("mid", Local(8, 15), sent: true),
            Mail("new", Local(9, 16)),
        ]);

        Assert.Equal(["Alex Rivera: Re: Deck new", "Asked Priya for the numbers", "You (Sent): Re: Deck mid", "Created from mail", "Alex Rivera: Re: Deck old"],
            lines.Select(l => l.Text));
        Assert.Equal([true, false, true, false, true], lines.Select(l => l.IsEmail));
        Assert.Equal([true, false, false, false, false], lines.Select(l => l.IsFirst));
        Assert.Equal([false, false, false, false, true], lines.Select(l => l.IsLast));

        var mid = lines[2];
        Assert.Equal(("mid", "store-1", TaskTimeline.SentByYou, "Re: Deck mid"), (mid.EntryId, mid.StoreId, mid.EmailSender, mid.EmailSubject));
        Assert.True(mid.HasWhen);
        Assert.False(mid.CanEdit);
        Assert.False(mid.CanDelete);
        Assert.False(mid.HasMail); // its own button, not the system line's
        Assert.False(mid.IsSystem);
        Assert.Contains("You (Sent)", mid.OpenEmailName);
    }

    [Fact]
    public void No_thread_leaves_the_timeline_as_it_was()
    {
        TaskEvent[] newestFirst = [Ev(TaskEventKind.Created, 1, Local(8, 9), TaskEventCause.Mail, sourceId: "m1")];

        var plain = TaskTimeline.Build(EmailTask(), newestFirst, Clock, canOpenMail: true);
        var empty = TaskTimeline.Build(EmailTask(), newestFirst, Clock, canOpenMail: true, threadEmails: []);

        Assert.Equal(plain, empty);
        Assert.DoesNotContain(empty, l => l.IsEmail);
    }

    [Fact]
    public void A_mail_with_no_sender_subject_or_date_still_reads_and_goes_last()
    {
        TaskEvent[] newestFirst = [Ev(TaskEventKind.Created, 1, Local(8, 9), TaskEventCause.Mail, sourceId: "m1")];

        var lines = TaskTimeline.Build(EmailTask(), newestFirst, Clock, canOpenMail: true,
            threadEmails: [new ThreadEmail("x", null, "", " ", DateTimeOffset.MinValue, false)]);

        var mail = lines[^1];
        Assert.True(mail.IsEmail);
        Assert.Equal(("Unknown sender", "(no subject)"), (mail.EmailSender, mail.EmailSubject));
        Assert.False(mail.HasWhen);
    }
}

public class TaskDetailThreadTests : IDisposable
{
    private readonly Harness _h = new();
    public void Dispose() => _h.Dispose();

    private static DateTimeOffset Local(int day, int hour) => new(2025, 12, day, hour, 0, 0, TimeSpan.FromHours(1));

    /// <summary>Answers each thread read when the test says so, and records what was opened.</summary>
    private sealed class ThreadOpener : IMailOpener
    {
        public Dictionary<string, TaskCompletionSource<IReadOnlyList<ThreadEmail>>> Reads { get; } = [];
        public Dictionary<string, CancellationToken> Tokens { get; } = [];
        public List<(string EntryId, string? StoreId)> Opened { get; } = [];
        public MailOpenResult Result { get; set; } = MailOpenResult.Opened;

        public Task<MailOpenResult> OpenAsync(string entryId, CancellationToken cancellationToken) => OpenAsync(entryId, null, cancellationToken);

        public Task<MailOpenResult> OpenAsync(string entryId, string? storeId, CancellationToken cancellationToken)
        {
            Opened.Add((entryId, storeId));
            return Task.FromResult(Result);
        }

        public Task<IReadOnlyList<ThreadEmail>> GetThreadEmailsAsync(string entryId, CancellationToken cancellationToken)
        {
            Tokens[entryId] = cancellationToken;
            var tcs = new TaskCompletionSource<IReadOnlyList<ThreadEmail>>();
            Reads[entryId] = tcs;
            return tcs.Task;
        }
    }

    private (TaskDetailViewModel Vm, ThreadOpener Opener) Vm()
    {
        var opener = new ThreadOpener();
        var vm = new TaskDetailViewModel(_h.Core, _h.Clock);
        vm.UseMailOpener(opener);
        return (vm, opener);
    }

    [Fact]
    public async Task The_page_shows_at_once_and_the_thread_mails_come_in_by_time()
    {
        var task = _h.Add("Send the deck", daysAgo: 2, sourceId: "m1"); // created Mon 8 Dec 10:00
        var (vm, opener) = Vm();

        await vm.OpenAsync(task.Id);

        Assert.Equal(["Created from mail · Sam Rivers"], vm.Lines.Select(l => l.Text)); // not held up by the read
        opener.Reads["m1"].SetResult(
        [
            new ThreadEmail("before", "store-1", "Alex Rivera", "Deck", Local(7, 9), false),
            new ThreadEmail("m1", "store-1", "Sam Rivers", "Deck", Local(8, 10), false),
            new ThreadEmail("after", "store-2", "Priya Nair", "Re: Deck", Local(9, 9), true),
        ]);
        await vm.ThreadMailsTask;

        Assert.Equal(["You (Sent): Re: Deck", "Created from mail · Sam Rivers", "Alex Rivera: Deck"], vm.Lines.Select(l => l.Text));
        Assert.True(vm.Lines[0].IsFirst);
        Assert.True(vm.Lines[^1].IsLast);
        Assert.False(vm.IsEmpty);

        await vm.RefreshAsync(); // a reload keeps the thread and reads it no second time
        Assert.Equal(3, vm.Lines.Count);
        Assert.Single(opener.Reads);
    }

    [Fact]
    public async Task Switching_task_cancels_the_stale_read_and_its_mails_never_show()
    {
        var first = _h.Add("Send the deck", sourceId: "m-first");
        var second = _h.Add("Book the room", sourceId: "m-second");
        var (vm, opener) = Vm();

        await vm.OpenAsync(first.Id);
        var stale = vm.ThreadMailsTask;
        await vm.OpenAsync(second.Id);

        Assert.True(opener.Tokens["m-first"].IsCancellationRequested);
        Assert.False(opener.Tokens["m-second"].IsCancellationRequested);
        opener.Reads["m-first"].SetResult([new ThreadEmail("stale", null, "Alex Rivera", "Deck", Harness.Wed10am, false)]);
        await stale;
        Assert.DoesNotContain(vm.Lines, l => l.IsEmail);

        opener.Reads["m-second"].SetResult([new ThreadEmail("fresh", null, "Priya Nair", "Room", Harness.Wed10am.AddHours(-1), false)]);
        await vm.ThreadMailsTask;
        Assert.Equal(["fresh"], vm.Lines.Where(l => l.IsEmail).Select(l => l.EntryId));
    }

    [Fact]
    public async Task Clearing_the_page_cancels_the_read()
    {
        var task = _h.Add("Send the deck", sourceId: "m1");
        var (vm, opener) = Vm();
        await vm.OpenAsync(task.Id);

        vm.Clear();

        Assert.True(opener.Tokens["m1"].IsCancellationRequested);
    }

    [Fact]
    public async Task A_failed_or_cancelled_read_leaves_the_timeline_quiet()
    {
        var task = _h.Add("Send the deck", sourceId: "m1");
        var (vm, opener) = Vm();
        await vm.OpenAsync(task.Id);

        opener.Reads["m1"].SetException(new InvalidOperationException("Test: Outlook went away"));
        await vm.ThreadMailsTask;

        Assert.Equal(["Created from mail · Sam Rivers"], vm.Lines.Select(l => l.Text));
        Assert.Null(vm.Error);
        Assert.False(vm.HasNote);
    }

    [Fact]
    public async Task Open_on_a_thread_mail_opens_that_exact_mail_in_its_store()
    {
        var task = _h.Add("Send the deck", daysAgo: 2, sourceId: "m1");
        var (vm, opener) = Vm();
        await vm.OpenAsync(task.Id);
        opener.Reads["m1"].SetResult(
        [
            new ThreadEmail("reply-1", "store-1", "Alex Rivera", "Re: Deck", Local(9, 9), false),
            new ThreadEmail("reply-2", "store-archive", "Priya Nair", "Re: Re: Deck", Local(9, 11), false),
        ]);
        await vm.ThreadMailsTask;

        var line = vm.Lines.Single(l => l.EntryId == "reply-1");
        await vm.OpenThreadEmailCommand.ExecuteAsync(line);
        Assert.Equal([("reply-1", (string?)"store-1")], opener.Opened);
        Assert.False(vm.HasNote);

        opener.Result = MailOpenResult.NotRunning;
        await vm.OpenThreadEmailCommand.ExecuteAsync(vm.Lines.Single(l => l.EntryId == "reply-2"));
        Assert.Equal(("reply-2", (string?)"store-archive"), opener.Opened[^1]);
        Assert.Equal("Outlook isn't running.", vm.Note);

        await vm.OpenThreadEmailCommand.ExecuteAsync(vm.Lines.Single(l => !l.IsEmail)); // a system line: nothing
        Assert.Equal(2, opener.Opened.Count);
    }

    [Fact]
    public async Task A_task_that_is_not_from_mail_reads_no_thread()
    {
        var typed = _h.Add("Call the venue", kind: SourceKind.ManualCapture);
        var (vm, opener) = Vm();

        await vm.OpenAsync(typed.Id);

        Assert.Empty(opener.Reads);
        Assert.DoesNotContain(vm.Lines, l => l.IsEmail);
    }

    [Fact]
    public async Task A_sent_task_reads_the_thread_of_the_mail_it_came_from()
    {
        var sent = _h.Add("Get the figures from Priya", kind: SourceKind.Sent, sourceId: "sent-1#to-priya");
        var (vm, opener) = Vm();

        await vm.OpenAsync(sent.Id);

        Assert.True(opener.Reads.ContainsKey("sent-1"));
    }

    [Fact]
    public async Task With_no_mail_opener_nothing_is_read()
    {
        var task = _h.Add("Send the deck", sourceId: "m1");
        var vm = new TaskDetailViewModel(_h.Core, _h.Clock);

        await vm.OpenAsync(task.Id);

        Assert.DoesNotContain(vm.Lines, l => l.IsEmail);
        await vm.ThreadMailsTask;
    }
}
