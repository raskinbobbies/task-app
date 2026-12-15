using System.Runtime.CompilerServices;
using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Pipeline;
using TaskApp.Ui.Sync;

namespace TaskApp.Ui.Tests;

public sealed class PipelineHostTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 3, 4, 9, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "taskapp-sync-" + Guid.NewGuid().ToString("N"));
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly ListSource _source = new();
    private readonly AllowPolicy _policy = new();
    private CoreGateway _core = null!;
    private PipelineHost _host = null!;
    private int _coreChanges;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        var clock = new FakeClock(Now);
        _core = new CoreGateway(new TaskService(_store, new CoreOptions(), clock));
        _core.Changed += () => Interlocked.Increment(ref _coreChanges);
        _host = new PipelineHost(_core, InboxStore.Open(Path.Combine(_dir, "pipeline.db")),
            [new PipelineSource("mail", _source, TimeSpan.FromMinutes(5), IsFlagged: m => m.SourceId.StartsWith("flag"))],
            _policy, new RulePreFilter(new TaskApp.Extraction.Filtering.RuleMessageFilter()), clock: clock);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        _store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private static SourceMessage Mail(string id, string subject, string from = "Robin Vale", string address = "robin@example.test") =>
        new(id, SourceKind.Email, from, address, ["me@example.test"], [], subject,
            "Hi, could you review the onboarding checklist by Thursday? Thanks, Robin", Now.AddMinutes(-30), $"conv-{id}");

    [Fact]
    public async Task A_message_flows_from_the_source_through_the_extractor_into_a_core_task()
    {
        _source.Messages.Add(Mail("m1", "Onboarding checklist"));
        var extractor = new ScriptedExtractor();

        Assert.Equal(1, await _host.PollNowAsync("mail"));
        Assert.Equal(StepResult.Paused, await _host.Pipeline.ProcessNextAsync()); // no model yet: mail waits
        Assert.Equal("Waiting for the model", _host.Pipeline.Status.PausedReason);
        Assert.Equal(1, _host.Pipeline.Status.QueueDepth);

        await _host.LoadModelAsync(() => extractor);
        Assert.True(_host.HasModel);
        Assert.Equal(StepResult.Processed, await _host.Pipeline.ProcessNextAsync());

        var task = Assert.Single(_core.Service.TriageQueue());
        Assert.Equal("Review the onboarding checklist", task.Summary);
        Assert.Equal(["m1"], extractor.Calls);
        Assert.True(_coreChanges > 0); // the UI hears about it and refreshes
    }

    [Fact]
    public async Task Flagged_mail_becomes_a_task_even_when_the_model_finds_no_ask()
    {
        _source.Messages.Add(Mail("flag-1", "FYI: parking changes"));
        await _host.LoadModelAsync(() => new ScriptedExtractor { IsAsk = false });

        await _host.PollNowAsync("mail");
        await _host.Pipeline.ProcessNextAsync();

        Assert.Single(_core.Service.TriageQueue());
    }

    [Fact]
    public async Task Start_and_dispose_run_and_stop_the_loops()
    {
        _host.Start();
        Assert.True(_host.Pipeline.Status.Running);
        await _host.DisposeAsync(); // second dispose in DisposeAsync is safe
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

    private sealed class UnreadableExtractor : IAskExtractor
    {
        public Task<ExtractionResult> ExtractAsync(SourceMessage m, CancellationToken ct) =>
            Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.Failed, [], "unreadable"));
    }

    [Fact]
    public void The_pipeline_and_the_extractor_agree_on_how_a_message_is_blamed() =>
        Assert.Equal(TaskApp.Extraction.LlamaAskExtractor.PerMessage, IngestPipeline.ThisMessage);

    [Fact]
    public async Task Try_again_marks_skipped_mail_and_reads_the_source_at_once_off_the_callers_thread()
    {
        _source.Messages.Add(Mail("m1", "Onboarding checklist"));
        await _host.LoadModelAsync(() => new UnreadableExtractor());
        await _host.PollNowAsync("mail");
        Assert.Equal(StepResult.Processed, await _host.Pipeline.ProcessNextAsync());
        Assert.Equal(1, _host.Pipeline.Status.FailedCount);
        Assert.Equal(0, await _host.ClearSkippedAsync()); // it can still be tried again

        await _host.LoadModelAsync(() => new ScriptedExtractor());
        var retry = _host.RetrySkippedAsync();
        Assert.Equal(1, await retry);

        var status = _host.Pipeline.Status;
        Assert.Equal((0, 0, 1), (status.FailedCount, status.RetryingCount, status.QueueDepth)); // found and queued again
        Assert.Equal(StepResult.Processed, await _host.Pipeline.ProcessNextAsync());
        Assert.Single(_core.Service.TriageQueue());
        Assert.Equal(0, await _host.RetrySkippedAsync());

        await _host.DisposeAsync();
        Assert.Equal((0, 0), (await _host.RetrySkippedAsync(), await _host.ClearSkippedAsync()));
    }

    private sealed class ScriptedExtractor : IAskExtractor
    {
        public bool IsAsk { get; init; } = true;
        public List<string> Calls { get; } = [];

        public Task<ExtractionResult> ExtractAsync(SourceMessage m, CancellationToken ct)
        {
            Calls.Add(m.SourceId);
            IReadOnlyList<ExtractedAsk> asks = IsAsk
                ? [new ExtractedAsk(m.SourceId, true, "Review the onboarding checklist", m.From, null, Effort.Medium, 0.9)]
                : [];
            return Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.Completed, asks));
        }
    }

    private sealed class AllowPolicy : IRunPolicy
    {
        public RunDecision Evaluate() => RunDecision.Yes("test");
    }
}

