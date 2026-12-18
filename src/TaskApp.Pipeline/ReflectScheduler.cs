using TaskApp.Core;

namespace TaskApp.Pipeline;

public sealed record ReflectSchedule
{
    /// <summary>A pass runs at most this often...</summary>
    public TimeSpan Every { get; init; } = TimeSpan.FromDays(1);

    /// <summary>...or sooner once this many acted tasks are waiting...</summary>
    public int EarlyTasks { get; init; } = 10;

    /// <summary>...but never closer together than this.</summary>
    public TimeSpan MinGap { get; init; } = TimeSpan.FromHours(1);

    /// <summary>How often the loop looks at whether a pass is due.</summary>
    public TimeSpan Recheck { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Wait after a pass failed (the model threw), so a broken model isn't retried every look.</summary>
    public TimeSpan RetryAfterError { get; init; } = TimeSpan.FromHours(1);
}

/// <summary>
/// Decides when the reflect pass (<see cref="ReflectPass"/>) runs. It never goes ahead of mail: a pass starts only
/// with the mail queue empty, the run policy allowing the model, learning not paused, and 2 or more acted tasks
/// waiting; the queue and the policy are asked again before every batch. The model gate is the generator's own
/// <c>SemaphoreSlim</c>, not a priority queue, so mail that arrives during a call waits for that one call (about 4 s
/// on the Mac) and the pass then stops at the next check. <see cref="Interrupt"/> cancels the call in flight (pause,
/// Reset); stopping cancels it too.
/// </summary>
public sealed class ReflectScheduler(
    MemoryStore memory, ReflectCall call, IRunPolicy policy, Func<int> mailQueueDepth, ReflectSchedule? schedule = null,
    TimeProvider? clock = null, Action<string>? log = null, Action<string, Exception>? logError = null,
    Func<bool>? isEnabled = null) : IAsyncDisposable
{
    private readonly ReflectSchedule _schedule = schedule ?? new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private CancellationTokenSource? _stop, _run;
    private Task? _loop;
    private readonly SemaphoreSlim _running = new(1, 1);
    private DateTimeOffset _retryAt;

    /// <summary>Why the pass can't start or go on now, or null when it may.</summary>
    private string? Hold()
    {
        if (isEnabled is not null && !isEnabled()) return "learning off";
        if (mailQueueDepth() > 0) return "mail waiting";
        var decision = policy.Evaluate();
        return decision.Allowed ? null : decision.Reason;
    }

    /// <summary>Whether a pass is due: the rules above plus its timing.</summary>
    public bool IsDue()
    {
        if (isEnabled is not null && !isEnabled()) return false;
        var now = _clock.GetUtcNow();
        var state = memory.State();
        if (state.Paused || now < _retryAt || Hold() is not null) return false;
        if (state.LastRunAt is { } last && now - last < _schedule.MinGap) return false;
        var waiting = memory.SelectActed(_schedule.EarlyTasks).Count; // no more than the rules need
        return waiting >= 2 && (state.LastRunAt is null || now - state.LastRunAt >= _schedule.Every || waiting >= _schedule.EarlyTasks);
    }

    /// <summary>One look: runs a pass if one is due. Null when none was. Never throws: a failed pass is logged and
    /// waits <see cref="ReflectSchedule.RetryAfterError"/>; a cancelled one just ends.</summary>
    public async Task<ReflectPassResult?> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        if (!_running.Wait(0, CancellationToken.None)) return null; // one pass at a time
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_gate) _run = run;
        try
        {
            if (!IsDue()) return null;
            var result = await new ReflectPass(memory, call, Hold, log).RunAsync(run.Token).ConfigureAwait(false);
            log?.Invoke($"reflect pass: {result.Batches} batches, {result.Tasks} tasks, {result.Added} added, "
                        + $"{result.Merged} reinforced, stopped: {result.Stopped ?? "no"}");
            return result;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            _retryAt = _clock.GetUtcNow() + _schedule.RetryAfterError;
            logError?.Invoke("reflect pass", ex);
            return null;
        }
        finally
        {
            lock (_gate) _run = null;
            _running.Release();
        }
    }

    /// <summary>Cancels the pass in flight, if any: for Pause and Reset. The next look starts a fresh one.</summary>
    public void Interrupt()
    {
        lock (_gate) _run?.Cancel();
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_loop is not null) return;
            memory.BeginLearning(); // the first time, learning starts from now, not from the whole history
            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            _loop = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(_schedule.Recheck, _clock, token).ConfigureAwait(false);
                        await RunOnceAsync(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { }
                }
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? loop;
        lock (_gate)
        {
            _stop?.Cancel();
            loop = _loop;
            _loop = null;
        }
        if (loop is not null) await loop.ConfigureAwait(false);
    }
}
