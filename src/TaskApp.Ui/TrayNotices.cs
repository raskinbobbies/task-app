namespace TaskApp.Ui;

/// <summary>A tray balloon: a warning, or a quiet one (no icon, no sound) whose click runs <see cref="Clicked"/>.</summary>
public sealed record TrayNotice(string Title, string Text, bool Warning, Action? Clicked = null);

/// <summary>
/// One balloon at a time. Windows shows a new balloon over the current one, so a second problem used to hide the
/// first before it could be read. The tray shows what <see cref="Add"/> or <see cref="Next"/> returns and calls
/// <see cref="Next"/> when that balloon is gone. The same title and text already showing or waiting isn't added twice.
/// </summary>
public sealed class TrayNoticeQueue
{
    private readonly Queue<TrayNotice> _waiting = new();
    private TrayNotice? _showing;

    /// <summary>The notice to show now, or null when it has to wait (or is a repeat).</summary>
    public TrayNotice? Add(TrayNotice notice)
    {
        if (Same(_showing, notice) || _waiting.Any(w => Same(w, notice))) return null;
        if (_showing is null) return _showing = notice;
        _waiting.Enqueue(notice);
        return null;
    }

    /// <summary>The current balloon is gone: the next one to show, or null.</summary>
    public TrayNotice? Next() => _showing = _waiting.Count > 0 ? _waiting.Dequeue() : null;

    private static bool Same(TrayNotice? a, TrayNotice b) => a is not null && a.Title == b.Title && a.Text == b.Text;

    /// <summary>
    /// Startup problems as one balloon instead of several in a row: one is shown as it is; more become a list of
    /// their titles (the details are in the log and in Settings). Several of one kind keep the title and list their texts.
    /// </summary>
    public static TrayNotice? Combine(IReadOnlyList<TrayNotice> warnings, string logPath)
    {
        if (warnings.Count <= 1) return warnings.FirstOrDefault();
        var titles = warnings.Select(w => w.Title).Distinct().ToList();
        if (titles.Count == 1) return warnings[0] with { Text = string.Join("\n", warnings.Select(w => w.Text).Distinct()) };
        return new TrayNotice($"Task started with {titles.Count} problems",
            string.Join("\n", titles) + $"\nDetails are in {logPath}.", Warning: true);
    }
}

/// <summary>What to do about an exception nobody handled (see <see cref="CrashGuard"/>).</summary>
public enum CrashVerdict
{
    /// <summary>New this session: log it and tell the owner once.</summary>
    FirstSeen,
    /// <summary>Seen before: log it, no balloon.</summary>
    Seen,
    /// <summary>The same error keeps coming back: stop what raises it (or stop reporting it) and say so once.</summary>
    Repeating,
    /// <summary>Already reported as repeating: still logged, no balloon, until the mute expires.</summary>
    Muted,
    /// <summary>Close the app.</summary>
    Fatal,
}

