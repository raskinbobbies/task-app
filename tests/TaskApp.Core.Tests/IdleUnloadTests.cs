using TaskApp.Core;
using Xunit;

namespace TaskApp.Core.Tests;

public class IdleUnloadTests
{
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(5);

    private sealed class FakeModel : IDisposable
    {
        public bool Disposed { get; private set; }
        public bool Throws { get; init; }

        public void Dispose()
        {
            Disposed = true;
            if (Throws) throw new InvalidOperationException("still busy");
        }
    }

    private sealed class Harness
    {
        public readonly TimerClock Clock = new();
        public readonly List<string> Log = [];
        public readonly List<FakeModel> Loaded = [];
        public Func<FakeModel>? LoadOverride;
        public readonly IdleUnload<FakeModel> Unload;

        public Harness(TimeSpan? idle = null, bool idleSet = true, TimeSpan? disposeWait = null)
        {
            Unload = new IdleUnload<FakeModel>(() =>
            {
                var model = LoadOverride?.Invoke() ?? new FakeModel();
                Loaded.Add(model);
                return model;
            }, idleSet ? idle ?? Idle : null, Clock, Log.Add, disposeWait: disposeWait);
        }

        public async Task UseAsync()
        {
            using var lease = await Unload.WaitAsync(CancellationToken.None);
            _ = lease.Value;
        }
    }

