using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using TaskApp.Ui;

namespace TaskApp.App.Shell;

/// <summary>
/// One running copy per user session (ported from Drop's SingleInstanceCoordinator). The first copy owns a mutex
/// and listens on a pipe; a later launch sends "open" to it and exits. A copy that is quitting stops listening first
/// and lets go of the mutex last, so a launch in between can tell it is closing (see <see cref="TaskApp.Ui.InstanceHandover"/>).
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private const string Name = "TaskApp.SingleInstance.0E5B7C1A";
    private Mutex? _mutex;
    private static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(2);
    /// <summary>For the whole exchange. Longer than <see cref="ClientTimeout"/>, so a copy that is only busy with a stalled
    /// launch still answers this one.</summary>
    internal static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(4);
    internal const int QuitExchanges = 3;
    private static readonly uint SessionId = (uint)System.Diagnostics.Process.GetCurrentProcess().SessionId;
    private readonly CancellationTokenSource _stop = new();
    private readonly string _name, _pipe, _oldPipe;
    private readonly uint _session;
    private readonly Action<string> _log;

    public SingleInstance() : this(Name, AppLog.Write) { }

    /// <summary>For tests, which must never use Task's own name.</summary>
    internal SingleInstance(string name, Action<string> log, uint? session = null)
    {
        _name = name;
        _session = session ?? SessionId;
        // Pipe names are shared by the whole PC, the mutex is not: with one pipe name, the Task of a second signed-in
        // account could not listen. The old name (no session) is only asked, never listened on.
        _pipe = PipeFor(name, _session);
        _oldPipe = name;
        _log = log;
        IsPrimary = TryClaim();
    }

    internal static string PipeFor(string name, uint session) => $"{name}.{session}";

    public bool IsPrimary { get; private set; }

    /// <summary>Takes the name if no other copy holds it. A copy that doesn't get it keeps no handle: holding one
    /// would keep the name alive after the old copy closes, and this copy could never take over.</summary>
    public bool TryClaim()
    {
        if (IsPrimary) return true;
        // "Local\" scopes the mutex to this logon session.
        var mutex = new Mutex(initiallyOwned: false, @"Local\" + _name, out var createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            return false;
        }
        _mutex = mutex;
        return IsPrimary = true;
    }

    /// <summary>Primary only: calls <paramref name="onCommand"/> (on a pool thread) for each command received.</summary>
    public void Listen(Action<string> onCommand)
    {
        if (!IsPrimary) throw new InvalidOperationException("Only the primary instance listens.");
        _ = Task.Run(async () =>
        {
            var retry = new ListenRetry();
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(_pipe, PipeDirection.InOut, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync(_stop.Token);
                    retry.Connected();

                    // A client that connects and then stalls must not block later launches.
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    timeout.CancelAfter(ClientTimeout);
                    using var reader = new StreamReader(server, leaveOpen: true);
                    await using var writer = new StreamWriter(server, leaveOpen: true) { AutoFlush = true };
                    await writer.WriteLineAsync($"PID:{Environment.ProcessId}".AsMemory(), timeout.Token);
                    // Hung up without a word: a launch that gave up waiting. It will ask again if it still wants something.
                    if (await reader.ReadLineAsync(timeout.Token) is not { } command) continue;
                    onCommand(command);
                    await writer.WriteLineAsync("OK".AsMemory(), timeout.Token);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    // Covers client timeouts and broken pipes: drop this client and keep listening.
                    var (wait, log) = retry.Failed();
                    if (log) _log($"single-instance listener: {ex.GetType().Name}: {ex.Message}");
                    try { await Task.Delay(wait, _stop.Token); }
                    catch (OperationCanceledException) { }
                }
            }
        });
    }

    /// <summary>Secondary only: asks the primary to run <paramref name="command"/>. False if it didn't answer. A copy
    /// from before 2026-12-15 listens on the old name, so that is tried second.</summary>
    /// <param name="attempts">Tries, 100 ms apart, each waiting up to 500 ms for the pipe (and 100 ms for the old one).
    /// A copy that takes the connection and then says nothing for <see cref="ReplyTimeout"/> ends them, except for "quit":
    /// setup waits for that one, and a copy Windows has paged out can need longer, so it gets
    /// <see cref="QuitExchanges"/> such waits.</param>
    public bool SendToPrimary(string command, int attempts = 10)
    {
        var askOld = true;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var pipe = _pipe;
            var reply = Ask(pipe, command, 500);
            if (reply == Reply.Nobody && askOld) reply = Ask(pipe = _oldPipe, command, 100);
            if (reply is Reply.Yes or Reply.No) return reply == Reply.Yes;
            if (reply == Reply.TimedOut) return command == App.QuitCommand && AskSlow(pipe, command);
            // Only one copy on the PC can hold the old name, so ours isn't there: don't wait for that one again.
            if (reply == Reply.NotOurs) askOld = false;
            Thread.Sleep(100);
        }
        return false;
    }

    /// <summary>The rest of the <see cref="QuitExchanges"/>. The copy can't take a new connection until it has noticed that the
    /// last one hung up, so connecting gets the long wait too: a frozen copy costs 12 s in all.</summary>
    private bool AskSlow(string pipe, string command)
    {
        for (var i = 1; i < QuitExchanges; i++)
            if (Ask(pipe, command, (int)ReplyTimeout.TotalMilliseconds) is var reply and (Reply.Yes or Reply.No)) return reply == Reply.Yes;
        return false;
    }

    /// <summary>What one try on one pipe gave. NotOurs: the copy there runs in another session.</summary>
    private enum Reply { Nobody, NotOurs, TimedOut, No, Yes }

    private Reply Ask(string pipe, string command, int connectMs)
    {
        var ours = true;
        try
        {
            using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            client.Connect(connectMs);
            // The old name is one for the whole PC: the copy there can be in another session. Hanging up without a word
            // would read as "open" to it, so it gets the command that does nothing.
            ours = pipe != _oldPipe || !GetNamedPipeServerSessionId(client.SafePipeHandle, out var session) || session == _session;
            // On the pool: this runs on the UI thread, and the awaits must not wait for it.
            var answered = Task.Run(() => Exchange(client, ours ? command : "ping")).GetAwaiter().GetResult();
            return !ours ? Reply.NotOurs : answered ? Reply.Yes : Reply.No;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return ours ? Reply.Nobody : Reply.NotOurs; // nobody there, busy, hung up, or another account's
        }
        catch (OperationCanceledException)
        {
            return ours ? Reply.TimedOut : Reply.NotOurs;
        }
    }

    private static async Task<bool> Exchange(NamedPipeClientStream client, string command)
    {
        using var limit = new CancellationTokenSource(ReplyTimeout);
        using var reader = new StreamReader(client, leaveOpen: true);
        // Let the primary bring its window to the front; Windows blocks that otherwise.
        var pidLine = await reader.ReadLineAsync(limit.Token);
        if (pidLine?.StartsWith("PID:", StringComparison.Ordinal) == true && uint.TryParse(pidLine[4..], out var pid))
            AllowSetForegroundWindow(pid);
        // Straight to the pipe: a StreamWriter would flush again, without a limit, when it is disposed.
        await client.WriteAsync(System.Text.Encoding.UTF8.GetBytes(command + "\n"), limit.Token);
        return await reader.ReadLineAsync(limit.Token) == "OK";
    }

    /// <summary>Stops answering launches, first thing on quit: a launch then knows this copy is closing instead
    /// of handing its command to a copy that will never act on it.</summary>
    public void StopListening() => _stop.Cancel();

    /// <summary>Lets go of the name (last thing on quit).</summary>
    public void Dispose()
    {
        _stop.Cancel();
        _mutex?.Dispose();
        _mutex = null;
    }

    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint sessionId);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint processId);
}
