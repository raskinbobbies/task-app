namespace TaskApp.Ui.Meetings;

/// <summary>How the owner answered the invite.</summary>
public enum MeetingAttendance { Accepted, Organizer, NotResponded, Tentative, Declined }

/// <summary>Outlook's "Show as".</summary>
public enum MeetingBusy { Busy, Free, Tentative, OutOfOffice, WorkingElsewhere }

/// <summary>
/// One calendar occurrence, as the meeting-end prompt sees it. Source-neutral: the app maps Outlook meetings into it.
/// <see cref="Id"/> must be unique per occurrence (recurring meetings included).
/// </summary>
public sealed record CalendarMeeting(
    string Id,
    string Subject,
    DateTimeOffset Start,
    DateTimeOffset End,
    MeetingAttendance Attendance = MeetingAttendance.Accepted,
    MeetingBusy ShowAs = MeetingBusy.Busy,
    bool AllDay = false,
    bool Cancelled = false,
    bool HasAttendees = true,
    string? Organizer = null);

/// <summary>A meeting that just ended, ready to prompt for actions.</summary>
public sealed record MeetingEnded(string MeetingId, string Subject, DateTimeOffset EndedAt, bool Tentative = false)
{
    /// <summary>Shown in the prompt and used as the capture's context.</summary>
    public string Prompt => Tentative ? $"Did you attend {Subject}? Any actions?" : $"Any actions from {Subject}?";
}

/// <summary>
/// Notifies <see cref="MeetingEndWatcher"/> as soon as an open prompt closes (saved, dismissed or auto-hidden) so a
/// queued meeting can open immediately instead of waiting for the next timer check.
/// </summary>
public interface IMeetingPromptHost
{
    event Action? PromptClosed;
}

/// <summary>
/// Decides when to ask "Any actions from …?". Pure: the caller passes the meetings, the time and whether a focus session
/// is running, and calls <see cref="Tick"/> every half minute or so. A meeting becomes due <see cref="Delay"/> after
/// it ends and stays due for <see cref="Window"/> (so a sleeping laptop or a late start doesn't prompt for the
/// morning's meetings). Each occurrence is considered once.
/// <para>
/// Back-to-back meetings: one per tick, in chronological order (<c>End</c>, then <c>Start</c>), keeping additional due
/// meetings queued so each is asked about in turn once the open prompt closes. A meeting whose prompt was refused
/// (<see cref="Forget"/>, e.g. another prompt is open) is queued again immediately.
/// </para>
/// <para>
/// Focus: a meeting that is due during a focus session is postponed, not dropped: it stays queued (past its window, up
/// to <see cref="MaxPostpone"/> after it ended) and is returned on the first tick after the session.
/// </para>
/// </summary>
public sealed class MeetingEndScheduler(TimeSpan? delay = null, TimeSpan? window = null)
{
    public static readonly TimeSpan DefaultDelay = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan MinLength = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MaxPostpone = TimeSpan.FromHours(4); // a postponed meeting is dropped after this
    private const string Untitled = "your meeting";

    private readonly Dictionary<string, DateTimeOffset> _handled = new(StringComparer.Ordinal); // id → due until
    private readonly Dictionary<string, CalendarMeeting> _deferred = new(StringComparer.Ordinal); // waiting for focus to end or an open prompt to close
    private readonly Dictionary<string, CalendarMeeting> _lastReturned = new(StringComparer.Ordinal); // most recently returned, for Forget

    public TimeSpan Delay { get; } = delay ?? DefaultDelay;
    public TimeSpan Window { get; } = window ?? DefaultWindow;

    /// <summary>True when at least one due meeting is queued waiting for focus to end or the current prompt to close.</summary>
    public bool HasDeferred => _deferred.Count > 0;

    /// <summary>Why a meeting never gets a prompt, or null when it can.</summary>
    public static string? SkipReason(CalendarMeeting m) => m switch
    {
        { AllDay: true } => "all-day",
        { Cancelled: true } => "cancelled",
        { Attendance: MeetingAttendance.Declined } => "declined",
        { ShowAs: MeetingBusy.Free } => "shown as free",
        { HasAttendees: false } => "no attendees",
        _ when m.End - m.Start < MinLength => "shorter than 10 minutes",
        _ => null,
    };

