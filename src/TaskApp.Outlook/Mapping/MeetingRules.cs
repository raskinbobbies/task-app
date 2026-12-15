using System.Globalization;

namespace TaskApp.Outlook.Mapping;

public static class MeetingRules
{
    // OlMeetingStatus
    private const int NonMeeting = NonMeetingStatus, Canceled = 5, ReceivedAndCanceled = 7;

    /// <summary>olNonMeeting: an appointment nobody is invited to.</summary>
    public const int NonMeetingStatus = 0;

    /// <summary>
    /// Whether the organizer and recipients must be read (guarded) for an item with this MeetingStatus. A solo block
    /// (olNonMeeting) is alone by definition, so it needs no guarded read.
    /// </summary>
    public static bool NeedsGuardedRead(int meetingStatus) => meetingStatus != NonMeetingStatus;

    /// <summary>
    /// Null for items the owner isn't going to or that aren't timed: cancelled, declined, all-day. Plain appointments
    /// with nobody invited (focus blocks, reminders) are returned with <see cref="Meeting.Solo"/> set, so callers that
    /// ask "when is the owner busy" see them; anything that prompts or creates must skip them (see
    /// <see cref="HasOtherAttendees"/>, <see cref="EndedWithin"/>).
    /// </summary>
    public static Meeting? ToMeeting(RawMeeting r, TimeZoneInfo zone)
    {
        if (r.AllDay || r.MeetingStatus is Canceled or ReceivedAndCanceled) return null;
        if (r.ResponseStatus == (int)MeetingResponse.Declined) return null;
        var start = InZone(r.StartUtc, zone);
        // Recurring occurrences share an EntryID, so the start time makes the id unique.
        var id = $"{r.EntryId}@{start.UtcDateTime:yyyyMMddTHHmmssZ}";
        return new Meeting(id, r.Subject, start, InZone(r.EndUtc, zone), r.Organizer, r.AttendeeCount,
            r.IsRecurring, Enum.IsDefined(typeof(MeetingResponse), r.ResponseStatus) ? (MeetingResponse)r.ResponseStatus : MeetingResponse.None,
            Enum.IsDefined(typeof(MeetingShowAs), r.BusyStatus) ? (MeetingShowAs)r.BusyStatus : MeetingShowAs.Busy,
            Solo: r.MeetingStatus == NonMeeting);
    }

    /// <summary>A UTC instant from Outlook (Kind may be Unspecified over COM) shown in <paramref name="zone"/>'s offset.</summary>
    public static DateTimeOffset InZone(DateTime utc, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)), zone);

    /// <summary>
    /// Someone besides the owner is invited. Solo blocks (MeetingStatus NonMeeting, unguarded) are alone whatever the
    /// guard did. For real meetings, recipients include the organizer, so exactly one means alone. A real meeting
    /// always has at least one recipient, so a count of 0 (the count read refused, or the gate closed after the
    /// organizer read) and a null organizer both mean unknown: assume others.
    /// </summary>
    public static bool HasOtherAttendees(Meeting m) => !m.Solo && (m.Organizer is null || m.AttendeeCount is 0 or > 1);

    /// <summary>
    /// Meetings whose end is in (now - window, now], oldest first. Drives the meeting-end prompt, so solo blocks are
    /// left out here (they stay in the busy-time reads).
    /// </summary>
    public static IReadOnlyList<Meeting> EndedWithin(IEnumerable<Meeting> meetings, DateTimeOffset now, TimeSpan window) =>
        meetings.Where(m => !m.Solo && m.End <= now && m.End > now - window).OrderBy(m => m.End).ToList();

    /// <summary>Jet restriction for calendar items overlapping [start, end) in local time (Jet compares local time).</summary>
    public static string OverlapFilter(DateTime startLocal, DateTime endLocal, CultureInfo culture) =>
        $"[Start] < '{MailMapper.OutlookDate(endLocal, culture)}' AND [End] > '{MailMapper.OutlookDate(startLocal, culture)}'";
}
