using TaskApp.Core;
using TaskApp.Extraction;
using Xunit;

namespace TaskApp.Extraction.Tests;

public class ModelCallTests
{
    private sealed class Model : IDisposable
    {
        public void Dispose() { }
    }

    private static GenerationRequest Request(TimeSpan timeout, GenerationMeter meter) =>
        new("system", "user", "root ::= \"x\"", 16) { Timeout = timeout, Meter = meter };

    private static IdleUnload<Model> Unloaded(Func<Model> load) => new(load, TimeSpan.FromMinutes(5));

    [Fact]
    public async Task A_reload_is_not_counted_against_the_generation_timeout()
    {
        // The timeout is a real timer, so the test leaves it nothing to race. The reload spins until twice the timeout has
        // passed on a stopwatch (never short, whatever the sleep granularity). The run waits for nothing: its first act is
        // to check whether the timeout has fired. Had the reload counted, it would have (2 x timeout); it doesn't, so the
        // check comes microseconds after the timer starts, and only a stall of a whole timeout between those two lines
        // could trip it. The old version slept 20 ms inside the run against a 200 ms timeout, so a busy machine (parallel
        // builds) that kept the run waiting 200 ms made it throw TimeoutException.
        var timeout = TimeSpan.FromMilliseconds(300);
        using var model = Unloaded(() =>
        {
            var reload = System.Diagnostics.Stopwatch.StartNew();
            while (reload.Elapsed < timeout * 2) Thread.Sleep(10);
            return new Model();
        });
        var meter = new GenerationMeter();
        var text = await ModelCall.RunAsync(model, Request(timeout, meter), CancellationToken.None,
            CancellationToken.None, this, null, (_, ct) =>
            {
                ct.ThrowIfCancellationRequested(); // the timeout's token: already fired if the reload had been counted
                return Task.FromResult("ok");
            });
        Assert.Equal("ok", text);
        Assert.True(model.IsLoaded);
        Assert.True(meter.Generation >= timeout * 2); // the reload is model time, not queue wait
    }

    [Fact]
    public async Task The_generation_itself_still_times_out()
    {
        using var model = Unloaded(() => new Model());
        await Assert.ThrowsAsync<TimeoutException>(() => ModelCall.RunAsync(model,
            Request(TimeSpan.FromMilliseconds(50), new GenerationMeter()), CancellationToken.None, CancellationToken.None,
            this, null, async (_, ct) =>
            {
                await Task.Delay(5000, ct);
                return "late";
            }));
    }

    [Fact]
    public async Task A_failed_reload_throws_ModelLoadException_and_the_next_call_tries_again()
    {
        var fail = true;
        using var model = Unloaded(() => fail ? throw new IOException("file in use") : new Model());
        var ex = await Assert.ThrowsAsync<ModelLoadException>(() => ModelCall.RunAsync(model,
            Request(TimeSpan.FromSeconds(5), new GenerationMeter()), CancellationToken.None, CancellationToken.None,
            this, null, (_, _) => Task.FromResult("never")));
        Assert.IsType<IOException>(ex.InnerException);
        Assert.False(model.IsLoaded);

        fail = false;
        Assert.Equal("ok", await ModelCall.RunAsync(model, Request(TimeSpan.FromSeconds(5), new GenerationMeter()),
            CancellationToken.None, CancellationToken.None, this, null, (_, _) => Task.FromResult("ok")));
    }
}
