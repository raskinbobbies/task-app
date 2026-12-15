using Microsoft.Extensions.Logging;
using TaskApp.Core;

namespace TaskApp.Ui;

/// <summary>
/// The one writer of the local log, logs\app.log under <see cref="AppPaths.DataDir"/>. The app's AppLog and the model
/// code (as an <see cref="ILogger"/>) both go through <see cref="Append"/>, so their lines share one lock and neither is
/// lost to the other holding the file. Never uploaded; never log message or task text.
/// </summary>
public sealed class AppLogFile(string path) : ILogger
{
    private static readonly object Gate = new();

    public static string DefaultPath { get; } = Path.Combine(AppPaths.DataDir, "logs", "app.log");

    public static AppLogFile Default { get; } = new(DefaultPath);

    /// <summary>Set when the data folder is in a synced folder: nothing may be written there, by anyone (the model
    /// code logs through <see cref="Default"/>, not through the app's AppLog).</summary>
    public static bool Off { get => _off; set => _off = value; }
    private static volatile bool _off;

    private static readonly LineAppender Writer = new(File.AppendAllText, Thread.Sleep, () => Environment.TickCount64);

    /// <summary>Appends one timestamped line. Never throws: logging must never take the app down. A sharing or lock
    /// violation (a file another process holds without write sharing) is retried briefly before the line is dropped.</summary>
    public static void Append(string path, string message)
    {
        if (Off) return;
        try
        {
            Writer.Write(path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch (Exception)
        {
        }
    }

    public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Information and not LogLevel.None;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(logLevel))
            Append(path, formatter(state, exception));
    }
}

/// <summary>
/// Writes log lines one at a time, retrying a sharing violation for about 150 ms. It is its own class so tests can give it
/// a fake write, sleep and clock instead of holding real files.
/// </summary>
/// <remarks>
/// Only <c>IOException</c> with Win32 error 32 (sharing violation) or 33 (lock violation) is retried: a scanner, reader or
/// sync client holds the file for a few milliseconds. Disk full, a path that is too long or a missing folder do not clear
/// by waiting. <c>UnauthorizedAccessException</c> is not retried either: it means a read-only file or an ACL, which
/// stay; the rare transient case (a file mid-delete) is left to the next line.
/// A line that fails every retry trips a breaker: for <see cref="BreakerMs"/> every line gets one attempt and no sleep,
/// so a file locked for good costs the UI thread one 150 ms pause, not 150 ms per line.
/// </remarks>
internal sealed class LineAppender(Action<string, string> write, Action<int> sleep, Func<long> nowMs)
{
    public static readonly int[] RetryDelaysMs = [10, 20, 40, 80];
    public const int BreakerMs = 5000;

    private readonly object _gate = new();
    private long _breakerUntil;

    /// <summary>Writes <paramref name="line"/>; throws only what is not worth retrying or after the last retry.</summary>
    public void Write(string path, string line)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var retries = nowMs() < _breakerUntil ? 0 : RetryDelaysMs.Length;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    write(path, line);
                    _breakerUntil = 0;
                    return;
                }
                catch (IOException e) when (IsSharingViolation(e) && attempt < retries)
                {
                    sleep(RetryDelaysMs[attempt]);
                }
                catch (IOException e) when (IsSharingViolation(e))
                {
                    if (retries > 0) _breakerUntil = nowMs() + BreakerMs;
                    throw;
                }
            }
        }
    }

    private static bool IsSharingViolation(IOException e) => (e.HResult & 0xFFFF) is 32 or 33;
}