/// <summary>
/// What happens after an exception nobody handled on the UI thread. One failed click shouldn't close the app and
/// lose the tray, so the app keeps running. Limits:
/// <list type="bullet">
/// <item>An error the process can't recover from, or a burst (more than <c>burst</c> within <c>burstWithin</c>, e.g.
/// a view that throws on every layout pass), is <see cref="CrashVerdict.Fatal"/>.</item>
/// <item>The owner is told once per distinct error (its type and the first frame in Task's own code; see
/// <see cref="Key"/>).</item>
/// <item>A slow loop (a timer that throws on every tick) never makes a burst: the same error <c>repeats</c> times
/// within <c>repeatsWithin</c> is <see cref="CrashVerdict.Repeating"/>, once, and <see cref="CrashVerdict.Muted"/>
/// for <c>muteFor</c> after that. Then it counts from zero again (no new "first seen" balloon).</item>
/// </list>
/// </summary>
public sealed class CrashGuard(TimeProvider clock, int burst = 3, TimeSpan? burstWithin = null, int repeats = 10,
    TimeSpan? repeatsWithin = null, TimeSpan? muteFor = null)
{
    private readonly TimeSpan _burstWithin = burstWithin ?? TimeSpan.FromSeconds(30);
    private readonly TimeSpan _repeatsWithin = repeatsWithin ?? TimeSpan.FromMinutes(30);
    private readonly TimeSpan _muteFor = muteFor ?? TimeSpan.FromMinutes(30);
    private readonly Queue<DateTimeOffset> _recent = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _byError = [];
    private readonly Dictionary<string, DateTimeOffset> _mutedUntil = [];

    public CrashVerdict Report(Exception exception)
    {
        if (exception is OutOfMemoryException or AccessViolationException or StackOverflowException) return CrashVerdict.Fatal;
        var now = clock.GetUtcNow();
        while (_recent.Count > 0 && now - _recent.Peek() > _burstWithin) _recent.Dequeue();
        _recent.Enqueue(now);
        if (_recent.Count > burst) return CrashVerdict.Fatal;

        var key = Key(exception);
        if (_mutedUntil.TryGetValue(key, out var until))
        {
            if (now < until) return CrashVerdict.Muted;
            _mutedUntil.Remove(key);
            _byError[key].Clear();
        }
        var first = !_byError.TryGetValue(key, out var times);
        times ??= _byError[key] = new Queue<DateTimeOffset>();
        while (times.Count > 0 && now - times.Peek() > _repeatsWithin) times.Dequeue();
        times.Enqueue(now);
        if (times.Count >= repeats)
        {
            _mutedUntil[key] = now + _muteFor;
            return CrashVerdict.Repeating;
        }
        return first ? CrashVerdict.FirstSeen : CrashVerdict.Seen;
    }

    /// <summary>
    /// The exception's type and the first frame in Task's own code (a <c>TaskApp.</c> namespace): the same bug each
    /// time, whatever its message. The top frame alone merged distinct errors: every SqliteException is thrown from
    /// <c>SqliteException.ThrowExceptionForRC</c>, whichever query failed. With no frame of ours, the top frame.
    /// </summary>
    public static string Key(Exception exception)
    {
        var lines = (exception.StackTrace ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var frame = lines.FirstOrDefault(l => l.StartsWith("at TaskApp.", StringComparison.Ordinal))
                    ?? lines.FirstOrDefault() ?? "";
        return $"{exception.GetType().FullName}@{frame}";
    }
}

/// <summary>Where an error report goes: the log (every time) and the tray (when the owner should hear of it).</summary>
public interface IErrorOutput
{
    void LogError(string context, Exception exception);
    void LogLine(string line);
    void Notify(TrayNotice notice);
}

/// <summary>
/// Logs and tells the owner about errors nobody handled, by the <see cref="CrashGuard"/> verdict. Every non-fatal
/// error is logged, muted ones included (they only lose the balloon), so the log shows how often it happened.
/// </summary>
public sealed class ErrorReporter(CrashGuard guard, IErrorOutput output, string logPath)
{
    /// <summary>An exception from a click handler or other UI work. Fatal is returned untouched: the caller logs
    /// it and closes.</summary>
    public CrashVerdict Unhandled(Exception exception)
    {
        var verdict = guard.Report(exception);
        if (verdict == CrashVerdict.Fatal) return verdict;
        output.LogError(verdict == CrashVerdict.Muted ? "unhandled (dispatcher), still running (repeat; no balloon)"
            : "unhandled (dispatcher), still running", exception);
        if (verdict == CrashVerdict.FirstSeen) output.Notify(SomethingWentWrong());
        else if (verdict == CrashVerdict.Repeating)
        {
            output.LogLine("unhandled (dispatcher): the same error keeps coming back; no more balloons for it for a while");
            output.Notify(new TrayNotice("Something keeps going wrong",
                $"Restart Task when you can. Details are in {logPath}.", Warning: true));
        }
        return verdict;
    }

    /// <summary>A timer's tick failed. True when the timer should stop: only when the same error keeps coming back
    /// (<see cref="CrashVerdict.Repeating"/>). One failure never stops it, whatever the verdict.</summary>
    public bool TimerFailed(string feature, Exception exception)
    {
        var verdict = guard.Report(exception);
        output.LogError(verdict == CrashVerdict.Muted ? $"{feature} (repeat; no balloon)" : feature, exception);
        if (verdict == CrashVerdict.FirstSeen) output.Notify(SomethingWentWrong());
        if (verdict != CrashVerdict.Repeating) return false;
        output.LogLine($"{feature}: stopped until Task restarts (the same error kept coming back)");
        output.Notify(new TrayNotice($"{feature} stopped",
            $"They kept failing. Restart Task to turn them back on. Details are in {logPath}.", Warning: true));
        return true;
    }

    private TrayNotice SomethingWentWrong() =>
        new("Something went wrong", $"Task is still running. Details are in {logPath}.", Warning: false);
}
