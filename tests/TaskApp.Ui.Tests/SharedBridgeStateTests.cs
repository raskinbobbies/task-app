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
