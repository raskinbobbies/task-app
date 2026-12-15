using System.Diagnostics;
using System.Globalization;

namespace TaskApp.Core;

/// <summary>Memory of this process: what is in RAM now (working set) and what it owns (private bytes).</summary>
public readonly record struct MemorySample(long WorkingSetBytes, long PrivateBytes);

/// <summary>Where <see cref="UsageMeter"/> reads the process from; a test swaps in a fake.</summary>
public interface IProcessStats
{
    /// <summary>CPU time this process has used so far. Read at every busy-span edge, so it must be cheap.</summary>
    TimeSpan ReadCpuTime();

    /// <summary>Memory now. Read once per window, not per span.</summary>
    MemorySample ReadMemory();
}

/// <summary>This process: no performance counters, no admin rights.</summary>
public sealed class CurrentProcessStats : IProcessStats
{
    private readonly Process _process = Process.GetCurrentProcess();

    public TimeSpan ReadCpuTime() => Environment.CpuUsage.TotalTime;

    public MemorySample ReadMemory()
    {
        _process.Refresh();
        return new MemorySample(_process.WorkingSet64, _process.PrivateMemorySize64);
    }
}

/// <summary>A busy span that ends when disposed; see <see cref="BusyActivity.Span"/>.</summary>
public readonly struct BusySpan : IDisposable
{
    public void Dispose() => BusyActivity.End();
}

/// <summary>
/// Busy spans for <see cref="UsageMeter"/>. The text generator brackets every model call and the model load, and the
/// pipeline brackets every source read and every item the worker takes, so "idle" is what is left: Task open and not
/// reading mail. Does nothing until the app sets <see cref="Meter"/>.
/// </summary>
public static class BusyActivity
{
    public static volatile UsageMeter? Meter;

    public static void Begin() => Meter?.BeginBusy();

    public static void End() => Meter?.EndBusy();

    /// <summary>Begins a span now; dispose to end it.</summary>
    public static BusySpan Span()
    {
        Begin();
        return default;
    }
}

