using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using TaskApp.App.Shell;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Now;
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
        public Task<WorkspaceOpenResult> OpenTaskAsync(Guid taskId, string title, string? mailId, CancellationToken cancellationToken) => task;
        public Task SendTaskStateAsync(TaskStateUpdate update, CancellationToken cancellationToken) => Task.CompletedTask;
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
}
