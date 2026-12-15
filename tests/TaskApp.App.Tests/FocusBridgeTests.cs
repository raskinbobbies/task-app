using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using TaskApp.App.Shell;
using TaskApp.Ui;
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
    }
}
