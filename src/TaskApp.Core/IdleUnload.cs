using System.Diagnostics;
using System.Globalization;

namespace TaskApp.Core;

/// <summary>
/// Keeps a heavy native resource (the language model, the speech model) in memory only while it is used: it is freed
/// once nothing has used it for <c>idleAfter</c> and loaded again on the next use. One user at a time: a use, a load
/// and an unload never overlap, so the resource is never freed under a running call and never loaded twice.
/// <para>Freed only after a use (or after <see cref="Adopt"/>): the idle clock starts when the last user lets go.</para>
/// </summary>
public sealed class IdleUnload<T> : IDisposable where T : class, IDisposable
{
    private readonly Func<T> _load;
    private readonly TimeSpan? _idleAfter;
    private readonly TimeProvider _clock;
    private readonly Action<string>? _log;
    private readonly string _name;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ITimer? _timer;
    private T? _value;
    private long _lastUsed;
    private readonly TimeSpan _disposeWait;
    private volatile bool _disposed;
    private int _disposeStarted;

    /// <param name="load">Loads the resource; runs while the gate is held, so never twice at once.</param>
    /// <param name="idleAfter">Free it after this long unused; null or zero keeps it loaded for good.</param>
    /// <param name="name">Names the resource in the log lines ("model", "speech model").</param>
    /// <param name="disposeWait">How long <see cref="Dispose"/> waits for a use in progress (default 5 s).</param>
    public IdleUnload(Func<T> load, TimeSpan? idleAfter, TimeProvider? clock = null, Action<string>? log = null,
        string name = "model", TimeSpan? disposeWait = null)
    {
        _disposeWait = disposeWait ?? TimeSpan.FromSeconds(5);
        _load = load;
        _idleAfter = idleAfter is { } after && after > TimeSpan.Zero ? after : null;
        _clock = clock ?? TimeProvider.System;
        _log = log;
        _name = name;
        if (_idleAfter is not null)
            _timer = _clock.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Whether the resource is in memory now (for the usage line). Not a promise: it may be freed next.</summary>
    public bool IsLoaded => Volatile.Read(ref _value) is not null;

    /// <summary>Hands in a resource loaded elsewhere (the first load, which has its own crash marker and log line) and
    /// starts its idle clock. Ignored, and the resource disposed, if one is already held or this is disposed.</summary>
    public void Adopt(T value)
    {
        _gate.Wait();
        try
        {
            if (_disposed || _value is not null) { value.Dispose(); return; }
            Volatile.Write(ref _value, value);
            Touch();
        }
        finally { _gate.Release(); }
    }

    /// <summary>Waits for the resource's turn. The lease loads the resource on first <see cref="Lease.Value"/> (so a
    /// caller can time the wait apart from the load); disposing the lease restarts the idle clock and lets the next
    /// user in.</summary>
    public async Task<Lease> WaitAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this); // don't queue behind a use Dispose gave up on
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (_disposed)
        {
            _gate.Release();
            throw new ObjectDisposedException(GetType().Name);
        }
        _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        return new Lease(this);
    }

    private T Value()
    {
        if (_value is { } value) return value;
        var started = Stopwatch.GetTimestamp();
        value = _load();
        Volatile.Write(ref _value, value);
        _log?.Invoke(string.Create(CultureInfo.InvariantCulture,
            $"{_name}: loaded in {Stopwatch.GetElapsedTime(started).TotalSeconds:F1} s"));
        return value;
    }

    private void Touch()
    {
        _lastUsed = _clock.GetTimestamp();
        if (_value is not null && _idleAfter is { } after)
            _timer?.Change(after, Timeout.InfiniteTimeSpan);
    }

    private void OnTimer()
    {
        // A user holds the gate: it restarts the clock when it lets go, so this tick has nothing to do.
        if (!_gate.Wait(0)) return;
        try
        {
            if (_disposed || _value is null || _idleAfter is not { } after) return;
            var idle = _clock.GetElapsedTime(_lastUsed);
            if (idle < after)
            {
                _timer?.Change(after - idle, Timeout.InfiniteTimeSpan);
                return;
            }
            // A timer callback that throws would end the process: catch, log, and forget the resource either way
            // (half-freed native memory can't be used again).
            if (Free())
                _log?.Invoke(string.Create(CultureInfo.InvariantCulture,
                    $"{_name}: unloaded (idle {idle.TotalMinutes:0.#} min)"));
        }
        finally { _gate.Release(); }
    }

    /// <summary>Frees the resource with the gate held. False (and logged) when its Dispose threw.</summary>
    private bool Free()
    {
        var value = _value;
        Volatile.Write(ref _value, null);
        try
        {
            value?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"{_name}: freeing it failed ({ex.GetType().Name}: {ex.Message})");
            return false;
        }
    }

    /// <summary>Waits a few seconds for a use in progress (cancel it first, through its token), then frees the
    /// resource. A use (or load) that doesn't stop in time is left behind, so quitting never hangs on it: it frees the
    /// resource itself when it ends. Further <see cref="WaitAsync"/> calls throw <see cref="ObjectDisposedException"/>.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
        _disposed = true;
        _timer?.Dispose();
        if (!_gate.Wait(_disposeWait))
        {
            _log?.Invoke(string.Create(CultureInfo.InvariantCulture,
                $"{_name}: still busy after {_disposeWait.TotalSeconds:0.#} s at close; left to finish on its own"));
            return;
        }
        try { Free(); }
        finally { _gate.Release(); }
    }

    /// <summary>One turn with the resource; see <see cref="WaitAsync"/>.</summary>
    public sealed class Lease : IDisposable
    {
        private IdleUnload<T>? _owner;

        internal Lease(IdleUnload<T> owner) => _owner = owner;

        /// <summary>The resource, loaded now if it was freed. A load that throws leaves it unloaded.</summary>
        public T Value => (_owner ?? throw new ObjectDisposedException(nameof(Lease))).Value();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is not { } owner) return;
            if (owner._disposed) owner.Free(); // Dispose gave up waiting for this use
            else owner.Touch();
            owner._gate.Release();
        }
    }
}
