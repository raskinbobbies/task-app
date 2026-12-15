using TaskApp.Core;

namespace TaskApp.Ui;

/// <summary>
/// The UI's way into Core. Every call runs on a background thread so the UI never waits on SQLite;
/// <see cref="TaskService"/> is already safe to call from several threads.
/// </summary>
public sealed class CoreGateway
{
    private readonly TaskService _service;
    private readonly HashSet<Task> _pending = [];
    private readonly object _focusGate = new();
    private IWorkspaceOpener? _workspaceOpener;
    private Task _focusPush = Task.CompletedTask;

    public CoreGateway(TaskService service)
    {
        _service = service;
        _service.TaskStateChanged += OnTaskStateChanged;
    }

    /// <summary>Raised after an owner action or a capture changed tasks, on the caller's context.</summary>
    public event Action? Changed;

    public TaskService Service => _service;

    /// <summary>Wires Focus for <c>task-done</c> and <c>task-reopened</c> pushes. Null when the setting is off or in tests.</summary>
    public void UseWorkspaceOpener(IWorkspaceOpener? opener) => Volatile.Write(ref _workspaceOpener, opener);

    /// <summary>Runs a query (or a write nobody needs to hear about, such as marking a task surfaced).</summary>
    public Task<T> RunAsync<T>(Func<TaskService, T> work) => Track(Task.Run(() => work(_service)));

    /// <summary>Runs an owner action, then raises <see cref="Changed"/>.</summary>
    public async Task<T> ActAsync<T>(Func<TaskService, T> work)
    {
        var result = await Track(Task.Run(() => work(_service)));
        Changed?.Invoke();
        return result;
    }

    private void OnTaskStateChanged(Guid taskId, TaskState oldState, TaskState newState)
    {
        var opener = Volatile.Read(ref _workspaceOpener);
        if (opener is null) return;
        bool? done = (oldState, newState) switch
        {
            (not TaskState.Done, TaskState.Done) => true,
            (TaskState.Done, TaskState.Active or TaskState.Snoozed or TaskState.New) => false,
            _ => null,
        };
        if (done is not { } isDone) return;

        lock (_focusGate)
        {
            var previous = _focusPush;
            _focusPush = PushFocusLifecycleAsync(previous, opener, taskId, isDone);
        }
    }

    private static async Task PushFocusLifecycleAsync(Task previous, IWorkspaceOpener opener, Guid taskId, bool done)
    {
        try { await previous.ConfigureAwait(false); }
        catch (Exception) { }
        try
        {
            await Task.Run(() => done
                ? opener.SendTaskDoneAsync(taskId, CancellationToken.None)
                : opener.SendTaskReopenedAsync(taskId, CancellationToken.None)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            UiLog.Error(done ? "focus task-done" : "focus task-reopened", ex);
        }
    }

    /// <summary>Raises <see cref="Changed"/> for tasks written outside the gateway (the background pipeline), on the
    /// caller's thread.</summary>
    public void NotifyChanged() => Changed?.Invoke();

    /// <summary>Blocks until work already started (e.g. a capture being saved) finishes, or the timeout passes.
    /// For app exit, before the store closes. Only the background work is waited on, so calling this on the UI
    /// thread can't deadlock. Returns false if something was still running.</summary>
    public bool WaitForPendingWork(TimeSpan timeout)
    {
        Task[] pending;
        lock (_pending) pending = [.. _pending];
        try
        {
            return Task.WaitAll(pending, timeout);
        }
        catch (AggregateException)
        {
            // A failed task is finished; its caller has already seen the error.
            return pending.All(t => t.IsCompleted);
        }
    }

    private Task<T> Track<T>(Task<T> work)
    {
        lock (_pending) _pending.Add(work);
        work.ContinueWith(t => { lock (_pending) _pending.Remove(t); }, TaskContinuationOptions.ExecuteSynchronously);
        return work;
    }
}

/// <summary>Turns a quick capture straight into a task: a capture is always an ask from the owner.</summary>
/// <param name="ownerNames">The owner's own names (settings), so a pasted mail they sent is never "from" them.</param>
public sealed class TaskCaptureSink(CoreGateway core, Func<IReadOnlyCollection<string>>? ownerNames = null) : ICaptureSink
{
    public const string Requester = ContactResolver.Self;

    /// <summary>Words a meeting or channel title is made of, never a person's name ("Budget Review  10:30 AM").</summary>
    private static readonly HashSet<string> NotNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "review", "meeting", "sync", "standup", "stand-up", "lunch", "call", "update", "updates", "budget", "project",
        "team", "weekly", "daily", "monthly", "planning", "report", "status", "general", "chat", "channel", "notes",
    };

    public Task SaveAsync(SourceMessage message, CaptureOrigin origin, CancellationToken cancellationToken)
    {
        var ask = ToAsk(message, ownerNames?.Invoke());
        return core.ActAsync(s => s.Ingest(message, ask));
    }

    /// <summary>
    /// Summary: the message's subject (the first line that isn't a header or a greeting). Requester: "Me" for typed
    /// and meeting captures; for pasted text (no <see cref="SourceMessage.From"/>), the sender its header or chat
    /// line names, else "Me". The whole text becomes the task's note at ingest.
    /// </summary>
    public static ExtractedAsk ToAsk(SourceMessage message, IReadOnlyCollection<string>? ownerNames = null)
    {
        var summary = string.IsNullOrWhiteSpace(message.Subject) ? CaptureText.Summary(message.Body) : message.Subject.Trim();
        var from = !string.IsNullOrWhiteSpace(message.From) ? message.From.Trim()
            : PastedSender(message.Body, ownerNames ?? []) ?? Requester;
        return new ExtractedAsk(message.SourceId, IsAsk: true, Summary: summary, Requester: from,
            DueAt: null, Effort: Effort.Unknown, Confidence: 1);
    }

    /// <summary>The sender a pasted mail or chat names first; null when there is none, it is the owner (their own
    /// forwarded mail), or a chat "sender" without an address is really a title ("Budget Review  10:30 AM").</summary>
    private static string? PastedSender(string body, IReadOnlyCollection<string> ownerNames)
    {
        if (TaskApp.Core.ScreenCapture.ScreenText.Clean(body) is not { From.Length: > 0 } draft) return null;
        // "Moreau, Alex" is "Alex Moreau".
        static string FirstLast(string name) =>
            name.Split(',', 2, StringSplitOptions.TrimEntries) is [var last, var first] ? $"{first} {last}" : name.Trim();
        var sender = FirstLast(draft.From);
        if (ownerNames.Any(n => string.Equals(FirstLast(n), sender, StringComparison.OrdinalIgnoreCase))) return null;
        var titleLike = draft.FromAddress is null && draft.From.Split(' ').Any(NotNames.Contains);
        return titleLike ? null : draft.From;
    }
}
