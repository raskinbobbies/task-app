using System.Text.Json;

namespace TaskApp.Ui.Focus;

public sealed class SharedBridgeState
{
    private const int RetryCount = 3;
    private const int RetryDelayMs = 50;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _path;

    public SharedBridgeState(string? path = null) =>
        _path = Path.GetFullPath(path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TaskFocus", "bridge.json"));

    public bool TryRead(out bool enabled)
    {
        enabled = false;
        if (!File.Exists(_path)) return false;
        try
        {
            var json = RetryIo(() => File.ReadAllText(_path));
            var state = JsonSerializer.Deserialize<BridgeState>(json, JsonOptions);
            if (state?.Enabled is not { } value) return false;
            enabled = value;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    public bool ReconcileOnStartup(bool localEnabled)
    {
        if (TryRead(out var enabled)) return enabled;
        if (localEnabled && !File.Exists(_path))
        {
            // Focus may publish its setting while Task starts. Seed only if the file is still absent.
            Write(true, "task", overwrite: false);
            if (TryRead(out enabled)) return enabled;
        }
        return localEnabled;
    }

    public void Write(bool enabled, string updatedBy = "task") => Write(enabled, updatedBy, overwrite: true);

    private void Write(bool enabled, string updatedBy, bool overwrite)
    {
        var temp = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = JsonSerializer.Serialize(new BridgeState(enabled, DateTime.UtcNow, updatedBy), JsonOptions);
            RetryIo(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllText(temp, json);
                File.Move(temp, _path, overwrite);
                return true;
            });
        }
        catch (IOException) when (!overwrite && File.Exists(_path)) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            UiLog.Error("focus bridge: write state", ex);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                UiLog.Error("focus bridge: remove temporary state", ex);
            }
        }
    }

    public IDisposable Watch(Action<bool> onExternalChange)
    {
        var subscription = new Subscription(this, onExternalChange);
        try
        {
            subscription.Start();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            subscription.Dispose();
            UiLog.Error("focus bridge: watch state", ex);
        }
        return subscription;
    }

    private static T RetryIo<T>(Func<T> operation)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return operation(); }
            catch (IOException) when (attempt < RetryCount) { Thread.Sleep(RetryDelayMs); }
        }
    }

    private sealed record BridgeState(bool? Enabled, DateTime UpdatedAt, string UpdatedBy);

    private sealed class Subscription(SharedBridgeState bridge, Action<bool> onExternalChange) : IDisposable
    {
        private const int DebounceMs = 150;
        private readonly object _gate = new();
        private FileSystemWatcher? _watcher;
        private Timer? _timer;
        private long _readAt;
        private bool _disposed;

        public void Start()
        {
            var directory = Path.GetDirectoryName(bridge._path)!;
            Directory.CreateDirectory(directory);
            _timer = new Timer(Read, null, Timeout.Infinite, Timeout.Infinite);
            _watcher = new FileSystemWatcher(directory, Path.GetFileName(bridge._path))
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            _watcher.Changed += ScheduleRead;
            _watcher.Created += ScheduleRead;
            _watcher.Renamed += ScheduleRead;
            _watcher.EnableRaisingEvents = true;
        }

        private void ScheduleRead(object sender, FileSystemEventArgs e)
        {
            lock (_gate)
            {
                if (_disposed) return;
                _readAt = Environment.TickCount64 + DebounceMs;
                _timer!.Change(DebounceMs, Timeout.Infinite);
            }
        }

        private void Read(object? state)
        {
            lock (_gate)
            {
                if (_disposed) return;
                var remaining = _readAt - Environment.TickCount64;
                if (remaining > 0)
                {
                    _timer!.Change(remaining, Timeout.Infinite);
                    return;
                }
                if (bridge.TryRead(out var enabled)) onExternalChange(enabled);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
            }
            _watcher?.Dispose();
            _timer?.Dispose();
        }
    }
}
