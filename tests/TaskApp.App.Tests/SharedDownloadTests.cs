using TaskApp.App.Meetings;

namespace TaskApp.App.Tests;

public class SharedDownloadTests
{
    private static SharedDownload<string> Create(Func<CancellationToken, Task<string>> start, CancellationToken exit = default) => new(start, exit);

    [Fact]
    public async Task Concurrent_callers_share_one_download()
    {
        var starts = 0;
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var d = Create(_ => { Interlocked.Increment(ref starts); return gate.Task; });

        var a = d.RunAsync(CancellationToken.None);
        var b = d.RunAsync(CancellationToken.None);
        gate.SetResult("model");

        Assert.Equal(["model", "model"], await Task.WhenAll(a, b));
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task One_caller_cancelling_does_not_stop_the_download_for_the_other()
    {
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var d = Create(ct => { started.TrySetResult(ct); return gate.Task; });
        using var cancelA = new CancellationTokenSource();

        var a = d.RunAsync(cancelA.Token);
        var b = d.RunAsync(CancellationToken.None);
        var stop = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        cancelA.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);
        Assert.False(stop.IsCancellationRequested);
        Assert.False(b.IsCompleted);

        gate.SetResult("model");
        Assert.Equal("model", await b);
    }

    [Fact]
    public async Task Last_waiter_cancelling_stops_the_download_and_a_new_call_starts_afresh()
    {
        var starts = 0;
        var tokens = new List<CancellationToken>();
        var d = Create(async ct =>
        {
            lock (tokens) tokens.Add(ct);
            if (Interlocked.Increment(ref starts) == 1) await Task.Delay(Timeout.Infinite, ct);
            return "model";
        });
        using var cancelA = new CancellationTokenSource();
        using var cancelB = new CancellationTokenSource();

        var a = d.RunAsync(cancelA.Token);
        var b = d.RunAsync(cancelB.Token);
        for (var i = 0; i < 500; i++) { lock (tokens) if (tokens.Count == 1) break; await Task.Delay(10); }
        cancelA.Cancel();
        cancelB.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b);
        Assert.True(tokens[0].IsCancellationRequested);

        Assert.Equal("model", await d.RunAsync(CancellationToken.None));
        Assert.Equal(2, starts);
    }

    [Fact]
    public async Task Pre_cancelled_exit_token_cancels_cleanly_without_null_ref()
    {
        using var exit = new CancellationTokenSource();
        exit.Cancel();
        var d = Create(_ => Task.FromResult("model"), exit.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => d.RunAsync(CancellationToken.None));
        Assert.False(d.IsRunning);
    }

    [Fact]
    public async Task Faulted_download_resets_so_next_caller_can_retry()
    {
        var starts = 0;
        var d = Create(_ => Interlocked.Increment(ref starts) == 1
            ? Task.FromException<string>(new InvalidOperationException("boom"))
            : Task.FromResult("ok"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => d.RunAsync(CancellationToken.None));
        Assert.Equal("ok", await d.RunAsync(CancellationToken.None));
        Assert.Equal(2, starts);
    }
}