public sealed class SyncSessionTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 3, 4, 9, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "taskapp-session-" + Guid.NewGuid().ToString("N"));
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly GatedSource _source = new();
    private CoreGateway _core = null!;
    private int _builds;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _core = new CoreGateway(new TaskService(_store, new CoreOptions(), new FakeClock(Now)));
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
        return Task.CompletedTask;
    }

    private SyncSession Session(bool storeFailed = false, string? model = null, Func<string, IAskExtractor>? load = null,
        TimeSpan? shutdownWait = null, Action? inBuild = null) =>
        new(storeFailed, () =>
            {
                Interlocked.Increment(ref _builds);
                inBuild?.Invoke();
                return new PipelineHost(_core, InboxStore.Open(Path.Combine(_dir, "pipeline.db")),
                    [new PipelineSource("mail", _source, TimeSpan.FromHours(1), IsFlagged: m => _source.IsFlagged(m))],
                    new Allow(), clock: new FakeClock(Now));
            },
            _ => Task.FromResult(model), load ?? (_ => new Extractor()), shutdownWait);

    [Fact]
    public async Task A_task_list_in_memory_keeps_sync_off()
    {
        await using var session = Session(storeFailed: true, model: "/models/m.gguf");
        await session.StartAsync();

        Assert.True(session.SyncOff);
        Assert.Null(session.Host);
        Assert.Equal(0, _builds);
        Assert.Equal(0, await session.PollNowAsync("mail"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.UseModelAsync("/models/m.gguf"));
    }

    [Fact]
    public async Task Try_again_while_the_loop_polls_waits_its_turn()
    {
        await using var session = Session();
        await session.StartAsync(); // the loop's first poll starts and blocks in the source
        await _source.Entered.Task.WaitAsync(Patience.HangGuard);

        var again = session.PollNowAsync("mail");
        await Task.Delay(100);
        Assert.Equal(1, _source.MaxConcurrent);
        Assert.False(again.IsCompleted);

        _source.Release.SetResult();
        await again.WaitAsync(Patience.HangGuard);
        Assert.Equal(1, _source.MaxConcurrent); // reads (and recovery sweeps) never overlap
        Assert.True(session.Host!.Pipeline.Status.Sources.Single().State.Healthy);
    }

    [Fact]
    public async Task Quitting_during_the_model_load_disposes_the_new_model()
    {
        _source.Release.SetResult();
        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var proceed = new ManualResetEventSlim();
        var extractor = new Extractor();
        // Dispose mustn't wait for the blocked load (it would sit out the whole shutdown wait).
        var session = Session(model: "/models/m.gguf",
            load: _ => { loading.SetResult(); proceed.Wait(Patience.HangGuard); return extractor; },
            shutdownWait: TimeSpan.Zero);
        try
        {
            var start = session.StartAsync();
            await loading.Task.WaitAsync(Patience.HangGuard);

            await session.DisposeAsync();
            proceed.Set();
            await start.WaitAsync(Patience.HangGuard);
        }
        finally { proceed.Set(); } // never leave the load thread blocked if an assert above fails

        // StartAsync returns only after the host has swapped in (or, disposed, thrown away) the loaded model, so no
        // waiting is needed here.
        Assert.True(extractor.Disposed);
        Assert.False(session.Host!.HasModel);
    }

    [Fact]
    public async Task No_poll_runs_after_dispose()
    {
        var session = Session(shutdownWait: TimeSpan.Zero);
        await session.StartAsync(); // the loop's first poll blocks in the source and is never released
        await _source.Entered.Task.WaitAsync(Patience.HangGuard);
        var host = session.Host!;
        // Waits behind the loop's poll. No token of its own: only the host's dispose can cancel it.
        var waiting = host.PollNowAsync("mail");
        var later = session.After(TimeSpan.FromHours(1), () => session.PollNowAsync("mail"));
        Assert.False(waiting.IsCompleted);

        await session.DisposeAsync();
        Assert.Equal(0, await waiting.WaitAsync(Patience.HangGuard)); // cancelled, not read after the inbox closed
        Assert.Equal(0, await host.PollNowAsync("mail"));
        Assert.Equal(0, await session.PollNowAsync("mail"));
        await later.WaitAsync(Patience.HangGuard); // cancelled by dispose, without waiting out the hour
        // Every poll has finished (dispose stopped the loop; the others were awaited above), so nothing can read later:
        // only the loop's first read ever reached the source.
        Assert.Equal(1, _source.Reads);
    }

    [Fact]
    public async Task Quitting_while_the_pipeline_builds_starts_nothing_and_never_throws()
    {
        using var building = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        var session = Session(shutdownWait: TimeSpan.Zero, inBuild: () => { building.Set(); proceed.Wait(Patience.HangGuard); });
        try
        {
            var start = session.StartAsync();
            await Task.Run(() => Assert.True(building.Wait(Patience.HangGuard)));

            await session.DisposeAsync(); // the host does not exist yet: dispose never waits for the build
            proceed.Set();
            await start.WaitAsync(Patience.HangGuard);
        }
        finally { proceed.Set(); }

        Assert.Null(session.Host); // the host built after the quit is released, never started
        Assert.False(session.SyncOff);
        Assert.Equal(1, _builds);
        Assert.Equal(0, _source.Reads); // nothing was started, so nothing read
    }

    [Fact]
    public async Task A_session_end_gives_the_mail_being_read_its_try_back_and_releases_the_model_in_time()
    {
        var path = Path.Combine(_dir, "pipeline.db");
        var reader = new StuckExtractor();
        var mail = new SourceMessage("m1", SourceKind.Email, "Robin Vale", "robin@example.test", ["me@example.test"], [],
            "Onboarding checklist", "Could you review the onboarding checklist by Thursday?", Now.AddMinutes(-30), "conv-m1");
        var session = new SyncSession(false, () => new PipelineHost(_core, InboxStore.Open(path),
                [new PipelineSource("mail", new OneMail(mail), TimeSpan.FromHours(1))], new Allow(), clock: new FakeClock(Now)),
            _ => Task.FromResult<string?>("/models/m.gguf"), _ => reader);
        await session.StartAsync();
        await reader.Entered.Task.WaitAsync(Patience.HangGuard);

        // The limit App.OnExit waits for; past it Task closes anyway.
        await session.StopAsync(ExitTimeouts.DrainFor(sessionEnding: true)).AsTask()
            .WaitAsync(ExitTimeouts.For(ExitTimeouts.Sync, sessionEnding: true));

        Assert.True(reader.Disposed);
        using var inbox = InboxStore.Open(path);
        var entry = inbox.Get("m1")!;
        Assert.Equal((InboxState.Pending, 0), (entry.State, entry.Attempts));
    }

    private sealed class OneMail(SourceMessage mail) : IMessageSource
    {
        public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return mail;
        }
    }

    /// <summary>A model that reads until it is cancelled.</summary>
    private sealed class StuckExtractor : IAskExtractor, IDisposable
    {
        public volatile bool Disposed;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ExtractionResult> ExtractAsync(SourceMessage m, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("never reached");
        }

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task Quitting_while_start_finishes_never_throws()
    {
        _source.Release.SetResult();
        for (var i = 0; i < 20; i++)
        {
            var session = Session(shutdownWait: TimeSpan.Zero);
            var start = Task.Run(session.StartAsync);
            await Task.Delay(i % 4);
            await session.DisposeAsync();
            // Smoke test: StartAsync never throws (no ObjectDisposedException from Start after dispose). The window
            // between the gate and Start is too small to hit reliably, so this passes on the old code too.
            await start.WaitAsync(Patience.HangGuard);
            Assert.False(session.SyncOff);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }

    /// <summary>Blocks every read until released; records how many reads overlap.</summary>
    private sealed class GatedSource : IMessageSource
    {
        private int _inside;
        public int Reads, MaxConcurrent;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private HashSet<string> _flagged = [];
        public bool IsFlagged(SourceMessage m) => _flagged.Contains(m.SourceId);

        public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since, [EnumeratorCancellation] CancellationToken ct)
        {
            var inside = Interlocked.Increment(ref _inside);
            MaxConcurrent = Math.Max(MaxConcurrent, inside);
            Interlocked.Increment(ref Reads);
            _flagged = [$"flag-{Reads}"]; // per-read state, like Outlook's flagged ids
            Entered.TrySetResult();
            try { await Release.Task.WaitAsync(ct); }
            finally { Interlocked.Decrement(ref _inside); }
            yield break;
        }
    }

    private sealed class Extractor : IAskExtractor, IDisposable
    {
        public volatile bool Disposed;
        public Task<ExtractionResult> ExtractAsync(SourceMessage m, CancellationToken ct) =>
            Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.Completed, []));
        public void Dispose() => Disposed = true;
    }

    private sealed class Allow : IRunPolicy
    {
        public RunDecision Evaluate() => RunDecision.Yes("test");
    }
}