/// <summary>
/// Answers "how much CPU does Task use when it isn't reading mail?": every window (10 minutes, plus the partial one at
/// shutdown) it logs one line with Task's CPU share of the whole machine, split into idle time and busy time (see
/// <see cref="BusyActivity"/>), plus memory. The split is exact: CPU time is read at the start and end of every busy
/// span, and the window total comes from the same two kinds of reading, so idle = total - busy. Wall time is monotonic
/// (<see cref="TimeProvider.GetTimestamp"/>), so a clock change can't distort a window. One timer, no polling thread.
/// Numbers only: no text, names or paths.
/// </summary>
public sealed class UsageMeter : IDisposable
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(10);

    private readonly IProcessStats _stats;
    private readonly TimeProvider _clock;
    private readonly Action<string> _log;
    private readonly Func<bool> _modelLoaded;
    private readonly int _processors;
    private readonly TimeSpan _window;
    private readonly object _gate = new();
    private ITimer? _timer;
    private bool _stopped;

    private long _windowStart;
    private TimeSpan _windowCpuStart;
    private int _depth;
    private long _spanStart;
    private TimeSpan _spanCpuStart;
    private TimeSpan _busyWall;
    private TimeSpan _busyCpu;

    /// <param name="log">Where a line goes (the app's log, which stays silent when logging is off).</param>
    /// <param name="modelLoaded">Whether the model is in memory right now.</param>
    public UsageMeter(IProcessStats stats, TimeProvider clock, Action<string> log, Func<bool> modelLoaded,
        int? processorCount = null, TimeSpan? window = null)
    {
        _stats = stats;
        _clock = clock;
        _log = log;
        _modelLoaded = modelLoaded;
        _processors = Math.Max(1, processorCount ?? Environment.ProcessorCount);
        _window = window ?? DefaultWindow;
    }

    /// <summary>Starts the first window and the timer that ends each window.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_timer is not null || _stopped) return;
            _windowStart = _clock.GetTimestamp();
            _windowCpuStart = _stats.ReadCpuTime();
            _timer = _clock.CreateTimer(_ => Report(final: false), null, _window, _window);
        }
    }

    /// <summary>A busy span starts. Never throws: the meter must not break the work it measures.</summary>
    public void BeginBusy()
    {
        try
        {
            lock (_gate)
            {
                if (_depth++ > 0) return;
                _spanStart = _clock.GetTimestamp();
                _spanCpuStart = _stats.ReadCpuTime();
            }
        }
        catch (Exception) { }
    }

    public void EndBusy()
    {
        try
        {
            lock (_gate)
            {
                if (_depth == 0 || --_depth > 0) return;
                CloseSpan(_clock.GetTimestamp(), _stats.ReadCpuTime());
            }
        }
        catch (Exception) { }
    }

    /// <summary>Throws the window so far away and starts a new one (the machine woke from sleep: the time asleep says
    /// nothing about Task). A busy span in progress carries on.</summary>
    public void Reset()
    {
        try
        {
            lock (_gate)
            {
                if (_timer is null || _stopped) return;
                StartNextWindow(_clock.GetTimestamp(), _stats.ReadCpuTime());
            }
        }
        catch (Exception) { }
    }

    /// <summary>Stops the timer and logs the partial window.</summary>
    public void Dispose()
    {
        ITimer? timer;
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
            timer = _timer;
        }
        timer?.Dispose();
        Report(final: true);
    }

    private void CloseSpan(long now, TimeSpan cpu)
    {
        _busyWall += _clock.GetElapsedTime(_spanStart, now);
        _busyCpu += cpu - _spanCpuStart;
    }

    private void StartNextWindow(long now, TimeSpan cpu)
    {
        _windowStart = now;
        _windowCpuStart = cpu;
        _busyWall = _busyCpu = TimeSpan.Zero;
        _spanStart = now;
        _spanCpuStart = cpu;
    }

    /// <summary>Ends the current window: logs its line and starts the next one.</summary>
    private void Report(bool final)
    {
        string? line;
        try
        {
            lock (_gate)
            {
                if (_timer is null || (_stopped && !final)) return;
                var now = _clock.GetTimestamp();
                var cpu = _stats.ReadCpuTime();
                // A span still running is cut at the window edge and carries on into the next window.
                if (_depth > 0) CloseSpan(now, cpu);
                var wall = _clock.GetElapsedTime(_windowStart, now);
                line = wall > _window * 1.5
                    // Far longer than a window: the machine slept (or Task was frozen). Say so instead of a CPU share.
                    ? $"usage: window of {Duration(wall)} skipped (machine slept or Task was suspended)"
                    : Format(wall, cpu - _windowCpuStart, _busyWall, _busyCpu);
                StartNextWindow(now, cpu);
            }
            if (line is not null) _log(line);
        }
        catch (Exception) { } // logging must never take the app down
    }

    private string? Format(TimeSpan wall, TimeSpan cpu, TimeSpan busyWall, TimeSpan busyCpu)
    {
        if (wall < TimeSpan.FromSeconds(1)) return null; // a shutdown right after a window: nothing worth a line
        busyWall = Min(busyWall, wall);
        var idleWall = wall - busyWall;
        var idleCpu = Max(cpu - busyCpu, TimeSpan.Zero);
        var memory = _stats.ReadMemory();
        var model = _modelLoaded() ? "model loaded" : "model not loaded";
        return $"usage: {Duration(wall)}, cpu {Percent(cpu, wall)}% avg ({Part("idle", idleWall, idleCpu)}, " +
            $"{Part("busy", busyWall, busyCpu)}), ram {Gb(memory.WorkingSetBytes)} GB working set, " +
            $"{Gb(memory.PrivateBytes)} GB private, {model}";
    }

    private string Part(string name, TimeSpan wall, TimeSpan cpu) =>
        wall <= TimeSpan.Zero ? $"{name} 0 s" : $"{name} {Duration(wall)} at {Percent(cpu, wall)}%";

    /// <summary>CPU time over wall time and cores: the share of the whole machine.</summary>
    private string Percent(TimeSpan cpu, TimeSpan wall) =>
        (Math.Max(0, cpu.TotalSeconds) / (wall.TotalSeconds * _processors) * 100).ToString("F1", CultureInfo.InvariantCulture);

    /// <summary>Seconds under a minute, minutes from there ("12 s", "9.5 min").</summary>
    private static string Duration(TimeSpan span) => span < TimeSpan.FromMinutes(1)
        ? span.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " s"
        : span.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture) + " min";

    private static string Gb(long bytes) => (bytes / (1024.0 * 1024 * 1024)).ToString("F1", CultureInfo.InvariantCulture);

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
