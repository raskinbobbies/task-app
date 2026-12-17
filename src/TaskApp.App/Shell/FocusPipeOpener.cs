using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using TaskApp.Ui;
using TaskApp.Ui.Settings;

namespace TaskApp.App.Shell;

/// <summary>
/// Connects to Focus on this PC over a local, current-user-only named pipe (<c>FocusApp.Tasks.v1.&lt;session&gt;</c>),
/// sends one line of JSON, reads one line, and disconnects. Never blocks the UI thread or starts Focus.
/// </summary>
public sealed class FocusPipeOpener : IWorkspaceOpener
{
    public const int ProtocolVersion = 1;
    internal const int MaxReplyBytes = 4096;

    internal static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan DefaultExchangeTimeout = TimeSpan.FromSeconds(2);

    private readonly string _pipeName;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _exchangeTimeout;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public FocusPipeOpener() : this(PipeNameFor(Process.GetCurrentProcess().SessionId)) { }

    /// <summary>For tests, which must pass their own pipe name so a real Focus instance is never contacted.</summary>
    internal FocusPipeOpener(string pipeName, TimeSpan? connectTimeout = null, TimeSpan? exchangeTimeout = null)
    {
        _pipeName = pipeName;
        _connectTimeout = connectTimeout ?? DefaultConnectTimeout;
        _exchangeTimeout = exchangeTimeout ?? DefaultExchangeTimeout;
    }

    internal static string PipeNameFor(int sessionId) => $"FocusApp.Tasks.v1.{sessionId}";

    private const uint NmpwaitNowait = 1;
    private const int ErrorSemTimeout = 121;
    private const int ErrorPipeBusy = 231;