    [Fact]
    public async Task Unloads_after_idle_and_loads_again_on_the_next_use()
    {
        var h = new Harness();
        await h.UseAsync();
        Assert.True(h.Unload.IsLoaded);

        h.Clock.Advance(Idle - TimeSpan.FromSeconds(1));
        Assert.True(h.Unload.IsLoaded);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(h.Unload.IsLoaded);
        Assert.True(h.Loaded[0].Disposed);
        Assert.Contains("model: unloaded (idle 5 min)", h.Log);

        await h.UseAsync();
        Assert.True(h.Unload.IsLoaded);
        Assert.Equal(2, h.Loaded.Count);
        Assert.Equal(2, h.Log.Count(l => l.StartsWith("model: loaded in ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_use_restarts_the_idle_clock()
    {
        var h = new Harness();
        await h.UseAsync();
        h.Clock.Advance(TimeSpan.FromMinutes(4));
        await h.UseAsync();
        h.Clock.Advance(TimeSpan.FromMinutes(4));
        Assert.True(h.Unload.IsLoaded);
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(h.Unload.IsLoaded);
        Assert.Single(h.Loaded);
    }

    [Fact]
    public async Task Never_unloads_while_a_use_runs()
    {
        var h = new Harness();
        await h.UseAsync();
        var lease = await h.Unload.WaitAsync(CancellationToken.None);
        _ = lease.Value;

        h.Clock.Advance(TimeSpan.FromMinutes(30));
        Assert.True(h.Unload.IsLoaded);
        Assert.False(h.Loaded[0].Disposed);

        lease.Dispose(); // the clock starts again from here
        h.Clock.Advance(TimeSpan.FromMinutes(4));
        Assert.True(h.Unload.IsLoaded);
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(h.Unload.IsLoaded);
    }

    [Fact]
    public async Task Users_wait_their_turn_and_the_model_loads_once()
    {
        var h = new Harness();
        var first = await h.Unload.WaitAsync(CancellationToken.None);
        var second = h.Unload.WaitAsync(CancellationToken.None);
        Assert.False(second.IsCompleted);
        _ = first.Value;
        first.Dispose();
        using (var lease = await second) _ = lease.Value;
        Assert.Single(h.Loaded);
    }

    [Fact]
    public async Task Adopted_model_is_used_and_freed_after_idle()
    {
        var h = new Harness();
        var first = new FakeModel();
        h.Unload.Adopt(first);
        Assert.True(h.Unload.IsLoaded);

        using (var lease = await h.Unload.WaitAsync(CancellationToken.None))
            Assert.Same(first, lease.Value);
        Assert.Empty(h.Loaded);

        h.Clock.Advance(Idle);
        Assert.True(first.Disposed);
        Assert.False(h.Unload.IsLoaded);
    }

    [Fact]
    public async Task No_timeout_keeps_the_model_loaded()
    {
        var h = new Harness(idleSet: false);
        await h.UseAsync();
        h.Clock.Advance(TimeSpan.FromHours(24));
        Assert.True(h.Unload.IsLoaded);
        Assert.Equal(0, h.Clock.TimerCount);
    }

    [Fact]
    public async Task A_failed_load_leaves_it_unloaded_and_the_next_use_tries_again()
    {
        var h = new Harness { LoadOverride = () => throw new IOException("disk") };
        await Assert.ThrowsAsync<IOException>(h.UseAsync);
        Assert.False(h.Unload.IsLoaded);

        h.LoadOverride = null;
        await h.UseAsync();
        Assert.True(h.Unload.IsLoaded);
    }

    [Fact]
    public async Task Dispose_waits_for_the_use_frees_the_model_and_refuses_new_uses()
    {
        var h = new Harness();
        var lease = await h.Unload.WaitAsync(CancellationToken.None);
        _ = lease.Value;

        var dispose = Task.Run(h.Unload.Dispose);
        await Task.Delay(50);
        Assert.False(dispose.IsCompleted);
        Assert.False(h.Loaded[0].Disposed);

        lease.Dispose();
        await dispose;
        Assert.True(h.Loaded[0].Disposed);
        Assert.False(h.Unload.IsLoaded);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => h.Unload.WaitAsync(CancellationToken.None));
        h.Unload.Dispose(); // idempotent
    }

    [Fact]
    public async Task A_timer_tick_during_a_use_does_nothing()
    {
        var h = new Harness();
        await h.UseAsync();
        h.Clock.Advance(Idle); // freed
        var lease = await h.Unload.WaitAsync(CancellationToken.None);
        _ = lease.Value; // loaded again
        h.Clock.Advance(Idle * 3);
        h.Clock.FireAll(); // a tick that was already queued when the use began
        Assert.True(h.Unload.IsLoaded);
        Assert.False(h.Loaded[1].Disposed);
        lease.Dispose();
    }

    [Fact]
    public async Task A_queued_user_gets_the_model_the_last_one_used_and_a_fresh_one_after_an_unload()
    {
        var h = new Harness();
        var lease = await h.Unload.WaitAsync(CancellationToken.None);
        _ = lease.Value;
        var queued = h.Unload.WaitAsync(CancellationToken.None);
        h.Clock.Advance(Idle * 2);
        h.Clock.FireAll();
        lease.Dispose();
        using (var next = await queued)
            Assert.Same(h.Loaded[0], next.Value);
        Assert.False(h.Loaded[0].Disposed);

        h.Clock.Advance(Idle);
        Assert.True(h.Loaded[0].Disposed);
        var waiter = h.Unload.WaitAsync(CancellationToken.None);
        using (var fresh = await waiter)
        {
            var value = fresh.Value;
            Assert.Same(h.Loaded[1], value);
        }
        Assert.Equal(2, h.Loaded.Count);
    }

    [Fact]
    public async Task Dispose_gives_up_on_a_use_that_does_not_stop_and_the_use_frees_the_model_when_it_ends()
    {
        var h = new Harness(disposeWait: TimeSpan.FromMilliseconds(50));
        var lease = await h.Unload.WaitAsync(CancellationToken.None);
        _ = lease.Value;

        h.Unload.Dispose(); // returns after 50 ms instead of hanging the quit
        Assert.Contains(h.Log, l => l.Contains("still busy", StringComparison.Ordinal));
        Assert.False(h.Loaded[0].Disposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => h.Unload.WaitAsync(CancellationToken.None));

        lease.Dispose();
        Assert.True(h.Loaded[0].Disposed);
        Assert.False(h.Unload.IsLoaded);
    }

    [Fact]
    public async Task A_resource_that_throws_while_freed_on_the_timer_is_logged_not_thrown()
    {
        var h = new Harness { LoadOverride = () => new FakeModel { Throws = true } };
        await h.UseAsync();
        h.Clock.Advance(Idle); // the timer callback must not throw (that would end the process)
        Assert.False(h.Unload.IsLoaded);
        Assert.Contains("model: freeing it failed (InvalidOperationException: still busy)", h.Log);
        Assert.DoesNotContain(h.Log, l => l.StartsWith("model: unloaded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_cancelled_wait_leaves_the_gate_free()
    {
        var h = new Harness();
        var lease = await h.Unload.WaitAsync(CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var waiting = h.Unload.WaitAsync(cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        lease.Dispose();
        await h.UseAsync();
    }
}

/// <summary>A clock whose timers fire only from <see cref="Advance"/>, on the calling thread.</summary>
public sealed class TimerClock : TimeProvider
{
    private readonly List<ManualTimer> _timers = [];
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2025, 12, 10, 10, 0, 0, TimeSpan.Zero).AddTicks(GetTimestamp());

    public int TimerCount
    {
        get { lock (_timers) return _timers.Count; }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (_timers) _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Fires every timer now, due or not, as a tick that was already queued would.</summary>
    public void FireAll()
    {
        List<ManualTimer> all;
        lock (_timers) all = [.. _timers];
        foreach (var timer in all) timer.Fire();
    }

    /// <summary>Moves time forward, firing each timer as its due time passes.</summary>
    public void Advance(TimeSpan by)
    {
        var end = GetTimestamp() + by.Ticks;
        while (true)
        {
            ManualTimer? next;
            lock (_timers)
                next = _timers.Where(t => t.Due is { } due && due <= end).MinBy(t => t.Due);
            if (next is null) break;
            Interlocked.Exchange(ref _ticks, Math.Max(GetTimestamp(), next.Due!.Value));
            next.Fire();
        }
        Interlocked.Exchange(ref _ticks, end);
    }

    private void Remove(ManualTimer timer)
    {
        lock (_timers) _timers.Remove(timer);
    }

    private sealed class ManualTimer(TimerClock clock, TimerCallback callback, object? state) : ITimer
    {
        public long? Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.GetTimestamp() + dueTime.Ticks;
            return true;
        }

        public void Fire()
        {
            Due = null;
            callback(state);
        }

        public void Dispose() => clock.Remove(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
