using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using TaskApp.App.Shell;
using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Ui;
using TaskApp.Ui.Now;
using TaskApp.Ui.Settings;
using ThemeMode = TaskApp.Ui.Settings.ThemeMode;
using static TaskApp.App.Tests.FocusAfterActionsTests;

namespace TaskApp.App.Tests;

/// <summary>Named-pipe round-trip for <see cref="FocusPipeOpener"/> and steady running card layout for <c>Now.FocusStatus</c>.</summary>
public sealed class FocusBridgeTests
{
    private static string UniquePipe() => "TaskApp.Tests.Focus." + Guid.NewGuid().ToString("N");

    private static NamedPipeServerStream CreateServer(string pipe) =>
        new(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static Task<string?> ServeOneAsync(string pipe, string? replyLine) => Task.Run(async () =>
    {
        await using var server = CreateServer(pipe);
        await server.WaitForConnectionAsync();
        using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var request = await reader.ReadLineAsync();
        if (replyLine is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(replyLine + "\n");
            await server.WriteAsync(bytes);
            server.WaitForPipeDrain();
        }
        return request;
    });

    [Theory]
    [InlineData("""{"v":1,"ok":true,"result":"opened"}""", WorkspaceOpenResult.Opened)]
    [InlineData("""{"v":1,"ok":true,"result":"asking"}""", WorkspaceOpenResult.Opened)]
    [InlineData("""{"v":1,"ok":false,"error":"busy"}""", WorkspaceOpenResult.Busy)]
    [InlineData("""{"v":1,"ok":false,"error":"version"}""", WorkspaceOpenResult.VersionMismatch)]
    [InlineData("""{"v":1,"ok":false,"error":"quitting"}""", WorkspaceOpenResult.NotRunning)]
    [InlineData("not-json", WorkspaceOpenResult.NoAnswer)]
    [InlineData("""{"v":1,"ok":true,"result":"unknown"}""", WorkspaceOpenResult.NoAnswer)]
    [InlineData("""{"v":99,"ok":true,"result":"opened"}""", WorkspaceOpenResult.NoAnswer)]
    [InlineData(null, WorkspaceOpenResult.NoAnswer)]
    public async Task Pipe_round_trip_parses_every_reply_shape(string? reply, WorkspaceOpenResult expected)
    {
        var pipe = UniquePipe();
        var serverTask = ServeOneAsync(pipe, reply);
        var opener = new FocusPipeOpener(pipe);
        var id = Guid.NewGuid();
        var longTitle = "Line 1\nLine 2 " + new string('a', 120);

        var result = await opener.OpenTaskAsync(id, longTitle, "00000000ABCD", CancellationToken.None);
        var rawRequest = await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(expected, result);
        Assert.NotNull(rawRequest);
        using var doc = JsonDocument.Parse(rawRequest!);
        Assert.Equal(1, doc.RootElement.GetProperty("v").GetInt32());
        Assert.Equal("open-task", doc.RootElement.GetProperty("op").GetString());
        Assert.Equal(id.ToString("N"), doc.RootElement.GetProperty("task").GetString());
        Assert.True(doc.RootElement.GetProperty("title").GetString()!.Length <= WorkspaceOpen.MaxTitleLength);
        Assert.Equal("00000000ABCD", doc.RootElement.GetProperty("mail").GetString());
    }

    [Fact]
    public async Task Pipe_omits_mail_field_when_null()
    {
        var pipe = UniquePipe();
        var serverTask = ServeOneAsync(pipe, """{"v":1,"ok":true,"result":"opened"}""");
        var opener = new FocusPipeOpener(pipe);

        var result = await opener.OpenTaskAsync(Guid.NewGuid(), "Plain task", null, CancellationToken.None);
        var rawRequest = await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WorkspaceOpenResult.Opened, result);
        using var doc = JsonDocument.Parse(rawRequest!);
        Assert.False(doc.RootElement.TryGetProperty("mail", out _));
    }

    [Fact]
    public async Task Pipe_IsAvailable_tracks_listening_and_busy_server_without_connecting()
    {
        var pipe = UniquePipe();
        var opener = new FocusPipeOpener(pipe);
        Assert.False(opener.IsAvailable);

        using var cts = new CancellationTokenSource();
        await using (var server = CreateServer(pipe))
        {
            var waitTask = server.WaitForConnectionAsync(cts.Token);

            // Listening server: available, and checking never triggers a connection.
            Assert.True(opener.IsAvailable);
            Assert.False(waitTask.IsCompleted);

            // Single-instance server currently connected (busy): still reports available.
            await using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(2000);
            await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(opener.IsAvailable);
        }

        // Server closed: no longer available.
        Assert.False(opener.IsAvailable);
    }

    [Fact]
    public async Task Pipe_returns_NotRunning_when_no_server_listens()
    {
        var opener = new FocusPipeOpener(UniquePipe(), connectTimeout: TimeSpan.FromMilliseconds(100));

        var result = await opener.OpenTaskAsync(Guid.NewGuid(), "Send numbers", null, CancellationToken.None);

        Assert.Equal(WorkspaceOpenResult.NotRunning, result);
    }

