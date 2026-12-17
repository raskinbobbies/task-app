using System.Runtime.CompilerServices;
using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Pipeline;
using TaskApp.Ui.Sync;
using TaskApp.Ui.Testing;

namespace TaskApp.Ui.Tests;

public sealed class SentUpdateRunnerTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 3, 4, 9, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "taskapp-sent-upd-" + Guid.NewGuid().ToString("N"));
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Start);
    private CoreGateway _core = null!;
    private PipelineHost? _host;
    private SentUpdateRunner? _runner;
    private int _changes;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _core = new CoreGateway(new TaskService(_store, new CoreOptions
        {
            OfferDoneOnReply = true,
            OwnerAddresses = ["owner@example.test"],
        }, _clock));
        _core.Changed += () => Interlocked.Increment(ref _changes);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_runner is not null) await _runner.StopAsync();
        if (_host is not null) await _host.DisposeAsync();
        _store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private TaskItem SeedOpenEmailTask(string conversationId = "conv-1", string summary = "Send Q1 numbers", bool activate = false)
    {
        var msg = new SourceMessage($"mail-{conversationId}", SourceKind.Email, "Robin Vale", "robin@example.test",
            ["owner@example.test"], [], "Q1 numbers", "Could you send the Q1 numbers?", Start.AddMinutes(-30), conversationId);
        var ask = new ExtractedAsk(msg.SourceId, true, summary, "Robin Vale", null, Effort.Medium, 0.9);
        var task = _core.Service.Ingest(msg, ask).Task!;
        if (activate)
        {
            task = _core.Service.Keep(task.Id);
        }
        return task;
    }

    private static SourceMessage SentReply(
        string id = "sent-1",
        string conversationId = "conv-1",
        string body = "Working on the Q1 numbers now, will share tomorrow.",
        DateTimeOffset? at = null) =>
        new(id, SourceKind.Sent, "Owner", "owner@example.test", ["Sam Rivers"], [], "RE: Q1 numbers",
            body, at ?? Start.AddMinutes(5), conversationId);

    [Fact]
    public async Task Sent_reply_updates_progress_appends_timeline_comment_and_fires_Changed()
    {
        var task = SeedOpenEmailTask();
        var classifier = new StubClassifier(_ => new SentUpdateResult(
            SentUpdateOutcome.Ok, SentUpdateStatus.InProgress, "Working on Q1 numbers, sharing tomorrow"));
        _runner = new SentUpdateRunner(_core, classifier, new TogglePolicy(true));
        _runner.Start();
        var changesBefore = Volatile.Read(ref _changes);

        Assert.True(_runner.Enqueue(SentReply()));

        await Patience.UntilAsync(() => _core.Service.Get(task.Id)!.Progress == TaskProgress.InProgress, "progress updated");
        var updated = _core.Service.Get(task.Id)!;
        Assert.Equal(TaskProgress.InProgress, updated.Progress);
        var comment = Assert.Single(_core.Service.History(task.Id), e => e.Kind == TaskEventKind.Comment);
        Assert.Equal(TaskEventCause.Mail, comment.Cause);
        Assert.Equal("sent-1", comment.SourceId);
        Assert.Equal("Working on Q1 numbers, sharing tomorrow", comment.Text);
        Assert.True(Volatile.Read(ref _changes) > changesBefore);
        Assert.Equal(1, classifier.Calls);
    }

    [Fact]
    public async Task Repeat_sweep_with_same_EntryId_is_a_noop_and_does_not_call_classifier_again()
    {
        var task = SeedOpenEmailTask();
        var classifier = new StubClassifier(_ => new SentUpdateResult(
            SentUpdateOutcome.Ok, SentUpdateStatus.Waiting, "Shared draft with Sam, awaiting sign-off"));
        _runner = new SentUpdateRunner(_core, classifier, new TogglePolicy(true));
        _runner.Start();

        var sent = SentReply("sent-dup");
        Assert.True(_runner.Enqueue(sent));
        await Patience.UntilAsync(() => _store.HasSentUpdate("sent-dup"), "first sweep applied");
        Assert.Equal(1, classifier.Calls);

        // Repeat sweep enqueues the same EntryId after the first finished (wait for in-flight cleanup).
        await Patience.UntilAsync(() => _runner.Enqueue(sent), "re-enqueued duplicate");
        // Enqueue a sentinel on another conversation to prove the worker drained past the duplicate.
        var other = SeedOpenEmailTask("conv-2", "Review contract");
        Assert.True(_runner.Enqueue(SentReply("sent-other", "conv-2", "Shared contract with legal")));
        await Patience.UntilAsync(() => _store.HasSentUpdate("sent-other"), "sentinel applied");

        Assert.Equal(2, classifier.Calls); // once for sent-dup, once for sent-other; never a second time for sent-dup
        Assert.Single(_core.Service.History(task.Id), e => e.Kind == TaskEventKind.Comment);
        Assert.Equal(TaskProgress.Waiting, _core.Service.Get(other.Id)!.Progress);
    }

    [Fact]
    public async Task Guard_closed_empty_body_on_first_poll_does_not_mark_sent_updates_and_later_sweep_with_body_succeeds()
    {
        var task = SeedOpenEmailTask();
        var sentSource = new ListSource();
        var classifier = new StubClassifier(_ => new SentUpdateResult(
            SentUpdateOutcome.Ok, SentUpdateStatus.InProgress, "Pulling Q1 numbers now"));
        var inbox = InboxStore.Open(Path.Combine(_dir, "pipeline.db"));
        var replies = new SentReplies(_core, enabled: true);
        _host = new PipelineHost(_core, inbox,
            [], new TogglePolicy(true), clock: _clock,
            sent: new PipelineSource(PipelineHost.SentSource, sentSource, TimeSpan.FromMinutes(5)),
            replies: replies,
            sentUpdateClassifier: classifier);
        _host.Start();

        // Wait for SentReplies.Attach's start-over at Start before advancing the fake clock.
        await Patience.UntilAsync(() => inbox.GetWatermark(PipelineHost.SentSource) is not null, "sent start watermark");
        await _host.PollNowAsync(PipelineHost.SentSource);
        _clock.Advance(TimeSpan.FromMinutes(10));

        // First read arrives while Outlook guard is closed -> empty body.
        sentSource.Messages.Add(SentReply("sent-guard", task.ConversationId!, body: "", at: Start.AddMinutes(5)));
        await _host.PollNowAsync(PipelineHost.SentSource);

        Assert.False(_store.HasSentUpdate("sent-guard"));
        Assert.Equal(0, classifier.Calls);

        // Later sweep returns the same EntryId with populated body.
        sentSource.Messages.Clear();
        sentSource.Messages.Add(SentReply("sent-guard", task.ConversationId!,
            body: "Pulling the Q1 numbers now, will share shortly.", at: Start.AddMinutes(5)));
        _clock.Advance(TimeSpan.FromMinutes(2));
        await _host.PollNowAsync(PipelineHost.SentSource);

        await Patience.UntilAsync(() => _store.HasSentUpdate("sent-guard"), "populated sweep classified");
        Assert.Equal(1, classifier.Calls);
        Assert.Equal(TaskProgress.InProgress, _core.Service.Get(task.Id)!.Progress);
        Assert.Single(_core.Service.History(task.Id), e => e.Kind == TaskEventKind.Comment);
    }

    [Fact]
    public async Task ModelUnavailable_leaves_sent_updates_unmarked_so_subsequent_enqueue_succeeds()
    {
        var task = SeedOpenEmailTask();
        var attempt = 0;
        var classifier = new StubClassifier(_ => Interlocked.Increment(ref attempt) == 1
            ? new SentUpdateResult(SentUpdateOutcome.ModelUnavailable)
            : new SentUpdateResult(SentUpdateOutcome.Ok, SentUpdateStatus.Waiting, "Sent draft to Sam"));
        _runner = new SentUpdateRunner(_core, classifier, new TogglePolicy(true));
        _runner.Start();

        var sent = SentReply("sent-retry");
        Assert.True(_runner.Enqueue(sent));
        await Patience.UntilAsync(() => classifier.Calls == 1, "first attempt ran");
        Assert.False(_store.HasSentUpdate("sent-retry"));

        // Retry once model is resident (wait briefly for _pending cleanup if needed).
        await Patience.UntilAsync(() => _runner.Enqueue(sent), "re-enqueued after first attempt");
        await Patience.UntilAsync(() => _store.HasSentUpdate("sent-retry"), "second attempt applied");

        Assert.Equal(2, classifier.Calls);
        Assert.Equal(TaskProgress.Waiting, _core.Service.Get(task.Id)!.Progress);
    }

    [Fact]
    public async Task Busy_retries_with_backoff_and_succeeds_without_re_enqueue()
    {
        var task = SeedOpenEmailTask();
        var attempt = 0;
        var classifier = new StubClassifier(_ => Interlocked.Increment(ref attempt) <= 2
            ? new SentUpdateResult(SentUpdateOutcome.Busy)
            : new SentUpdateResult(SentUpdateOutcome.Ok, SentUpdateStatus.Waiting, "Handed off to Sam"));
        _runner = new SentUpdateRunner(_core, classifier, new TogglePolicy(true),
            busyBackoffs: [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(15), TimeSpan.FromMilliseconds(20)]);
        _runner.Start();

        Assert.True(_runner.Enqueue(SentReply("sent-busy")));
        await Patience.UntilAsync(() => _store.HasSentUpdate("sent-busy"), "succeeded after busy retries");

        Assert.Equal(3, classifier.Calls);
        Assert.Equal(TaskProgress.Waiting, _core.Service.Get(task.Id)!.Progress);
    }

    [Fact]
    public async Task SentUpdateRunner_runs_when_TrackWaiting_is_on_and_OfferDoneOnReply_is_off()
    {
        using var store = TaskStore.InMemory();
        var core = new CoreGateway(new TaskService(store, new CoreOptions
        {
            OfferDoneOnReply = false,
            TrackWaiting = true,
            OwnerAddresses = ["owner@example.test"],
        }, _clock));
        var msg = new SourceMessage("mail-w1", SourceKind.Email, "Robin Vale", "robin@example.test",
            ["owner@example.test"], [], "Q1 numbers", "Could you send the Q1 numbers?", Start.AddMinutes(-30), "conv-w1");
        var task = core.Service.Ingest(msg, new ExtractedAsk(msg.SourceId, true, "Send Q1 numbers", "Robin Vale", null, Effort.Medium, 0.9)).Task!;

        var sentSource = new ListSource();
        string? seenCc = null;
        var classifier = new StubClassifier((_, cc) =>
        {
            seenCc = cc;
            return new SentUpdateResult(SentUpdateOutcome.Ok, SentUpdateStatus.Waiting, "Looped in Pat on CC");
        });
        var inbox = InboxStore.Open(Path.Combine(_dir, "pipeline-waiting.db"));
        var replies = new SentReplies(core, enabled: false);
        _host = new PipelineHost(core, inbox, [], new TogglePolicy(true), clock: _clock,
            sent: new PipelineSource(PipelineHost.SentSource, sentSource, TimeSpan.FromMinutes(5)),
            replies: replies,
            sentUpdateClassifier: classifier);
        _host.Start();
        await _host.PollNowAsync(PipelineHost.SentSource); // establishes initial watermark at Start

        sentSource.Messages.Add(new SourceMessage("sent-w1", SourceKind.Sent, "Owner", "owner@example.test",
            ["Sam Rivers"], ["Pat Lee"], "FW: Q1 numbers", "Pat, can you handle this?", Start.AddMinutes(5), "conv-w1"));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _host.PollNowAsync(PipelineHost.SentSource);

        await Patience.UntilAsync(() => store.HasSentUpdate("sent-w1"), "sent update applied with TrackWaiting only");
        var updated = core.Service.Get(task.Id)!;
        Assert.Equal(TaskProgress.Waiting, updated.Progress);
        Assert.False(core.Service.ReplyOffered(updated)); // Done? offer stays off
        Assert.Equal("Pat Lee", seenCc);
    }

    [Fact]
    public async Task NotifySentItemAdded_debounces_rapid_triggers_into_one_immediate_poll_and_disposes_cleanly()
    {
        var sentSource = new ListSource();
        var inbox = InboxStore.Open(Path.Combine(_dir, "pipeline-debounce.db"));
        var replies = new SentReplies(_core, enabled: true);
        _host = new PipelineHost(_core, inbox, [], new TogglePolicy(true), clock: _clock,
            sent: new PipelineSource(PipelineHost.SentSource, sentSource, TimeSpan.FromMinutes(5)),
            replies: replies,
            sentDebounce: TimeSpan.FromMilliseconds(40));

        await Patience.UntilAsync(() => inbox.GetWatermark(PipelineHost.SentSource) is not null, "sent start watermark");
        await _host.PollNowAsync(PipelineHost.SentSource); // initial poll + sweep done
        var readsBefore = sentSource.Reads;

        // Burst of 3 rapid ItemAdd notifications coalesces into 1 poll.
        _host.NotifySentItemAdded();
        _host.NotifySentItemAdded();
        _host.NotifySentItemAdded();

        await Patience.UntilAsync(() => sentSource.Reads > readsBefore, "debounced immediate sent poll ran");
        await Task.Delay(80);
        Assert.Equal(readsBefore + 1, sentSource.Reads);

        // Trigger another debounce and dispose before it fires: must cancel cleanly without polling.
        var readsBeforeDispose = sentSource.Reads;
        _host.NotifySentItemAdded();
        await _host.DisposeAsync();
        _host = null;
        await Task.Delay(80);
        Assert.Equal(readsBeforeDispose, sentSource.Reads);
    }

    [Fact]
    public async Task DoneCandidate_appends_timeline_comment_and_leaves_task_open()
    {
        var task = SeedOpenEmailTask(activate: true);
        Assert.Equal(TaskState.Active, task.State);
        var classifier = new StubClassifier(_ => new SentUpdateResult(
            SentUpdateOutcome.Ok, SentUpdateStatus.DoneCandidate, "Sent final Q1 numbers to Robin"));
        _runner = new SentUpdateRunner(_core, classifier, new TogglePolicy(true));
        _runner.Start();

        Assert.True(_runner.Enqueue(SentReply("sent-done", body: "Attached are the final Q1 numbers.")));
        await Patience.UntilAsync(() => _store.HasSentUpdate("sent-done"), "done candidate applied");

        var after = _core.Service.Get(task.Id)!;
        Assert.Equal(TaskState.Active, after.State);
        Assert.Equal(TaskProgress.None, after.Progress);
        var comment = Assert.Single(_core.Service.History(task.Id), e => e.Kind == TaskEventKind.Comment);
        Assert.Equal("Sent final Q1 numbers to Robin", comment.Text);
    }

    [Fact]
    public async Task StopAsync_cancels_in_flight_classification_and_exits_cleanly()
    {
        SeedOpenEmailTask();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var classifier = new BlockingClassifier(entered, cancelled);
        _runner = new SentUpdateRunner(_core, classifier, new TogglePolicy(true));
        _runner.Start();

        Assert.True(_runner.Enqueue(SentReply("sent-cancel")));
        await entered.Task.WaitAsync(Patience.HangGuard);

        await _runner.StopAsync().AsTask().WaitAsync(Patience.HangGuard);
        await cancelled.Task.WaitAsync(Patience.HangGuard);

        Assert.False(_store.HasSentUpdate("sent-cancel"));
        Assert.False(_runner.Enqueue(SentReply("sent-after-stop")));
    }

    [Fact]
    public async Task Paused_policy_skips_without_marking_sent_updates_and_retries_when_allowed()
    {
        var task = SeedOpenEmailTask();
        var policy = new TogglePolicy(false);
        var classifier = new StubClassifier(_ => new SentUpdateResult(
            SentUpdateOutcome.Ok, SentUpdateStatus.InProgress, "Started working on Q1 numbers"));
        _runner = new SentUpdateRunner(_core, classifier, policy);
        _runner.Start();

        var sent = SentReply("sent-paused");
        Assert.True(_runner.Enqueue(sent));
        // Wait until _pending clears after the skipped run.
        await Patience.UntilAsync(() => _runner.Enqueue(sent), "re-enqueued after paused skip");
        Assert.Equal(0, classifier.Calls);
        Assert.False(_store.HasSentUpdate("sent-paused"));

        policy.Allowed = true;
        await Patience.UntilAsync(() => _runner.Enqueue(sent) || _store.HasSentUpdate("sent-paused"), "enqueued when allowed");
        await Patience.UntilAsync(() => _store.HasSentUpdate("sent-paused"), "applied once policy allowed");
        Assert.Equal(TaskProgress.InProgress, _core.Service.Get(task.Id)!.Progress);
    }

    [Fact]
    public async Task CanRun_false_skips_classification_and_retries_when_true()
    {
        var task = SeedOpenEmailTask();
        var canRun = false;
        var classifier = new StubClassifier(_ => new SentUpdateResult(
            SentUpdateOutcome.Ok, SentUpdateStatus.InProgress, "Working on Q1 numbers"));
        _runner = new SentUpdateRunner(_core, classifier, new TogglePolicy(true), canRun: () => Volatile.Read(ref canRun));
        _runner.Start();

        var sent = SentReply("sent-reading-paused");
        Assert.True(_runner.Enqueue(sent));
        await Patience.UntilAsync(() => _runner.Enqueue(sent), "re-enqueued after canRun=false skip");
        Assert.Equal(0, classifier.Calls);
        Assert.False(_store.HasSentUpdate("sent-reading-paused"));

        Volatile.Write(ref canRun, true);
        await Patience.UntilAsync(() => _runner.Enqueue(sent) || _store.HasSentUpdate("sent-reading-paused"), "enqueued when canRun=true");
        await Patience.UntilAsync(() => _store.HasSentUpdate("sent-reading-paused"), "applied once canRun=true");
        Assert.Equal(1, classifier.Calls);
        Assert.Equal(TaskProgress.InProgress, _core.Service.Get(task.Id)!.Progress);
    }

    private sealed class StubClassifier : ISentUpdateClassifier
    {
        private readonly Func<string, string?, SentUpdateResult> _handle;
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public StubClassifier(Func<string, SentUpdateResult> handle) => _handle = (body, _) => handle(body);
        public StubClassifier(Func<string, string?, SentUpdateResult> handle) => _handle = handle;

        public Task<SentUpdateResult> ClassifyAsync(string taskTitle, string sentSubject, string sentTo, string sentBody,
            string? sentCc = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(_handle(sentBody, sentCc));
        }
    }

    private sealed class BlockingClassifier(TaskCompletionSource entered, TaskCompletionSource cancelled) : ISentUpdateClassifier
    {
        public async Task<SentUpdateResult> ClassifyAsync(string taskTitle, string sentSubject, string sentTo, string sentBody,
            string? sentCc = null, CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return new SentUpdateResult(SentUpdateOutcome.Ok);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
        }
    }

    private sealed class TogglePolicy(bool allowed) : IRunPolicy
    {
        public volatile bool Allowed = allowed;
        public RunDecision Evaluate() => Allowed ? RunDecision.Yes("test") : RunDecision.No("paused");
    }

    private sealed class ListSource : IMessageSource
    {
        private int _reads;
        public int Reads => Volatile.Read(ref _reads);
        public List<SourceMessage> Messages { get; } = [];

        public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            Interlocked.Increment(ref _reads);
            foreach (var m in Messages.Where(m => m.ReceivedAt > since))
                yield return m;
        }
    }
}
