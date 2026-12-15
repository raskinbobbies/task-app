using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Now;

namespace TaskApp.App.Shell;

/// <summary>
/// Local, current-user-only named-pipe server (<c>TaskApp.Focus.v1.&lt;session&gt;</c>) that receives Step 2a
/// commands from Focus on this PC (<c>complete-task</c>, <c>snooze-task</c>, <c>keep-going</c>).
/// One connection at a time, 4 KiB request cap, 2 s per-connection timeout, never steals focus.
/// </summary>
public sealed class FocusPipeServer : IDisposable
{
    public const int ProtocolVersion = 1;
    internal const int MaxRequestBytes = 4096;
    internal const int InBufferSize = 4098;
    internal const int OutBufferSize = 512;

    internal static readonly TimeSpan DefaultConnectionTimeout = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan DefaultDispatchTimeout = TimeSpan.FromSeconds(2);

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        MaxDepth = 1,
        AllowDuplicateProperties = false,
    };

    private readonly string _pipeName;
    private readonly CoreGateway _core;
    private readonly TimeProvider _clock;
    private readonly Func<Func<bool>, Task<bool>> _invokeOnUi;
    private readonly Func<Guid, bool> _tryKeepGoing;
    private readonly Func<bool> _isQuitting;
    private readonly Action<string> _log;
    private readonly TimeSpan _connectionTimeout;
    private readonly TimeSpan _dispatchTimeout;
    private readonly CancellationTokenSource _stop = new();
    private int _started;

    public FocusPipeServer(
        CoreGateway core,
        TimeProvider clock,
        Func<Func<bool>, Task<bool>> invokeOnUi,
        Func<Guid, bool> tryKeepGoing,
        Func<bool> isQuitting,
        Action<string>? log = null)
        : this(PipeNameFor(Process.GetCurrentProcess().SessionId), core, clock, invokeOnUi, tryKeepGoing, isQuitting, log) { }

    /// <summary>For tests, which must pass their own pipe name so a real Focus instance is never contacted.</summary>
    internal FocusPipeServer(
        string pipeName,
        CoreGateway core,
        TimeProvider clock,
        Func<Func<bool>, Task<bool>> invokeOnUi,
        Func<Guid, bool> tryKeepGoing,
        Func<bool> isQuitting,
        Action<string>? log = null,
        TimeSpan? connectionTimeout = null,
        TimeSpan? dispatchTimeout = null)
    {
        _pipeName = pipeName;
        _core = core;
        _clock = clock;
        _invokeOnUi = invokeOnUi;
        _tryKeepGoing = tryKeepGoing;
        _isQuitting = isQuitting;
        _log = log ?? AppLog.Write;
        _connectionTimeout = connectionTimeout ?? DefaultConnectionTimeout;
        _dispatchTimeout = dispatchTimeout ?? DefaultDispatchTimeout;
    }

    internal static string PipeNameFor(int sessionId) => $"TaskApp.Focus.v1.{sessionId}";

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        var stop = _stop.Token;
        _ = Task.Run(() => ListenLoopAsync(stop));
    }

    public void Stop() => _stop.Cancel();

    public void Dispose() => Stop();

    private async Task ListenLoopAsync(CancellationToken stop)
    {
        var retry = new ListenRetry();
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                    InBufferSize,
                    OutBufferSize);
                await server.WaitForConnectionAsync(stop).ConfigureAwait(false);
                retry.Connected();

                await HandleConnectionAsync(server, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex)
            {
                var (wait, log) = retry.Failed();
                if (log) _log($"focus pipe server: {ex.GetType().Name}: {ex.Message}");
                try { await Task.Delay(wait, stop).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream server, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(_connectionTimeout);
        try
        {
            var raw = await ReadRequestLineAsync(server, timeout.Token).ConfigureAwait(false);
            if (raw is null) return;

            var reply = await ProcessRequestAsync(raw.Value, timeout.Token).ConfigureAwait(false);
            if (reply is null) return;

            var bytes = Encoding.UTF8.GetBytes(reply + "\n");
            await server.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
            await server.FlushAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (TimeoutException) { }
        catch (IOException) { }
    }

    private static async Task<ReadOnlyMemory<byte>?> ReadRequestLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxRequestBytes];
        var total = 0;
        while (true)
        {
            if (total == buffer.Length) return null; // exceeds 4 KiB cap
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken).ConfigureAwait(false);
            if (read == 0) return null; // EOF before newline

            var newline = Array.IndexOf(buffer, (byte)'\n', total, read);
            if (newline >= 0)
            {
                var length = newline > 0 && buffer[newline - 1] == (byte)'\r' ? newline - 1 : newline;
                // Reject UTF-8 BOM.
                if (length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF) return null;
                return buffer.AsMemory(0, length);
            }

            total += read;
        }
    }

    internal async Task<string?> ProcessRequestAsync(ReadOnlyMemory<byte> raw, CancellationToken cancellationToken)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(raw, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            if (!root.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number || !vEl.TryGetInt32(out var version))
                return null;
            if (version != ProtocolVersion)
                return Error("version");

            if (_isQuitting())
                return Error("quitting");

            if (!root.TryGetProperty("op", out var opEl) || opEl.ValueKind != JsonValueKind.String || opEl.GetString() is not { } op)
                return null;

            return op switch
            {
                "complete-task" => await HandleCompleteTaskAsync(root).ConfigureAwait(false),
                "snooze-task" => await HandleSnoozeTaskAsync(root).ConfigureAwait(false),
                "keep-going" => await HandleKeepGoingAsync(root, cancellationToken).ConfigureAwait(false),
                _ => Error("unsupported"),
            };
        }
    }

    private async Task<string?> HandleCompleteTaskAsync(JsonElement root)
    {
        if (!HasOnlyProperties(root, "v", "op", "task") || !TryGetTaskId(root, out var taskId))
            return null;

        var outcome = await _core.ActAsync(s =>
        {
            var task = s.Get(taskId);
            if (task is null) return "not-found";
            if (!task.IsOpen) return "already-done";
            s.Done(taskId);
            return "ok";
        }).ConfigureAwait(false);

        return outcome == "ok" ? Ok("ok") : Error(outcome);
    }

    private async Task<string?> HandleSnoozeTaskAsync(JsonElement root)
    {
        if (!HasOnlyProperties(root, "v", "op", "task", "preset") || !TryGetTaskId(root, out var taskId))
            return null;

        if (!root.TryGetProperty("preset", out var presetEl) || presetEl.ValueKind != JsonValueKind.String)
            return Error("bad-request");

        var preset = presetEl.GetString();
        if (preset is not ("15m" or "1h" or "later-today" or "tomorrow"))
            return Error("bad-request");

        var outcome = await _core.ActAsync(s =>
        {
            var task = s.Get(taskId);
            if (task is null) return "not-found";
            if (!task.IsOpen) return "already-done";
            if (task.Direction == TaskDirection.Waiting) return "unsupported";

            var now = _clock.GetUtcNow();
            switch (preset)
            {
                case "15m":
                    s.Snooze(taskId, now + TimeSpan.FromMinutes(15));
                    break;
                case "1h":
                    s.Snooze(taskId, now + TimeSpan.FromHours(1));
                    break;
                case "later-today":
                    if (SnoozeTimes.LaterToday(now, _clock.LocalTimeZone) is { } later)
                        s.Snooze(taskId, later);
                    else
                        s.SnoozeUntilNextMorning(taskId);
                    break;
                case "tomorrow":
                    s.SnoozeUntilNextMorning(taskId);
                    break;
            }
            return "ok";
        }).ConfigureAwait(false);

        return outcome == "ok" ? Ok("ok") : Error(outcome);
    }

    private async Task<string?> HandleKeepGoingAsync(JsonElement root, CancellationToken cancellationToken)
    {
        if (!HasOnlyProperties(root, "v", "op", "task") || !TryGetTaskId(root, out var taskId))
            return null;

        var task = await _core.RunAsync(s => s.Get(taskId)).ConfigureAwait(false);
        if (task is null) return Error("not-found");
        if (!task.IsOpen) return Error("already-done");

        var deadline = Environment.TickCount64 + (long)_dispatchTimeout.TotalMilliseconds;
        var invokeTask = _invokeOnUi(() =>
            Environment.TickCount64 <= deadline && !cancellationToken.IsCancellationRequested && _tryKeepGoing(taskId));
        var kept = await invokeTask.WaitAsync(_dispatchTimeout, cancellationToken).ConfigureAwait(false);
        return kept ? Ok("ok") : Error("not-found");
    }

    private static bool HasOnlyProperties(JsonElement root, params string[] allowed)
    {
        foreach (var prop in root.EnumerateObject())
        {
            var match = false;
            foreach (var name in allowed)
            {
                if (prop.NameEquals(name)) { match = true; break; }
            }
            if (!match) return false;
        }
        return true;
    }

    private static bool TryGetTaskId(JsonElement root, out Guid taskId)
    {
        taskId = default;
        if (!root.TryGetProperty("task", out var taskEl) || taskEl.ValueKind != JsonValueKind.String)
            return false;
        var text = taskEl.GetString();
        return text is { Length: 32 } && Guid.TryParseExact(text, "N", out taskId);
    }

    private static string Ok(string result) =>
        JsonSerializer.Serialize(new OkReply(ProtocolVersion, true, result));

    private static string Error(string error) =>
        JsonSerializer.Serialize(new ErrorReply(ProtocolVersion, false, error));

    private sealed record OkReply(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("result")] string Result);

    private sealed record ErrorReply(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("error")] string Error);
}
