using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Com;

/// <summary>
/// Calendar items from the default calendar (meetings and solo blocks: see <see cref="Meeting.Solo"/>), recurring
/// occurrences expanded. "Today" is the Windows local date (the
/// <c>zone</c> argument, default <see cref="TimeZoneInfo.Local"/>), the same calendar day Outlook shows. One read covers
/// yesterday to tomorrow and is cached for <see cref="CacheFor"/>, so frequent meeting-end polling stays cheap.
/// Each read first checks the connection like the mail source (throws when it can't sync, reads degraded otherwise).
/// Organizer and attendee count are guarded by the Object Model Guard and optional: when the guard refuses they are
/// null and 0, and the meeting is still returned. They are also null and 0 for solo items (MeetingStatus NonMeeting),
/// which are not read through the guard at all. Times are read as StartUTC/EndUTC (unguarded) and shown in
/// <c>zone</c>; only the Restrict filter uses local times, because Jet compares [Start]/[End] in local time.
/// </summary>
/// <exception cref="OutlookUnavailableException">When Outlook can't be read.</exception>
public sealed class OutlookCalendarSource(OutlookConnection outlook, TimeZoneInfo? zone = null, TimeProvider? clock = null)
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(3);
    private const int OlFolderCalendar = 9, OlAppointment = 26, MaxItems = 300;
    private readonly TimeZoneInfo _zone = zone ?? TimeZoneInfo.Local;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private (DateTimeOffset ReadAt, DateTime Today, IReadOnlyList<Meeting> Meetings)? _cache;

    /// <summary>Items skipped in the last read because Outlook couldn't read them, with the reason.</summary>
    public IReadOnlyList<string> Skipped { get; private set; } = [];

    /// <summary>Everything that takes the owner's time today and tomorrow, solo blocks included (busy time). Callers that
    /// prompt or create anything must skip <see cref="Meeting.Solo"/> and honour <see cref="Meeting.ShowAs"/>.</summary>
    public async Task<IReadOnlyList<Meeting>> GetTodayAndTomorrowAsync(CancellationToken cancellationToken)
    {
        var (today, meetings) = await ReadCachedAsync(cancellationToken);
        var start = MailMapper.ToOffset(today, _zone);
        var end = MailMapper.ToOffset(today.AddDays(2), _zone);
        return meetings.Where(m => m.Start < end && m.End > start).ToList();
    }

    /// <summary>Meetings (never solo blocks) that ended in the last <paramref name="window"/>, for the meeting-end prompt, across midnight too.</summary>
    public async Task<IReadOnlyList<Meeting>> GetEndedWithinAsync(TimeSpan window, CancellationToken cancellationToken) =>
        MeetingRules.EndedWithin((await ReadCachedAsync(cancellationToken)).Meetings, _clock.GetUtcNow(), window);

    private async Task<(DateTime Today, IReadOnlyList<Meeting> Meetings)> ReadCachedAsync(CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var today = TimeZoneInfo.ConvertTime(now, _zone).DateTime.Date;
        if (_cache is { } c && c.Today == today && now - c.ReadAt < CacheFor) return (today, c.Meetings);

        // Same rule as mail: read whenever the connection can sync, degraded (guard closed) included.
        var (status, message) = await outlook.CheckAsync(cancellationToken);
        if (!status.CanSync()) throw new OutlookUnavailableException(status, message);

        var filter = MeetingRules.OverlapFilter(today.AddDays(-1), today.AddDays(2), WindowsLocale.UserCulture());
        var skipped = new List<string>();
        // Urgent: a few hundred items at most, and the meeting-end prompt can't wait behind a first mail sync.
        var meetings = await outlook.InvokeAsync<IReadOnlyList<Meeting>>(app => Read(app, filter, skipped), cancellationToken, urgent: true);
        Skipped = skipped;
        _cache = (now, today, meetings);
        return (today, meetings);
    }

    private IReadOnlyList<Meeting> Read(dynamic app, string filter, List<string> skipped)
    {
        var meetings = new List<Meeting>();
        object? ns = null, folder = null, all = null, restricted = null, item = null;
        try
        {
            ns = app.GetNamespace("MAPI");
            folder = ((dynamic)ns!).GetDefaultFolder(OlFolderCalendar);
            all = ((dynamic)folder!).Items;
            // Order matters for recurrences: Sort, then IncludeRecurrences, then Restrict. Count is meaningless here.
            ((dynamic)all!).Sort("[Start]");
            ((dynamic)all!).IncludeRecurrences = true;
            restricted = ((dynamic)all!).Restrict(filter);
            var items = (dynamic)restricted!;
            var n = 0;
            for (item = items.GetFirst(); item is not null && n++ < MaxItems; item = items.GetNext())
            {
                try
                {
                    var appointment = (dynamic)item;
                    if ((int)appointment.Class == OlAppointment
                        && MeetingRules.ToMeeting((RawMeeting)ReadOne(appointment, outlook.Guard), _zone) is { } m)
                        meetings.Add(m);
                }
                catch (Exception e) when (!Com.IsFatal(e))
                {
                    skipped.Add($"{e.GetType().Name}: {e.Message}");
                }
                finally { Com.Release(item); item = null; }
            }
        }
        finally
        {
            Com.Release(item); Com.Release(restricted); Com.Release(all); Com.Release(folder); Com.Release(ns);
        }
        return meetings;
    }

    private static RawMeeting ReadOne(dynamic a, GuardGate guard)
    {
        var (subject, baseline) = guard.Time(() => (string?)a.Subject); // unguarded, timed: Outlook's current speed
        var meetingStatus = (int)a.MeetingStatus; // unguarded
        string? organizer = null;
        var attendees = 0;
        // A solo block (nobody invited) needs no guarded read: MeetingStatus already says it is alone, and skipping the
        // read keeps focus blocks from costing guard prompts. A refused read of a real meeting stays organizer null,
        // count 0 (unknown, assume others); ToMeeting only calls an item solo from MeetingStatus.
        if (MeetingRules.NeedsGuardedRead(meetingStatus))
        {
            // Organizer is the first guarded read (it decides about the guard); the attendee count only fails this item.
            if (!guard.ReadFirst(() => (string?)a.Organizer, baseline, out organizer) || !guard.IsOpen
                || !guard.ReadMore(() => (int)AttendeeCount(a), out attendees))
                attendees = 0;
        }
        return new RawMeeting((string)a.EntryID, subject ?? "", (DateTime)a.StartUTC, (DateTime)a.EndUTC,
            organizer, attendees, (bool)a.IsRecurring, (bool)a.AllDayEvent, meetingStatus, (int)a.ResponseStatus,
            (int)a.BusyStatus);
    }

    private static int AttendeeCount(dynamic a)
    {
        object? recipients = a.Recipients;
        try { return (int)((dynamic)recipients!).Count; }
        finally { Com.Release(recipients); }
    }
}
