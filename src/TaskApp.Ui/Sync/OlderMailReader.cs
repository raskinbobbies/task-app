using TaskApp.Pipeline;

namespace TaskApp.Ui.Sync;

/// <summary>
/// "Read older mail", owned by the app and not by the Settings window: one read at a time, which goes on when Settings
/// closes (the Now status line shows it, and a reopened Settings shows the same state) and stops only at
/// <see cref="Stop"/> or when the app exits (<see cref="Dispose"/>). What a stopped read had queued stays queued.
/// When it ends, Now shows one end line (<see cref="EndText"/>): a success clears itself after
/// <see cref="EndLineLifetime"/>, a problem stays until <see cref="DismissEnd"/>; Settings' <see cref="Result"/> is dropped
/// after <see cref="ResultLifetime"/>, so a later day doesn't open on yesterday's "Done".
/// Call everything except the read itself on the UI thread; <c>post</c> brings the read's progress back to it.
/// </summary>
public sealed class OlderMailReader : IDisposable
{
    public const int MinDays = 1, MaxDays = 14;
    public const string PausedText = "Mail reading is paused. Resume it to read older mail.";
    public static readonly TimeSpan EndLineLifetime = TimeSpan.FromSeconds(30), ResultLifetime = TimeSpan.FromHours(1);

    /// <summary>Starts the read-back; reports the running count of new mails queued.</summary>
    public delegate Task<ReadBackResult> ReadBack(TimeSpan lookback, IProgress<int> progress, CancellationToken cancellationToken);

    private readonly ReadBack? _read;
    private readonly Action<Action> _post;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _run;
    private ITimer? _endTimer, _resultTimer;
    private bool _running, _disposed, _stopRequested, _resultIsProblem, _showEnd, _resultExpired;
    private int _days, _found, _generation;
    private string _result = "";