public sealed class StatusViewModelTests
{
    private readonly FakeActions _actions = new();
    private readonly FakeModel _model = new();
    private readonly StatusViewModel _vm;

    public StatusViewModelTests() => _vm = new StatusViewModel(_actions, _model);

    private static PipelineStatus Status(SourceState state, string? message = null, int failed = 0, int withheld = 0,
        int queued = 0, string? paused = null, params SkippedMessage[] skipped) =>
        new([new SourceStatus("mail", state, message, null)], queued, null, failed, true, paused, withheld, skipped);

    [Fact]
    public async Task Skipped_messages_can_be_listed_and_tried_again()
    {
        var at = new DateTimeOffset(2026, 3, 4, 9, 0, 0, TimeSpan.Zero);
        _vm.Update(Status(SourceState.Ok, failed: 3, skipped:
            [new("Robin Vale", "Venue booking", at, "unreadable"), new("", " ", at, null)]));
        var line = Line("skipped");
        Assert.Equal(("Try again", "Show them", null), (line.ActionText, line.SecondText, line.Items));
        Assert.Equal((false, null), (line.SecondExpanded, line.Hint));

        await _vm.ShowSkippedCommand.ExecuteAsync();
        Assert.Same(line, Line("skipped"));
        // Sender first, in its own column; the tooltip adds the reason.
        Assert.Equal([new("Robin Vale", "Venue booking", "Venue booking\nunreadable"), new("Unknown sender", "(no subject)", "(no subject)"),
            new StatusItem("", "and 1 more")], line.Items);
        Assert.Equal("Robin Vale, Venue booking", line.Items![0].Name);
        Assert.Equal(("Hide", true, null), (line.SecondText, line.SecondExpanded, line.MoreItemsText));

        Assert.Same(_vm.RetrySkippedCommand, line.Action);
        await _vm.RetrySkippedCommand.ExecuteAsync();
        Assert.Equal(1, _actions.RetriedSkipped);
        Assert.Null(Line("skipped").Items); // closed; the line goes when the next status has no failures
        _vm.Update(Status(SourceState.Ok));
        Assert.Empty(_vm.Lines);
    }

