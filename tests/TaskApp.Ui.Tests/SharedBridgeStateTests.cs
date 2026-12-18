using System.Text.Json;
using System.Threading.Channels;
using TaskApp.Ui.Focus;

namespace TaskApp.Ui.Tests;

public sealed class SharedBridgeStateTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"task-focus-{Guid.NewGuid():N}", "bridge.json");
    private SharedBridgeState Bridge => new(_path);

    [Theory]
    [InlineData(true, "task")]
    [InlineData(false, "focus")]
    public void Write_round_trips_and_uses_camel_case(bool enabled, string updatedBy)
    {
        var bridge = Bridge;
        bridge.Write(!enabled);
        bridge.Write(enabled, updatedBy);

        Assert.True(bridge.TryRead(out var actual));
        Assert.Equal(enabled, actual);
        using var json = JsonDocument.Parse(File.ReadAllText(_path));
        Assert.Equal(new[] { "enabled", "updatedAt", "updatedBy" },
            json.RootElement.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(enabled, json.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal(updatedBy, json.RootElement.GetProperty("updatedBy").GetString());
        Assert.Equal(DateTimeKind.Utc, json.RootElement.GetProperty("updatedAt").GetDateTime().Kind);
        Assert.Equal(_path, Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(_path)!)));
    }

    [Fact]
    public void Read_accepts_mixed_case()
    {
        WriteExternal("""{ "EnAbLeD": true, "UPDATEDAT": "2026-12-18T01:12:00Z", "UpdatedBy": "focus" }""");
        Assert.True(Bridge.TryRead(out var enabled));
        Assert.True(enabled);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{ "enabled": "true" }""")]
    public void Read_rejects_missing_or_corrupt_state(string? json)
    {
        if (json is not null) WriteExternal(json);
        Assert.False(Bridge.TryRead(out _));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Startup_adopts_shared_value_without_rewriting(bool local, bool shared)
    {
        Bridge.Write(shared, "focus");
        var original = File.ReadAllText(_path);

        Assert.Equal(shared, Bridge.ReconcileOnStartup(local));
        Assert.Equal(original, File.ReadAllText(_path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Startup_seeds_missing_file_only_when_locally_enabled(bool enabled)
    {
        Assert.Equal(enabled, Bridge.ReconcileOnStartup(enabled));
        Assert.Equal(enabled, File.Exists(_path));
        if (!enabled) return;

        Assert.True(Bridge.TryRead(out var shared));
        Assert.True(shared);
        using var json = JsonDocument.Parse(File.ReadAllText(_path));
        Assert.Equal("task", json.RootElement.GetProperty("updatedBy").GetString());
    }

    [Fact]
    public void Startup_preserves_corrupt_file()
    {
        WriteExternal("{");
        Assert.True(Bridge.ReconcileOnStartup(localEnabled: true));
        Assert.Equal("{", File.ReadAllText(_path));
    }

    [Fact]
    public async Task Watch_reads_external_creation_and_replacement_then_stops_after_disposal()
    {
        var changes = Channel.CreateUnbounded<bool>();
        using (Bridge.Watch(enabled => changes.Writer.TryWrite(enabled)))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Assert.True(Directory.Exists(Path.GetDirectoryName(_path)));
            WriteExternal("""{ "enabled": true }""");
            Assert.True(await changes.Reader.ReadAsync(timeout.Token));

            new SharedBridgeState(_path).Write(false, "focus");
            Assert.False(await changes.Reader.ReadAsync(timeout.Token));
        }

        WriteExternal("""{ "enabled": true }""");
        using var quietPeriod = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => changes.Reader.ReadAsync(quietPeriod.Token).AsTask());
    }

    [Fact]
    public void Io_is_retried_on_access_denied_as_on_io_errors()
    {
        var attempts = 0;
        var result = SharedBridgeState.RetryIo(() =>
        {
            attempts++;
            return attempts switch
            {
                1 => throw new UnauthorizedAccessException("Test: held open by Focus"),
                2 => throw new IOException("Test: sharing violation"),
                _ => 42,
            };
        }, sleep: _ => { });

        Assert.Equal(42, result);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public void Io_gives_up_after_the_retries()
    {
        var attempts = 0;
        Assert.Throws<UnauthorizedAccessException>(() => SharedBridgeState.RetryIo<int>(() =>
        {
            attempts++;
            throw new UnauthorizedAccessException("Test");
        }, sleep: _ => { }));
        Assert.Equal(4, attempts);
    }

    [Fact]
    public async Task Write_waits_out_a_reader_holding_the_file_open()
    {
        Bridge.Write(false, "focus");
        var held = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read); // no delete sharing: replace fails
        var release = Task.Run(async () => { await Task.Delay(20); held.Dispose(); });

        Bridge.Write(true);
        await release;

        Assert.True(Bridge.TryRead(out var enabled));
        Assert.True(enabled);
    }

    [Fact]
    public async Task A_throwing_listener_is_contained_and_later_changes_still_arrive()
    {
        var changes = Channel.CreateUnbounded<bool>();
        var calls = 0;
        using var watch = Bridge.Watch(enabled =>
        {
            changes.Writer.TryWrite(enabled);
            if (Interlocked.Increment(ref calls) == 1) throw new InvalidOperationException("Test: listener broke");
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        WriteExternal("""{ "enabled": true }""");
        Assert.True(await changes.Reader.ReadAsync(timeout.Token));
        await Task.Delay(300, timeout.Token); // let the first read finish before the next change

        WriteExternal("""{ "enabled": false }""");
        Assert.False(await ReadUntil(changes.Reader, false, timeout.Token));
    }

    [Fact]
    public async Task The_listener_runs_outside_the_lock_so_another_thread_can_dispose()
    {
        var disposedInTime = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable? watch = null;
        watch = Bridge.Watch(_ =>
        {
            // Dispose takes the subscription's lock: it would deadlock here if the listener held it.
            disposedInTime.TrySetResult(Task.Run(() => watch!.Dispose()).Wait(TimeSpan.FromSeconds(2)));
        });

        WriteExternal("""{ "enabled": true }""");
        Assert.True(await disposedInTime.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task A_watcher_error_restarts_it_and_reads_what_was_missed()
    {
        var changes = Channel.CreateUnbounded<bool>();
        using var watch = Bridge.Watch(enabled => changes.Writer.TryWrite(enabled));
        var subscription = Assert.IsType<SharedBridgeState.Subscription>(watch);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // The folder is reset while the watcher is down (as when it overflowed), and the file reappears.
        Directory.Delete(Path.GetDirectoryName(_path)!, recursive: true);
        subscription.OnWatcherError(new InternalBufferOverflowException("Test"));
        await WaitFor(() => Directory.Exists(Path.GetDirectoryName(_path)), timeout.Token);
        WriteExternal("""{ "enabled": true }""");
        Assert.True(await ReadUntil(changes.Reader, true, timeout.Token));

        // The new watcher sees later changes.
        WriteExternal("""{ "enabled": false }""");
        Assert.False(await ReadUntil(changes.Reader, false, timeout.Token));
    }

    [Fact]
    public async Task A_watcher_error_after_disposal_restarts_nothing()
    {
        var watch = Bridge.Watch(_ => { });
        var subscription = Assert.IsType<SharedBridgeState.Subscription>(watch);
        watch.Dispose();
        Directory.Delete(Path.GetDirectoryName(_path)!, recursive: true);

        subscription.OnWatcherError(new InternalBufferOverflowException("Test"));
        await Task.Delay(SharedBridgeState.Subscription.FirstRestartDelayMs * 3);

        Assert.False(Directory.Exists(Path.GetDirectoryName(_path)));
    }

    private static async Task<bool> ReadUntil(ChannelReader<bool> reader, bool expected, CancellationToken token)
    {
        while (await reader.ReadAsync(token) != expected) { }
        return expected;
    }

    private static async Task WaitFor(Func<bool> condition, CancellationToken token)
    {
        while (!condition()) await Task.Delay(20, token);
    }

    private void WriteExternal(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, json);
    }

    public void Dispose()
    {
        var directory = Path.GetDirectoryName(_path)!;
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