    /// <summary>The meeting to ask about now, or null. Never returns the same occurrence twice.</summary>
    public MeetingEnded? Tick(IEnumerable<CalendarMeeting> meetings, DateTimeOffset now, bool inFocus)
    {
        foreach (var id in _handled.Where(h => h.Value <= now).Select(h => h.Key).ToList())
        {
            _handled.Remove(id);
            _lastReturned.Remove(id);
        }
        foreach (var id in _deferred.Where(d => now >= d.Value.End + MaxPostpone || _handled.ContainsKey(d.Key)).Select(d => d.Key).ToList())
            _deferred.Remove(id);

        foreach (var m in meetings)
        {
            if (_handled.ContainsKey(m.Id)) continue;
            if (SkipReason(m) is not null)
            {
                _deferred.Remove(m.Id);
                continue;
            }
            if (m.End + Delay <= now && now < m.End + Delay + Window)
                _deferred[m.Id] = m;
            else if (_deferred.ContainsKey(m.Id) && m.End + Delay <= now && now < m.End + MaxPostpone)
                _deferred[m.Id] = m;
        }

        if (inFocus) return null;

        var pick = _deferred.Values
            .OrderBy(m => m.End).ThenBy(m => m.Start)
            .FirstOrDefault();
        if (pick is null) return null;

        _deferred.Remove(pick.Id);
        _handled[pick.Id] = Max(pick.End + Delay + Window, now + Window);
        _lastReturned[pick.Id] = pick;
        return ToEnded(pick);
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    /// <summary>Builds the prompt payload for <paramref name="meeting"/> (used by both the timer and manual triggers).</summary>
    public static MeetingEnded ToEnded(CalendarMeeting meeting) => new(
        meeting.Id,
        Title(meeting.Subject),
        meeting.End,
        Tentative: meeting.Attendance == MeetingAttendance.Tentative || meeting.ShowAs == MeetingBusy.Tentative);

    /// <summary>Marks <paramref name="meetingId"/> handled until <paramref name="until"/> (e.g. after an early manual
    /// prompt), so <see cref="Tick"/> won't prompt again when its scheduled end passes.</summary>
    public void MarkHandled(string meetingId, DateTimeOffset until)
    {
        _deferred.Remove(meetingId);
        _lastReturned.Remove(meetingId);
        if (_handled.TryGetValue(meetingId, out var existing) && existing >= until) return;
        _handled[meetingId] = until;
    }

    /// <summary>The prompt couldn't be shown for this occurrence (another prompt is open): re-queue it so it opens as
    /// soon as the current prompt closes (or on the next <see cref="Tick"/>).</summary>
    public void Forget(string meetingId)
    {
        _handled.Remove(meetingId);
        if (_lastReturned.Remove(meetingId, out var meeting))
            _deferred[meetingId] = meeting;
    }

    private static string Title(string subject)
    {
        var s = subject.ReplaceLineEndings(" ").Trim();
        return s.Length == 0 ? Untitled : s.Length > 80 ? s[..79] + "…" : s;
    }
}

/// <summary>
/// Glue for the app: reads the calendar, ticks the scheduler and raises <see cref="MeetingEnded"/>. A failed read
/// (Outlook closed, busy, guard prompt) is logged and retried on the next check; it never throws.
/// <para>
/// The scheduler only remembers occurrences in memory, so after a restart inside a meeting's window it would ask
/// again. <paramref name="asked"/> (a small file of meetings already asked about, whatever the answer) and
/// <paramref name="alreadyAnswered"/> (Core: a Meeting task with that id already exists, in case the file was lost)
/// stop that; if the Core check fails the prompt is shown anyway, since a second Add merges into the same task.
/// </para>
/// <para>
/// <paramref name="show"/> shows the prompt and says whether it did. A meeting is recorded as asked only once it was
/// shown; a refused one (the owner is typing in the prompt for an earlier meeting) is tried again on the next check.
/// </para>
/// </summary>
public sealed class MeetingEndWatcher
{
    public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);