    [Fact]
    public async Task Mail_waiting_on_battery_says_so_and_can_be_read_now()
    {
        _vm.Update(Status(SourceState.Ok, queued: 4, paused: ConditionsRunPolicy.OnBattery));
        var line = Line("waiting");
        Assert.Equal(("4 messages waiting until you're plugged in.", "Read now", false), (line.Text, line.ActionText, line.IsProblem));
        Assert.Same(_vm.ReadNowCommand, line.Action);
        await _vm.ReadNowCommand.ExecuteAsync();
        Assert.Equal(1, _actions.ReadNows);

        _vm.Update(Status(SourceState.Ok, queued: 1, paused: ConditionsRunPolicy.OnBattery));
        Assert.Equal("1 message waiting until you're plugged in.", Line("waiting").Text);
        _vm.Update(Status(SourceState.Ok, queued: 1, paused: IngestPipeline.ModelHold));
        Assert.Equal("Task couldn't read mail just now. 1 message will be tried again later.", Line("waiting").Text);
        Assert.Null(Line("waiting").ActionText);

        _vm.Update(Status(SourceState.Ok, queued: 0, paused: ConditionsRunPolicy.OnBattery)); // nothing waiting
        Assert.Empty(_vm.Lines);
        _vm.Update(Status(SourceState.Ok, queued: 2, paused: PipelineHost.WaitingForModel)); // the model line covers it
        Assert.DoesNotContain(_vm.Lines, l => l.Id == "waiting");
        _vm.Update(Status(SourceState.Ok, queued: 2)); // being read
        Assert.Empty(_vm.Lines);
    }

    private static SkippedMessage[] Skipped(int n, bool canRetry = true) =>
        [.. Enumerable.Range(1, n).Select(i => new SkippedMessage("Robin Vale", $"Venue booking {i}",
            new DateTimeOffset(2026, 3, 4, 9, 0, 0, TimeSpan.Zero), "unreadable", canRetry))];

    [Fact]
    public async Task A_long_skipped_list_shows_five_then_opens_inside_the_scrolling_area()
    {
        _vm.Update(Status(SourceState.Ok, failed: 25, skipped: Skipped(20)));
        await _vm.ShowSkippedCommand.ExecuteAsync();
        var line = Line("skipped");
        Assert.Equal((StatusViewModel.SkippedShown, "and 20 more", false), (line.Items!.Count, line.MoreItemsText, _vm.Scrolls));
        Assert.Same(_vm.MoreSkippedCommand, line.MoreItems);

        await _vm.MoreSkippedCommand.ExecuteAsync();
        Assert.Equal((21, "Show fewer", true), (line.Items!.Count, line.MoreItemsText, _vm.Scrolls));
        Assert.Equal("and 5 more", line.Items[^1].Text); // past what the pipeline lists

        await _vm.MoreSkippedCommand.ExecuteAsync();
        Assert.Equal((StatusViewModel.SkippedShown, false), (line.Items!.Count, _vm.Scrolls));
        await _vm.MoreSkippedCommand.ExecuteAsync();
        await _vm.ShowSkippedCommand.ExecuteAsync(); // Hide
        Assert.Equal((null, null, false, false), (line.Items, line.MoreItemsText, line.SecondExpanded, _vm.Scrolls));
        await _vm.ShowSkippedCommand.ExecuteAsync();
        Assert.Equal(StatusViewModel.SkippedShown, line.Items!.Count); // opens short again
    }

    [Fact]
    public async Task Skipped_messages_that_cant_be_read_again_get_Clear_instead_of_a_dead_Try_again()
    {
        _vm.Update(Status(SourceState.Ok, failed: 3, skipped: Skipped(3)) with { RetryableCount = 1 });
        var line = Line("skipped");
        Assert.Equal(("Try again", "2 of them can't be read again: too old, or no longer in the Inbox."), (line.ActionText, line.Hint));

        _vm.Update(Status(SourceState.Ok, failed: 2, skipped: Skipped(2, canRetry: false)) with { RetryableCount = 0 });
        Assert.Equal(("Clear", "They can't be read again: too old, or no longer in the Inbox."), (line.ActionText, line.Hint));
        Assert.Same(_vm.ClearSkippedCommand, line.Action);
        await _vm.ShowSkippedCommand.ExecuteAsync();
        Assert.Equal("Venue booking 1\nToo old to read again", line.Items![0].Tip);
        await _vm.ClearSkippedCommand.ExecuteAsync();
        Assert.Equal((1, 0), (_actions.Cleared, _actions.RetriedSkipped));
    }

    [Fact]
    public void Messages_being_tried_again_stay_on_show()
    {
        _vm.Update(Status(SourceState.Ok) with { RetryingCount = 3 });
        var line = Line("retrying");
        Assert.Equal(("Trying 3 messages again…", null, false), (line.Text, line.ActionText, line.IsProblem));
        _vm.Update(Status(SourceState.Ok) with { RetryingCount = 1 });
        Assert.Equal("Trying 1 message again…", line.Text);
        _vm.Update(Status(SourceState.Ok));
        Assert.Empty(_vm.Lines);
    }

