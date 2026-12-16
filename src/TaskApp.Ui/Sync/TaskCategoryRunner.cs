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

    private readonly CoreGateway _core;
    private readonly ITaskCategoryClassifier _classifier;
    private readonly Func<bool> _canRun;
    private readonly int _capacity;
    private readonly int _exampleLimit;
    private readonly object _gate = new();
    private readonly Queue<Guid> _queue = new();
    private readonly HashSet<Guid> _pending = [];
    private readonly SemaphoreSlim _signal = new(0);
    private CancellationTokenSource? _stop;
    private Task? _worker;
    private bool _stopped;

    public TaskCategoryRunner(CoreGateway core, ITaskCategoryClassifier classifier, IRunPolicy policy,
        Func<bool>? canRun = null, int capacity = DefaultCapacity, int exampleLimit = DefaultExampleLimit)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (exampleLimit < 0) throw new ArgumentOutOfRangeException(nameof(exampleLimit));
        _core = core;
        _classifier = classifier;
        _canRun = canRun is null ? () => policy.Evaluate().Allowed : () => canRun() && policy.Evaluate().Allowed;
        _capacity = capacity;
        _exampleLimit = exampleLimit;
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
        task is { IsOpen: true, CategoryId: null } && !string.IsNullOrWhiteSpace(task.Summary) && Enqueue(task.Id);

    public bool Enqueue(Guid taskId)
    {
        if (taskId == Guid.Empty) return false;
        lock (_gate)
        {
            if (_stopped || _queue.Count >= _capacity || !_pending.Add(taskId)) return false;
            _queue.Enqueue(taskId);
            _signal.Release();
            return true;
        }
    }

    public async ValueTask StopAsync()
    {
        Task? worker;
        CancellationTokenSource? stop;
        lock (_gate)
        {
            _stopped = true;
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
    }

    public ValueTask DisposeAsync() => StopAsync();

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _signal.WaitAsync(ct).ConfigureAwait(false);
                Guid taskId;
                lock (_gate) { if (!_queue.TryDequeue(out taskId)) continue; }
                try { await ProcessOneAsync(taskId, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) { UiLog.Error("task category", ex); }
                finally { lock (_gate) _pending.Remove(taskId); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task ProcessOneAsync(Guid taskId, CancellationToken ct)
    {
        if (!_canRun()) return;
        var input = await _core.RunAsync(s =>
        {
            var categories = s.ListCategories();
            if (categories.Count == 0) return null;
            var task = s.Get(taskId);
            if (task is null || !task.IsOpen || task.CategoryId is not null || string.IsNullOrWhiteSpace(task.Summary)) return null;
            return new Input(task.Summary, task.Requester, categories, _exampleLimit > 0 ? s.RecentCategorizedExamples(_exampleLimit) : []);
        }).ConfigureAwait(false);
        if (input is null || ct.IsCancellationRequested || !_canRun()) return;

        var picked = await _classifier.ClassifyAsync(input.Summary, input.Requester, input.Categories, input.Examples, ct).ConfigureAwait(false);
        if (picked is not { } categoryId || ct.IsCancellationRequested) return;

        if (await _core.RunAsync(s => s.TryAssignAutoCategory(taskId, categoryId)).ConfigureAwait(false))
            _core.NotifyChanged();
    }

    private sealed record Input(string Summary, string? Requester, IReadOnlyList<TaskCategory> Categories, IReadOnlyList<CategorizedTaskExample> Examples);
}
