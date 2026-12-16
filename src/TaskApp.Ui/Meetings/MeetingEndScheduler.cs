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
/// Decides when to ask "Any actions from …?". Pure: the caller passes the meetings, the time and whether a focus session
/// is running, and calls <see cref="Tick"/> every half minute or so. A meeting becomes due <see cref="Delay"/> after
/// it ends and stays due for <see cref="Window"/> (so a sleeping laptop or a late start doesn't prompt for the
/// morning's meetings). Each occurrence is considered once.
/// <para>
/// Back-to-back meetings: latest wins. When several are due in the same tick only the one that ended last is asked
/// about; the others are dropped. The window replaces an open prompt with the newer one (never two at once).
/// </para>
/// <para>
/// Focus: a meeting that becomes due during a focus session is skipped, not postponed.
/// </para>
/// </summary>
public sealed class MeetingEndScheduler(TimeSpan? delay = null, TimeSpan? window = null)
{
    public static readonly TimeSpan DefaultDelay = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan MinLength = TimeSpan.FromMinutes(10);
    private const string Untitled = "your meeting";

    private readonly Dictionary<string, DateTimeOffset> _handled = new(StringComparer.Ordinal); // id → due until

    public TimeSpan Delay { get; } = delay ?? DefaultDelay;
    public TimeSpan Window { get; } = window ?? DefaultWindow;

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
        foreach (var id in _handled.Where(h => h.Value <= now).Select(h => h.Key).ToList()) _handled.Remove(id);

        var due = meetings
            .Where(m => m.End + Delay <= now && now < m.End + Delay + Window && !_handled.ContainsKey(m.Id))
            .ToList();
        foreach (var m in due) _handled[m.Id] = m.End + Delay + Window;
        if (inFocus) return null;

        var pick = due.Where(m => SkipReason(m) is null).OrderBy(m => m.End).ThenBy(m => m.Start).LastOrDefault();
        return pick is null ? null : ToEnded(pick);
    }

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
        if (_handled.TryGetValue(meetingId, out var existing) && existing >= until) return;
        _handled[meetingId] = until;
    }

    /// <summary>The prompt couldn't be shown for this occurrence (the owner was using the current one): it becomes
    /// due again on the next <see cref="Tick"/>, while its window lasts.</summary>
    public void Forget(string meetingId) => _handled.Remove(meetingId);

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
public sealed class MeetingEndWatcher(
    Func<CancellationToken, Task<IReadOnlyList<CalendarMeeting>>> readMeetings,
    Func<bool> inFocus,
    Func<bool> enabled,
    TimeProvider clock,
    MeetingEndScheduler? scheduler = null,
    Func<string, Task<bool>>? alreadyAnswered = null,
    MeetingsAsked? asked = null,
    Func<MeetingEnded, Task<bool>>? show = null)
{
    public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);
    private readonly MeetingEndScheduler _scheduler = scheduler ?? new();

    /// <summary>Raised on the caller's thread of <see cref="CheckAsync"/>, once the prompt is shown.</summary>
    public event Action<MeetingEnded>? MeetingEnded;

    /// <summary>The last read's error, null after a good read.</summary>
    public string? LastError { get; private set; }

    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        if (!enabled()) return;
        IReadOnlyList<CalendarMeeting> meetings;
        try
        {
            meetings = await readMeetings(cancellationToken);
            LastError = null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            if (e.Message != LastError) UiLog.Error("Meeting calendar read", e); // once per new error, not every 30 s
            LastError = e.Message;
            return;
        }
        if (_scheduler.Tick(meetings, clock.GetUtcNow(), inFocus()) is not { } ended) return;
        if (asked?.Contains(ended.MeetingId) == true) return;
        if (alreadyAnswered is not null)
        {
            try { if (await alreadyAnswered(ended.MeetingId)) return; }
            catch (Exception e) { UiLog.Error("Meeting already answered check", e); }
        }
        if (show is not null)
        {
            var shown = false;
            try { shown = await show(ended); }
            catch (Exception e) { UiLog.Error("Meeting prompt show", e); }
            if (!shown)
            {
                _scheduler.Forget(ended.MeetingId);
                return;
            }
        }
        asked?.Add(ended.MeetingId, ended.EndedAt + _scheduler.Delay + _scheduler.Window);
        MeetingEnded?.Invoke(ended);
    }

    /// <summary>
    /// Opens the prompt for <paramref name="meeting"/> right now (e.g. a meeting that ended early), bypassing the
    /// scheduled wait, focus-session skip and already-asked checks. Marks it handled and persists it in
    /// <paramref name="asked"/> once shown so the 30 s timer won't ask again after its scheduled end.
    /// </summary>
    public async Task<bool> PromptNowAsync(CalendarMeeting meeting)
    {
        var ended = MeetingEndScheduler.ToEnded(meeting);
        if (show is not null)
        {
            var shown = false;
            try { shown = await show(ended); }
            catch (Exception e) { UiLog.Error("Meeting prompt show", e); }
            if (!shown) return false;
        }
        var until = ended.EndedAt + _scheduler.Delay + _scheduler.Window;
        _scheduler.MarkHandled(ended.MeetingId, until);
        asked?.Add(ended.MeetingId, until);
        MeetingEnded?.Invoke(ended);
        return true;
    }
}
