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

    [Theory]
    [InlineData(SentUpdateOutcome.Busy)]
    [InlineData(SentUpdateOutcome.ModelUnavailable)]
    public async Task Busy_or_ModelUnavailable_leaves_sent_updates_unmarked_so_subsequent_enqueue_succeeds(SentUpdateOutcome transient)
    {
        var task = SeedOpenEmailTask();
        var attempt = 0;
        var classifier = new StubClassifier(_ => Interlocked.Increment(ref attempt) == 1
            ? new SentUpdateResult(transient)
            : new SentUpdateResult(SentUpdateOutcome.Ok, SentUpdateStatus.Waiting, "Sent draft to Sam"));
        _runner = new SentUpdateRunner(_core, classifier, new TogglePolicy(true));
        _runner.Start();

        var sent = SentReply("sent-retry");
        Assert.True(_runner.Enqueue(sent));
        await Patience.UntilAsync(() => classifier.Calls == 1, "first attempt ran");
        Assert.False(_store.HasSentUpdate("sent-retry"));

        // Retry once model is idle/resident (wait briefly for _pending cleanup if needed).
        await Patience.UntilAsync(() => _runner.Enqueue(sent), "re-enqueued after first attempt");
        await Patience.UntilAsync(() => _store.HasSentUpdate("sent-retry"), "second attempt applied");

        Assert.Equal(2, classifier.Calls);
        Assert.Equal(TaskProgress.Waiting, _core.Service.Get(task.Id)!.Progress);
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

    private sealed class StubClassifier(Func<string, SentUpdateResult> handle) : ISentUpdateClassifier
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public Task<SentUpdateResult> ClassifyAsync(string taskTitle, string sentSubject, string sentTo, string sentBody,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(handle(sentBody));
        }
    }

    private sealed class BlockingClassifier(TaskCompletionSource entered, TaskCompletionSource cancelled) : ISentUpdateClassifier
    {
        public async Task<SentUpdateResult> ClassifyAsync(string taskTitle, string sentSubject, string sentTo, string sentBody,
            CancellationToken cancellationToken = default)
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
        public List<SourceMessage> Messages { get; } = [];

        public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            foreach (var m in Messages.Where(m => m.ReceivedAt > since))
                yield return m;
        }
    }
}
