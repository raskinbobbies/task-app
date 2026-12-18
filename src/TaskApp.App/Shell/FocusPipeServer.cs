using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Ui;
using TaskApp.Ui.Now;
using TaskApp.Ui.Settings;

namespace TaskApp.App.Shell;

/// <summary>
/// Local, current-user-only named-pipe server (<c>TaskApp.Focus.v1.&lt;session&gt;</c>) that receives commands
/// from Focus on this PC (<c>complete-task</c>, <c>snooze-task</c>, <c>keep-going</c>, <c>add-note</c>,
/// <c>create-task</c>, <c>set-theme</c>, <c>suggest-view-name</c>, <c>reply-with-attachments</c>).
/// Up to 4 concurrent connections, 4 KiB request cap, 2 s timeout for instant ops (10 s for <c>suggest-view-name</c>,
/// 15 s for <c>reply-with-attachments</c>),
/// never steals focus.
/// </summary>
public sealed class FocusPipeServer : IDisposable
{
    public const int ProtocolVersion = 1;
    internal const int MaxConcurrentConnections = 4;
    internal const int MaxRequestBytes = 4096;
    internal const int MaxMailIdLength = 512;
    internal const int MaxReplyPaths = 10;
    internal const int MaxReplyPathLength = 1024;
    internal const int InBufferSize = 4098;
    internal const int OutBufferSize = 512;

