using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Pipeline;

namespace TaskApp.Ui.Sync;

/// <summary>
/// Bounded background worker that auto-assigns a category to newly ingested uncategorized tasks via
/// <see cref="ITaskCategoryClassifier"/> and <see cref="TaskService.TryAssignAutoCategory"/>.
/// </summary>
public sealed class TaskCategoryRunner : IAsyncDisposable
{
    public const int DefaultCapacity = 64;
    public const int DefaultExampleLimit = TaskCategoryPrompt.MaxExamples;
    public static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(30);

    private readonly CoreGateway _core;
    private readonly ITaskCategoryClassifier _classifier;
    private readonly Func<bool> _canRun;
    private readonly int _capacity;
    private readonly int _exampleLimit;
    private readonly TimeSpan _retryDelay;
    private readonly object _gate = new();
    private readonly Queue<Guid> _queue = new();
    private readonly HashSet<Guid> _pending = [];
    private readonly SemaphoreSlim _signal = new(0, 1);
    private CancellationTokenSource? _stop;
    private Task? _worker;
    private bool _stopped;

    public TaskCategoryRunner(CoreGateway core, ITaskCategoryClassifier classifier, IRunPolicy policy,
        Func<bool>? canRun = null, int capacity = DefaultCapacity, int exampleLimit = DefaultExampleLimit,
        TimeSpan? retryDelay = null)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (exampleLimit < 0) throw new ArgumentOutOfRangeException(nameof(exampleLimit));
        var delay = retryDelay ?? DefaultRetryDelay;
        if (delay <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retryDelay));
        _core = core;
        _classifier = classifier;
        _canRun = canRun is null ? () => policy.Evaluate().Allowed : () => canRun() && policy.Evaluate().Allowed;
        _capacity = capacity;
        _exampleLimit = exampleLimit;
        _retryDelay = delay;
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_stopped || _worker is not null) return;
            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            _worker = Task.Run(() => RunLoopAsync(token));
        }
    }

    public bool Enqueue(TaskItem task) =>
        task is { IsOpen: true, CategoryId: null, CategoryManual: false } && !string.IsNullOrWhiteSpace(task.Summary) && Enqueue(task.Id);

    public bool Enqueue(Guid taskId)
    {
        if (taskId == Guid.Empty) return false;
        lock (_gate)
        {
            if (_stopped || _queue.Count >= _capacity || !_pending.Add(taskId)) return false;
            _queue.Enqueue(taskId);
            Signal();
            return true;
        }
    }

    /// <summary>Wakes the worker if deferred tasks are queued (for example once the model finishes loading or reading resumes).</summary>
    public void Trigger()
    {
        lock (_gate)
        {
            if (_stopped || _queue.Count == 0) return;
            Signal();
        }
    }

    private void Signal()
    {
        if (_signal.CurrentCount == 0)
        {
            try { _signal.Release(); }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }
    }

    public async ValueTask StopAsync()
    {
        Task? worker;
        CancellationTokenSource? stop;
        var disposeSignal = false;
        lock (_gate)
        {
            if (!_stopped)
            {
                _stopped = true;
                disposeSignal = true;
            }
            (stop, _stop, worker, _worker) = (_stop, null, _worker, null);
            _queue.Clear();
            _pending.Clear();
        }
        stop?.Cancel();
        if (worker is not null)
        {
            try { await worker.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        stop?.Dispose();
        if (disposeSignal) _signal.Dispose();
    }

    public ValueTask DisposeAsync() => StopAsync();

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                bool hasWork;
                lock (_gate) hasWork = _queue.Count > 0;
                if (!hasWork)
                {
                    await _signal.WaitAsync(ct).ConfigureAwait(false);
                    continue;
                }

                if (!_canRun())
                {
                    await _signal.WaitAsync(_retryDelay, ct).ConfigureAwait(false);
                    continue;
                }

                Guid taskId;
                lock (_gate)
                {
                    if (!_queue.TryDequeue(out taskId)) continue;
                }

                var requeue = false;
                try
                {
                    var done = await ProcessOneAsync(taskId, ct).ConfigureAwait(false);
                    requeue = !done && !ct.IsCancellationRequested;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) { UiLog.Error("task category", ex); }
                finally
                {
                    lock (_gate)
                    {
                        if (requeue && !_stopped && _queue.Count < _capacity)
                            _queue.Enqueue(taskId);
                        else
                            _pending.Remove(taskId);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>Returns true when finished (classified or permanently skipped), false when deferred because the gate is closed.</summary>
    private async Task<bool> ProcessOneAsync(Guid taskId, CancellationToken ct)
    {
        if (!_canRun()) return false;
        var input = await _core.RunAsync(s =>
        {
            var categories = s.ListCategories();
            if (categories.Count == 0) return null;
            var task = s.Get(taskId);
            if (task is null || !task.IsOpen || task.CategoryId is not null || task.CategoryManual || string.IsNullOrWhiteSpace(task.Summary)) return null;
            return new Input(task.Summary, task.Requester, categories, _exampleLimit > 0 ? s.RecentCategorizedExamples(_exampleLimit) : []);
        }).ConfigureAwait(false);
        if (input is null || ct.IsCancellationRequested) return true;
        if (!_canRun()) return false;

        var picked = await _classifier.ClassifyAsync(input.Summary, input.Requester, input.Categories, input.Examples, ct).ConfigureAwait(false);
        if (picked is not { } categoryId || ct.IsCancellationRequested) return true;

        if (await _core.RunAsync(s => s.TryAssignAutoCategory(taskId, categoryId)).ConfigureAwait(false))
            _core.NotifyChanged();
        return true;
    }

    private sealed record Input(string Summary, string? Requester, IReadOnlyList<TaskCategory> Categories, IReadOnlyList<CategorizedTaskExample> Examples);
}
