using System.Runtime.CompilerServices;
using TaskApp.Core;
using TaskApp.Pipeline;
using TaskApp.Ui.Settings;
using TaskApp.Ui.Sync;
using TaskApp.Ui.Testing;

namespace TaskApp.Ui.Tests;

/// <summary>
/// Close on reply in the running pipeline (docs/SENT-ITEMS.md, F6): the <c>sent</c> source registered by
/// <see cref="PipelineHost"/> through <see cref="SentReplies"/>, under the settings switch.
/// </summary>
public sealed class SentRepliesTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 3, 4, 9, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "taskapp-sent-" + Guid.NewGuid().ToString("N"));
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Start);
    private readonly ListSource _mail = new();
    private readonly ListSource _sentList = new();
    private CoreGateway _core = null!;
    private PipelineHost? _host;
    private SentReplies _replies = null!;
    private int _changes;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
        _store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    /// <summary>The host with the sent source (<paramref name="sent"/>, or the list) under the switch.</summary>
    private PipelineHost Build(bool switchOn, IMessageSource? sent = null, Action<SourceMessage>? own = null,
        Action<IngestPipeline, string>? resetStart = null)
    {
        _core = new CoreGateway(new TaskService(_store, new CoreOptions { OfferDoneOnReply = switchOn }, _clock));
        _core.Changed += () => Interlocked.Increment(ref _changes);
        _replies = new SentReplies(_core, switchOn, resetStart);
        return _host = new PipelineHost(_core, InboxStore.Open(Path.Combine(_dir, "pipeline.db")),
            [new PipelineSource("mail", _mail, TimeSpan.FromMinutes(5))], new AllowPolicy(),
            new RulePreFilter(new TaskApp.Extraction.Filtering.RuleMessageFilter()), clock: _clock,
            sent: new PipelineSource(PipelineHost.SentSource, sent ?? _sentList, TimeSpan.FromMinutes(5), OnRead: own),
            replies: _replies);
    }

    private static SourceMessage Ask(string id, DateTimeOffset at) =>
        new(id, SourceKind.Email, "Robin Vale", "robin@example.test", ["me@example.test"], [], "Onboarding checklist",
            "Hi, could you review the onboarding checklist by Thursday? Thanks, Robin", at, $"conv-{id}");

    private static SourceMessage Reply(string id, string conversation, DateTimeOffset at, string subject = "RE: Onboarding checklist") =>
        new(id, SourceKind.Sent, "", null, [], [], subject, "", at, conversation);

    /// <summary>Reads the ask into a task through the pipeline (the model finds the ask).</summary>
    private async Task<TaskItem> TaskFromMailAsync(string id = "m1")
    {
        _mail.Messages.Add(Ask(id, Start.AddMinutes(-30)));
        await _host!.LoadModelAsync(() => new AskEveryMail());
        await _host.PollNowAsync("mail");
        Assert.Equal(StepResult.Processed, await _host.Pipeline.ProcessNextAsync());
        return Assert.Single(_core.Service.TriageQueue());
    }

    [Fact]
    public async Task With_the_switch_on_a_reply_read_from_Sent_Items_marks_the_task_and_offers_it_without_a_model_call_or_a_queue_row()
    {
        Build(switchOn: true);
        await _host!.PollNowAsync(PipelineHost.SentSource); // the first read: Sent Items starts here, at switch-on
        var task = await TaskFromMailAsync();
        var changes = _changes;

        _clock.Advance(TimeSpan.FromMinutes(10));
        _sentList.Messages.Add(Reply("sent-1", task.ConversationId!, Start.AddMinutes(5)));
        await _host.PollNowAsync(PipelineHost.SentSource);

        var after = _core.Service.Get(task.Id)!;
        Assert.Equal((Start.AddMinutes(5), "sent-1"), (after.RepliedAt, after.ReplyId));
        Assert.True(_core.Service.ReplyOffered(after));
        Assert.Equal(TaskState.New, after.State); // nothing else changed
        Assert.True(_changes > changes); // the UI hears about it
        Assert.Equal(0, _host.Pipeline.Status.QueueDepth); // sent mail is never queued for the model
        Assert.Single(_core.Service.TriageQueue()); // and makes no task
    }

    [Fact]
    public async Task Sent_mail_never_creates_a_task_even_one_that_reads_like_an_ask()
    {
        var model = new AskEveryMail();
        Build(switchOn: true);
        await _host!.LoadModelAsync(() => model);
        await _host.PollNowAsync(PipelineHost.SentSource);

        _clock.Advance(TimeSpan.FromMinutes(10));
        _sentList.Messages.Add(Reply("sent-1", "conv-x", Start.AddMinutes(5), "Could you review the onboarding checklist by Thursday?"));
        await _host.PollNowAsync(PipelineHost.SentSource);

        Assert.Equal(StepResult.Idle, await _host.Pipeline.ProcessNextAsync());
        Assert.Empty(model.Calls);
        Assert.Empty(_core.Service.AllTasks());
        Assert.Equal((0, 0), (_host.Pipeline.Status.QueueDepth, _host.Pipeline.Status.FailedCount));
        Assert.Single(_store.OwnerRepliesIn("conv-x")); // read and kept, to match a task that comes later
    }

    [Fact]
    public async Task A_reply_read_before_its_task_exists_is_matched_when_the_task_is_made()
    {
        Build(switchOn: true);
        await _host!.PollNowAsync(PipelineHost.SentSource);
        _clock.Advance(TimeSpan.FromMinutes(10));
        _sentList.Messages.Add(Reply("sent-1", "conv-m1", Start.AddMinutes(5))); // the owner answered; the model hasn't read the ask
        await _host.PollNowAsync(PipelineHost.SentSource);

        var task = await TaskFromMailAsync();

        Assert.Equal("sent-1", _core.Service.Get(task.Id)!.ReplyId);
        Assert.True(_core.Service.ReplyOffered(_core.Service.Get(task.Id)!));
    }

    [Fact]
    public async Task The_same_item_read_again_by_the_overlap_is_kept_once()
    {
        Build(switchOn: true);
        await _host!.PollNowAsync(PipelineHost.SentSource);
        _clock.Advance(TimeSpan.FromMinutes(10));
        _sentList.Messages.Add(Reply("sent-1", "conv-1", Start.AddMinutes(5)));

        await _host.PollNowAsync(PipelineHost.SentSource);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await _host.PollNowAsync(PipelineHost.SentSource); // 10 minutes of overlap: the item comes round again

        Assert.True(_sentList.Reads >= 2); // each poll reads, and the sweep reads again
        Assert.Single(_store.OwnerRepliesIn("conv-1"));
    }

    // ---- The switch ----

    [Fact]
    public async Task With_the_switch_off_Sent_Items_is_not_read_at_all()
    {
        Build(switchOn: false);
        var task = await TaskFromMailAsync();
        _clock.Advance(TimeSpan.FromMinutes(10));
        _sentList.Messages.Add(Reply("sent-1", task.ConversationId!, Start.AddMinutes(5)));

        await _host!.PollNowAsync(PipelineHost.SentSource);

        Assert.Equal(0, _sentList.Reads);
        Assert.Null(_core.Service.Get(task.Id)!.RepliedAt);
        Assert.Empty(_store.OwnerRepliesIn(task.ConversationId!));
    }

    [Fact]
    public async Task Switching_on_starts_Sent_Items_from_now_so_mail_sent_while_it_was_off_is_never_read()
    {
        Build(switchOn: false);
        await _host!.PollNowAsync(PipelineHost.SentSource); // off: the first poll sets the watermark and reads nothing
        var task = await TaskFromMailAsync();
        _sentList.Messages.Add(Reply("sent-old", task.ConversationId!, Start.AddMinutes(5))); // sent while it was off
        _clock.Advance(TimeSpan.FromHours(1));

        await _replies.SetEnabled(true); // the owner flips the switch at 10:00
        Assert.True(_replies.Enabled);
        _core.Service.Options = new CoreOptions { OfferDoneOnReply = true }; // what ApplySettings does next
        await _host.PollNowAsync(PipelineHost.SentSource);
        Assert.Null(_core.Service.Get(task.Id)!.RepliedAt);

        _clock.Advance(TimeSpan.FromMinutes(5));
        _sentList.Messages.Add(Reply("sent-new", task.ConversationId!, Start.AddMinutes(70)));
        await _host.PollNowAsync(PipelineHost.SentSource);

        Assert.Equal("sent-new", _core.Service.Get(task.Id)!.ReplyId);
    }

    [Fact]
    public async Task A_start_over_that_fails_keeps_Sent_Items_closed_and_the_next_poll_tries_again()
    {
        var fail = false;
        Build(switchOn: false, resetStart: (p, source) => { if (fail) throw new IOException("database is locked"); p.ResetStart(source); });
        await _host!.PollNowAsync(PipelineHost.SentSource);
        var task = await TaskFromMailAsync();
        _sentList.Messages.Add(Reply("sent-old", task.ConversationId!, Start.AddMinutes(5))); // sent while it was off
        _clock.Advance(TimeSpan.FromHours(1));
        var reads = _sentList.Reads;

        fail = true;
        await _replies.SetEnabled(true); // the start-over throws
        _core.Service.Options = new CoreOptions { OfferDoneOnReply = true };
        await _host.PollNowAsync(PipelineHost.SentSource);
        Assert.True(_replies.Enabled);
        Assert.Equal(reads, _sentList.Reads); // still closed: not read from the old watermark
        Assert.Null(_core.Service.Get(task.Id)!.RepliedAt);

        fail = false; // the next poll retries it, then reads from now
        await _host.PollNowAsync(PipelineHost.SentSource);
        Assert.Null(_core.Service.Get(task.Id)!.RepliedAt); // the old reply is still skipped
        _clock.Advance(TimeSpan.FromMinutes(5));
        _sentList.Messages.Add(Reply("sent-new", task.ConversationId!, Start.AddMinutes(70)));
        await _host.PollNowAsync(PipelineHost.SentSource);
        Assert.Equal("sent-new", _core.Service.Get(task.Id)!.ReplyId);
    }

    [Fact]
    public async Task The_start_over_from_the_switch_never_opens_the_gate_only_a_poll_does_and_nothing_old_is_recorded()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var calls = 0;
        Build(switchOn: false, resetStart: (p, source) =>
        {
            p.ResetStart(source);
            if (Interlocked.Increment(ref calls) != 1) return; // the first call is the switch's, on a pool thread
            entered.Set();
            release.Wait(Patience.HangGuard); // reset done, the switch's thread has not returned yet
        });
        await _host!.PollNowAsync(PipelineHost.SentSource);
        var task = await TaskFromMailAsync();
        _clock.Advance(TimeSpan.FromHours(1));
        _sentList.Messages.Add(Reply("sent-before", task.ConversationId!, Start.AddHours(1).AddMinutes(-1))); // sent while it was off

        var switching = _replies.SetEnabled(true);
        Assert.True(entered.Wait(Patience.HangGuard));
        _core.Service.Options = new CoreOptions { OfferDoneOnReply = true };
        await _host.PollNowAsync(PipelineHost.SentSource); // a poll between the reset and the switch's thread returning
        Assert.Null(_core.Service.Get(task.Id)!.RepliedAt);
        release.Set();
        await switching;

        await _host.PollNowAsync(PipelineHost.SentSource); // the gate was opened by a poll, which read nothing: now it reads
        Assert.Null(_core.Service.Get(task.Id)!.RepliedAt);
        _clock.Advance(TimeSpan.FromMinutes(5));
        _sentList.Messages.Add(Reply("sent-after", task.ConversationId!, Start.AddHours(1).AddMinutes(4)));
        await _host.PollNowAsync(PipelineHost.SentSource);
        Assert.Equal("sent-after", _core.Service.Get(task.Id)!.ReplyId);
    }

    [Fact]
    public async Task A_poll_right_after_the_switch_goes_on_records_nothing_old_and_the_next_one_reads_new_mail()
    {
        Build(switchOn: false);
        await _host!.PollNowAsync(PipelineHost.SentSource);
        var task = await TaskFromMailAsync();
        _clock.Advance(TimeSpan.FromHours(1));
        _sentList.Messages.Add(Reply("sent-old", task.ConversationId!, Start.AddMinutes(30))); // sent while it was off
        await _replies.SetEnabled(true); // the start-over is done; the gate is still closed
        _core.Service.Options = new CoreOptions { OfferDoneOnReply = true };

        await _host.PollNowAsync(PipelineHost.SentSource); // opens the gate; its own read-from time is old, and it reads nothing
        Assert.Null(_core.Service.Get(task.Id)!.RepliedAt);

        _sentList.Messages.Add(Reply("sent-1", task.ConversationId!, Start.AddHours(1).AddMinutes(1)));
        _clock.Advance(TimeSpan.FromMinutes(5));
        await _host.PollNowAsync(PipelineHost.SentSource);
        Assert.Equal("sent-1", _core.Service.Get(task.Id)!.ReplyId);
    }

    [Fact]
    public async Task A_switch_turned_on_while_Task_was_closed_still_skips_mail_sent_before_it_started()
    {
        // settings.json said true at start, but the watermark is stale: the last run left it with the switch off, an hour ago.
        _core = new CoreGateway(new TaskService(_store, new CoreOptions { OfferDoneOnReply = true }, _clock));
        var inbox = InboxStore.Open(Path.Combine(_dir, "pipeline.db"));
        inbox.AdvanceWatermark(PipelineHost.SentSource, Start.AddHours(-1));
        _replies = new SentReplies(_core, enabled: false);
        _host = new PipelineHost(_core, inbox, [new PipelineSource("mail", _mail, TimeSpan.FromMinutes(5))], new AllowPolicy(),
            new RulePreFilter(new TaskApp.Extraction.Filtering.RuleMessageFilter()), clock: _clock,
            sent: new PipelineSource(PipelineHost.SentSource, _sentList, TimeSpan.FromMinutes(5)), replies: _replies);
        var task = await TaskFromMailAsync();
        _sentList.Messages.Add(Reply("sent-old", task.ConversationId!, Start.AddMinutes(-10))); // sent while Task was closed

        // The switch is off for a while: each poll moves the start up to now, so editing settings.json later can't expose it.
        _clock.Advance(TimeSpan.FromMinutes(20));
        await _host.PollNowAsync(PipelineHost.SentSource);
        Assert.Equal(Start.AddMinutes(20), inbox.GetWatermark(PipelineHost.SentSource));

        await _replies.SetEnabled(true);
        await _host.PollNowAsync(PipelineHost.SentSource);
        Assert.Null(_core.Service.Get(task.Id)!.RepliedAt);
    }

    [Fact]
    public async Task Switching_off_stops_reading_and_keeps_no_new_replies()
    {
        Build(switchOn: true);
        await _host!.PollNowAsync(PipelineHost.SentSource);
        await _replies.SetEnabled(false);
        _core.Service.Options = new CoreOptions { OfferDoneOnReply = false };
        _clock.Advance(TimeSpan.FromMinutes(10));
        _sentList.Messages.Add(Reply("sent-1", "conv-1", Start.AddMinutes(5)));
        var reads = _sentList.Reads;

        await _host.PollNowAsync(PipelineHost.SentSource);

        Assert.Equal(reads, _sentList.Reads); // Sent Items isn't touched
        Assert.Empty(_store.OwnerRepliesIn("conv-1"));
    }

    [Fact]
    public async Task A_switch_on_made_before_the_pipeline_exists_still_starts_over_when_it_does()
    {
        _core = new CoreGateway(new TaskService(_store, new CoreOptions { OfferDoneOnReply = true }, _clock));
        var replies = new SentReplies(_core, enabled: false);
        await replies.SetEnabled(true); // no pipeline yet: remembered

        var inbox = InboxStore.Open(Path.Combine(_dir, "pipeline.db"));
        _host = new PipelineHost(_core, inbox, [new PipelineSource("mail", _mail, TimeSpan.FromMinutes(5))], new AllowPolicy(),
            clock: _clock, sent: new PipelineSource(PipelineHost.SentSource, _sentList, TimeSpan.FromMinutes(5)), replies: replies);
        await Patience.UntilAsync(() => inbox.GetWatermark(PipelineHost.SentSource) is not null, "the Sent Items watermark"); // Attach starts over on a pool thread

        Assert.Equal(Start, inbox.GetWatermark(PipelineHost.SentSource));
    }

    // ---- Error paths: nothing is marked replied ----

    [Theory]
    [InlineData("throws")]
    [InlineData("empty and cut short")]
    public async Task When_Sent_Items_cant_be_read_nothing_is_marked_replied(string how)
    {
        // The Outlook source returns no item for a folder it couldn't read (partial, with the horizon at "since") and
        // throws when Outlook isn't there; either way the pipeline gets no item to record.
        var source = how == "throws" ? new BrokenSource() : (IMessageSource)new EmptySource();
        Build(switchOn: true, sent: source);
        var task = await TaskFromMailAsync();
        _clock.Advance(TimeSpan.FromMinutes(10));

        await _host!.PollNowAsync(PipelineHost.SentSource);

        Assert.Null(_core.Service.Get(task.Id)!.RepliedAt);
        Assert.Empty(_store.OwnerRepliesIn(task.ConversationId!));
        Assert.False(_core.Service.ReplyOffered(_core.Service.Get(task.Id)!));
        var status = _host.Pipeline.Status.Sources.Single(s => s.Name == PipelineHost.SentSource);
        Assert.Equal(how == "throws" ? SourceState.Error : SourceState.Ok, status.State);
    }

    [Fact]
    public async Task A_read_that_throws_after_the_first_poll_leaves_what_was_marked_and_marks_nothing_more()
    {
        var source = new FailsAfterFirstRead();
        Build(switchOn: true, sent: source);
        await _host!.PollNowAsync(PipelineHost.SentSource); // the first read, at switch-on
        var task = await TaskFromMailAsync();
        _clock.Advance(TimeSpan.FromMinutes(10));
        source.Messages.Add(Reply("sent-1", task.ConversationId!, Start.AddMinutes(5)));
        await _host.PollNowAsync(PipelineHost.SentSource);
        var marked = _core.Service.Get(task.Id)!;
        Assert.Equal("sent-1", marked.ReplyId);

        source.Fail = true;
        source.Messages.Add(Reply("sent-2", task.ConversationId!, Start.AddMinutes(8)));
        await _host.PollNowAsync(PipelineHost.SentSource);

        Assert.Equal("sent-1", _core.Service.Get(task.Id)!.ReplyId);
    }

    [Fact]
    public async Task The_sources_own_OnRead_still_runs_first()
    {
        var seen = new List<string>();
        Build(switchOn: true, own: m => seen.Add(m.SourceId));
        await _host!.PollNowAsync(PipelineHost.SentSource);
        _clock.Advance(TimeSpan.FromMinutes(10));
        _sentList.Messages.Add(Reply("sent-1", "conv-1", Start.AddMinutes(5)));

        await _host.PollNowAsync(PipelineHost.SentSource);

        Assert.Equal(["sent-1"], seen);
    }

    [Fact]
    public void The_sent_source_and_its_replies_go_together_and_it_must_be_named_sent()
    {
        var inbox = InboxStore.Open(Path.Combine(_dir, "pipeline.db"));
        _core = new CoreGateway(new TaskService(_store, new CoreOptions(), _clock));
        var sent = new PipelineSource(PipelineHost.SentSource, _sentList, TimeSpan.FromMinutes(5));
        try
        {
            Assert.Throws<ArgumentException>(() => new PipelineHost(_core, inbox, [], new AllowPolicy(), sent: sent));
            Assert.Throws<ArgumentException>(() => new PipelineHost(_core, inbox, [], new AllowPolicy(), replies: new SentReplies(_core, true)));
            Assert.Throws<ArgumentException>(() => new PipelineHost(_core, inbox, [], new AllowPolicy(),
                sent: sent with { Name = "mail" }, replies: new SentReplies(_core, true)));
        }
        finally { inbox.Dispose(); }
    }

    // ---- --fake-mail ----

    [Fact]
    public async Task Fake_mail_sent_json_marks_a_task_end_to_end()
    {
        var mail = new FakeMail(_dir, _clock);
        File.WriteAllText(Path.Combine(_dir, FakeMail.MailFile), $$"""
            [ { "id": "m1", "from": "Robin Vale", "fromAddress": "robin@example.test", "subject": "Onboarding checklist",
                "body": "Hi, could you review the onboarding checklist by Thursday? Thanks, Robin",
                "receivedAt": "{{Start.AddMinutes(-30):o}}", "conversationId": "conv-1" } ]
            """);
        _core = new CoreGateway(new TaskService(_store, new CoreOptions { OfferDoneOnReply = true }, _clock));
        _replies = new SentReplies(_core, true);
        _host = new PipelineHost(_core, InboxStore.Open(Path.Combine(_dir, "pipeline.db")), [mail.Source()], new AllowPolicy(),
            new RulePreFilter(new TaskApp.Extraction.Filtering.RuleMessageFilter()), clock: _clock, sent: mail.SentSource(), replies: _replies);
        await _host.LoadModelAsync(() => new AskEveryMail());
        await _host.PollNowAsync(PipelineHost.SentSource);
        await _host.PollNowAsync("mail");
        await _host.Pipeline.ProcessNextAsync();
        var task = Assert.Single(_core.Service.TriageQueue());

        _clock.Advance(TimeSpan.FromMinutes(10));
        File.WriteAllText(Path.Combine(_dir, FakeMail.SentFile), $$"""
            [ { "id": "s1", "subject": "RE: Onboarding checklist", "receivedAt": "{{Start.AddMinutes(5):o}}", "conversationId": "conv-1" } ]
            """);
        await _host.PollNowAsync(PipelineHost.SentSource);

        Assert.Equal("s1", _core.Service.Get(task.Id)!.ReplyId);
        Assert.True(_core.Service.ReplyOffered(_core.Service.Get(task.Id)!));
    }

    // ---- Settings ----

    [Fact]
    public void The_switch_is_off_by_default_and_reaches_Core_options()
    {
        Assert.False(new AppSettings().OfferDoneOnReply);
        Assert.False(CoreSettings.OptionsFor(new AppSettings()).OfferDoneOnReply);
        Assert.True(CoreSettings.OptionsFor(new AppSettings { OfferDoneOnReply = true }).OfferDoneOnReply);
        // Other options survive the change.
        Assert.Equal(8, CoreSettings.OptionsFor(new AppSettings { OfferDoneOnReply = true }, new CoreOptions { MorningHour = 8 }).MorningHour);
    }

    // ---- Doubles ----

    private sealed class ListSource : IMessageSource
    {
        public List<SourceMessage> Messages { get; } = [];
        public int Reads { get; private set; }

        public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            Reads++;
            foreach (var m in Messages.Where(m => m.ReceivedAt > since)) yield return m;
        }
    }

    /// <summary>Outlook closed: the read throws before any item.</summary>
    private sealed class BrokenSource : IMessageSource
    {
        public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            throw new InvalidOperationException("Outlook isn't running");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }

    /// <summary>A folder that couldn't be read: no items.</summary>
    private sealed class EmptySource : IMessageSource
    {
        public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield break;
        }
    }

    private sealed class FailsAfterFirstRead : IMessageSource
    {
        public List<SourceMessage> Messages { get; } = [];
        public bool Fail { get; set; }

        public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            if (Fail) throw new IOException("Sent Items read failed");
            foreach (var m in Messages.Where(m => m.ReceivedAt > since)) yield return m;
        }
    }

    /// <summary>A model that finds an ask in every mail it is given, and counts the calls.</summary>
    private sealed class AskEveryMail : TaskApp.Core.IAskExtractor
    {
        public List<string> Calls { get; } = [];

        public Task<ExtractionResult> ExtractAsync(SourceMessage m, CancellationToken ct)
        {
            Calls.Add(m.SourceId);
            return Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.Completed,
                [new ExtractedAsk(m.SourceId, true, "Review the onboarding checklist", m.From, null, Effort.Medium, 0.9)]));
        }
    }

    private sealed class AllowPolicy : IRunPolicy
    {
        public RunDecision Evaluate() => RunDecision.Yes("test");
    }
}