    [Fact]
    public async Task Pipe_returns_NoAnswer_when_server_stalls_after_connect()
    {
        var pipe = UniquePipe();
        using var release = new ManualResetEventSlim();
        var serverTask = Task.Run(async () =>
        {
            await using var server = CreateServer(pipe);
            await server.WaitForConnectionAsync();
            release.Wait(TimeSpan.FromSeconds(5));
        });
        var opener = new FocusPipeOpener(pipe, connectTimeout: TimeSpan.FromMilliseconds(500), exchangeTimeout: TimeSpan.FromMilliseconds(150));

        var result = await opener.OpenTaskAsync(Guid.NewGuid(), "Send numbers", null, CancellationToken.None);
        release.Set();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WorkspaceOpenResult.NoAnswer, result);
    }

    [Fact]
    public async Task Pipe_returns_NoAnswer_when_server_reply_exceeds_4KiB()
    {
        var pipe = UniquePipe();
        var oversized = $$$"""{"v":1,"ok":true,"result":"opened","pad":"{{{new string('x', FocusPipeOpener.MaxReplyBytes)}}}"}""";
        var serverTask = Task.Run(async () =>
        {
            await using var server = CreateServer(pipe);
            await server.WaitForConnectionAsync();
            using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            await reader.ReadLineAsync();
            try
            {
                var bytes = Encoding.UTF8.GetBytes(oversized + "\n");
                await server.WriteAsync(bytes);
                server.WaitForPipeDrain();
            }
            catch (IOException) { } // client disconnects as soon as the 4 KiB cap is hit
        });
        var opener = new FocusPipeOpener(pipe);

        var result = await opener.OpenTaskAsync(Guid.NewGuid(), "Send numbers", null, CancellationToken.None);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WorkspaceOpenResult.NoAnswer, result);
    }

    [SkippableFact]
    public void Focus_status_appears_below_running_buttons_without_shifting_them() => Run(async t =>
    {
        var gate = new TaskCompletionSource<WorkspaceOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        t.Now.UseWorkspaceOpener(new DeferredOpener(gate.Task));
        t.Add("Send the Q3 numbers");
        await t.Open(Screen.Now);

        await t.Press("Now.Start");
        await t.Until(() => t.Now.IsRunning);
        await t.Settle();

        var done = t.Find<Button>("Now.RunningDone");
        var stop = t.Find<Button>("Now.StopTimer");
        var doneBefore = done.TranslatePoint(new Point(0, 0), t.Window);
        var stopBefore = stop.TranslatePoint(new Point(0, 0), t.Window);

        gate.SetResult(WorkspaceOpenResult.NotRunning);
        await t.Until(() => t.Now.HasFocusMessage);
        await t.Settle();

        var status = t.Find<TextBlock>("Now.FocusStatus");
        Assert.Equal("Focus isn't running.", status.Text);

        var doneAfter = done.TranslatePoint(new Point(0, 0), t.Window);
        var stopAfter = stop.TranslatePoint(new Point(0, 0), t.Window);
        var statusTop = status.TranslatePoint(new Point(0, 0), t.Window).Y;

        Assert.Equal(doneBefore.Y, doneAfter.Y, precision: 1);
        Assert.Equal(stopBefore.Y, stopAfter.Y, precision: 1);
        Assert.True(statusTop >= doneAfter.Y + done.ActualHeight,
            $"Expected FocusStatus (Y={statusTop}) below Done button (bottom={doneAfter.Y + done.ActualHeight}).");
    });

    private sealed class DeferredOpener(Task<WorkspaceOpenResult> task) : IWorkspaceOpener
    {
        public bool IsAvailable => true;
        public Task<WorkspaceOpenResult> OpenTaskAsync(Guid taskId, string title, string? mailId, CancellationToken cancellationToken) => task;
        public Task SendTaskStateAsync(TaskStateUpdate update, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendTaskDoneAsync(Guid taskId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendTaskReopenedAsync(Guid taskId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendThemeAsync(ThemeMode theme, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FixedClock(DateTimeOffset utcNow, TimeZoneInfo? zone = null) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone { get; } = zone ?? TimeZoneInfo.Utc;
    }

    private static async Task<string?> SendRawAsync(string pipe, byte[] payload, bool waitReply = true)
    {
        await using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(2000);
        await client.WriteAsync(payload);
        await client.FlushAsync();
        if (!waitReply) return null;
        using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        return await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2));
    }

    private static Task<string?> SendJsonAsync(string pipe, string jsonLine) =>
        SendRawAsync(pipe, Encoding.UTF8.GetBytes(jsonLine + "\n"));

    private static TaskItem AddTask(
        TaskStore store,
        FixedClock clock,
        string summary = "Send Q3 numbers",
        TaskState state = TaskState.Active,
        TaskDirection direction = TaskDirection.Owed)
    {
        var item = new TaskItem
        {
            Id = Guid.NewGuid(),
            Summary = summary,
            Requester = "Alex",
            Direction = direction,
            SourceKind = SourceKind.Email,
            SourceIds = [Guid.NewGuid().ToString("N")],
            CreatedAt = clock.GetUtcNow(),
            AskedAt = clock.GetUtcNow(),
            LastTouchedAt = clock.GetUtcNow(),
            State = state,
        };
        store.Save(item, TaskEventCause.Owner, clock.GetUtcNow());
        return item;
    }

    private static (TaskStore Store, CoreGateway Core, TaskItem Task) CreateStoreWithTask(
        FixedClock clock,
        string summary = "Send Q3 numbers",
        TaskDirection direction = TaskDirection.Owed)
    {
        var store = TaskStore.InMemory();
        var service = new TaskService(store, new CoreOptions(), clock);
        var core = new CoreGateway(service);
        var item = AddTask(store, clock, summary, TaskState.Active, direction);
        return (store, core, item);
    }

    [Fact]
    public async Task Opener_serializes_open_task_and_task_state_on_single_instance_pipe()
    {
        var pipe = UniquePipe();
        var received = new List<string>();
        var serverTask = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                await using var server = CreateServer(pipe);
                await server.WaitForConnectionAsync();
                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                received.Add((await reader.ReadLineAsync())!);
                var reply = i == 0 ? """{"v":1,"ok":true,"result":"opened"}""" : """{"v":1,"ok":true,"result":"ok"}""";
                await server.WriteAsync(Encoding.UTF8.GetBytes(reply + "\n"));
                server.WaitForPipeDrain();
            }
        });

        var opener = new FocusPipeOpener(pipe);
        var id = Guid.NewGuid();
        var endsAt = new DateTimeOffset(2026, 12, 15, 12, 30, 0, TimeSpan.Zero);

        var openTask = opener.OpenTaskAsync(id, "Send numbers", null, CancellationToken.None);
        var stateTask = opener.SendTaskStateAsync(new TaskStateUpdate(TaskStateKind.Running, id, "Send numbers", endsAt, "Confirm spend"), CancellationToken.None);

        var openResult = await openTask;
        await stateTask;
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WorkspaceOpenResult.Opened, openResult);
        Assert.Equal(2, received.Count);
        using var firstDoc = JsonDocument.Parse(received[0]);
        Assert.Equal("open-task", firstDoc.RootElement.GetProperty("op").GetString());
        using var secondDoc = JsonDocument.Parse(received[1]);
        Assert.Equal("task-state", secondDoc.RootElement.GetProperty("op").GetString());
        Assert.Equal("running", secondDoc.RootElement.GetProperty("state").GetString());
        Assert.Equal(id.ToString("N"), secondDoc.RootElement.GetProperty("task").GetString());
        Assert.Equal("Confirm spend", secondDoc.RootElement.GetProperty("nextStep").GetString());
        Assert.True(DateTimeOffset.TryParse(secondDoc.RootElement.GetProperty("endsAt").GetString(), out var parsedEnds));
        Assert.Equal(endsAt, parsedEnds.ToUniversalTime());
    }

    [Fact]
    public async Task Pipe_server_handles_complete_task_success_not_found_and_already_done()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        using var store = TaskStore.InMemory();
        var service = new TaskService(store, new CoreOptions(), clock);
        var core = new CoreGateway(service);
        var open = AddTask(store, clock, "Open task", TaskState.Active);
        var dropped = AddTask(store, clock, "Dropped task", TaskState.Dropped);

        var pipe = UniquePipe();
        using var server = new FocusPipeServer(pipe, core, clock, f => Task.FromResult(f()), _ => false, () => false, _ => { });
        server.Start();

        var r1 = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"complete-task","task":"{{{open.Id:N}}}"}""");
        Assert.Equal("""{"v":1,"ok":true,"result":"ok"}""", r1);
        Assert.Equal(TaskState.Done, service.Get(open.Id)!.State);

        var r2 = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"complete-task","task":"{{{open.Id:N}}}"}""");
        Assert.Equal("""{"v":1,"ok":false,"error":"already-done"}""", r2);

        var r3 = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"complete-task","task":"{{{dropped.Id:N}}}"}""");
        Assert.Equal("""{"v":1,"ok":false,"error":"already-done"}""", r3);

        var r4 = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"complete-task","task":"{{{Guid.NewGuid():N}}}"}""");
        Assert.Equal("""{"v":1,"ok":false,"error":"not-found"}""", r4);
    }

    [Theory]
    [InlineData("15m", 10, 15)]
    [InlineData("1h", 11, 0)]
    [InlineData("later-today", 13, 0)]
    [InlineData("tomorrow", 9, 0)]
    public async Task Pipe_server_handles_snooze_task_presets_and_guards(string preset, int expectedHour, int expectedMinute)
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
        var (store, core, task) = CreateStoreWithTask(clock);
        using var _ = store;
        var pipe = UniquePipe();
        using var server = new FocusPipeServer(pipe, core, clock, f => Task.FromResult(f()), _ => false, () => false, _ => { });
        server.Start();

        var reply = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"snooze-task","task":"{{{task.Id:N}}}","preset":"{{{preset}}}"}""");
        Assert.Equal("""{"v":1,"ok":true,"result":"ok"}""", reply);

        var updated = core.Service.Get(task.Id)!;
        Assert.Equal(TaskState.Snoozed, updated.State);
        var expectedDay = preset == "tomorrow" ? 16 : 15;
        Assert.Equal(new DateTimeOffset(2026, 12, expectedDay, expectedHour, expectedMinute, 0, TimeSpan.Zero), updated.SnoozedUntil);
    }

    [Fact]
    public async Task Pipe_server_snooze_later_today_falls_back_to_next_morning_and_rejects_waiting_and_closed()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 15, 22, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
        var (store, core, task) = CreateStoreWithTask(clock);
        using var _ = store;
        var waiting = AddTask(store, clock, "Waiting on Sam", TaskState.Active, TaskDirection.Waiting);

        var pipe = UniquePipe();
        using var server = new FocusPipeServer(pipe, core, clock, f => Task.FromResult(f()), _ => false, () => false, _ => { });
        server.Start();

        // Late-evening later-today falls back to next morning (2026-12-16 09:00 UTC).
        var r1 = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"snooze-task","task":"{{{task.Id:N}}}","preset":"later-today"}""");
        Assert.Equal("""{"v":1,"ok":true,"result":"ok"}""", r1);
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero), core.Service.Get(task.Id)!.SnoozedUntil);

        // Waiting task returns unsupported.
        var r2 = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"snooze-task","task":"{{{waiting.Id:N}}}","preset":"15m"}""");
        Assert.Equal("""{"v":1,"ok":false,"error":"unsupported"}""", r2);

        // Invalid preset returns bad-request.
        var r3 = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"snooze-task","task":"{{{task.Id:N}}}","preset":"5y"}""");
        Assert.Equal("""{"v":1,"ok":false,"error":"bad-request"}""", r3);

        // Closed task returns already-done.
        core.Service.Done(task.Id);
        var r4 = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"snooze-task","task":"{{{task.Id:N}}}","preset":"15m"}""");
        Assert.Equal("""{"v":1,"ok":false,"error":"already-done"}""", r4);
    }

    [Fact]
    public async Task Pipe_server_handles_keep_going_on_current_card()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var (store, core, task) = CreateStoreWithTask(clock);
        using var _ = store;
        var now = new NowViewModel(core, clock);
        await now.RefreshAsync();
        await now.StartFocusCommand.ExecuteAsync();
        clock.Now += NowViewModel.FocusLength;
        now.Tick();
        Assert.True(now.IsEnded);

        var pipe = UniquePipe();
        using var server = new FocusPipeServer(pipe, core, clock, f => Task.FromResult(f()), now.TryKeepGoing, () => false, _ => { });
        server.Start();

        var ok = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"keep-going","task":"{{{task.Id:N}}}"}""");
        Assert.Equal("""{"v":1,"ok":true,"result":"ok"}""", ok);
        Assert.True(now.IsRunning);

        var missing = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"keep-going","task":"{{{Guid.NewGuid():N}}}"}""");
        Assert.Equal("""{"v":1,"ok":false,"error":"not-found"}""", missing);

        core.Service.Done(task.Id);
        var done = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"keep-going","task":"{{{task.Id:N}}}"}""");
        Assert.Equal("""{"v":1,"ok":false,"error":"already-done"}""", done);
    }

    [Fact]
    public async Task Pipe_server_handles_protocol_errors_quitting_and_drops_malformed_frames()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var (store, core, task) = CreateStoreWithTask(clock);
        using var _ = store;
        var quitting = false;
        var pipe = UniquePipe();
        using var server = new FocusPipeServer(pipe, core, clock, f => Task.FromResult(f()), _ => false, () => quitting, _ => { });
        server.Start();

        // Unknown op -> unsupported.
        Assert.Equal("""{"v":1,"ok":false,"error":"unsupported"}""",
            await SendJsonAsync(pipe, """{"v":1,"op":"mystery"}"""));

        // Wrong version -> version.
        Assert.Equal("""{"v":1,"ok":false,"error":"version"}""",
            await SendJsonAsync(pipe, $$$"""{"v":2,"op":"complete-task","task":"{{{task.Id:N}}}"}"""));

        // Unknown field -> closes without reply.
        Assert.Null(await SendJsonAsync(pipe, $$$"""{"v":1,"op":"complete-task","task":"{{{task.Id:N}}}","extra":1}"""));

        // Duplicate property -> closes without reply.
        Assert.Null(await SendJsonAsync(pipe, $$$"""{"v":1,"op":"complete-task","op":"complete-task","task":"{{{task.Id:N}}}"}"""));

        // Malformed JSON -> closes without reply.
        Assert.Null(await SendJsonAsync(pipe, "not-json"));

        // Oversized (>4 KiB) -> closes without reply.
        var oversized = Encoding.UTF8.GetBytes("{\"v\":1,\"op\":\"complete-task\",\"task\":\"" + new string('a', FocusPipeServer.MaxRequestBytes + 10) + "\"}\n");
        Assert.Null(await SendRawAsync(pipe, oversized));

        // Quitting -> quitting error (also proves server recovered from every bad frame above).
        quitting = true;
        Assert.Equal("""{"v":1,"ok":false,"error":"quitting"}""",
            await SendJsonAsync(pipe, $$$"""{"v":1,"op":"complete-task","task":"{{{task.Id:N}}}"}"""));
    }

    [Fact]
    public async Task Pipe_server_rapid_start_and_dispose_logs_zero_errors()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var (store, core, _) = CreateStoreWithTask(clock);
        using var _ = store;
        var logs = new System.Collections.Concurrent.ConcurrentBag<string>();

        for (var i = 0; i < 20; i++)
        {
            var server = new FocusPipeServer(UniquePipe(), core, clock, f => Task.FromResult(f()), _ => false, () => false, logs.Add);
            server.Start();
            server.Dispose();
        }

        await Task.Delay(100);
        Assert.Empty(logs);
    }

    [Fact]
    public async Task Opener_sends_task_done_and_task_reopened_serialized_on_pipe()
    {
        var pipe = UniquePipe();
        var received = new List<string>();
        var serverTask = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                await using var server = CreateServer(pipe);
                await server.WaitForConnectionAsync();
                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                received.Add((await reader.ReadLineAsync())!);
                await server.WriteAsync(Encoding.UTF8.GetBytes("""{"v":1,"ok":true,"result":"ok"}""" + "\n"));
                server.WaitForPipeDrain();
            }
        });

        var opener = new FocusPipeOpener(pipe);
        var id = Guid.NewGuid();
        var t1 = opener.SendTaskDoneAsync(id, CancellationToken.None);
        var t2 = opener.SendTaskReopenedAsync(id, CancellationToken.None);
        await Task.WhenAll(t1, t2);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, received.Count);
        Assert.Equal($$$"""{"v":1,"op":"task-done","task":"{{{id:N}}}"}""", received[0]);
        Assert.Equal($$$"""{"v":1,"op":"task-reopened","task":"{{{id:N}}}"}""", received[1]);
    }

    [Fact]
    public async Task Pipe_server_handles_add_note_live_nextStep_push_and_guards()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var (store, core, task) = CreateStoreWithTask(clock, "Send Q3 numbers");
        using var _ = store;
        var dropped = AddTask(store, clock, "Dropped task", TaskState.Dropped);

        var focusPipe = UniquePipe();
        var pushedStates = new List<string>();
        var focusServerTask = Task.Run(async () =>
        {
            // Expects: 1) open-task, 2) task-state (running, no nextStep), 3) task-state (running, updated nextStep).
            for (var i = 0; i < 3; i++)
            {
                await using var fs = CreateServer(focusPipe);
                await fs.WaitForConnectionAsync();
                using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                pushedStates.Add((await reader.ReadLineAsync())!);
                var reply = i == 0 ? """{"v":1,"ok":true,"result":"opened"}""" : """{"v":1,"ok":true,"result":"ok"}""";
                await fs.WriteAsync(Encoding.UTF8.GetBytes(reply + "\n"));
                fs.WaitForPipeDrain();
            }
        });

        var opener = new FocusPipeOpener(focusPipe);
        var now = new NowViewModel(core, clock);
        now.UseWorkspaceOpener(opener);
        await now.RefreshAsync();
        await now.StartFocusCommand.ExecuteAsync();

        var pipe = UniquePipe();
        using var server = new FocusPipeServer(
            pipe, core, clock, f => Task.FromResult(f()), now.TryKeepGoing, () => false, _ => { },
            onNoteAdded: now.NotifyNoteAdded);
        server.Start();

        // Valid add-note appends TaskEventKind.Comment and pushes live task-state.
        var longNote = "Waiting on\r\nSamira's Q3 marketing numbers " + new string('x', 220);
        var rOk = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"add-note","task":"{{{task.Id:N}}}","text":"{{{longNote.Replace("\r", "\\r").Replace("\n", "\\n")}}}"}""");
        Assert.Equal("""{"v":1,"ok":true,"result":"ok"}""", rOk);

        var comment = Assert.Single(core.Service.History(task.Id), e => e.Kind == TaskEventKind.Comment);
        Assert.NotNull(comment.Text);
        Assert.True(comment.Text!.Length <= WorkspaceOpen.MaxNextStepLength);
        Assert.StartsWith("Waiting on Samira's Q3 marketing numbers ", comment.Text);

        await focusServerTask.WaitAsync(TimeSpan.FromSeconds(5));
        using var liveDoc = JsonDocument.Parse(pushedStates[2]);
        Assert.Equal("task-state", liveDoc.RootElement.GetProperty("op").GetString());
        Assert.Equal("running", liveDoc.RootElement.GetProperty("state").GetString());
        Assert.Equal(comment.Text, liveDoc.RootElement.GetProperty("nextStep").GetString());

        // Blank / whitespace / missing text -> bad-request.
        Assert.Equal("""{"v":1,"ok":false,"error":"bad-request"}""",
            await SendJsonAsync(pipe, $$$"""{"v":1,"op":"add-note","task":"{{{task.Id:N}}}","text":"   \r\n\t  "}"""));
        Assert.Equal("""{"v":1,"ok":false,"error":"bad-request"}""",
            await SendJsonAsync(pipe, $$$"""{"v":1,"op":"add-note","task":"{{{task.Id:N}}}"}"""));

        // Unknown field -> dropped (null).
        Assert.Null(await SendJsonAsync(pipe, $$$"""{"v":1,"op":"add-note","task":"{{{task.Id:N}}}","text":"hi","extra":1}"""));

        // Unknown task -> not-found.
        Assert.Equal("""{"v":1,"ok":false,"error":"not-found"}""",
            await SendJsonAsync(pipe, $$$"""{"v":1,"op":"add-note","task":"{{{Guid.NewGuid():N}}}","text":"Note"}"""));

        // Dropped task -> already-done.
        Assert.Equal("""{"v":1,"ok":false,"error":"already-done"}""",
            await SendJsonAsync(pipe, $$$"""{"v":1,"op":"add-note","task":"{{{dropped.Id:N}}}","text":"Note"}"""));

        // Done task -> already-done.
        core.Service.Done(task.Id);
        Assert.Equal("""{"v":1,"ok":false,"error":"already-done"}""",
            await SendJsonAsync(pipe, $$$"""{"v":1,"op":"add-note","task":"{{{task.Id:N}}}","text":"Note"}"""));
    }

    [Fact]
    public async Task Complete_task_over_pipe_triggers_outbound_task_done()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var (store, core, task) = CreateStoreWithTask(clock, "Send Q3 numbers");
        using var _ = store;

        var focusPipe = UniquePipe();
        var doneReceived = ServeOneAsync(focusPipe, """{"v":1,"ok":true,"result":"ok"}""");
        core.UseWorkspaceOpener(new FocusPipeOpener(focusPipe));

        var pipe = UniquePipe();
        using var server = new FocusPipeServer(pipe, core, clock, f => Task.FromResult(f()), _ => false, () => false, _ => { });
        server.Start();

        var reply = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"complete-task","task":"{{{task.Id:N}}}"}""");
        Assert.Equal("""{"v":1,"ok":true,"result":"ok"}""", reply);

        var pushed = await doneReceived.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal($$$"""{"v":1,"op":"task-done","task":"{{{task.Id:N}}}"}""", pushed);
    }

    [Fact]
    public async Task Pipe_server_handles_create_task_for_web_app_and_email_with_dedup_and_reopen()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        using var store = TaskStore.InMemory();
        var service = new TaskService(store, new CoreOptions(), clock);
        var core = new CoreGateway(service);
        var changedCount = 0;
        core.Changed += () => Interlocked.Increment(ref changedCount);

        var pipe = UniquePipe();
        using var server = new FocusPipeServer(pipe, core, clock, f => Task.FromResult(f()), _ => false, () => false, _ => { });
        server.Start();

        // source:"web" creates a new Active task, sanitizes/clamps title, triggers CoreGateway.Changed.
        var longTitle = "Line 1\r\nLine 2\t" + new string('a', 120);
        var webReply = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"create-task","title":"{{{longTitle.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t")}}}","source":"web"}""");
        Assert.NotNull(webReply);
        using (var doc = JsonDocument.Parse(webReply!))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("v").GetInt32());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("created", doc.RootElement.GetProperty("result").GetString());
            var idText = doc.RootElement.GetProperty("task").GetString()!;
            Assert.Equal(32, idText.Length);
            Assert.True(Guid.TryParseExact(idText, "N", out var webId));
            var webTask = service.Get(webId)!;
            Assert.Equal(TaskState.Active, webTask.State);
            Assert.Equal(SourceKind.ManualCapture, webTask.SourceKind);
            Assert.True(webTask.Summary.Length <= WorkspaceOpen.MaxTitleLength);
            Assert.StartsWith("Line 1 Line 2 ", webTask.Summary);
        }
        Assert.Equal(1, Volatile.Read(ref changedCount));

        // source:"app" with null/empty mail creates a new Active task.
        var appReply = await SendJsonAsync(pipe, """{"v":1,"op":"create-task","title":"Check budget sheet","mail":null,"source":"app"}""");
        using (var doc = JsonDocument.Parse(appReply!))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("created", doc.RootElement.GetProperty("result").GetString());
            Assert.True(Guid.TryParseExact(doc.RootElement.GetProperty("task").GetString(), "N", out var appId));
            Assert.Equal(TaskState.Active, service.Get(appId)!.State);
        }
        Assert.Equal(2, Volatile.Read(ref changedCount));

        // source:"email" + mail creates an Active Email task with mail EntryId attached.
        const string entryId = "00000000AABBCCDDEEFF001122334455";
        var emailReply = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"create-task","title":"Re: Q3 vendor quotes approved","mail":"{{{entryId}}}","source":"email"}""");
        Guid emailId;
        using (var doc = JsonDocument.Parse(emailReply!))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("created", doc.RootElement.GetProperty("result").GetString());
            emailId = Guid.ParseExact(doc.RootElement.GetProperty("task").GetString()!, "N");
            var emailTask = service.Get(emailId)!;
            Assert.Equal(TaskState.Active, emailTask.State);
            Assert.Equal(SourceKind.Email, emailTask.SourceKind);
            Assert.Equal(entryId, TaskMail.IdOf(emailTask));
        }
        Assert.Equal(3, Volatile.Read(ref changedCount));

        // Calling create-task again with the same mail while open -> "existing", same task ID, no duplicate.
        var existingReply = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"create-task","title":"Re: Q3 vendor quotes approved","mail":"{{{entryId}}}","source":"email"}""");
        Assert.Equal($$$"""{"v":1,"ok":true,"result":"existing","task":"{{{emailId:N}}}"}""", existingReply);
        Assert.Equal(3, service.AllTasks().Count);
        Assert.Equal(3, Volatile.Read(ref changedCount));

        // Mark Done, then create-task with same mail -> "reopened" to Active, same task ID, triggers Changed.
        clock.Now += TimeSpan.FromMinutes(1);
        service.Done(emailId);
        clock.Now += TimeSpan.FromMinutes(1);
        var reopenedReply = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"create-task","title":"Re: Q3 vendor quotes approved","mail":"{{{entryId}}}","source":"email"}""");
        Assert.Equal($$$"""{"v":1,"ok":true,"result":"reopened","task":"{{{emailId:N}}}"}""", reopenedReply);
        Assert.Equal(TaskState.Active, service.Get(emailId)!.State);
        Assert.Contains(service.History(emailId), e => e.Kind == TaskEventKind.Reopened);
        Assert.Equal(4, Volatile.Read(ref changedCount));
    }

    [Fact]
    public async Task Pipe_server_create_task_rejects_invalid_requests()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        using var store = TaskStore.InMemory();
        var service = new TaskService(store, new CoreOptions(), clock);
        var core = new CoreGateway(service);

        var pipe = UniquePipe();
        using var server = new FocusPipeServer(pipe, core, clock, f => Task.FromResult(f()), _ => false, () => false, _ => { });
        server.Start();

        const string badRequest = """{"v":1,"ok":false,"error":"bad-request"}""";

        // Blank / whitespace / missing title.
        Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"create-task","title":"   \r\n\t  ","source":"web"}"""));
        Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"create-task","source":"web"}"""));

        // Invalid / missing source.
        Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"create-task","title":"Task","source":"slack"}"""));
        Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"create-task","title":"Task"}"""));

        // Invalid mail (whitespace-only, control chars, embedded space, too long, non-string).
        Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"create-task","title":"Task","mail":"   ","source":"email"}"""));
        Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"create-task","title":"Task","mail":"abc\ndef","source":"email"}"""));
        Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"create-task","title":"Task","mail":"abc def","source":"email"}"""));
        Assert.Equal(badRequest, await SendJsonAsync(pipe, $$$"""{"v":1,"op":"create-task","title":"Task","mail":"{{{new string('A', FocusPipeServer.MaxMailIdLength + 1)}}}","source":"email"}"""));
        Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"create-task","title":"Task","mail":123,"source":"email"}"""));

        // Unknown JSON property -> bad-request.
        Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"create-task","title":"Task","source":"web","extra":1}"""));

        Assert.Empty(service.AllTasks());
    }

    [Fact]
    public async Task Opener_sends_set_theme_for_system_light_and_dark_serialized_on_pipe()
    {
        var pipe = UniquePipe();
        var received = new List<string>();
        var serverTask = Task.Run(async () =>
        {
            for (var i = 0; i < 3; i++)
            {
                await using var server = CreateServer(pipe);
                await server.WaitForConnectionAsync();
                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                received.Add((await reader.ReadLineAsync())!);
                await server.WriteAsync(Encoding.UTF8.GetBytes("""{"v":1,"ok":true,"result":"ok"}""" + "\n"));
                server.WaitForPipeDrain();
            }
        });

        var opener = new FocusPipeOpener(pipe);
        await Task.WhenAll(
            opener.SendThemeAsync(ThemeMode.Dark, CancellationToken.None),
            opener.SendThemeAsync(ThemeMode.Light, CancellationToken.None),
            opener.SendThemeAsync(ThemeMode.System, CancellationToken.None));
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(3, received.Count);
        Assert.Equal("""{"v":1,"op":"set-theme","theme":"dark"}""", received[0]);
        Assert.Equal("""{"v":1,"op":"set-theme","theme":"light"}""", received[1]);
        Assert.Equal("""{"v":1,"op":"set-theme","theme":"system"}""", received[2]);
    }

    [Fact]
    public async Task Pipe_server_handles_set_theme_saves_reloads_settings_without_echo_and_guards_invalid_requests()
    {
        var dir = Path.Combine(Path.GetTempPath(), "task-focus-pipe-theme-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var clock = new FixedClock(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
            using var store = TaskStore.InMemory();
            var service = new TaskService(store, new CoreOptions(), clock);
            var core = new CoreGateway(service);

            var settingsPath = Path.Combine(dir, "settings.json");
            var settingsStore = new SettingsStore(settingsPath);
            var appSettings = new AppSettings { OpenFocusOnStart = true, Theme = ThemeMode.System };
            settingsStore.Save(appSettings);

            var echoCount = 0;
            var spyOpener = new SpyThemeOpener(() => Interlocked.Increment(ref echoCount));
            using var settingsVm = new SettingsViewModel(
                appSettings, settingsPath, new DummyHotkeyRegistrar(), settingsStore.Save, _ => { }, clock,
                findModel: _ => Task.FromResult<string?>(null), workspaceOpener: spyOpener);

            var appliedModes = new List<ThemeMode>();
            var quitting = false;
            var pipe = UniquePipe();
            using var server = new FocusPipeServer(
                pipe, core, clock, f => Task.FromResult(f()), _ => false, () => quitting, _ => { },
                onSetTheme: mode =>
                {
                    appliedModes.Add(mode);
                    appSettings = appSettings with { Theme = mode };
                    settingsStore.Save(appSettings);
                    settingsVm.Reload(appSettings);
                });
            server.Start();

            // Valid set-theme ("dark", "light", "system") applies, persists, updates open SettingsViewModel, and never echoes.
            Assert.Equal("""{"v":1,"ok":true,"result":"ok"}""",
                await SendJsonAsync(pipe, """{"v":1,"op":"set-theme","theme":"dark"}"""));
            Assert.Equal(ThemeMode.Dark, settingsStore.Load().Settings.Theme);
            Assert.Equal(ThemeMode.Dark, settingsVm.Theme);
            Assert.True(settingsVm.IsThemeDark);

            Assert.Equal("""{"v":1,"ok":true,"result":"ok"}""",
                await SendJsonAsync(pipe, """{"v":1,"op":"set-theme","theme":"light"}"""));
            Assert.Equal(ThemeMode.Light, settingsStore.Load().Settings.Theme);
            Assert.Equal(ThemeMode.Light, settingsVm.Theme);

            Assert.Equal("""{"v":1,"ok":true,"result":"ok"}""",
                await SendJsonAsync(pipe, """{"v":1,"op":"set-theme","theme":"system"}"""));
            Assert.Equal(ThemeMode.System, settingsStore.Load().Settings.Theme);
            Assert.Equal(ThemeMode.System, settingsVm.Theme);

            await Task.Delay(50);
            Assert.Equal(0, Volatile.Read(ref echoCount));
            Assert.Equal([ThemeMode.Dark, ThemeMode.Light, ThemeMode.System], appliedModes);

            // Invalid / missing theme or unknown property -> bad-request.
            const string badRequest = """{"v":1,"ok":false,"error":"bad-request"}""";
            Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"set-theme","theme":"sepia"}"""));
            Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"set-theme","theme":"Dark"}"""));
            Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"set-theme","theme":""}"""));
            Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"set-theme","theme":123}"""));
            Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"set-theme"}"""));
            Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"set-theme","theme":"dark","extra":1}"""));

            // Quitting -> quitting.
            quitting = true;
            Assert.Equal("""{"v":1,"ok":false,"error":"quitting"}""",
                await SendJsonAsync(pipe, """{"v":1,"op":"set-theme","theme":"dark"}"""));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Pipe_server_handles_suggest_view_name_auto_manual_and_validation()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var (store, core, _) = CreateStoreWithTask(clock);
        using var _ = store;

        var mode = ViewNameStatus.Ok;
        var replyText = "Q3 Budget";
        IReadOnlyList<string>? lastTitles = null;
        bool? lastAuto = null;
        var quitting = false;

        var suggester = new StubViewNameSuggester((titles, auto, _) =>
        {
            lastTitles = titles;
            lastAuto = auto;
            return Task.FromResult(new ViewNameSuggestion(mode, replyText));
        });

        var pipe = UniquePipe();
        using var server = new FocusPipeServer(
            pipe, core, clock, f => Task.FromResult(f()), _ => false, () => quitting, _ => { },
            viewNameSuggester: suggester);
        server.Start();

        // Happy path (auto:true) returns sanitized name.
        var okReply = await SendJsonAsync(pipe, """{"v":1,"op":"suggest-view-name","titles":"Q3 Forecast.xlsx\nVendor Quotes.docx\nRe: Q3 vendor quotes approved","auto":true}""");
        Assert.Equal("""{"v":1,"ok":true,"result":"ok","name":"Q3 Budget"}""", okReply);
        Assert.True(lastAuto);
        Assert.Equal(["Q3 Forecast.xlsx", "Vendor Quotes.docx", "Re: Q3 vendor quotes approved"], lastTitles);

        // Omitting auto defaults to false.
        var manualReply = await SendJsonAsync(pipe, """{"v":1,"op":"suggest-view-name","titles":"Q3 Forecast.xlsx"}""");
        Assert.Equal("""{"v":1,"ok":true,"result":"ok","name":"Q3 Budget"}""", manualReply);
        Assert.False(lastAuto);

        // Model not loaded -> model-unavailable.
        mode = ViewNameStatus.ModelUnavailable;
        Assert.Equal("""{"v":1,"ok":false,"error":"model-unavailable"}""",
            await SendJsonAsync(pipe, """{"v":1,"op":"suggest-view-name","titles":"Q3 Forecast.xlsx","auto":true}"""));

        // Busy -> busy.
        mode = ViewNameStatus.Busy;
        Assert.Equal("""{"v":1,"ok":false,"error":"busy"}""",
            await SendJsonAsync(pipe, """{"v":1,"op":"suggest-view-name","titles":"Q3 Forecast.xlsx","auto":true}"""));

        // Generic/empty output falls back to model-unavailable.
        mode = ViewNameStatus.Ok;
        replyText = "Untitled";
        Assert.Equal("""{"v":1,"ok":false,"error":"model-unavailable"}""",
            await SendJsonAsync(pipe, """{"v":1,"op":"suggest-view-name","titles":"Q3 Forecast.xlsx"}"""));

        // Validation guards -> bad-request.
        const string badRequest = """{"v":1,"ok":false,"error":"bad-request"}""";
        Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"suggest-view-name","titles":"   \n\t  "}"""));
        Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"suggest-view-name"}"""));
        Assert.Equal(badRequest, await SendJsonAsync(pipe, $$$"""{"v":1,"op":"suggest-view-name","titles":"{{{new string('a', ViewNamePrompt.MaxTitlesChars + 1)}}}"}"""));
        Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"suggest-view-name","titles":"Doc.docx","auto":"yes"}"""));
        Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"suggest-view-name","titles":"Doc.docx","auto":null}"""));
        Assert.Equal(badRequest, await SendJsonAsync(pipe, """{"v":1,"op":"suggest-view-name","titles":"Doc.docx","extra":1}"""));

        // Quitting -> quitting.
        quitting = true;
        Assert.Equal("""{"v":1,"ok":false,"error":"quitting"}""",
            await SendJsonAsync(pipe, """{"v":1,"op":"suggest-view-name","titles":"Doc.docx"}"""));
    }

    [Fact]
    public async Task Pipe_server_slow_suggest_view_name_does_not_block_concurrent_instant_ops()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var (store, core, task) = CreateStoreWithTask(clock, "Send Q3 numbers");
        using var _ = store;

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ViewNameSuggestion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var suggester = new StubViewNameSuggester(async (_, _, ct) =>
        {
            entered.TrySetResult();
            return await release.Task.WaitAsync(ct);
        });

        ThemeMode? appliedTheme = null;
        var pipe = UniquePipe();
        using var server = new FocusPipeServer(
            pipe, core, clock, f => Task.FromResult(f()), _ => false, () => false, _ => { },
            onSetTheme: m => appliedTheme = m,
            viewNameSuggester: suggester,
            suggestTimeout: TimeSpan.FromSeconds(10));
        server.Start();

        // Start a slow suggest-view-name call and wait until it is actively running inside the handler.
        var suggestTask = SendJsonAsync(pipe, """{"v":1,"op":"suggest-view-name","titles":"Q3 Forecast.xlsx\nBudget.docx","auto":false}""");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // While suggest-view-name is blocked, instant ops on the same pipe must complete immediately.
        var themeReply = await SendJsonAsync(pipe, """{"v":1,"op":"set-theme","theme":"dark"}""");
        Assert.Equal("""{"v":1,"ok":true,"result":"ok"}""", themeReply);
        Assert.Equal(ThemeMode.Dark, appliedTheme);

        var completeReply = await SendJsonAsync(pipe, $$$"""{"v":1,"op":"complete-task","task":"{{{task.Id:N}}}"}""");
        Assert.Equal("""{"v":1,"ok":true,"result":"ok"}""", completeReply);
        Assert.Equal(TaskState.Done, core.Service.Get(task.Id)!.State);
        Assert.False(suggestTask.IsCompleted);

        // Now release suggest-view-name and confirm it finishes cleanly.
        release.SetResult(new ViewNameSuggestion(ViewNameStatus.Ok, "Q3 Budget"));
        var suggestReply = await suggestTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("""{"v":1,"ok":true,"result":"ok","name":"Q3 Budget"}""", suggestReply);
    }

    [Fact]
    public async Task Pipe_server_synchronously_blocking_suggest_view_name_does_not_block_concurrent_instant_ops()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var (store, core, _) = CreateStoreWithTask(clock, "Send Q3 numbers");
        using var _ = store;

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var suggester = new StubViewNameSuggester((_, _, _) =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            return Task.FromResult(new ViewNameSuggestion(ViewNameStatus.Ok, "Q3 Budget"));
        });

        ThemeMode? appliedTheme = null;
        var pipe = UniquePipe();
        using var server = new FocusPipeServer(
            pipe, core, clock, f => Task.FromResult(f()), _ => false, () => false, _ => { },
            onSetTheme: m => appliedTheme = m,
            viewNameSuggester: suggester,
            suggestTimeout: TimeSpan.FromSeconds(10));
        server.Start();

        try
        {
            var suggestTask = SendJsonAsync(pipe, """{"v":1,"op":"suggest-view-name","titles":"Q3 Forecast.xlsx","auto":false}""");
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));

            // Even while the suggester blocks synchronously (simulating a cold model load), set-theme succeeds immediately.
            var themeReply = await SendJsonAsync(pipe, """{"v":1,"op":"set-theme","theme":"light"}""");
            Assert.Equal("""{"v":1,"ok":true,"result":"ok"}""", themeReply);
            Assert.Equal(ThemeMode.Light, appliedTheme);
            Assert.False(suggestTask.IsCompleted);

            release.Set();
            var suggestReply = await suggestTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("""{"v":1,"ok":true,"result":"ok","name":"Q3 Budget"}""", suggestReply);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task Pipe_server_StopAsync_awaits_in_flight_request_and_times_out_when_stuck()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var (store, core, _) = CreateStoreWithTask(clock, "Send Q3 numbers");
        using var _ = store;

        // 1. StopAsync stops accepting new connections and awaits the in-flight handler until it finishes.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ViewNameSuggestion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var suggester = new StubViewNameSuggester(async (_, _, _) =>
        {
            entered.TrySetResult();
            return await release.Task;
        });

        var pipe = UniquePipe();
        using var server = new FocusPipeServer(
            pipe, core, clock, f => Task.FromResult(f()), _ => false, () => false, _ => { },
            viewNameSuggester: suggester,
            suggestTimeout: TimeSpan.FromSeconds(10));
        server.Start();

        var requestTask = SendJsonAsync(pipe, """{"v":1,"op":"suggest-view-name","titles":"Q3 Forecast.xlsx","auto":false}""");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var stopTask = server.StopAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        Assert.False(stopTask.IsCompleted);

        // New connections are refused once StopAsync has started.
        var opener = new FocusPipeOpener(pipe, connectTimeout: TimeSpan.FromMilliseconds(100));
        Assert.Equal(WorkspaceOpenResult.NotRunning, await opener.OpenTaskAsync(Guid.NewGuid(), "Late", null, CancellationToken.None));

        release.SetResult(new ViewNameSuggestion(ViewNameStatus.Ok, "Q3 Budget"));
        Assert.True(await stopTask.WaitAsync(TimeSpan.FromSeconds(2)));
        await requestTask.WaitAsync(TimeSpan.FromSeconds(2));

        // Dispose is safe and idempotent after StopAsync.
        server.Dispose();
        server.Dispose();

        // 2. StopAsync returns false when an in-flight handler does not finish within the bounded timeout.
        var stuckEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stuckRelease = new TaskCompletionSource<ViewNameSuggestion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stuckSuggester = new StubViewNameSuggester(async (_, _, _) =>
        {
            stuckEntered.TrySetResult();
            return await stuckRelease.Task;
        });

        var stuckPipe = UniquePipe();
        using var stuckServer = new FocusPipeServer(
            stuckPipe, core, clock, f => Task.FromResult(f()), _ => false, () => false, _ => { },
            viewNameSuggester: stuckSuggester,
            suggestTimeout: TimeSpan.FromSeconds(10));
        stuckServer.Start();

        try
        {
            var stuckRequest = SendJsonAsync(stuckPipe, """{"v":1,"op":"suggest-view-name","titles":"Q3 Forecast.xlsx","auto":false}""");
            await stuckEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.False(await stuckServer.StopAsync(TimeSpan.FromMilliseconds(100)));

            stuckRelease.SetResult(new ViewNameSuggestion(ViewNameStatus.Ok, "Q3 Budget"));
            Assert.True(await stuckServer.StopAsync(TimeSpan.FromSeconds(2)));
            try { await stuckRequest.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception) { }
        }
        finally
        {
            stuckRelease.TrySetResult(new ViewNameSuggestion(ViewNameStatus.Ok, "Q3 Budget"));
        }
    }

    [Fact]
    public async Task Pipe_server_post_lock_deadline_rejects_timed_out_create_task_and_add_note()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var (store, core, task) = CreateStoreWithTask(clock, "Existing task");
        using var _ = store;

        var pipe = UniquePipe();
        using var server = new FocusPipeServer(
            pipe, core, clock, f => Task.FromResult(f()), _ => false, () => false, _ => { },
            connectionTimeout: TimeSpan.FromMilliseconds(150));
        server.Start();

        using var lockHeld = new ManualResetEventSlim();
        using var releaseLock = new ManualResetEventSlim();
        var blocker = Task.Run(() => store.Atomic(() =>
        {
            lockHeld.Set();
            releaseLock.Wait(TimeSpan.FromSeconds(5));
            return 0;
        }));

        try
        {
            Assert.True(lockHeld.Wait(TimeSpan.FromSeconds(2)));

            // Send create-task and add-note while the store lock is held past connectionTimeout.
            var createReply = SendJsonAsync(pipe, """{"v":1,"op":"create-task","title":"Should not be created","source":"web"}""");
            var noteReply = SendJsonAsync(pipe, $$$"""{"v":1,"op":"add-note","task":"{{{task.Id:N}}}","text":"Should not be added"}""");

            // Both requests time out without receiving an ok reply.
            Assert.Null(await createReply.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Null(await noteReply.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            releaseLock.Set();
        }

        await blocker.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(core.WaitForPendingWork(TimeSpan.FromSeconds(2)));
        Assert.True(await server.StopAsync(TimeSpan.FromSeconds(2)));

        // Neither timed-out mutation took effect once the store lock was released.
        Assert.Single(core.Service.AllTasks());
        Assert.DoesNotContain(core.Service.History(task.Id), e => e.Kind == TaskEventKind.Comment);
    }

    private static (FocusPipeServer Server, CoreGateway Core, TaskItem Task) ReplyServer(IMailReplyOpener? opener, bool quitting = false)
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
        var (_, core, task) = CreateStoreWithTask(clock);
        var server = new FocusPipeServer(UniquePipe(), core, clock, f => Task.FromResult(f()), _ => false, () => quitting, _ => { }, mailReplyOpener: opener);
        return (server, core, task);
    }

    private static Task<string?> SendReplyAsync(FocusPipeServer server, string json) =>
        server.ProcessRequestAsync(Encoding.UTF8.GetBytes(json), CancellationToken.None);

    private static string ReplyJson(Guid task, string paths, string? replyAll = null) =>
        $$$"""{"v":1,"op":"reply-with-attachments","task":"{{{task:N}}}"{{{(replyAll is null ? "" : $",\"replyAll\":{replyAll}")}}},"paths":{{{paths}}}}""";

    private static string JsonPaths(params string[] paths) => JsonSerializer.Serialize(paths);

    private const string BadRequest = """{"v":1,"ok":false,"error":"bad-request"}""";

    [Fact]
    public async Task Reply_with_attachments_answers_bad_request_to_a_unc_path()
    {
        var opener = new SpyReplyOpener(MailOpenResult.Opened);
        var (server, _, task) = ReplyServer(opener);
        using (server)
            Assert.Equal(BadRequest, await SendReplyAsync(server, ReplyJson(task.Id, JsonPaths(@"\\server\share\a.xlsx"))));
        Assert.Empty(opener.Requests);
    }

    [Fact]
    public async Task Reply_with_attachments_finds_an_opener_made_after_the_server()
    {
        // At start-up the Focus server is made before Outlook sync: the opener must be read per request.
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
        var (_, core, task) = CreateStoreWithTask(clock);
        SpyReplyOpener? opener = null;
        using var file = new TempFile();
        using (var server = new FocusPipeServer(UniquePipe(), core, clock, f => Task.FromResult(f()), _ => false, () => false, _ => { },
                   mailReplyOpenerProvider: () => opener))
        {
            Assert.Equal("""{"v":1,"ok":false,"error":"unavailable"}""", await SendReplyAsync(server, ReplyJson(task.Id, JsonPaths(file.Path))));

            opener = new SpyReplyOpener(MailOpenResult.Opened);
            Assert.Equal("""{"v":1,"ok":true,"attached":1}""", await SendReplyAsync(server, ReplyJson(task.Id, JsonPaths(file.Path))));
        }
        Assert.Equal([file.Path], Assert.Single(opener.Requests).FilePaths);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"C:\\\\a.txt\"")]
    [InlineData("[1]")]
    [InlineData("[\"\"]")]
    [InlineData("[\"relative.txt\"]")]
    [InlineData("[\"\\\\\\\\server\\\\share\\\\a.txt\"]")]
    [InlineData("[\"C:a.txt\"]")]
    [InlineData("[\"C:\\\\1\",\"C:\\\\2\",\"C:\\\\3\",\"C:\\\\4\",\"C:\\\\5\",\"C:\\\\6\",\"C:\\\\7\",\"C:\\\\8\",\"C:\\\\9\",\"C:\\\\10\",\"C:\\\\11\"]")]
    public async Task Reply_with_attachments_answers_bad_request_to_malformed_paths(string paths)
    {
        var opener = new SpyReplyOpener(MailOpenResult.Opened);
        var (server, _, task) = ReplyServer(opener);
        using (server)
            Assert.Equal(BadRequest, await SendReplyAsync(server, ReplyJson(task.Id, paths)));
        Assert.Empty(opener.Requests);
    }

    [Fact]
    public async Task Reply_with_attachments_rejects_a_bad_replyAll_extra_property_missing_or_nested_paths()
    {
        var opener = new SpyReplyOpener(MailOpenResult.Opened);
        var (server, _, task) = ReplyServer(opener);
        using var file = new TempFile();
        using (server)
        {
            Assert.Equal(BadRequest, await SendReplyAsync(server, ReplyJson(task.Id, JsonPaths(file.Path), "\"yes\"")));
            Assert.Equal(BadRequest, await SendReplyAsync(server, $$$"""{"v":1,"op":"reply-with-attachments","task":"{{{task.Id:N}}}"}"""));
            // Too deep for the reader (MaxDepth 2): unparseable, so no answer, like any malformed request.
            Assert.Null(await SendReplyAsync(server, ReplyJson(task.Id, "[[\"C:\\\\a.txt\"]]")));
            Assert.Null(await SendReplyAsync(server, $$$"""{"v":1,"op":"reply-with-attachments","task":"{{{task.Id:N}}}","paths":{{{JsonPaths(file.Path)}}},"send":true}"""));
            Assert.Null(await SendReplyAsync(server, $$$"""{"v":1,"op":"reply-with-attachments","task":"nope","paths":{{{JsonPaths(file.Path)}}}}"""));
        }
        Assert.Empty(opener.Requests);
    }

    [Fact]
    public async Task Reply_with_attachments_answers_not_found_no_mail_and_no_files()
    {
        var opener = new SpyReplyOpener(MailOpenResult.Opened);
        var (server, core, task) = ReplyServer(opener);
        using var file = new TempFile();
        using (server)
        {
            Assert.Equal("""{"v":1,"ok":false,"error":"not-found"}""",
                await SendReplyAsync(server, ReplyJson(Guid.NewGuid(), JsonPaths(file.Path))));

            var capture = core.Service.CreateFromFocus("Call the venue", null).Task;
            Assert.Equal("""{"v":1,"ok":false,"error":"no-mail"}""",
                await SendReplyAsync(server, ReplyJson(capture.Id, JsonPaths(file.Path))));

            var missing = Path.Combine(Path.GetTempPath(), "taskapp-missing-" + Guid.NewGuid().ToString("N") + ".xlsx");
            Assert.Equal("""{"v":1,"ok":false,"error":"no-files"}""",
                await SendReplyAsync(server, ReplyJson(task.Id, JsonPaths(missing))));
        }
        Assert.Empty(opener.Requests);
    }

    [Fact]
    public async Task Reply_with_attachments_forwards_the_mail_replyAll_and_existing_paths()
    {
        var opener = new SpyReplyOpener(MailOpenResult.Opened);
        var (server, _, task) = ReplyServer(opener);
        using var a = new TempFile();
        using var b = new TempFile();
        var missing = Path.Combine(Path.GetTempPath(), "taskapp-missing-" + Guid.NewGuid().ToString("N") + ".docx");
        using (server)
        {
            Assert.Equal("""{"v":1,"ok":true,"attached":2}""",
                await SendReplyAsync(server, ReplyJson(task.Id, JsonPaths(a.Path, missing, b.Path, a.Path))));
            Assert.Equal("""{"v":1,"ok":true,"attached":1}""",
                await SendReplyAsync(server, ReplyJson(task.Id, JsonPaths(b.Path), "false")));
        }

        Assert.Equal(2, opener.Requests.Count);
        Assert.Equal(TaskMail.IdOf(task), opener.Requests[0].MailEntryId);
        Assert.True(opener.Requests[0].ReplyAll); // omitted means reply all
        Assert.Equal([a.Path, b.Path], opener.Requests[0].FilePaths);
        Assert.False(opener.Requests[1].ReplyAll);
        Assert.Equal([b.Path], opener.Requests[1].FilePaths);
    }

    [Theory]
    [InlineData(MailOpenResult.NotRunning, "outlook-not-running")]
    [InlineData(MailOpenResult.NotFound, "mail-not-found")]
    [InlineData(MailOpenResult.Unavailable, "unavailable")]
    public async Task Reply_with_attachments_maps_each_outlook_miss(MailOpenResult status, string error)
    {
        var (server, _, task) = ReplyServer(new SpyReplyOpener(status));
        using var file = new TempFile();
        using (server)
            Assert.Equal($$"""{"v":1,"ok":false,"error":"{{error}}"}""", await SendReplyAsync(server, ReplyJson(task.Id, JsonPaths(file.Path))));
    }

    [Fact]
    public async Task Reply_with_attachments_without_an_opener_or_while_quitting_does_nothing()
    {
        using var file = new TempFile();
        var (noOpener, _, task) = ReplyServer(null);
        using (noOpener)
            Assert.Equal("""{"v":1,"ok":false,"error":"unavailable"}""", await SendReplyAsync(noOpener, ReplyJson(task.Id, JsonPaths(file.Path))));

        var spy = new SpyReplyOpener(MailOpenResult.Opened);
        var (quitting, _, task2) = ReplyServer(spy, quitting: true);
        using (quitting)
            Assert.Equal("""{"v":1,"ok":false,"error":"quitting"}""", await SendReplyAsync(quitting, ReplyJson(task2.Id, JsonPaths(file.Path))));
        Assert.Empty(spy.Requests);
    }

    [Fact]
    public void Reply_paths_must_be_local_and_fully_qualified()
    {
        Assert.True(FocusPipeServer.IsLocalFullPath(@"C:\Work\Q3 numbers.xlsx"));
        Assert.False(FocusPipeServer.IsLocalFullPath(@"\\server\share\a.xlsx"));
        Assert.False(FocusPipeServer.IsLocalFullPath(@"\\?\C:\a.xlsx"));
        Assert.False(FocusPipeServer.IsLocalFullPath(@"\/server\share\a.xlsx"));
        Assert.False(FocusPipeServer.IsLocalFullPath(@"/\server\share\a.xlsx"));
        Assert.False(FocusPipeServer.IsLocalFullPath(@"\?\C:\a.xlsx"));
        Assert.False(FocusPipeServer.IsLocalFullPath(@"/?\C:\a.xlsx"));
        Assert.False(FocusPipeServer.IsLocalFullPath("//server/share/a.xlsx"));
        Assert.False(FocusPipeServer.IsLocalFullPath(@"\Work\a.xlsx"));
        Assert.False(FocusPipeServer.IsLocalFullPath("a.xlsx"));
    }

    private sealed class TempFile : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskapp-reply-" + Guid.NewGuid().ToString("N") + ".txt");
        public TempFile() => File.WriteAllText(Path, "fictional test attachment");
        public void Dispose() { try { File.Delete(Path); } catch (IOException) { } }
    }

    private sealed class SpyReplyOpener(MailOpenResult status) : IMailReplyOpener
    {
        public List<MailReplyRequest> Requests { get; } = [];
        public Task<MailReplyResult> OpenReplyWithAttachmentsAsync(MailReplyRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new MailReplyResult(status, status == MailOpenResult.Opened ? request.FilePaths.Count : 0));
        }
    }

    private sealed class StubViewNameSuggester(Func<IReadOnlyList<string>, bool, CancellationToken, Task<ViewNameSuggestion>> handler) : IViewNameSuggester
    {
        public Task<ViewNameSuggestion> SuggestAsync(IReadOnlyList<string> titles, bool auto, CancellationToken cancellationToken) =>
            handler(titles, auto, cancellationToken);
    }

    private sealed class SpyThemeOpener(Action onTheme) : IWorkspaceOpener
    {
        public Task<WorkspaceOpenResult> OpenTaskAsync(Guid taskId, string title, string? mailId, CancellationToken cancellationToken) =>
            Task.FromResult(WorkspaceOpenResult.Opened);
        public Task SendTaskStateAsync(TaskStateUpdate update, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendTaskDoneAsync(Guid taskId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendTaskReopenedAsync(Guid taskId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendThemeAsync(ThemeMode theme, CancellationToken cancellationToken)
        {
            onTheme();
            return Task.CompletedTask;
        }
    }

    private sealed class DummyHotkeyRegistrar : IHotkeyRegistrar
    {
        public HotkeyRefusal? TryApply(HotkeySlot slot, string hotkey) => null;
        public string? ProblemWith(HotkeySlot slot) => null;
    }
}
