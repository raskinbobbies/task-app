using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using TaskApp.App.Shell;

namespace TaskApp.App.Tests;

/// <summary>The single-instance pipe, under names made up for each test: never Task's own, so a running Task is not touched.</summary>
public class SingleInstanceTests
{
    private readonly string _name = "TaskApp.Tests." + Guid.NewGuid().ToString("N");
    private readonly ConcurrentQueue<string> _log = new();

    private SingleInstance Create() => new(_name, _log.Enqueue);

    private NamedPipeServerStream Server(string pipe) =>
        new(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static uint Session => (uint)Process.GetCurrentProcess().SessionId;

    [Fact]
    public void A_second_copy_reaches_the_first()
    {
        using var first = Create();
        using var second = Create();
        var got = new BlockingCollection<string>();
        first.Listen(got.Add);

        Assert.False(second.IsPrimary);
        Assert.True(second.SendToPrimary("quit"));
        Assert.True(got.TryTake(out var command, TimeSpan.FromSeconds(5)));
        Assert.Equal("quit", command);
    }

    [Fact]
    public void The_pipe_is_per_session_so_another_accounts_Task_does_not_block_it()
    {
        Assert.NotEqual(SingleInstance.PipeFor("x", 1), SingleInstance.PipeFor("x", 2));

        // The whole-PC name is taken, as by an older Task in another account.
        using var other = Server(_name);
        using var first = Create();
        using var second = Create();
        first.Listen(_ => { });

        Assert.True(second.SendToPrimary("ping"));
        Assert.Empty(_log);
    }

    [Fact]
    public async Task A_copy_on_the_old_pipe_name_is_still_reached()
    {
        using var old = Server(_name);
        var command = Task.Run(async () =>
        {
            await old.WaitForConnectionAsync();
            using var reader = new StreamReader(old, leaveOpen: true);
            await using var writer = new StreamWriter(old, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync("PID:0");
            var line = await reader.ReadLineAsync();
            await writer.WriteLineAsync("OK");
            return line;
        });
        using var instance = Create();

        Assert.True(instance.SendToPrimary("quit"));
        Assert.Equal("quit", await command.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_frozen_copy_does_not_hold_a_launch_for_ever(bool saysPid)
    {
        using var frozen = Server(SingleInstance.PipeFor(_name, Session));
        var connected = frozen.WaitForConnectionAsync();
        if (saysPid) _ = connected.ContinueWith(_ => frozen.WriteAsync("PID:0\n"u8.ToArray()).AsTask(), TaskScheduler.Default);
        using var instance = Create();

        var answered = await Task.Run(() => instance.SendToPrimary("quit")).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.False(answered);
        Assert.True(connected.IsCompletedSuccessfully);
    }

    /// <summary>One connection: says nothing for <paramref name="silent"/>, then answers and returns the command.</summary>
    private async Task<string?> Serve(string pipe, TimeSpan silent)
    {
        using var server = Server(pipe);
        await server.WaitForConnectionAsync();
        await Task.Delay(silent);
        using var reader = new StreamReader(server, leaveOpen: true);
        await server.WriteAsync("PID:0\n"u8.ToArray());
        var command = await reader.ReadLineAsync();
        await server.WriteAsync("OK\n"u8.ToArray());
        server.WaitForPipeDrain();
        return command;
    }

    [Theory]
    [InlineData("quit", true)]
    [InlineData("open", false)]
    public async Task A_copy_slower_than_one_wait_still_gets_the_quit(string command, bool reached)
    {
        var pipe = SingleInstance.PipeFor(_name, Session);
        var got = Task.Run(async () =>
        {
            try { return await Serve(pipe, SingleInstance.ReplyTimeout + TimeSpan.FromSeconds(1)); }
            catch (IOException) { return await Serve(pipe, TimeSpan.Zero); } // the first launch hung up
        });
        using var instance = Create();

        Assert.Equal(reached, await Task.Run(() => instance.SendToPrimary(command)));
        if (reached) Assert.Equal(command, await got.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task A_silent_old_copy_in_another_session_does_not_end_the_tries()
    {
        // This copy believes it is in another session than the (real) one the old pipe's server runs in.
        using var foreign = Server(_name);
        _ = foreign.WaitForConnectionAsync();
        using var instance = new SingleInstance(_name, _log.Enqueue, Session + 1);
        var ours = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2)); // up only after the old name was asked
            return await Serve(SingleInstance.PipeFor(_name, Session + 1), TimeSpan.Zero);
        });

        Assert.True(await Task.Run(() => instance.SendToPrimary("open")));
        Assert.Equal("open", await ours.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task A_launch_that_hangs_up_without_a_word_opens_nothing()
    {
        using var first = Create();
        var got = new BlockingCollection<string>();
        first.Listen(got.Add);
        using (var client = new NamedPipeClientStream(".", SingleInstance.PipeFor(_name, Session), PipeDirection.InOut, PipeOptions.CurrentUserOnly))
        {
            client.Connect(5000);
            using var reader = new StreamReader(client, leaveOpen: true);
            Assert.StartsWith("PID:", await reader.ReadLineAsync());
        }
        using var second = Create();
        Assert.True(second.SendToPrimary("ping"));
        Assert.True(got.TryTake(out var command, TimeSpan.FromSeconds(5)));
        Assert.Equal("ping", command);
    }
}