    /// <param name="read">Null when mail sync is off: nothing can be read.</param>
    /// <param name="post">Runs an action on the UI thread (progress arrives on a background thread).</param>
    /// <param name="clock">Times how long the end line and the result stay.</param>
    public OlderMailReader(ReadBack? read, Action<Action>? post = null, TimeProvider? clock = null)
    {
        _read = read;
        _post = post ?? (a => a());
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Raised on the UI thread when the running state, the count, the result or the end line changes.</summary>
    public event Action? Changed;

    /// <summary>Mail sync is on, so a read can start.</summary>
    public bool CanRead => _read is not null;

    public bool IsRunning => _running;

    /// <summary>How many days back the running read goes (what it was started with); the last read's after it ends.</summary>
    public int Days => _days;

    /// <summary>New mails queued so far by the running read.</summary>
    public int Found => _found;

    /// <summary>How the last read ended, as one line ("Done: 14 new mails queued."); empty before the first read, while one runs, and an hour after it ended.</summary>
    public string Result => _result;

    /// <summary>The last read ended in something to act on or know (failed, blocked, Outlook not running, cut short), not in "Done" or the owner's own Stop.</summary>
    public bool ResultIsProblem => _resultIsProblem;

    /// <summary>The line Now shows after the read ended; null once it cleared itself (a success) or was dismissed (a problem), and while a read runs.</summary>
    public string? EndText => _showEnd && !_running && _result.Length > 0 ? _result : null;

    /// <summary>
    /// The change just raised is worth announcing to a screen reader (a start or an end, not each page's count).
    /// Set before <see cref="Changed"/> is raised.
    /// </summary>
    public bool Announce { get; private set; }

    /// <summary>"Reading mail from the last 14 days… 12 found so far." while a read runs; null otherwise.</summary>
    public string? RunningText => !_running ? null
        : _found == 0 ? $"Reading mail from the last {DayWord(_days)}…"
        : $"Reading mail from the last {DayWord(_days)}… {_found} found so far.";

    /// <summary>
    /// Reads the unseen mail of the last <paramref name="days"/> days (kept between 1 and 14). Does nothing while a read
    /// runs (one at a time), when sync is off, or after <see cref="Dispose"/>. The task ends with the read, not with the
    /// UI's note of it: at exit the UI thread is blocked and never gets to run that.
    /// </summary>
    public async Task StartAsync(int days)
    {
        if (_read is null || _running || _disposed) return;
        days = Math.Clamp(days, MinDays, MaxDays);
        using var run = _run = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var generation = ++_generation;
        StopTimers();
        (_running, _days, _found, _result, _resultIsProblem, _showEnd, _stopRequested) = (true, days, 0, "", false, false, false);
        _resultExpired = false;
        Raise(announce: true);
        try
        {
            var result = await _read(TimeSpan.FromDays(days), new Reporter(this, run), run.Token).ConfigureAwait(false);
            _post(() => Finish(Summary(result, days), generation));
        }
        catch (OperationCanceledException)
        {
            _post(() => Finish(_disposed ? ("", false) : Cancelled(), generation));
        }
        catch (Exception ex)
        {
            UiLog.Error("read older mail", ex);
            _post(() => Finish(("Couldn't read your mail. See the log.", true), generation));
        }
    }

    private void Finish((string Text, bool Problem) end, int generation)
    {
        if (generation != _generation) return;
        _run = null;
        _running = false;
        (_result, _resultIsProblem, _showEnd) = (end.Text, end.Problem, end.Text.Length > 0);
        // At exit nobody is looking, and the windows may be gone.
        if (_disposed) return;
        if (_result.Length > 0)
        {
            // A problem stays on Now until dismissed; a success goes by itself. Settings' line goes after an hour either way.
            if (!_resultIsProblem) Schedule(ref _endTimer, EndLineLifetime, generation, HideEnd);
            Schedule(ref _resultTimer, ResultLifetime, generation, ClearResult);
        }
        Raise(announce: true);
    }

    /// <summary>Stops the running read; what it had queued stays queued, and the line says so.</summary>
    public void Stop()
    {
        if (_run is not { } run) return;
        _stopRequested = true;
        try { run.Cancel(); }
        catch (ObjectDisposedException) { } // the read just ended
    }

    /// <summary>Takes the end line off Now (a problem stays on until this); Settings keeps its line.</summary>
    public void DismissEnd()
    {
        if (!_showEnd) return;
        HideEnd();
    }

    private void HideEnd()
    {
        if (!_showEnd) return;
        _showEnd = false;
        if (_resultExpired) ClearResult(); // its hour passed while the line was still up
        else Raise(announce: false);
    }

    private void ClearResult()
    {
        if (_running || _result.Length == 0) return;
        // A problem still on Now stays until dismissed; its hour is noted and it goes with the dismiss.
        if (_showEnd) { _resultExpired = true; return; }
        (_result, _resultIsProblem, _showEnd, _resultExpired) = ("", false, false, false);
        Raise(announce: false);
    }

    /// <summary>The read was cancelled: by the owner's Stop (a quiet end), or by something else (Outlook restarted, the host was rebuilt): stopped early.</summary>
    private (string, bool) Cancelled() => _stopRequested
        ? ($"Stopped: {Mails(_found)} queued before that.", false)
        : ($"Stopped early: {Mails(_found)} queued. Press Read now again to continue.", true);

    private void Schedule(ref ITimer? timer, TimeSpan after, int generation, Action onUi)
    {
        timer?.Dispose();
        timer = _clock.CreateTimer(_ => _post(() => { if (generation == _generation && !_disposed) onUi(); }), null, after, Timeout.InfiniteTimeSpan);
    }

    private void StopTimers()
    {
        _endTimer?.Dispose();
        _resultTimer?.Dispose();
        _endTimer = _resultTimer = null;
    }

    private void Raise(bool announce)
    {
        Announce = announce;
        Changed?.Invoke();
    }

    private (string Text, bool Problem) Summary(ReadBackResult r, int days) => r.End switch
    {
        ReadBackEnd.SourceNotRunning => ("Outlook isn't running, so nothing was read.", true),
        ReadBackEnd.Paused => (PausedText, false),
        ReadBackEnd.Blocked => ("Outlook is blocking mail bodies right now; try again later.", true),
        ReadBackEnd.Cancelled => Cancelled(),
        ReadBackEnd.Partial => ($"Stopped early: {Mails(r.Added)} queued. Press Read now again to continue.", true),
        ReadBackEnd.Failed => r.Added > 0
            ? ($"Stopped: {r.Message} {Mails(r.Added)} queued before that.", true)
            : ($"Couldn't read your mail: {r.Message}", true),
        _ when r.Message is { } note => ((r.Added == 0 ? $"Done: nothing new in the last {DayWord(days)}." : $"Done: {Mails(r.Added)} queued.") + " " + note, false),
        _ when r.Added == 0 => ($"Done: nothing new in the last {DayWord(days)}.", false),
        _ => ($"Done: {Mails(r.Added)} queued.", false),
    };

    private static string Mails(int n) => n == 1 ? "1 new mail" : $"{n} new mails";
    private static string DayWord(int n) => n == 1 ? "day" : $"{n} days";

    private sealed class Reporter(OlderMailReader reader, CancellationTokenSource run) : IProgress<int>
    {
        public void Report(int found) => reader._post(() =>
        {
            if (!reader._running || reader._run != run || reader._disposed) return;
            reader._found = found;
            reader.Raise(announce: false);
        });
    }

    /// <summary>App exit: cancels a running read. No line is set, and nothing is raised after this.</summary>
    public void Dispose()
    {
        _disposed = true;
        StopTimers();
        _lifetime.Cancel();
    }
}