    private readonly Func<CancellationToken, Task<IReadOnlyList<CalendarMeeting>>> _readMeetings;
    private readonly Func<bool> _inFocus;
    private readonly Func<bool> _enabled;
    private readonly TimeProvider _clock;
    private readonly MeetingEndScheduler _scheduler;
    private readonly Func<string, Task<bool>>? _alreadyAnswered;
    private readonly MeetingsAsked? _asked;
    private readonly Func<MeetingEnded, Task<bool>>? _show;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public MeetingEndWatcher(
        Func<CancellationToken, Task<IReadOnlyList<CalendarMeeting>>> readMeetings,
        Func<bool> inFocus,
        Func<bool> enabled,
        TimeProvider clock,
        MeetingEndScheduler? scheduler = null,
        Func<string, Task<bool>>? alreadyAnswered = null,
        MeetingsAsked? asked = null,
        Func<MeetingEnded, Task<bool>>? show = null)
    {
        _readMeetings = readMeetings;
        _inFocus = inFocus;
        _enabled = enabled;
        _clock = clock;
        _scheduler = scheduler ?? new();
        _alreadyAnswered = alreadyAnswered;
        _asked = asked;
        _show = show;
        if (show?.Target is IMeetingPromptHost host)
            host.PromptClosed += OnPromptClosed;
    }

    /// <summary>Raised on the caller's thread of <see cref="CheckAsync"/>, once the prompt is shown.</summary>
    public event Action<MeetingEnded>? MeetingEnded;

    /// <summary>The last read's error, null after a good read.</summary>
    public string? LastError { get; private set; }

    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        if (!_enabled()) return;
        IReadOnlyList<CalendarMeeting> meetings;
        try
        {
            meetings = await _readMeetings(cancellationToken);
            LastError = null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            if (e.Message != LastError) UiLog.Error("Meeting calendar read", e); // once per new error, not every 30 s
            LastError = e.Message;
            return;
        }
        await TryShowNextAsync(meetings, cancellationToken);
    }

    /// <summary>Shows the next queued meeting (if any), e.g. immediately after the current prompt closes.</summary>
    public Task DrainDeferredAsync(CancellationToken cancellationToken = default) =>
        !_enabled() ? Task.CompletedTask : TryShowNextAsync([], cancellationToken, onlyIfDeferred: true);

    private async void OnPromptClosed()
    {
        try { await DrainDeferredAsync(CancellationToken.None); }
        catch (Exception e) { UiLog.Error("Meeting prompt queue", e); }
    }

    private async Task TryShowNextAsync(IReadOnlyList<CalendarMeeting> meetings, CancellationToken cancellationToken, bool onlyIfDeferred = false)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (onlyIfDeferred && !_scheduler.HasDeferred) return;
            var batch = meetings;
            while (true)
            {
                if (!_enabled()) return;
                var now = _clock.GetUtcNow();
                var ended = _scheduler.Tick(batch, now, _inFocus());
                batch = [];
                if (ended is null) return;
                if (_asked?.Contains(ended.MeetingId) == true) continue;
                if (_alreadyAnswered is not null)
                {
                    var answered = false;
                    try { answered = await _alreadyAnswered(ended.MeetingId); }
                    catch (Exception e) { UiLog.Error("Meeting already answered check", e); }
                    if (answered) continue;
                }
                if (_show is not null)
                {
                    var shown = false;
                    try { shown = await _show(ended); }
                    catch (Exception e) { UiLog.Error("Meeting prompt show", e); }
                    if (!shown)
                    {
                        _scheduler.Forget(ended.MeetingId);
                        return;
                    }
                }
                _asked?.Add(ended.MeetingId, KeepUntil(ended, now));
                MeetingEnded?.Invoke(ended);
                return;
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Opens the prompt for <paramref name="meeting"/> right now (e.g. a meeting that ended early), bypassing the
    /// scheduled wait, focus-session skip and already-asked checks. Marks it handled and persists it in
    /// <paramref name="asked"/> once shown so the 30 s timer won't ask again after its scheduled end.
    /// </summary>
    public async Task<bool> PromptNowAsync(CalendarMeeting meeting)
    {
        await _gate.WaitAsync();
        try
        {
            var ended = MeetingEndScheduler.ToEnded(meeting);
            if (_show is not null)
            {
                var shown = false;
                try { shown = await _show(ended); }
                catch (Exception e) { UiLog.Error("Meeting prompt show", e); }
                if (!shown) return false;
            }
            var until = KeepUntil(ended, _clock.GetUtcNow());
            _scheduler.MarkHandled(ended.MeetingId, until);
            _asked?.Add(ended.MeetingId, until);
            MeetingEnded?.Invoke(ended);
            return true;
        }
        finally { _gate.Release(); }
    }

    private DateTimeOffset KeepUntil(MeetingEnded ended, DateTimeOffset now)
    {
        var windowUntil = ended.EndedAt + _scheduler.Delay + _scheduler.Window;
        var nowUntil = now + _scheduler.Window;
        return windowUntil > nowUntil ? windowUntil : nowUntil;
    }
}
