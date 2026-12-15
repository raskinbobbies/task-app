using System.Runtime.CompilerServices;
using TaskApp.Core;
using TaskApp.Pipeline;
using TaskApp.Ui.Sync;
using TaskApp.Ui.Testing;

namespace TaskApp.Ui.Tests;

/// <summary>
/// Waiting on others in the running pipeline (docs/SENT-ITEMS.md, F7): with <see cref="CoreOptions.TrackWaiting"/> on,
/// <see cref="PipelineHost"/> sends sent mail to the model and the mail source's reads to
/// <see cref="TaskService.NoteIncoming"/>; off, both are registered as before.
/// </summary>
public sealed class WaitingPipelineTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 3, 4, 9, 0, 0, TimeSpan.Zero);
    private const string Owner = "alex@example.test";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "taskapp-waiting-" + Guid.NewGuid().ToString("N"));
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Start);
    private readonly ListSource _mail = new();
    private readonly ListSource _sent = new();
    private readonly SentAsks _model = new();
    private CoreGateway _core = null!;
    private PipelineHost _host = null!;
    private InboxStore _inbox = null!;
    private int _changes;
    private volatile bool _gateClosed; // the guard's gate, as the Outlook sources report it
    private readonly HashSet<string> _flagged = []; // flagged sent mail, as the To-Do read hands it to the sent source

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        _store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private async Task BuildAsync(bool waiting, bool replies = false, bool startAtNow = false, DateTimeOffset? lastPoll = null, Action? started = null)
    {
        var options = new CoreOptions { OwnerAddresses = [Owner], TrackWaiting = waiting, OfferDoneOnReply = replies };
        _core = new CoreGateway(new TaskService(_store, options, _clock));
        _core.Changed += () => Interlocked.Increment(ref _changes);
        _inbox = InboxStore.Open(Path.Combine(_dir, "pipeline.db"));
        if (lastPoll is { } last) _inbox.AdvanceWatermark(PipelineHost.SentSource, last); // where the previous run's last poll got to
        _host = new PipelineHost(_core, _inbox,
            [new PipelineSource(PipelineHost.MailSource, _mail, TimeSpan.FromMinutes(5))], new AllowPolicy(),
            new RulePreFilter(new TaskApp.Extraction.Filtering.RuleMessageFilter()), clock: _clock,
            sent: new PipelineSource(PipelineHost.SentSource, _sent, TimeSpan.FromMinutes(5),
                Report: () => _gateClosed ? new SourceReport(SourceState.Blocked, "Outlook's guard") : null,
                IsFlagged: m => _flagged.Contains(m.SourceId)),
            replies: new SentReplies(_core, replies, startWaitingAtNow: startAtNow, waitingStarted: started));
        await _host.LoadModelAsync(() => _model);
        await _host.PollNowAsync(PipelineHost.SentSource); // the first read: Sent Items starts here
    }

    private static SourceMessage SentMail(string id, DateTimeOffset at, string? fromAddress = Owner, string body = "Sam, could you send the deck?",
        string? from = null) =>
        new(id, SourceKind.Sent, from ?? (fromAddress is null ? "" : "Alex Rivera"), fromAddress,
            fromAddress is null && from is null ? [] : ["Sam Rivers <sam@example.test>"], [], "Quarterly deck", body, at, "conv-1");

    /// <summary>What the Sent Items source gives while the guard's gate is closed: no sender, recipients or body.</summary>
    private static SourceMessage Unguarded(string id, DateTimeOffset at) =>
        new(id, SourceKind.Sent, "", null, [], [], "Quarterly deck", "", at, "conv-1");

    private static SourceMessage Incoming(string id, DateTimeOffset at) =>
        new(id, SourceKind.Email, "Sam Rivers", "sam@example.test", [Owner], [], "RE: Quarterly deck",
            "Here is the deck, thanks", at, "conv-1");

    private async Task DrainAsync()
    {
        while (await _host.Pipeline.ProcessNextAsync() == StepResult.Processed) { }
    }

    [Fact]
    public async Task On_a_sent_ask_makes_a_waiting_task_and_the_reply_from_the_person_marks_it_answered()
    {
        await BuildAsync(waiting: true);
        _sent.Messages.Add(SentMail("sent-1", Start.AddMinutes(5)));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _host.PollNowAsync(PipelineHost.SentSource);
        await DrainAsync();

        var task = Assert.Single(_store.All(TaskDirection.Waiting));
        Assert.Equal(("Sam Rivers", TaskState.Active), (task.Requester, task.State));
        Assert.Empty(_core.Service.TriageQueue()); // it starts Active

        _mail.Messages.Add(Incoming("in-1", Start.AddMinutes(12)));
        _clock.Advance(TimeSpan.FromMinutes(5));
        var changes = _changes;
        await _host.PollNowAsync(PipelineHost.MailSource);

        var after = _store.Get(task.Id)!;
        Assert.Equal(Start.AddMinutes(12), after.AnsweredAt);
        Assert.True(after.IsOpen);
        Assert.True(_changes > changes);
    }

    [Fact]
    public async Task With_waiting_newly_on_by_default_the_first_read_starts_at_now_not_at_the_old_last_poll()
    {
        // The old build's last Sent poll was two weeks ago; a mail sent since must not be judged in one go at start-up.
        var lastPoll = Start.AddDays(-14);
        var started = 0;
        await BuildAsync(waiting: true, startAtNow: true, lastPoll: lastPoll, started: () => started++);
        _sent.Messages.Add(SentMail("sent-old", Start.AddDays(-3)));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _host.PollNowAsync(PipelineHost.SentSource);
        await DrainAsync();

        Assert.Empty(_store.All(direction: null));
        Assert.DoesNotContain("sent-old", _model.Calls);
        Assert.True(_inbox.GetWatermark(PipelineHost.SentSource) >= Start);
        Assert.True(_inbox.GetFirstRead(PipelineHost.SentSource) >= Start); // sweeps don't reach back past it either
        Assert.Equal(1, started);

        // Mail sent after the start is read as ever.
        _sent.Messages.Add(SentMail("sent-new", Start.AddMinutes(20)));
        _clock.Advance(TimeSpan.FromMinutes(30));
        await _host.PollNowAsync(PipelineHost.SentSource);
        await DrainAsync();
        Assert.Single(_store.All(TaskDirection.Waiting));
        Assert.DoesNotContain("sent-old", _model.Calls);
    }

    [Fact]
    public async Task With_no_address_at_the_update_the_start_stays_pending_until_an_address_is_added_then_old_Sent_mail_is_not_read()
    {
        // The update: the file has no address, so tracking is not on and no start-over is due (or recorded).
        var atUpdate = new TaskApp.Ui.Settings.AppSettings { WaitingDefaultApplied = true };
        Assert.False(TaskApp.Ui.Settings.CoreSettings.WaitingNeedsStart(atUpdate));

        // Weeks later an address is added; at the next start tracking is on and the start-over is due.
        var later = atUpdate with { OwnerAddresses = [Owner] };
        Assert.True(TaskApp.Ui.Settings.CoreSettings.WaitingNeedsStart(later));
        var started = 0;
        await BuildAsync(waiting: true, startAtNow: TaskApp.Ui.Settings.CoreSettings.WaitingNeedsStart(later),
            lastPoll: Start.AddDays(-30), started: () => started++);
        _sent.Messages.Add(SentMail("sent-old", Start.AddDays(-20)));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _host.PollNowAsync(PipelineHost.SentSource);
        await DrainAsync();

        Assert.Equal(1, started);
        Assert.Empty(_store.All(direction: null));
        Assert.DoesNotContain("sent-old", _model.Calls);

        // Recorded: the next start reads on from the watermark.
        Assert.False(TaskApp.Ui.Settings.CoreSettings.WaitingNeedsStart(later with { WaitingStartedOver = true }));
        Assert.False(TaskApp.Ui.Settings.CoreSettings.WaitingNeedsStart(later with { TrackWaiting = false })); // the owner's off: not on
    }

    [Fact]
    public async Task With_waiting_already_on_at_start_Sent_Items_is_read_on_from_the_last_poll()
    {
        await BuildAsync(waiting: true, lastPoll: Start.AddDays(-14));
        _sent.Messages.Add(SentMail("sent-old", Start.AddDays(-3)));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _host.PollNowAsync(PipelineHost.SentSource);
        await DrainAsync();

        Assert.Single(_store.All(TaskDirection.Waiting)); // mail sent while Task was closed still counts
    }

    [Fact]
    public async Task On_a_sent_mail_read_without_its_sender_is_withheld_not_dropped()
    {
        await BuildAsync(waiting: true);
        _sent.Messages.Add(SentMail("sent-1", Start.AddMinutes(5), fromAddress: null, body: ""));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _host.PollNowAsync(PipelineHost.SentSource);
        await DrainAsync();

        Assert.Empty(_store.All(direction: null));
        Assert.Contains(_host.Pipeline.Failed, e => e.SourceId == "sent-1" && e.State == InboxState.Withheld);
        Assert.DoesNotContain("sent-1", _model.Calls);
    }

    [Theory]
    [InlineData("Pat Manager", null, "Sam, could you send the deck?", TaskService.NotOwnerReason)] // for a manager, address unread
    [InlineData("Jo Delegate", "jo@example.test", "Sam, could you send the deck?", TaskService.NotOwnerReason)] // a delegate
    [InlineData("Alex Rivera", Owner, "", TaskService.NoOwnTextReason)] // a plain forward, cut to nothing
    public async Task On_a_sent_mail_whose_sender_was_read_is_never_withheld_and_costs_no_inference_when_it_cannot_count(
        string from, string? fromAddress, string body, string reason)
    {
        await BuildAsync(waiting: true);
        _sent.Messages.Add(SentMail("sent-1", Start.AddMinutes(5), fromAddress, body, from));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _host.PollNowAsync(PipelineHost.SentSource);
        await DrainAsync();

        var entry = _inbox.Get("sent-1")!;
        Assert.Equal((InboxState.FilteredOut, reason), (entry.State, entry.Detail));
        Assert.DoesNotContain("sent-1", _model.Calls);
        Assert.Empty(_store.All(direction: null));
    }

    /// <summary>Worker steps until nothing is due, at most <paramref name="max"/>: a row requeued for ever would never drain.</summary>
    private async Task<int> StepsAsync(int max = 10)
    {
        var n = 0;
        while (n < max && await _host.Pipeline.ProcessNextAsync() == StepResult.Processed) n++;
        return n;
    }

    [Fact]
    public async Task On_a_flagged_sent_mail_that_is_skipped_finishes_once_and_keeps_its_flag()
    {
        await BuildAsync(waiting: true);
        _flagged.Add("sent-1");
        _sent.Messages.Add(SentMail("sent-1", Start.AddMinutes(5), "jo@example.test", from: "Jo Delegate"));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _host.PollNowAsync(PipelineHost.SentSource);

        Assert.Equal(1, await StepsAsync());
        var entry = _inbox.Get("sent-1")!;
        Assert.Equal((InboxState.FilteredOut, TaskService.NotOwnerReason, true), (entry.State, entry.Detail, entry.Flagged));

        // The next poll still finds it flagged: nothing new, so it isn't read again.
        await _host.PollNowAsync(PipelineHost.SentSource);
        Assert.Equal(0, await StepsAsync());
    }

    [Fact]
    public async Task On_a_flag_that_arrives_while_a_sent_mail_is_being_skipped_requeues_it_once()
    {
        await BuildAsync(waiting: true);
        _sent.Messages.Add(SentMail("sent-1", Start.AddMinutes(5), body: ""));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _host.PollNowAsync(PipelineHost.SentSource);
        // The worker has taken the row (unflagged) when a poll sees the flag: Changed is raised between the two.
        var raised = false;
        _host.Pipeline.Changed += (_, _) =>
        {
            if (raised) return;
            raised = true;
            _inbox.Enqueue(_sent.Messages[0], PipelineHost.SentSource, flagged: true, _clock.GetUtcNow());
        };

        Assert.Equal(2, await StepsAsync()); // skipped for its empty body, then read as flagged
        Assert.True(raised);
        Assert.Equal((InboxState.Extracted, true), (_inbox.Get("sent-1")!.State, _inbox.Get("sent-1")!.Flagged));
        Assert.Single(_store.All(TaskDirection.Waiting));
    }

    [Fact]
    public async Task Off_a_flagged_sent_row_left_from_when_waiting_was_on_finishes_once()
    {
        await BuildAsync(waiting: false, replies: true);
        _inbox.Enqueue(SentMail("sent-1", Start), PipelineHost.SentSource, flagged: true, Start);

        Assert.Equal(1, await StepsAsync());
        Assert.Equal((InboxState.FilteredOut, IngestPipeline.NotExtracted), (_inbox.Get("sent-1")!.State, _inbox.Get("sent-1")!.Detail));
    }

    /// <summary>
    /// An older build took flagged received mail for sent mail (<c>MailItem.Sent</c> is true for both) and requeued it for
    /// ever. The row clears on its next pass, and the mail source's next read makes the task it should have been.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // waiting turned off since
    public async Task A_received_mail_stuck_as_skipped_sent_mail_clears_and_becomes_a_task_when_read_as_received(bool waiting)
    {
        await BuildAsync(waiting, replies: true);
        var mail = Incoming("in-1", Start);
        _inbox.Enqueue(mail with { Kind = SourceKind.Sent }, PipelineHost.SentSource, flagged: true, Start);
        _inbox.Finish("in-1", InboxState.FilteredOut, TaskService.NotOwnerReason, 0, Start, flagged: false); // as it was left: queued again
        Assert.Equal((InboxState.Pending, true), (_inbox.Get("in-1")!.State, _inbox.Get("in-1")!.Flagged));

        Assert.Equal(1, await StepsAsync());
        Assert.Equal(InboxState.FilteredOut, _inbox.Get("in-1")!.State);

        Assert.True(_inbox.Enqueue(mail, PipelineHost.MailSource, flagged: true, _clock.GetUtcNow()));
        Assert.Equal(1, await StepsAsync());
        Assert.Equal(TaskDirection.Owed, Assert.Single(_store.All(direction: null)).Direction);

        Assert.False(_inbox.Enqueue(mail, PipelineHost.MailSource, flagged: true, _clock.GetUtcNow())); // once
        Assert.Equal(0, await StepsAsync());
    }

    private bool MailPoll(SourceMessage mail, bool sweep = false) =>
        _inbox.Enqueue(mail, PipelineHost.MailSource, flagged: true, _clock.GetUtcNow(), releaseWithheld: sweep);

    /// <summary>A flagged received mail's row as the older build left it once the stuck row cleared: skipped as not the owner's.</summary>
    private async Task SkipAsSentAsync(SourceMessage mail)
    {
        _inbox.Enqueue(mail with { Kind = SourceKind.Sent }, PipelineHost.SentSource, flagged: true, _clock.GetUtcNow());
        Assert.Equal(1, await StepsAsync());
        Assert.Equal((InboxState.FilteredOut, TaskService.NotOwnerReason), (_inbox.Get(mail.SourceId)!.State, _inbox.Get(mail.SourceId)!.Detail));
    }

    [Theory]
    [InlineData(true, false)] // the guard still hides the sender: a task from the subject
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_received_mail_withheld_as_sent_mail_becomes_a_task_when_read_as_received(bool gateClosed, bool sweep)
    {
        await BuildAsync(waiting: true);
        _inbox.Enqueue(Unguarded("in-1", Start), PipelineHost.SentSource, flagged: true, Start);
        Assert.Equal(1, await StepsAsync());
        Assert.Equal((InboxState.Withheld, false), (_inbox.Get("in-1")!.State, _inbox.Get("in-1")!.SubjectTask));

        var mail = gateClosed
            ? Incoming("in-1", Start) with { From = TaskService.UnknownSender, FromAddress = null, To = [], Body = "" }
            : Incoming("in-1", Start);
        Assert.True(MailPoll(mail, sweep));
        Assert.Equal(1, await StepsAsync());
        Assert.Equal(TaskDirection.Owed, Assert.Single(_store.All(direction: null)).Direction);

        Assert.False(MailPoll(mail)); // once
        Assert.Equal(0, await StepsAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // withheld by this build: its subject task was made, so the flag has been acted on
    public async Task A_received_mail_given_up_as_unreadable_sent_mail_is_reread_once(bool takenForSent)
    {
        await BuildAsync(waiting: true);
        _inbox.Enqueue(takenForSent ? Unguarded("in-1", Start) : Incoming("in-1", Start) with { Body = "" },
            takenForSent ? PipelineHost.SentSource : PipelineHost.MailSource, flagged: true, Start);
        Assert.Equal(1, await StepsAsync());
        Assert.Equal((InboxState.Withheld, !takenForSent), (_inbox.Get("in-1")!.State, _inbox.Get("in-1")!.SubjectTask));
        _inbox.Fail("in-1", "Gave up: still unreadable after 14 days", 0, _clock.GetUtcNow());

        Assert.Equal(takenForSent, MailPoll(Incoming("in-1", Start)));
        Assert.Equal(takenForSent ? 1 : 0, await StepsAsync());
        Assert.Equal(TaskDirection.Owed, Assert.Single(_store.All(direction: null)).Direction);

        Assert.False(MailPoll(Incoming("in-1", Start))); // once
    }

    [Fact]
    public async Task A_flagged_mail_skipped_for_another_reason_is_not_reread_under_the_same_flag()
    {
        await BuildAsync(waiting: true);
        _inbox.Enqueue(Incoming("in-1", Start), PipelineHost.MailSource, flagged: true, Start);
        _inbox.Fail("in-1", "Gave up after 5 tries: timed out", 5, Start);
        Assert.False(MailPoll(Incoming("in-1", Start)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task The_one_time_reread_leaves_a_done_task_done_but_a_new_flag_reopens_it(bool withheld, bool sweep)
    {
        await BuildAsync(waiting: true);
        var mail = Incoming("in-1", Start);
        MailPoll(mail);
        Assert.Equal(1, await StepsAsync());
        var task = Assert.Single(_store.All(direction: null));
        _core.Service.Done(task.Id);
        // The older build then saw the flag as one on sent mail.
        _inbox.Enqueue(mail, PipelineHost.MailSource, flagged: false, _clock.GetUtcNow());
        if (withheld)
        {
            _inbox.Enqueue(Unguarded("in-1", Start), PipelineHost.SentSource, flagged: true, _clock.GetUtcNow());
            Assert.Equal(1, await StepsAsync());
            Assert.Equal(InboxState.Withheld, _inbox.Get("in-1")!.State);
        }
        else await SkipAsSentAsync(mail);

        Assert.True(MailPoll(mail, sweep));
        Assert.Equal(1, await StepsAsync());
        Assert.Equal(TaskState.Done, _store.Get(task.Id)!.State);
        Assert.Single(_store.All(direction: null));

        // The owner takes the flag off and puts it back: that is a new flag.
        _inbox.Enqueue(mail, PipelineHost.MailSource, flagged: false, _clock.GetUtcNow());
        Assert.True(MailPoll(mail));
        Assert.Equal(1, await StepsAsync());
        Assert.True(_store.Get(task.Id)!.IsOpen);
    }

    [Fact]
    public async Task The_one_time_reread_of_another_mail_on_a_done_thread_still_makes_an_open_task()
    {
        await BuildAsync(waiting: true);
        MailPoll(Incoming("in-1", Start));
        Assert.Equal(1, await StepsAsync());
        _core.Service.Done(Assert.Single(_store.All(direction: null)).Id);
        var second = Incoming("in-2", Start.AddMinutes(-5)); // sent before the task was closed, never read
        await SkipAsSentAsync(second);

        Assert.True(MailPoll(second));
        Assert.Equal(1, await StepsAsync());
        Assert.Contains(_store.All(direction: null), t => t.IsOpen && t.SourceIds.Contains("in-2"));
    }

    /// <summary>
    /// Mail the owner sent for someone else, filed outside Sent Items: sent (and skipped) while the sender can be read,
    /// received while the guard hides it. However often the gate turns, it is re-read once per flag.
    /// </summary>
    [Fact]
    public async Task A_mail_that_turns_between_sent_and_received_with_the_gate_is_reread_once()
    {
        await BuildAsync(waiting: true);
        var open = SentMail("m-1", Start, fromAddress: null, from: "Pat Manager");
        var closed = Incoming("m-1", Start) with { From = TaskService.UnknownSender, FromAddress = null, To = [], Body = "" };
        _inbox.Enqueue(open, PipelineHost.SentSource, flagged: true, Start);
        Assert.Equal(1, await StepsAsync());

        var rereads = 0;
        for (var turn = 0; turn < 3; turn++)
        {
            if (MailPoll(closed)) rereads++;
            await StepsAsync();
            _inbox.Enqueue(open, PipelineHost.SentSource, flagged: true, _clock.GetUtcNow(), releaseWithheld: true); // a sweep, gate open
            await StepsAsync();
        }

        Assert.Equal(1, rereads);
        Assert.Single(_store.All(direction: null));
    }

    [Fact]
    public async Task On_sent_mail_withheld_while_the_gate_was_closed_is_read_again_when_it_opens()
    {
        await BuildAsync(waiting: true);
        _gateClosed = true;
        _sent.Messages.Add(Unguarded("sent-1", Start.AddMinutes(5)));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _host.PollNowAsync(PipelineHost.SentSource);
        await DrainAsync();
        Assert.Equal(InboxState.Withheld, _inbox.Get("sent-1")!.State);
        Assert.False(_host.Pipeline.Status.Sources.Single(s => s.Name == PipelineHost.SentSource).State.Healthy);

        // The gate opens: the next read has the sender, and the sweep after an unhealthy spell reaches back for it.
        _gateClosed = false;
        _sent.Messages[0] = SentMail("sent-1", Start.AddMinutes(5));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _host.PollNowAsync(PipelineHost.SentSource);
        await DrainAsync();

        Assert.Equal("Sam Rivers", Assert.Single(_store.All(TaskDirection.Waiting)).Requester);
    }

    [Fact]
    public async Task Off_close_on_reply_alone_has_no_guard_report_on_sent()
    {
        await BuildAsync(waiting: false, replies: true);
        _gateClosed = true;
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _host.PollNowAsync(PipelineHost.SentSource);

        Assert.True(_host.Pipeline.Status.Sources.Single(s => s.Name == PipelineHost.SentSource).State.Healthy);
    }

    [Fact]
    public async Task Off_sent_mail_is_never_queued_and_incoming_mail_never_answers_a_waiting_task()
    {
        await BuildAsync(waiting: false, replies: true); // the reply switch on, so Sent Items is read
        var waiting = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Send the deck", Requester = "Sam Rivers", RequesterAddress = "sam@example.test",
            Direction = TaskDirection.Waiting, SourceKind = SourceKind.Sent, SourceIds = ["old"], ConversationId = "conv-1",
            CreatedAt = Start, AskedAt = Start, State = TaskState.Active, LastTouchedAt = Start,
        };
        _store.Save(waiting, TaskEventCause.Mail, Start);

        _sent.Messages.Add(SentMail("sent-1", Start.AddMinutes(5)));
        _mail.Messages.Add(Incoming("in-1", Start.AddMinutes(6)));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _host.PollNowAsync(PipelineHost.SentSource);
        await _host.PollNowAsync(PipelineHost.MailSource);

        Assert.Equal(1, _host.Pipeline.Status.QueueDepth); // only the incoming mail
        Assert.Null(_store.Get(waiting.Id)!.AnsweredAt);
        Assert.Single(_store.All(direction: null));
    }

    private sealed class ListSource : IMessageSource
    {
        public List<SourceMessage> Messages { get; } = [];

        public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            foreach (var m in Messages.Where(m => m.ReceivedAt > since)) yield return m;
        }
    }

    /// <summary>Asks Sam on sent mail; finds no ask in incoming mail.</summary>
    [Fact]
    public async Task On_a_flagged_sent_mail_with_no_text_takes_the_subject_task_without_the_model()
    {
        await BuildAsync(waiting: true);
        _flagged.Add("sent-1");
        _sent.Messages.Add(SentMail("sent-1", Start.AddMinutes(5), body: ""));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _host.PollNowAsync(PipelineHost.SentSource);
        await DrainAsync();

        var task = Assert.Single(_store.All(TaskDirection.Waiting));
        Assert.Equal(("Quarterly deck", "Sam Rivers"), (task.Summary, task.Requester));
        Assert.Empty(_model.Calls);
    }

    [Fact]
    public async Task On_a_flagged_sent_mail_the_model_finds_no_ask_in_waits_on_its_To_recipient()
    {
        await BuildAsync(waiting: true);
        _model.None = true;
        _flagged.Add("sent-1");
        _sent.Messages.Add(SentMail("sent-1", Start.AddMinutes(5)));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _host.PollNowAsync(PipelineHost.SentSource);
        await DrainAsync();

        var task = Assert.Single(_store.All(TaskDirection.Waiting));
        Assert.Equal(("Quarterly deck", "Sam Rivers"), (task.Summary, task.Requester));
        Assert.Equal(["sent-1"], _model.Calls);
    }

    [Fact]
    public async Task Off_a_flagged_sent_mail_on_the_sent_source_is_never_queued()
    {
        await BuildAsync(waiting: false);
        _flagged.Add("sent-1");
        _sent.Messages.Add(SentMail("sent-1", Start.AddMinutes(5), body: ""));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _host.PollNowAsync(PipelineHost.SentSource);
        await DrainAsync();

        Assert.Empty(_store.All(direction: null));
        Assert.Empty(_model.Calls);
    }

    private sealed class SentAsks : IAskExtractor
    {
        public List<string> Calls { get; } = [];
        public bool None { get; set; }

        public Task<ExtractionResult> ExtractAsync(SourceMessage m, CancellationToken ct)
        {
            Calls.Add(m.SourceId);
            IReadOnlyList<ExtractedAsk> asks = m.Kind == SourceKind.Sent && !None
                ? [new ExtractedAsk(m.SourceId, true, "Send the quarterly deck", null, null, Effort.Medium, 0.9, "Sam")]
                : [];
            return Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.Completed, asks));
        }
    }

    private sealed class AllowPolicy : IRunPolicy
    {
        public RunDecision Evaluate() => RunDecision.Yes("test");
    }
}
