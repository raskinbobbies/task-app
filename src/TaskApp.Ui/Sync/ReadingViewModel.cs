using System.Globalization;
using TaskApp.Pipeline;

namespace TaskApp.Ui.Sync;

/// <summary>What the mail pipeline is doing, for the status line and the tray.</summary>
public enum ReadingPhase
{
    Idle,
    /// <summary>Reading Outlook for new mail (after a short delay, so a quick poll never flashes).</summary>
    Checking,
    /// <summary>The model is working through queued mail.</summary>
    Reading,
    /// <summary>Mail is queued but there is no model to read it (not loaded, or being reloaded).</summary>
    WaitingForModel,
    /// <summary>The owner paused reading mail.</summary>
    Paused,
}

/// <summary>How long "Pause reading mail" lasts.</summary>
public enum PauseLength { OneHour, UntilTomorrow, UntilResumed }

/// <summary>
/// "Reading mail… 3 left" and "Pause reading mail": the state behind the status line, the tray icon and its menu.
/// Fed by pipeline status snapshots and a pause setting (<c>ReadingPausedUntil</c>); drives the pipeline through
/// <paramref name="applyPause"/>. Call everything on the UI thread. Quick capture, voice and screen capture never
/// ask it: they are the owner's own and work while paused.
/// </summary>
/// <param name="applyPause">Holds or releases the pipeline (<see cref="SyncSession.ReadingPaused"/>).</param>
/// <param name="savePause">Stores the pause so it survives a restart (null: not paused).</param>
/// <param name="after">Runs an action later on the UI thread; the returned handle cancels it. Tests pass a fake.</param>
public sealed class ReadingViewModel(
    TimeProvider clock, Action<bool> applyPause, Action<DateTimeOffset?> savePause,
    Func<TimeSpan, Action, IDisposable> after) : Observable
{
    /// <summary>A read of Outlook shows as "Checking Outlook…" only once it has taken this long.</summary>
    public static readonly TimeSpan CheckingAfter = TimeSpan.FromSeconds(1.5);

    /// <summary>"Until tomorrow" ends at the next 06:00 (the morning triage rule).</summary>
    public static readonly TimeSpan Morning = TimeSpan.FromHours(6);

    /// <summary>The stored value of "Until I resume".</summary>
    public static readonly DateTimeOffset UntilResumed = DateTimeOffset.MaxValue;

    private PipelineStatus? _status;
    private long _applied;
    private DateTimeOffset? _until;
    private bool _checkingShown;
    private IDisposable? _checkingTimer;
    private int _peak;
    private (ReadingPhase Phase, int Left, DateTimeOffset? Until, int Queued) _shown;
    private AsyncCommand? _resume;
    private IReadOnlyList<StatusChoice>? _choices;

    /// <summary>Raised when what the owner sees changed (UI thread).</summary>
    public event Action? Changed;

    /// <summary>How times print; the PC's format unless a test says otherwise.</summary>
    public CultureInfo Culture { get; init; } = CultureInfo.CurrentCulture;

    public ReadingPhase Phase { get; private set; }

    /// <summary>
    /// Mail the model can take now. A message waiting out a back-off after a failed try isn't counted: nothing is
    /// reading it, so "N left" would stay up for minutes while nothing runs.
    /// </summary>
    public int Left => _status is { } s ? s.DueCount ?? s.QueueDepth : 0;

    /// <summary>All queued mail, due or not (what a pause leaves waiting).</summary>
    public int Queued => _status?.QueueDepth ?? 0;

    public bool IsPaused => _until is not null;

    /// <summary>When the pause ends; <see cref="UntilResumed"/> for "Until I resume"; null when not paused.</summary>
    public DateTimeOffset? PausedUntil => _until;

    /// <summary>Messages read of those queued since the queue was last empty (0..1), when there were several; else null.</summary>
    public double? Progress => Phase == ReadingPhase.Reading && _peak > 1 ? (double)(_peak - Left) / _peak : null;

    public AsyncCommand ResumeCommand => _resume ??= new AsyncCommand(() => { Resume(); return Task.CompletedTask; });

    /// <summary>1 hour / Until tomorrow / Until I resume, for the status line's menu.</summary>
    public IReadOnlyList<StatusChoice> PauseChoices => _choices ??=
    [
        Choice("1 hour", PauseLength.OneHour, "Status.Pause.OneHour"),
        Choice("Until tomorrow", PauseLength.UntilTomorrow, "Status.Pause.UntilTomorrow"),
        Choice("Until I resume", PauseLength.UntilResumed, "Status.Pause.UntilResumed"),
    ];

    private StatusChoice Choice(string text, PauseLength length, string id) =>
        new(text, new AsyncCommand(() => { Pause(length); return Task.CompletedTask; }), id);

    /// <summary>The status line's text: "Reading mail… 3 left", "Mail reading paused until 14:00"; null when idle.</summary>
    public string? Text => Phase switch
    {
        ReadingPhase.Checking => "Checking Outlook…",
        ReadingPhase.Reading => $"Reading mail… {Left} left",
        ReadingPhase.WaitingForModel => $"Waiting for the model · {Left} left",
        ReadingPhase.Paused => _until == UntilResumed ? "Mail reading paused" : $"Mail reading paused until {When(_until!.Value)}",
        _ => null,
    };

    /// <summary>A quieter second line while paused: what waits for the resume.</summary>
    public string? Hint => Phase == ReadingPhase.Paused && Queued > 0
        ? Queued == 1 ? "1 message is waiting. It's read after you resume." : $"{Queued} messages are waiting. They're read after you resume."
        : null;

    /// <summary>The tray's resume item: says until when, as the status line does.</summary>
    public string ResumeMenuText => _until is { } u && u != UntilResumed
        ? $"Resume reading mail (paused until {When(u)})" : "Resume reading mail";

    /// <summary>The tray tooltip while Task reads or is paused; null when the usual tooltip (the Now task) applies.</summary>
    public string? TrayTooltip => Phase switch
    {
        ReadingPhase.Checking => "Task — checking Outlook",
        ReadingPhase.Reading => $"Task — reading mail ({Left} left)",
        ReadingPhase.Paused => _until == UntilResumed ? "Task — mail reading paused" : $"Task — mail reading paused until {When(_until!.Value)}",
        _ => null,
    };

    /// <summary>Applies a status snapshot; one older than the last applied (it arrived late) is ignored.</summary>
    public void Update(PipelineStatus status, long sequence = 0)
    {
        if (sequence != 0)
        {
            if (sequence <= _applied) return;
            _applied = sequence;
        }
        var wasPolling = _status?.Polling == true;
        _status = status;
        if (status.Polling && !wasPolling)
        {
            _checkingTimer?.Dispose();
            _checkingTimer = after(CheckingAfter, () => { _checkingShown = true; Refresh(); });
        }
        else if (!status.Polling)
        {
            _checkingTimer?.Dispose();
            _checkingTimer = null;
            _checkingShown = false;
        }
        Refresh();
    }

    /// <summary>Pauses reading mail now, for <paramref name="length"/>.</summary>
    public void Pause(PauseLength length)
    {
        var until = UntilFor(length);
        _until = until;
        applyPause(true);
        Save(until);
        UiLog.Info(until == UntilResumed ? "sync: paused until resumed" : $"sync: paused until {Stamp(until)}");
        Refresh();
    }

    /// <summary>Resumes reading mail: the pipeline reads at once, from its watermark, so nothing is lost.</summary>
    public void Resume()
    {
        if (_until is null) return;
        Release();
        Refresh();
    }

    /// <summary>
    /// The stored pause, at start-up or after settings.json changed (a hand edit). An end time already past clears the
    /// pause. Does not save what it was just given.
    /// </summary>
    public void Apply(DateTimeOffset? until)
    {
        if (until is { } u && u != UntilResumed && u <= clock.GetUtcNow())
        {
            _until = u;
            Release(); // it ran out while Task was closed: clean the file too
            Refresh();
            return;
        }
        if (until == _until) return;
        _until = until;
        applyPause(until is not null);
        UiLog.Info(until is null ? "sync: resumed"
            : until == UntilResumed ? "sync: paused until resumed" : $"sync: paused until {Stamp(until.Value)}");
        Refresh();
    }

    /// <summary>Ends a pause whose time has come. Call about every 15 s.</summary>
    public void Tick()
    {
        if (_until is { } u && u != UntilResumed && clock.GetUtcNow() >= u) Resume();
    }

    private void Release()
    {
        _until = null;
        applyPause(false);
        Save(null);
        UiLog.Info("sync: resumed");
    }

    private void Save(DateTimeOffset? until)
    {
        try { savePause(until); }
        catch (Exception ex) { UiLog.Error("reading pause: save", ex); } // the pause still holds until Task closes
    }

    /// <summary>The end of a pause: an hour from now, or the next 06:00 ("until tomorrow", also after midnight).</summary>
    public DateTimeOffset UntilFor(PauseLength length)
    {
        var now = clock.GetUtcNow();
        if (length == PauseLength.OneHour) return now.AddHours(1);
        if (length == PauseLength.UntilResumed) return UntilResumed;
        var zone = clock.LocalTimeZone;
        var local = TimeZoneInfo.ConvertTime(now, zone).DateTime;
        var morning = local.Date + Morning;
        if (morning <= local) morning = morning.AddDays(1);
        return new DateTimeOffset(morning, zone.GetUtcOffset(morning));
    }

    private void Refresh()
    {
        var left = Left;
        Phase = _until is not null ? ReadingPhase.Paused
            : left > 0 && _status?.PausedReason == PipelineHost.WaitingForModel ? ReadingPhase.WaitingForModel
            : left > 0 && _status?.PausedReason is null ? ReadingPhase.Reading
            : _status?.Polling == true && _checkingShown ? ReadingPhase.Checking
            : ReadingPhase.Idle;
        if (left == 0) _peak = 0;
        else if (Phase == ReadingPhase.Reading) _peak = Math.Max(_peak, left);
        var now = (Phase, left, _until, Queued);
        if (now == _shown) return;
        _shown = now;
        Raise(nameof(Phase));
        Changed?.Invoke();
    }

    private string When(DateTimeOffset until) => PauseEnd(until, clock.GetUtcNow(), clock.LocalTimeZone, Culture);

    /// <summary>When a pause ends, as the status line, the tray and Settings say it: "14:00" today, "tomorrow 06:00"
    /// the next day, else "Mon 06:00".</summary>
    public static string PauseEnd(DateTimeOffset until, DateTimeOffset now, TimeZoneInfo zone, CultureInfo culture)
    {
        var at = TimeZoneInfo.ConvertTime(until, zone);
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var time = at.ToString("t", culture);
        return at.Date == today ? time
            : at.Date == today.AddDays(1) ? $"tomorrow {time}"
            : $"{at.ToString("ddd", culture)} {time}";
    }

    private string Stamp(DateTimeOffset until) =>
        TimeZoneInfo.ConvertTime(until, clock.LocalTimeZone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