    [Fact]
    public void A_waiting_line_is_announced_once_not_with_every_message_read()
    {
        var announced = new List<string?>();
        _vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(StatusViewModel.Announcement)) announced.Add(_vm.Announcement); };
        _vm.Update(Status(SourceState.Ok, queued: 4, paused: ConditionsRunPolicy.OnBattery));
        _vm.Update(Status(SourceState.Ok, queued: 3, paused: ConditionsRunPolicy.OnBattery));
        _vm.Update(Status(SourceState.Ok, queued: 2, paused: ConditionsRunPolicy.OnBattery) with { RetryingCount = 2 });
        _vm.Update(Status(SourceState.Ok, queued: 2, paused: ConditionsRunPolicy.OnBattery) with { RetryingCount = 1 });
        Assert.Equal(["4 messages waiting until you're plugged in.", "Trying 2 messages again…"], announced);

        _vm.Update(Status(SourceState.Ok, queued: 2, paused: IngestPipeline.ModelHold)); // a different wait: said again
        Assert.Equal("Task couldn't read mail just now. 2 messages will be tried again later.", announced[^1]);
        Assert.Equal(3, announced.Count);
    }

    [Fact]
    public void A_line_with_something_to_do_is_never_the_one_hidden_behind_more()
    {
        // "New Outlook" and the model hold are only to know about; skipped mail has its buttons.
        _vm.Update(Status(new SourceState("NewOutlookActive", false), failed: 1, queued: 2, paused: IngestPipeline.ModelHold,
            skipped: Skipped(1)) with { RetryingCount = 1 });
        _model.Installed = null;
        Assert.Equal("skipped", _vm.Lines[0].Id);
        Assert.Equal(StatusViewModel.MaxShown, _vm.Lines.Count);
        Assert.Equal(["skipped", "outlook"], _vm.Lines.Select(l => l.Id));
        Assert.Equal("+2 more", _vm.MoreText);
    }

    private StatusLine Line(string id) => Assert.Single(_vm.Lines, l => l.Id == id);

    [Fact]
    public void A_healthy_source_and_an_installed_model_show_nothing()
    {
        _vm.Update(Status(SourceState.Ok));
        Assert.Empty(_vm.Lines);
    }

    [Fact]
    public async Task Outlook_not_running_offers_open_outlook()
    {
        _vm.Update(Status(SourceState.NotRunning, "Outlook is not running."));
        var line = Line("outlook");
        Assert.Equal("Outlook isn't running.", line.Text);
        Assert.Equal("Open Outlook", line.ActionText);

        await ((AsyncCommand)line.Action!).ExecuteAsync();
        Assert.Equal(1, _actions.Opened);
    }

    [Fact]
    public void One_slow_outlook_read_is_a_calm_line_not_a_prompt_warning()
    {
        _vm.Update(Status(new SourceState("GuardPrompting", false), "Outlook was slow to answer. Task will try again in about 15 minutes."));
        var line = Line("outlook");
        Assert.Equal("Outlook was slow to answer. Task will try again in about 15 minutes.", line.Text);
        Assert.DoesNotContain("asks", line.Text);
        Assert.False(line.IsProblem);
        Assert.Null(line.Action);
        Assert.Null(line.ActionText);
    }

    [Fact]
    public void A_local_queue_failure_says_so_instead_of_blaming_Outlook()
    {
        _vm.Update(Status(SourceState.QueueError, IngestPipeline.QueueFailed));
        var line = Line("outlook");
        Assert.Equal("Task's mail queue couldn't be read; see the log.", line.Text);
        Assert.True(line.IsProblem);
        Assert.DoesNotContain("Outlook", line.Text);
    }

    [Fact]
    public void A_cut_short_read_shows_its_note_on_the_outlook_line()
    {
        const string note = "Outlook read: over 5000 mails arrived in one minute; 5000 were read and the rest of that minute is skipped.";
        _vm.Update(new PipelineStatus([new SourceStatus("mail", SourceState.Ok, null, null, note)], 0, null, 0, true, null));
        var line = Line("outlook");
        Assert.Equal("Outlook's last read was cut short.", line.Text);
        Assert.Equal(note, line.Detail);

        _vm.Update(new PipelineStatus([new SourceStatus("mail", new SourceState("Busy", false), "Outlook is busy", null, note)], 0, null, 0, true, null), 1);
        Assert.Equal($"Outlook is busy\n{note}", Line("outlook").Detail);

        _vm.Update(Status(SourceState.Ok), 2);
        Assert.DoesNotContain(_vm.Lines, l => l.Id == "outlook");
    }

    [Theory]
    [InlineData("GuardPrompting")]
    [InlineData("GuardDenied")]
    public async Task Guard_states_offer_try_again(string code)
    {
        _vm.Update(Status(new SourceState(code, false), "Outlook access was declined. Choose Try again to allow it."));
        var line = Line("outlook");
        Assert.Contains("subjects only", line.Text);
        Assert.Equal("Outlook access was declined. Choose Try again to allow it.", line.Detail);
        Assert.Equal("Try again", line.ActionText);

        await ((AsyncCommand)line.Action!).ExecuteAsync();
        Assert.Equal(1, _actions.TriedAgain);
    }

    [Fact]
    public void New_outlook_says_how_to_switch_back_without_an_action()
    {
        _vm.Update(Status(new SourceState("NewOutlookActive", false)));
        var line = Line("outlook");
        Assert.Contains("classic Outlook", line.Text);
        Assert.Contains("New Outlook", line.Text);
        Assert.Null(line.Action);
    }

    [Theory]
    [InlineData("NotInstalled", false)]
    [InlineData("Error", true)]
    [InlineData("Busy", false)]
    [InlineData("NotRunning", false)]
    public void Outlook_failures_are_problems(string code, bool problem)
    {
        _vm.Update(Status(new SourceState(code, false)));
        Assert.Equal(problem, Line("outlook").IsProblem);
    }

    [Fact]
    public void Busy_has_no_action()
    {
        _vm.Update(Status(new SourceState("Busy", false)));
        Assert.Null(Line("outlook").Action);
    }

    [Fact]
    public void Unexpected_errors_get_one_calm_line()
    {
        _vm.Update(Status(SourceState.Error, "COMException: 0x80010001"));
        var line = Line("outlook");
        Assert.Equal("Couldn't read Outlook just now. Task will try again.", line.Text);
        Assert.Equal("COMException: 0x80010001", line.Detail);
    }

    [Theory]
    [InlineData(1, "Task skipped 1 message it couldn't read.")]
    [InlineData(3, "Task skipped 3 messages it couldn't read.")]
    public void Skipped_messages_are_counted(int failed, string text)
    {
        _vm.Update(Status(SourceState.Ok, failed: failed));
        Assert.Equal(text, Line("skipped").Text);
    }

    [Theory]
    [InlineData(1, 0, "Task only partly read 1 message.")]
    [InlineData(2, 0, "Task only partly read 2 messages.")]
    [InlineData(1, 1, "Task skipped or only partly read 2 messages.")]
    [InlineData(0, 2, "Task skipped 2 messages it couldn't read.")]
    public void Partly_read_digests_are_said_to_be_partly_read(int partly, int skipped, string text)
    {
        const string why = "Partly read: chat 2 of 3: timed out after 60 s";
        var at = new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
        _vm.Update(Status(SourceState.Ok, failed: partly + skipped) with
        {
            Skipped = [.. Enumerable.Repeat(new SkippedMessage("Microsoft Teams", "Missed activity", at, why, PartlyRead: true), partly),
                .. Enumerable.Repeat(new SkippedMessage("Robin Vale", "Venue booking", at, "unreadable"), skipped)],
        });
        var line = Line("skipped");
        Assert.Equal((text, "Try again"), (line.Text, line.ActionText));

        _vm.ShowSkippedCommand.Execute(null);
        var items = Line("skipped").Items!;
        Assert.Equal(partly, items.Count(i => i.Text == "Partly read: Missed activity" && i.Tip == $"Missed activity\n{why}"));
        Assert.Equal(skipped, items.Count(i => i.Text == "Venue booking"));
    }

    [Fact]
    public void Withheld_messages_that_will_be_read_again_are_not_counted()
    {
        _vm.Update(Status(SourceState.Ok, withheld: 4));
        Assert.Empty(_vm.Lines);
    }

    [Fact]
    public void A_late_snapshot_does_not_overwrite_a_newer_one()
    {
        _vm.Update(Status(SourceState.Ok), sequence: 2);                 // after Try again worked
        _vm.Update(Status(SourceState.NotRunning), sequence: 1);         // taken earlier, arrived late
        Assert.Empty(_vm.Lines);
    }

    [Fact]
    public void Lines_keep_their_identity_while_they_change()
    {
        _vm.Update(Status(new SourceState("GuardDenied", false)), 1);
        var line = Line("outlook");
        _vm.Update(Status(SourceState.NotRunning), 2);
        Assert.Same(line, Line("outlook"));
        Assert.Equal("Open Outlook", line.ActionText);
        Assert.Equal("Outlook isn't running.", _vm.Announcement);
    }

    [Fact]
    public void A_line_that_returns_with_the_same_text_is_announced_again()
    {
        var announced = new List<string?>();
        _vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(StatusViewModel.Announcement)) announced.Add(_vm.Announcement); };
        _vm.Update(Status(SourceState.NotRunning), 1);
        _vm.Update(Status(SourceState.Ok), 2);
        _vm.Update(Status(SourceState.NotRunning), 3);
        Assert.Equal(["Outlook isn't running.", null, "Outlook isn't running."], announced);
    }

    [Fact]
    public void The_announcement_clears_when_its_line_goes_and_stays_when_another_does()
    {
        // The announcer is in the UI Automation tree: a gone line left in it is still reachable by a screen reader.
        _vm.Update(Status(SourceState.NotRunning), 1);
        _vm.SyncOff = true;
        Assert.Equal("Mail isn't syncing this session. Restart Task to try again.", _vm.Announcement);
        _vm.SyncOff = false;
        Assert.Null(_vm.Announcement);

        // Outlook was announced after the sync line: the sync line going leaves it.
        _vm.SyncOff = true;
        _vm.Update(Status(SourceState.Ok), 2);
        _vm.Update(Status(SourceState.NotRunning), 3);
        _vm.SyncOff = false;
        Assert.Equal("Outlook isn't running.", _vm.Announcement);
    }

    [Fact]
    public async Task A_loaded_model_is_announced()
    {
        _model.Installed = "/models/model.gguf";
        await _vm.CheckModelAsync();
        Assert.Equal("Model ready.", _vm.Announcement);
    }

    [Fact]
    public async Task A_model_on_the_CPU_after_an_unfinished_load_says_so()
    {
        var vm = new StatusViewModel(_actions, _model) { CpuAfterUnfinishedLoad = () => true };
        _model.Installed = "/models/model.gguf";
        await vm.CheckModelAsync();
        Assert.Contains(vm.Lines, l => l.Text == StatusViewModel.CpuFallbackText);
    }

    [Fact]
    public void With_no_address_a_quiet_line_offers_Set_up_and_goes_when_one_is_added()
    {
        var opened = 0;
        _vm.SetUpAddress = () => opened++;

        _vm.NeedsOwnAddress = true;
        var line = Assert.Single(_vm.Lines);
        Assert.Equal(("address", "Add your address to skip CC-only mail and to track what you ask others.", "Set up"), (line.Id, line.Text, line.ActionText));
        Assert.True(line.Silent); // a nudge, not announced
        line.Action!.Execute(null);
        Assert.Equal(1, opened);

        _vm.NeedsOwnAddress = false;
        Assert.Empty(_vm.Lines);
    }

    [Fact]
    public void The_address_line_comes_after_a_problem_line()
    {
        _vm.NeedsOwnAddress = true;
        _vm.Update(Status(SourceState.NotRunning, failed: 0));

        Assert.Equal(["outlook", "address"], _vm.Lines.Select(l => l.Id));
    }

    [Fact]
    public async Task At_most_two_lines_show_until_expanded()
    {
        _vm.StoreFailed = false;
        await _vm.CheckModelAsync(); // model line
        _vm.Update(Status(SourceState.NotRunning, failed: 2));
        Assert.Equal(["outlook", "model"], _vm.Lines.Select(l => l.Id));
        Assert.Equal("+1 more", _vm.MoreText);

        await _vm.MoreCommand.ExecuteAsync();
        Assert.Equal(["outlook", "model", "skipped"], _vm.Lines.Select(l => l.Id));
        Assert.Equal("Show less", _vm.MoreText);
        Assert.True(_vm.Expanded);

        _vm.Update(Status(SourceState.Ok, failed: 2)); // fits again: collapses by itself
        Assert.Null(_vm.MoreText);
        Assert.False(_vm.Expanded);
    }

    [Fact]
    public async Task Failures_are_marked_as_problems()
    {
        _vm.SyncOff = true;
        Assert.True(Line("sync-off").IsProblem);
        _vm.SyncOff = false;
        _model.Installed = "/models/model.gguf";
        _actions.UseError = new InvalidOperationException("off");
        await _vm.CheckModelAsync();
        Assert.True(Line("model").IsProblem);
    }

    [Fact]
    public async Task Sync_off_shows_one_line_and_no_model_offer()
    {
        await _vm.CheckModelAsync();
        _vm.SyncOff = true;
        Assert.Contains("isn't syncing", Assert.Single(_vm.Lines).Text);
    }

    [Fact]
    public async Task A_store_failure_leaves_the_message_to_the_Now_banner()
    {
        await _vm.CheckModelAsync();
        _vm.SyncOff = true;
        _vm.StoreFailed = true; // the Now view's "Nothing will be saved this session." banner is the one message
        Assert.Empty(_vm.Lines);
    }

    [Fact]
    public async Task An_installed_model_is_loaded_on_start_without_a_line()
    {
        _model.Installed = "/models/model.gguf";
        await _vm.CheckModelAsync();

        Assert.Equal(StatusViewModel.ModelState.Ready, _vm.Model);
        Assert.Equal(["/models/model.gguf"], _actions.Used);
        Assert.Empty(_vm.Lines);
        Assert.Equal(0, _model.Downloads); // never goes online by itself
    }

    [Fact]
    public async Task A_missing_model_offers_download_and_import()
    {
        await _vm.CheckModelAsync();

        var line = Line("model");
        Assert.Equal("Download model (~2.5 GB)", line.ActionText);
        Assert.Equal("Import from file", line.SecondText);
        Assert.Equal(0, _model.Downloads);
        Assert.Empty(_actions.Used);
    }

    [Fact]
    public async Task Download_reports_progress_then_loads_the_model()
    {
        await _vm.CheckModelAsync();
        var gate = new TaskCompletionSource();
        _model.OnDownload = async (progress, ct) =>
        {
            progress.Report(new ModelDownloadProgress(1_000_000_000, _model.SizeBytes));
            await gate.Task.WaitAsync(ct);
            return "/models/model.gguf";
        };

        var running = _vm.DownloadCommand.ExecuteAsync();
        Assert.Equal(StatusViewModel.ModelState.Installing, _vm.Model);
        Assert.False(_vm.ImportCommand.CanExecute(null));
        await WaitFor(() => _vm.Lines.Any(l => l.Id == "model" && l.Progress > 0.3));
        Assert.Equal("Pause", Line("model").ActionText);

        var loaded = new TaskCompletionSource();
        _actions.OnUse = () => loaded.Task;
        gate.SetResult();
        await WaitFor(() => _vm.Model == StatusViewModel.ModelState.Loading);
        Assert.Equal("Loading the model…", Line("model").Text);
        Assert.Null(Line("model").Action); // no dead Cancel while loading
        loaded.SetResult();
        await running;
        Assert.Equal(StatusViewModel.ModelState.Ready, _vm.Model);
        Assert.Equal(["/models/model.gguf"], _actions.Used);
        Assert.Empty(_vm.Lines);
    }

    [Fact]
    public async Task Cancel_stops_the_download_and_offers_it_again()
    {
        await _vm.CheckModelAsync();
        _model.OnDownload = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return ""; };

        var running = _vm.DownloadCommand.ExecuteAsync();
        await ((AsyncCommand)Line("model").Action!).ExecuteAsync();
        await running;

        Assert.Equal(StatusViewModel.ModelState.Missing, _vm.Model);
        Assert.Contains("paused", Line("model").Text);
        Assert.Equal("Resume download", Line("model").ActionText);
        Assert.Empty(_actions.Used);
        Assert.True(_vm.DownloadCommand.CanExecute(null));
    }

    [Fact]
    public async Task Import_copies_the_picked_file_and_loads_it()
    {
        await _vm.CheckModelAsync();
        _actions.Picked = "/usb/model.gguf";

        await _vm.ImportCommand.ExecuteAsync();

        Assert.Equal(["/usb/model.gguf"], _model.Imports);
        Assert.Equal(StatusViewModel.ModelState.Ready, _vm.Model);
    }

    [Fact]
    public async Task Import_cancelled_in_the_picker_does_nothing()
    {
        await _vm.CheckModelAsync();
        await _vm.ImportCommand.ExecuteAsync();
        Assert.Empty(_model.Imports);
        Assert.Equal(StatusViewModel.ModelState.Missing, _vm.Model);
    }

    [Fact]
    public async Task A_wrong_import_says_so_and_keeps_the_actions()
    {
        await _vm.CheckModelAsync();
        _actions.Picked = "/usb/other.gguf";
        _model.ImportError = new InvalidDataException("size mismatch");

        await _vm.ImportCommand.ExecuteAsync();

        var line = Line("model");
        Assert.Equal("That file isn't the expected model. Nothing was installed.", line.Text);
        Assert.NotNull(line.Action);
        Assert.NotNull(line.Second);
    }

    [Fact]
    public async Task A_model_that_fails_for_the_missing_vc_runtime_names_the_fix()
    {
        _model.Installed = "/models/model.gguf";
        _actions.UseError = new DllNotFoundException("Unable to load DLL 'llama': VCRUNTIME140_1.dll was not found");
        await _vm.CheckModelAsync();
        var line = Line("model");
        Assert.Equal(VcRuntime.MissingMessage, line.Text);
        Assert.Contains("Visual C++ Redistributable 2015–2022 (x64)", line.Text);
        Assert.DoesNotContain("OWNER-ACTIONS", line.Text);
        Assert.Equal("Try again", line.ActionText);
    }

    [Fact]
    public async Task A_model_that_fails_to_load_says_so()
    {
        _model.Installed = "/models/model.gguf";
        _actions.UseError = new InvalidOperationException("bad weights");
        await _vm.CheckModelAsync();
        Assert.Equal(StatusViewModel.ModelState.Failed, _vm.Model);
        var line = Line("model");
        Assert.Contains("couldn't start", line.Text);
        Assert.Equal("Try again", line.ActionText); // installed: nothing to download
        Assert.Equal("Import from file", line.SecondText);
        Assert.Null(line.Hint);
        Assert.Equal(0, _model.Downloads);

        _actions.UseError = null;
        await ((AsyncCommand)line.Action!).ExecuteAsync();
        Assert.Equal(StatusViewModel.ModelState.Ready, _vm.Model);
        Assert.Equal(["/models/model.gguf"], _actions.Used);
        Assert.Equal(0, _model.Downloads);
    }

    public static TheoryData<Exception> Interruptions => new()
    {
        new ModelDownloadStalledException("no bytes for 60 s"),
        new HttpRequestException("offline"),
        new HttpIOException(HttpRequestError.ResponseEnded, "connection dropped"),
        new TaskCanceledException("timed out", new TimeoutException()),
    };

    [Theory]
    [MemberData(nameof(Interruptions))]
    public async Task A_stalled_dropped_or_timed_out_download_offers_to_resume(Exception error)
    {
        await _vm.CheckModelAsync();
        _model.OnDownload = (_, _) => throw error;

        await _vm.DownloadCommand.ExecuteAsync();

        Assert.Equal(StatusViewModel.ModelState.Failed, _vm.Model);
        Assert.Equal("Resume download", Line("model").ActionText);
    }

    [Fact]
    public async Task A_discarded_download_offers_a_fresh_one()
    {
        await _vm.CheckModelAsync();
        _model.OnDownload = (_, _) => throw new InvalidDataException("hash mismatch");
        await _vm.DownloadCommand.ExecuteAsync();
        Assert.Equal("Download model (~2.5 GB)", Line("model").ActionText);
    }

    private static Task WaitFor(Func<bool> condition) => Patience.UntilAsync(condition);

    private sealed class FakeActions : IStatusActions
    {
        public int Opened, TriedAgain, RetriedSkipped, ReadNows;
        public Task RetrySkippedAsync() { RetriedSkipped++; return Task.CompletedTask; }
        public int Cleared;
        public Task ClearSkippedAsync() { Cleared++; return Task.CompletedTask; }
        public void ReadNow() => ReadNows++;
        public string? Picked;
        public Exception? UseError;
        public List<string> Used { get; } = [];
        public void OpenOutlook() => Opened++;
        public Task TryOutlookAgainAsync() { TriedAgain++; return Task.CompletedTask; }
        public string? PickModelFile() => Picked;
        public Func<Task>? OnUse;
        public async Task UseModelAsync(string path)
        {
            if (UseError is not null) throw UseError;
            if (OnUse is not null) await OnUse();
            Used.Add(path);
        }
    }

    private sealed class FakeModel : IModelSetup
    {
        public string? Installed;
        public int Downloads;
        public Exception? ImportError;
        public List<string> Imports { get; } = [];
        public Func<IProgress<ModelDownloadProgress>, CancellationToken, Task<string>> OnDownload { get; set; } =
            (_, _) => Task.FromResult("/models/model.gguf");

        public long SizeBytes => 2_497_281_120;
        public void Dispose() { }
        public Task<string?> FindInstalledAsync(CancellationToken ct) => Task.FromResult(Installed);

        public Task<string> DownloadAsync(IProgress<ModelDownloadProgress> progress, CancellationToken ct)
        {
            Downloads++;
            return OnDownload(progress, ct);
        }

        public Task<string> ImportAsync(string file, IProgress<ModelDownloadProgress> progress, CancellationToken ct)
        {
            if (ImportError is not null) throw ImportError;
            Imports.Add(file);
            return Task.FromResult("/models/model.gguf");
        }
    }
}