    /// <summary>
    /// Fast, non-blocking, zero-connection check for whether Focus's named pipe exists on this machine.
    /// Uses <c>WaitNamedPipeW(..., NMPWAIT_NOWAIT)</c> so it never opens a pipe connection, never blocks the UI thread,
    /// never launches Focus, and returns <c>false</c> on any error.
    /// </summary>
    public bool IsAvailable
    {
        get
        {
            if (string.IsNullOrEmpty(_pipeName)) return false;
            try
            {
                if (WaitNamedPipeW(@"\\.\pipe\" + _pipeName, NmpwaitNowait)) return true;
                var error = Marshal.GetLastWin32Error();
                return error is ErrorSemTimeout or ErrorPipeBusy;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    public async Task<WorkspaceOpenResult> OpenTaskAsync(Guid taskId, string title, string? mailId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var client = new NamedPipeClientStream(
                ".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(_connectTimeout);
            try
            {
                await client.ConnectAsync(connectCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return WorkspaceOpenResult.NotRunning;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                return WorkspaceOpenResult.NotRunning;
            }

            // Best-effort: allow Focus to bring its choice box or view window to the front.
            try
            {
                if (GetNamedPipeServerProcessId(client.SafePipeHandle, out var pid) && pid != 0)
                    AllowSetForegroundWindow(pid);
            }
            catch (Exception) { }

            using var exchangeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            exchangeCts.CancelAfter(_exchangeTimeout);
            try
            {
                var payload = new OpenTaskRequest(
                    ProtocolVersion,
                    "open-task",
                    taskId.ToString("N"),
                    WorkspaceOpen.SanitizeTitle(title),
                    string.IsNullOrEmpty(mailId) ? null : mailId);
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload) + "\n");
                // Straight to the pipe: a StreamWriter flushes synchronously on Dispose().
                await client.WriteAsync(bytes, exchangeCts.Token).ConfigureAwait(false);

                var line = await ReadReplyLineAsync(client, exchangeCts.Token).ConfigureAwait(false);
                return ParseReply(line);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return WorkspaceOpenResult.NoAnswer;
            }
            catch (IOException)
            {
                return WorkspaceOpenResult.NoAnswer;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task SendTaskStateAsync(TaskStateUpdate update, CancellationToken cancellationToken)
    {
        var state = update.State switch
        {
            TaskStateKind.Running => "running",
            TaskStateKind.Ended => "ended",
            _ => "idle",
        };
        var payload = new TaskStateRequest(
            ProtocolVersion,
            "task-state",
            state,
            update.TaskId?.ToString("N"),
            update.State == TaskStateKind.Idle ? null : WorkspaceOpen.SanitizeTitle(update.Title),
            update.State == TaskStateKind.Running && update.EndsAt is { } endsAt
                ? endsAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
                : null,
            update.State == TaskStateKind.Idle ? null : WorkspaceOpen.SanitizeNextStep(update.NextStep));
        return SendBestEffortAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload) + "\n"), cancellationToken);
    }

    public Task SendTaskDoneAsync(Guid taskId, CancellationToken cancellationToken)
    {
        var payload = new TaskLifecycleRequest(ProtocolVersion, "task-done", taskId.ToString("N"));
        return SendBestEffortAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload) + "\n"), cancellationToken);
    }

    public Task SendTaskReopenedAsync(Guid taskId, CancellationToken cancellationToken)
    {
        var payload = new TaskLifecycleRequest(ProtocolVersion, "task-reopened", taskId.ToString("N"));
        return SendBestEffortAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload) + "\n"), cancellationToken);
    }

    public Task SendThemeAsync(ThemeMode theme, CancellationToken cancellationToken)
    {
        var payload = new SetThemeRequest(ProtocolVersion, "set-theme", WorkspaceOpen.FormatTheme(theme));
        return SendBestEffortAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload) + "\n"), cancellationToken);
    }

    private async Task SendBestEffortAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            await using var client = new NamedPipeClientStream(
                ".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(_connectTimeout);
            try
            {
                await client.ConnectAsync(connectCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or UnauthorizedAccessException)
            {
                return;
            }

            using var exchangeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            exchangeCts.CancelAfter(_exchangeTimeout);
            try
            {
                await client.WriteAsync(bytes, exchangeCts.Token).ConfigureAwait(false);
                await ReadReplyLineAsync(client, exchangeCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                // Best-effort passive notification.
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<string?> ReadReplyLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxReplyBytes];
        var total = 0;
        while (true)
        {
            if (total == buffer.Length) return null;
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return total == 0 ? null : Encoding.UTF8.GetString(buffer, 0, total).TrimEnd('\r');

            var newline = Array.IndexOf(buffer, (byte)'\n', total, read);
            if (newline >= 0)
                return Encoding.UTF8.GetString(buffer, 0, newline).TrimEnd('\r');

            total += read;
        }
    }

    internal static WorkspaceOpenResult ParseReply(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return WorkspaceOpenResult.NoAnswer;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return WorkspaceOpenResult.NoAnswer;
            if (!root.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number || !vEl.TryGetInt32(out var v))
                return WorkspaceOpenResult.NoAnswer;
            if (!root.TryGetProperty("ok", out var okEl) || okEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return WorkspaceOpenResult.NoAnswer;

            if (!okEl.GetBoolean())
            {
                if (!root.TryGetProperty("error", out var errEl) || errEl.ValueKind != JsonValueKind.String)
                    return WorkspaceOpenResult.NoAnswer;
                var error = errEl.GetString();
                if (error == "version") return WorkspaceOpenResult.VersionMismatch;
                if (v != ProtocolVersion) return WorkspaceOpenResult.NoAnswer;
                return error switch
                {
                    "busy" => WorkspaceOpenResult.Busy,
                    "quitting" => WorkspaceOpenResult.NotRunning,
                    _ => WorkspaceOpenResult.NoAnswer,
                };
            }

            if (v != ProtocolVersion) return WorkspaceOpenResult.NoAnswer;
            if (!root.TryGetProperty("result", out var resEl) || resEl.ValueKind != JsonValueKind.String)
                return WorkspaceOpenResult.NoAnswer;
            return resEl.GetString() is "opened" or "asking" ? WorkspaceOpenResult.Opened : WorkspaceOpenResult.NoAnswer;
        }
        catch (JsonException)
        {
            return WorkspaceOpenResult.NoAnswer;
        }
    }

    private sealed record OpenTaskRequest(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("op")] string Op,
        [property: JsonPropertyName("task")] string Task,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("mail"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mail);

    private sealed record TaskStateRequest(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("op")] string Op,
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("task"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Task,
        [property: JsonPropertyName("title"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title,
        [property: JsonPropertyName("endsAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EndsAt,
        [property: JsonPropertyName("nextStep"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextStep);

    private sealed record TaskLifecycleRequest(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("op")] string Op,
        [property: JsonPropertyName("task")] string Task);

    private sealed record SetThemeRequest(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("op")] string Op,
        [property: JsonPropertyName("theme")] string Theme);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "WaitNamedPipeW", SetLastError = true)]
    private static extern bool WaitNamedPipeW(string lpNamedPipeName, uint nTimeOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
