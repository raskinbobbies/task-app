using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

/// <summary>When the reflect pass runs (docs/CONTACTS-PROFILE.md, "Learning: the reflect pass (v2)"); the pass itself is tested in Core.</summary>
public sealed class ReflectSchedulerTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Start.AddDays(2));
    private readonly MemoryStore _memory;
    private readonly FakePolicy _policy = new();
    private int _queue;
    private int _calls;
    private Func<CancellationToken, Task> _during = _ => Task.CompletedTask;

    public ReflectSchedulerTests() => _memory = new MemoryStore(_store, _clock);

    public void Dispose() => _store.Dispose();

    private void Acted(int count, int from = 0)
    {
        for (var i = from; i < from + count; i++)
            _store.Save(new TaskItem
            {
                Id = Guid.NewGuid(), Summary = $"Pricing proposals for Northgate {i}", SourceKind = SourceKind.Email,
                CreatedAt = Fx.Start, AskedAt = Fx.Start, State = TaskState.Done, LastTouchedAt = Fx.Start.AddMinutes(i),
            }, TaskEventCause.Owner, Fx.Start);
    }

    private ReflectScheduler Scheduler() => new(_memory, async (batch, _, _, _, ct) =>
    {
        _calls++;
        await _during(ct);
        return new ReflectResult([], new Dictionary<ReflectReject, int>());
    }, _policy, () => _queue, clock: _clock);

    [Fact]
    public async Task Nothing_runs_with_fewer_than_two_acted_tasks()
    {
        Acted(1);
        Assert.Null(await Scheduler().RunOnceAsync());
        Assert.Equal(0, _calls);
    }

    [Fact]
    public async Task A_pass_runs_once_when_due_and_not_again_for_a_day_unless_ten_new_tasks_wait()
    {
        var scheduler = Scheduler();
        Acted(8);
        Assert.Equal(8, (await scheduler.RunOnceAsync())!.Tasks);
        Assert.Equal(_clock.GetUtcNow(), _memory.State().LastRunAt);

        Acted(4, from: 8);
        _clock.Advance(TimeSpan.FromHours(2));
        Assert.Null(await scheduler.RunOnceAsync()); // 4 new, 2 hours on

        Acted(6, from: 12);
        Assert.Equal(10, (await scheduler.RunOnceAsync())!.Tasks); // 10 new: sooner

        Acted(2, from: 18);
        _clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Null(await scheduler.RunOnceAsync());
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(2, (await scheduler.RunOnceAsync())!.Tasks); // a day on
    }

    [Fact]
    public async Task It_waits_while_mail_is_queued_while_the_policy_says_no_and_while_paused()
    {
        Acted(8);
        var scheduler = Scheduler();

        _queue = 1;
        Assert.Null(await scheduler.RunOnceAsync());
        _queue = 0;
        _policy.Allowed = false;
        Assert.Null(await scheduler.RunOnceAsync());
        _policy.Allowed = true;
        _memory.SetPaused(true);
        Assert.Null(await scheduler.RunOnceAsync());
        _memory.SetPaused(false);

        Assert.Equal(0, _calls);
        Assert.NotNull(await scheduler.RunOnceAsync());
    }

    [Fact]
    public async Task Mail_arriving_during_a_call_stops_the_pass_before_the_next_batch()
    {
        Acted(24);
        _during = _ => { _queue = 1; return Task.CompletedTask; };

        var result = await Scheduler().RunOnceAsync();

        Assert.Equal((1, 1, "mail waiting"), (_calls, result!.Batches, result.Stopped));
        Assert.Equal(16, _memory.SelectActed().Count);
    }

    [Fact]
    public async Task The_policy_is_asked_again_before_each_batch()
    {
        Acted(16);
        _during = _ => { _policy.Allowed = false; return Task.CompletedTask; };

        var result = await Scheduler().RunOnceAsync();

        Assert.Equal((1, "On battery"), (_calls, result!.Stopped));
    }

    [Fact]
    public async Task Interrupt_cancels_the_call_in_flight_and_leaves_the_watermark_where_it_was()
    {
        Acted(16);
        var scheduler = Scheduler();
        _during = async ct => { scheduler.Interrupt(); await Task.Delay(Timeout.Infinite, ct); };

        Assert.Null(await scheduler.RunOnceAsync());

        Assert.Null(_memory.State().Watermark);
        Assert.Equal(16, _memory.SelectActed().Count);
        _during = _ => Task.CompletedTask; // the next look starts a fresh pass
        Assert.Equal(16, (await scheduler.RunOnceAsync())!.Tasks);
    }

    [Fact]
    public async Task A_failing_pass_is_logged_and_waits_an_hour()
    {
        Acted(8);
        var errors = new List<string>();
        var scheduler = new ReflectScheduler(_memory, (_, _, _, _, _) => throw new InvalidOperationException("model"), _policy,
            () => 0, clock: _clock, logError: (what, _) => errors.Add(what));

        Assert.Null(await scheduler.RunOnceAsync());
        Assert.Equal(["reflect pass"], errors);
        _clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Null(await scheduler.RunOnceAsync());
        Assert.Single(errors);
        _clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Null(await scheduler.RunOnceAsync());
        Assert.Equal(2, errors.Count);
    }
    [Fact]
    public async Task Disposing_during_a_call_cancels_it_and_returns()
    {
        Acted(8, from: 2 * 24 * 60 + 10); // after the start of learning, which is the clock
        var started = new TaskCompletionSource();
        _during = async ct => { started.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); };
        var scheduler = new ReflectScheduler(_memory, async (b, _, _, _, ct) =>
        {
            _calls++;
            await _during(ct);
            return new ReflectResult([], new Dictionary<ReflectReject, int>());
        }, _policy, () => 0, new ReflectSchedule { Recheck = TimeSpan.FromMilliseconds(10) }, _clock);
        scheduler.Start();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await scheduler.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, _calls);
        Assert.Equal(Fx.Start.AddDays(2), _memory.State().Watermark); // the start of learning; nothing was stored
    }

    [Fact]
    public async Task Two_looks_at_once_run_one_pass()
    {
        Acted(8);
        var release = new TaskCompletionSource();
        _during = _ => release.Task;
        var scheduler = Scheduler();

        var first = scheduler.RunOnceAsync();
        Assert.Null(await scheduler.RunOnceAsync());
        release.SetResult();
        Assert.NotNull(await first);
        Assert.Equal(1, _calls);
    }
}
