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

    internal static T RetryIo<T>(Func<T> operation, Action<int>? sleep = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return operation(); }
            // Windows reports a file another process (Focus) holds open as access denied, not as an IOException.
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < RetryCount)
            {
                (sleep ?? Thread.Sleep)(RetryDelayMs);
            }
        }
    }

    private sealed record BridgeState(bool? Enabled, DateTime UpdatedAt, string UpdatedBy);

    /// <summary>
    /// Watches the file and calls the listener (on a timer thread, outside any lock) once changes settle. A watcher
    /// error (buffer overflow, the folder deleted) restarts the watcher after a short backoff and then reads once, so
    /// a lost event never ends Task-Focus sync for the session. Internal for tests.
    /// </summary>
    internal sealed class Subscription(SharedBridgeState bridge, Action<bool> onExternalChange) : IDisposable
    {
        private const int DebounceMs = 150;
        internal const int FirstRestartDelayMs = 250;
        private const int MaxRestartDelayMs = 30_000;
        private readonly object _gate = new();
        private FileSystemWatcher? _watcher;
        private Timer? _timer;
        private Timer? _restartTimer;
        private int _restartDelayMs = FirstRestartDelayMs;
        private long _readAt;
        private bool _disposed;

        public void Start()
        {
            _timer = new Timer(Read, null, Timeout.Infinite, Timeout.Infinite);
            _restartTimer = new Timer(Restart, null, Timeout.Infinite, Timeout.Infinite);
            var watcher = CreateWatcher();
            lock (_gate)
            {
                if (!_disposed) { _watcher = watcher; return; }
            }
            watcher.Dispose();
        }

        private FileSystemWatcher CreateWatcher()
        {
            var directory = Path.GetDirectoryName(bridge._path)!;
            Directory.CreateDirectory(directory);
            var watcher = new FileSystemWatcher(directory, Path.GetFileName(bridge._path))
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            try
            {
                watcher.Changed += ScheduleRead;
                watcher.Created += ScheduleRead;
                watcher.Renamed += ScheduleRead;
                watcher.Error += OnWatcherError;
                watcher.EnableRaisingEvents = true;
                return watcher;
            }
            catch
            {
                watcher.Dispose();
                throw;
            }
        }

        private void ScheduleRead(object sender, FileSystemEventArgs e) => ScheduleRead();

        private void ScheduleRead()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _readAt = Environment.TickCount64 + DebounceMs;
                _timer!.Change(DebounceMs, Timeout.Infinite);
            }
        }

        private void OnWatcherError(object sender, ErrorEventArgs e) => OnWatcherError(e.GetException());

        /// <summary>The watcher failed (its events may be lost): restart it after the current backoff.</summary>
        internal void OnWatcherError(Exception error)
        {
            lock (_gate)
            {
                if (_disposed) return;
                UiLog.Error("focus bridge: watcher failed, restarting", error);
                _restartTimer!.Change(_restartDelayMs, Timeout.Infinite);
            }
        }

        private void Restart(object? state)
        {
            FileSystemWatcher? old;
            lock (_gate)
            {
                if (_disposed) return;
                old = _watcher;
                _watcher = null;
            }
            old?.Dispose(); // outside the lock: its handlers take it

            FileSystemWatcher watcher;
            try { watcher = CreateWatcher(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                lock (_gate)
                {
                    if (_disposed) return;
                    UiLog.Error("focus bridge: restart watcher", ex);
                    _restartDelayMs = Math.Min(_restartDelayMs * 2, MaxRestartDelayMs);
                    _restartTimer!.Change(_restartDelayMs, Timeout.Infinite);
                }
                return;
            }

            var adopted = false;
            FileSystemWatcher? replaced = null;
            lock (_gate)
            {
                if (!_disposed)
                {
                    replaced = _watcher;
                    _watcher = watcher;
                    _restartDelayMs = FirstRestartDelayMs;
                    adopted = true;
                }
            }
            replaced?.Dispose();
            if (!adopted) { watcher.Dispose(); return; }
            ScheduleRead(); // a change may have been missed while the watcher was down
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
            }
            // Outside the lock: a listener may take its own locks or dispose this subscription.
            if (!bridge.TryRead(out var enabled)) return;
            lock (_gate)
            {
                if (_disposed) return;
            }
            try { onExternalChange(enabled); }
            catch (Exception ex) // a timer thread: an escaping exception would end the process
            {
                UiLog.Error("focus bridge: apply external change", ex);
            }
        }

        public void Dispose()
        {
            FileSystemWatcher? watcher;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                watcher = _watcher;
                _watcher = null;
            }
            watcher?.Dispose();
            _timer?.Dispose();
            _restartTimer?.Dispose();
        }
    }
}