    internal static readonly TimeSpan DefaultConnectionTimeout = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan DefaultDispatchTimeout = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan DefaultSuggestTimeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan DefaultReplyTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(2);

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        MaxDepth = 2, // the top object and one array of strings (reply-with-attachments' paths)
        AllowDuplicateProperties = false,
    };

    private readonly string _pipeName;
    private readonly CoreGateway _core;
    private readonly TimeProvider _clock;
    private readonly Func<Func<bool>, Task<bool>> _invokeOnUi;
    private readonly Func<Guid, bool> _tryKeepGoing;
    private readonly Action<Guid, string>? _onNoteAdded;
    private readonly Action<ThemeMode>? _onSetTheme;
    private readonly IViewNameSuggester? _viewNameSuggester;
    /// <summary>Read on each request: the opener (Outlook sync) is usually made after this server starts.</summary>
    private readonly Func<IMailReplyOpener?> _mailReplyOpener;
    private readonly Func<bool> _isQuitting;
    private readonly Action<string> _log;
    private readonly TimeSpan _connectionTimeout;
    private readonly TimeSpan _dispatchTimeout;
    private readonly TimeSpan _suggestTimeout;
    private readonly TimeSpan _replyTimeout;
    private readonly SemaphoreSlim _concurrency = new(MaxConcurrentConnections, MaxConcurrentConnections);
    private readonly object _activeGate = new();
    private readonly HashSet<Task> _active = [];
    private readonly CancellationTokenSource _stop = new();
    private int _started;
    private int _stopped;
    private Task? _listenTask;

    public FocusPipeServer(
        CoreGateway core,
        TimeProvider clock,
        Func<Func<bool>, Task<bool>> invokeOnUi,
        Func<Guid, bool> tryKeepGoing,
        Func<bool> isQuitting,
        Action<string>? log = null,
        Action<Guid, string>? onNoteAdded = null,
        Action<ThemeMode>? onSetTheme = null,
        IViewNameSuggester? viewNameSuggester = null,
        IMailReplyOpener? mailReplyOpener = null,
        Func<IMailReplyOpener?>? mailReplyOpenerProvider = null)
        : this(PipeNameFor(Process.GetCurrentProcess().SessionId), core, clock, invokeOnUi, tryKeepGoing, isQuitting, log, onNoteAdded: onNoteAdded, onSetTheme: onSetTheme, viewNameSuggester: viewNameSuggester, mailReplyOpener: mailReplyOpener, mailReplyOpenerProvider: mailReplyOpenerProvider) { }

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
        TimeSpan? dispatchTimeout = null,
        Action<Guid, string>? onNoteAdded = null,
        Action<ThemeMode>? onSetTheme = null,
        IViewNameSuggester? viewNameSuggester = null,
        TimeSpan? suggestTimeout = null,
        IMailReplyOpener? mailReplyOpener = null,
        TimeSpan? replyTimeout = null,
        Func<IMailReplyOpener?>? mailReplyOpenerProvider = null)
    {
        _pipeName = pipeName;
        _core = core;
        _clock = clock;
        _invokeOnUi = invokeOnUi;
        _tryKeepGoing = tryKeepGoing;
        _onNoteAdded = onNoteAdded;
        _onSetTheme = onSetTheme;
        _viewNameSuggester = viewNameSuggester;
        _mailReplyOpener = mailReplyOpenerProvider ?? (() => mailReplyOpener);
        _isQuitting = isQuitting;
        _log = log ?? AppLog.Write;
        _connectionTimeout = connectionTimeout ?? DefaultConnectionTimeout;
        _dispatchTimeout = dispatchTimeout ?? DefaultDispatchTimeout;
        _suggestTimeout = suggestTimeout ?? DefaultSuggestTimeout;
        _replyTimeout = replyTimeout ?? DefaultReplyTimeout;
    }

    internal static string PipeNameFor(int sessionId) => $"TaskApp.Focus.v1.{sessionId}";

    public void Start()
    {
        if (Volatile.Read(ref _stopped) != 0) return;
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        var stop = _stop.Token;
        Volatile.Write(ref _listenTask, Task.Run(() => ListenLoopAsync(stop)));
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 0)
            _stop.Cancel();
    }

    /// <summary>
    /// Stops accepting new connections, cancels the server token, and waits up to <paramref name="timeout"/>
    /// for the listener and any in-flight connection handlers to finish. Returns true if all work drained in time.
    /// </summary>
    public async Task<bool> StopAsync(TimeSpan timeout)
    {
        Stop();
        using var cts = timeout == Timeout.InfiniteTimeSpan
            ? null
            : new CancellationTokenSource(timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout);
        var waitToken = cts?.Token ?? CancellationToken.None;

        var listen = Volatile.Read(ref _listenTask);
        if (listen is not null && !listen.IsCompleted)
        {
            try { await listen.WaitAsync(waitToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (waitToken.IsCancellationRequested) { return false; }
            catch (Exception) { }
        }

        Task[] inFlight;
        lock (_activeGate) inFlight = [.. _active];
        if (inFlight.Length == 0) return true;

        try
        {
            await Task.WhenAll(inFlight).WaitAsync(waitToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (waitToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception)
        {
            return inFlight.All(t => t.IsCompleted);
        }
    }

    public void Dispose() => Stop();

    private async Task ListenLoopAsync(CancellationToken stop)
    {
        var retry = new ListenRetry();
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            var acquired = false;
            try
            {
                await _concurrency.WaitAsync(stop).ConfigureAwait(false);
                acquired = true;

                server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: MaxConcurrentConnections,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                    InBufferSize,
                    OutBufferSize);
                await server.WaitForConnectionAsync(stop).ConfigureAwait(false);
                retry.Connected();

                var accepted = server;
                server = null;
                acquired = false;
                TrackConnection(accepted, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex)
            {
                var (wait, log) = retry.Failed();
                if (log) _log($"focus pipe server: {ex.GetType().Name}: {ex.Message}");
                try { await Task.Delay(wait, stop).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            finally
            {
                if (server is not null)
                {
                    try { await server.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception) { }
                }
                if (acquired)
                    _concurrency.Release();
            }
        }
    }

    private void TrackConnection(NamedPipeServerStream server, CancellationToken stop)
    {
        var task = Task.Run(() => RunConnectionAsync(server, stop));
        lock (_activeGate)
        {
            if (!task.IsCompleted)
                _active.Add(task);
        }
        _ = task.ContinueWith(
            static (t, state) =>
            {
                var self = (FocusPipeServer)state!;
                lock (self._activeGate) self._active.Remove(t);
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task RunConnectionAsync(NamedPipeServerStream server, CancellationToken stop)
    {
        try
        {
            await using (server)
            {
                await HandleConnectionAsync(server, stop).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log($"focus pipe server: connection: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _concurrency.Release();
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream server, CancellationToken stop)
    {
        try
        {
            ReadOnlyMemory<byte>? raw;
            using (var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                readTimeout.CancelAfter(_connectionTimeout);
                raw = await ReadRequestLineAsync(server, readTimeout.Token).ConfigureAwait(false);
            }
            if (raw is null) return;

            var reply = await ProcessRequestAsync(raw.Value, stop).ConfigureAwait(false);
            if (reply is null) return;

            using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            writeTimeout.CancelAfter(_connectionTimeout);
            var bytes = Encoding.UTF8.GetBytes(reply + "\n");
            await server.WriteAsync(bytes, writeTimeout.Token).ConfigureAwait(false);
            await server.FlushAsync(writeTimeout.Token).ConfigureAwait(false);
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

            using var opTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            opTimeout.CancelAfter(op switch
            {
                "suggest-view-name" => _suggestTimeout,
                "reply-with-attachments" => _replyTimeout,
                _ => _connectionTimeout,
            });

            return op switch
            {
                "complete-task" => await HandleCompleteTaskAsync(root, opTimeout.Token).ConfigureAwait(false),
                "snooze-task" => await HandleSnoozeTaskAsync(root, opTimeout.Token).ConfigureAwait(false),
                "keep-going" => await HandleKeepGoingAsync(root, opTimeout.Token).ConfigureAwait(false),
                "add-note" => await HandleAddNoteAsync(root, opTimeout.Token).ConfigureAwait(false),
                "create-task" => await HandleCreateTaskAsync(root, opTimeout.Token).ConfigureAwait(false),
                "set-theme" => await HandleSetThemeAsync(root, opTimeout.Token).ConfigureAwait(false),
                "suggest-view-name" => await HandleSuggestViewNameAsync(root, opTimeout.Token).ConfigureAwait(false),
                "reply-with-attachments" => await HandleReplyWithAttachmentsAsync(root, opTimeout.Token).ConfigureAwait(false),
                _ => Error("unsupported"),
            };
        }
    }

    private async Task<string?> HandleCompleteTaskAsync(JsonElement root, CancellationToken cancellationToken)
    {
        if (!HasOnlyProperties(root, "v", "op", "task") || !TryGetTaskId(root, out var taskId))
            return null;

        var deadline = Environment.TickCount64 + (long)_connectionTimeout.TotalMilliseconds;
        var outcome = await _core.RunAsync(s => s.Atomic(() =>
        {
            if (cancellationToken.IsCancellationRequested || Environment.TickCount64 > deadline)
                return "cancelled";
            if (_isQuitting())
                return "quitting";
            var task = s.Get(taskId);
            if (task is null) return "not-found";
            if (!task.IsOpen) return "already-done";
            s.Done(taskId);
            return "ok";
        })).WaitAsync(cancellationToken).ConfigureAwait(false);

        if (outcome == "cancelled") return null;
        if (outcome == "ok") _core.NotifyChanged();
        return outcome == "ok" ? Ok("ok") : Error(outcome);
    }

    private async Task<string?> HandleSnoozeTaskAsync(JsonElement root, CancellationToken cancellationToken)
    {
        if (!HasOnlyProperties(root, "v", "op", "task", "preset") || !TryGetTaskId(root, out var taskId))
            return null;

        if (!root.TryGetProperty("preset", out var presetEl) || presetEl.ValueKind != JsonValueKind.String)
            return Error("bad-request");

        var preset = presetEl.GetString();
        if (preset is not ("15m" or "1h" or "later-today" or "tomorrow"))
            return Error("bad-request");

        var deadline = Environment.TickCount64 + (long)_connectionTimeout.TotalMilliseconds;
        var outcome = await _core.RunAsync(s => s.Atomic(() =>
        {
            if (cancellationToken.IsCancellationRequested || Environment.TickCount64 > deadline)
                return "cancelled";
            if (_isQuitting())
                return "quitting";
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
        })).WaitAsync(cancellationToken).ConfigureAwait(false);

        if (outcome == "cancelled") return null;
        if (outcome == "ok") _core.NotifyChanged();
        return outcome == "ok" ? Ok("ok") : Error(outcome);
    }

    private async Task<string?> HandleKeepGoingAsync(JsonElement root, CancellationToken cancellationToken)
    {
        if (!HasOnlyProperties(root, "v", "op", "task") || !TryGetTaskId(root, out var taskId))
            return null;

        var task = await _core.RunAsync(s => s.Get(taskId)).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (task is null) return Error("not-found");
        if (!task.IsOpen) return Error("already-done");

        var deadline = Environment.TickCount64 + (long)_dispatchTimeout.TotalMilliseconds;
        var invokeTask = _invokeOnUi(() =>
            Environment.TickCount64 <= deadline && !cancellationToken.IsCancellationRequested && !_isQuitting() && _tryKeepGoing(taskId));
        var kept = await invokeTask.WaitAsync(_dispatchTimeout, cancellationToken).ConfigureAwait(false);
        return kept ? Ok("ok") : Error(_isQuitting() ? "quitting" : "not-found");
    }

    private async Task<string?> HandleAddNoteAsync(JsonElement root, CancellationToken cancellationToken)
    {
        if (!HasOnlyProperties(root, "v", "op", "task", "text") || !TryGetTaskId(root, out var taskId))
            return null;

        if (!root.TryGetProperty("text", out var textEl) || textEl.ValueKind != JsonValueKind.String)
            return Error("bad-request");

        var clean = WorkspaceOpen.SanitizeNextStep(textEl.GetString());
        if (clean is null)
            return Error("bad-request");

        var deadline = Environment.TickCount64 + (long)_connectionTimeout.TotalMilliseconds;
        var outcome = await _core.RunAsync(s => s.Atomic(() =>
        {
            if (cancellationToken.IsCancellationRequested || Environment.TickCount64 > deadline)
                return "cancelled";
            if (_isQuitting())
                return "quitting";
            var task = s.Get(taskId);
            if (task is null) return "not-found";
            if (!task.IsOpen) return "already-done";
            s.AddComment(taskId, clean);
            return "ok";
        })).WaitAsync(cancellationToken).ConfigureAwait(false);

        if (outcome == "cancelled") return null;
        if (outcome != "ok") return Error(outcome);
        _core.NotifyChanged();

        if (_onNoteAdded is { } onNoteAdded)
        {
            _ = _invokeOnUi(() =>
            {
                onNoteAdded(taskId, clean);
                return true;
            }).ContinueWith(
                t => _log($"focus pipe server: note push: {t.Exception!.GetBaseException().Message}"),
                TaskContinuationOptions.OnlyOnFaulted);
        }

        return Ok("ok");
    }

    private async Task<string?> HandleCreateTaskAsync(JsonElement root, CancellationToken cancellationToken)
    {
        if (!HasOnlyProperties(root, "v", "op", "title", "mail", "source"))
            return Error("bad-request");

        if (!root.TryGetProperty("title", out var titleEl) || titleEl.ValueKind != JsonValueKind.String)
            return Error("bad-request");

        var cleanTitle = WorkspaceOpen.SanitizeTitle(titleEl.GetString());
        if (cleanTitle.Length == 0)
            return Error("bad-request");

        if (!root.TryGetProperty("source", out var sourceEl) || sourceEl.ValueKind != JsonValueKind.String)
            return Error("bad-request");

        var source = sourceEl.GetString();
        if (source is not ("email" or "web" or "app"))
            return Error("bad-request");

        string? mail = null;
        if (root.TryGetProperty("mail", out var mailEl) && mailEl.ValueKind != JsonValueKind.Null)
        {
            if (mailEl.ValueKind != JsonValueKind.String)
                return Error("bad-request");
            var rawMail = mailEl.GetString()!;
            if (rawMail.Length > 0)
            {
                if (rawMail.Any(char.IsControl))
                    return Error("bad-request");
                var trimmed = rawMail.Trim();
                if (trimmed.Length == 0 || trimmed.Length > MaxMailIdLength || trimmed.Any(char.IsWhiteSpace))
                    return Error("bad-request");
                mail = trimmed;
            }
        }

        var deadline = Environment.TickCount64 + (long)_connectionTimeout.TotalMilliseconds;
        var (status, created) = await _core.RunAsync(s => s.Atomic(() =>
        {
            if (cancellationToken.IsCancellationRequested || Environment.TickCount64 > deadline)
                return ("cancelled", (FocusCreateResult?)null);
            if (_isQuitting())
                return ("quitting", (FocusCreateResult?)null);
            return ("ok", (FocusCreateResult?)s.CreateFromFocus(cleanTitle, mail));
        })).WaitAsync(cancellationToken).ConfigureAwait(false);

        if (status == "cancelled") return null;
        if (status != "ok" || created is null) return Error(status);

        if (created.Outcome != FocusCreateOutcome.Existing)
            _core.NotifyChanged();

        var result = created.Outcome switch
        {
            FocusCreateOutcome.Created => "created",
            FocusCreateOutcome.Existing => "existing",
            FocusCreateOutcome.Reopened => "reopened",
            _ => "created",
        };
        return OkTask(result, created.Task.Id);
    }

    private async Task<string?> HandleSetThemeAsync(JsonElement root, CancellationToken cancellationToken)
    {
        if (!HasOnlyProperties(root, "v", "op", "theme"))
            return Error("bad-request");

        if (!root.TryGetProperty("theme", out var themeEl) || themeEl.ValueKind != JsonValueKind.String
            || !WorkspaceOpen.TryParseTheme(themeEl.GetString(), out var mode))
            return Error("bad-request");

        if (_onSetTheme is null)
            return Error("unsupported");

        var deadline = Environment.TickCount64 + (long)_dispatchTimeout.TotalMilliseconds;
        var invokeTask = _invokeOnUi(() =>
        {
            if (Environment.TickCount64 > deadline || cancellationToken.IsCancellationRequested || _isQuitting())
                return false;
            _onSetTheme(mode);
            return true;
        });
        var applied = await invokeTask.WaitAsync(_dispatchTimeout, cancellationToken).ConfigureAwait(false);
        return applied ? Ok("ok") : Error(_isQuitting() ? "quitting" : "unsupported");
    }

    private async Task<string?> HandleSuggestViewNameAsync(JsonElement root, CancellationToken cancellationToken)
    {
        if (!HasOnlyProperties(root, "v", "op", "titles", "auto"))
            return Error("bad-request");

        if (!root.TryGetProperty("titles", out var titlesEl) || titlesEl.ValueKind != JsonValueKind.String)
            return Error("bad-request");

        if (!ViewNamePrompt.TryParseTitles(titlesEl.GetString(), out var titles))
            return Error("bad-request");

        var auto = false;
        if (root.TryGetProperty("auto", out var autoEl))
        {
            if (autoEl.ValueKind == JsonValueKind.True) auto = true;
            else if (autoEl.ValueKind == JsonValueKind.False) auto = false;
            else return Error("bad-request");
        }

        if (_viewNameSuggester is null)
            return Error("model-unavailable");

        var suggestion = await _viewNameSuggester.SuggestAsync(titles, auto, cancellationToken).ConfigureAwait(false);
        if (suggestion.Status == ViewNameStatus.Busy)
            return Error("busy");
        if (suggestion.Status != ViewNameStatus.Ok || ViewNamePrompt.Sanitize(suggestion.Name) is not { } clean)
            return Error("model-unavailable");

        return OkName("ok", clean);
    }

    /// <summary>
    /// Opens an unsent Outlook reply (reply all unless <c>replyAll</c> is false) to the task's mail, with the files that
    /// exist attached. Paths must be fully qualified local paths (no UNC or device paths: Task never reaches out to a
    /// share for Focus). Never sends: the owner finishes the draft in Outlook.
    /// </summary>
    private async Task<string?> HandleReplyWithAttachmentsAsync(JsonElement root, CancellationToken cancellationToken)
    {
        if (!HasOnlyProperties(root, "v", "op", "task", "replyAll", "paths") || !TryGetTaskId(root, out var taskId))
            return null;

        var replyAll = true;
        if (root.TryGetProperty("replyAll", out var replyAllEl))
        {
            if (replyAllEl.ValueKind == JsonValueKind.True) replyAll = true;
            else if (replyAllEl.ValueKind == JsonValueKind.False) replyAll = false;
            else return Error("bad-request");
        }

        // A structured answer, not silence: Focus would otherwise wait out its timeout ("Task didn't answer in time").
        if (!TryGetReplyPaths(root, out var paths))
            return Error("bad-request");

        if (_mailReplyOpener() is not { } opener)
        {
            _log("focus pipe server: reply-with-attachments unavailable (no opener)");
            return Error("unavailable");
        }

        var task = await _core.RunAsync(s => s.Get(taskId)).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (_isQuitting()) return Error("quitting");
        if (task is null) return Error("not-found");

        if ((TaskMail.IdOf(task) ?? TaskMail.SentIdOf(task)) is not { } mailId)
            return Error("no-mail");

        var existing = paths.Where(File.Exists).ToList();
        if (existing.Count == 0)
            return Error("no-files");

        var result = await opener
            .OpenReplyWithAttachmentsAsync(new MailReplyRequest(mailId, replyAll, existing), cancellationToken)
            .ConfigureAwait(false);
        return result.Status switch
        {
            MailOpenResult.Opened => OkAttached(result.AttachedCount),
            MailOpenResult.NotRunning => Error("outlook-not-running"),
            MailOpenResult.NotFound => Error("mail-not-found"),
            _ => Error("unavailable"),
        };
    }

    private static bool TryGetReplyPaths(JsonElement root, out List<string> paths)
    {
        paths = [];
        if (!root.TryGetProperty("paths", out var pathsEl) || pathsEl.ValueKind != JsonValueKind.Array)
            return false;
        var count = pathsEl.GetArrayLength();
        if (count is < 1 or > MaxReplyPaths)
            return false;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in pathsEl.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.String || el.GetString() is not { Length: > 0 and <= MaxReplyPathLength } path)
                return false;
            if (path.Any(char.IsControl) || !IsLocalFullPath(path))
                return false;
            if (seen.Add(path)) paths.Add(path);
        }
        return true;
    }

    /// <summary>A fully qualified drive path (<c>C:\...</c>): not relative, drive-relative, UNC (<c>\\server</c>) or a device path.</summary>
    internal static bool IsLocalFullPath(string path) =>
        path.Length >= 3
        && char.IsAsciiLetter(path[0])
        && path[1] == ':'
        && path[2] is '\\' or '/'
        && Path.IsPathFullyQualified(path)
        && path.IndexOfAny(Path.GetInvalidPathChars()) < 0;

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

    private static string OkTask(string result, Guid taskId) =>
        JsonSerializer.Serialize(new OkTaskReply(ProtocolVersion, true, result, taskId.ToString("N")));

    private static string OkName(string result, string name) =>
        JsonSerializer.Serialize(new OkNameReply(ProtocolVersion, true, result, name));

    private static string OkAttached(int attached) =>
        JsonSerializer.Serialize(new OkAttachedReply(ProtocolVersion, true, attached));

    private static string Error(string error) =>
        JsonSerializer.Serialize(new ErrorReply(ProtocolVersion, false, error));

    private sealed record OkReply(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("result")] string Result);

    private sealed record OkTaskReply(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("result")] string Result,
        [property: JsonPropertyName("task")] string Task);

    private sealed record OkNameReply(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("result")] string Result,
        [property: JsonPropertyName("name")] string Name);

    private sealed record OkAttachedReply(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("attached")] int Attached);

    private sealed record ErrorReply(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("error")] string Error);
}
