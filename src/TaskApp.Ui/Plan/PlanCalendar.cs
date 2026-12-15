using TaskApp.Core;
using TaskApp.Ui.Meetings;

namespace TaskApp.Ui.Plan;

/// <summary>Which calendar items block time in Plan my day.</summary>
public static class PlanCalendar
{
    /// <summary>
    /// The busy time a meeting takes, or null when it takes none: all-day events (a birthday or "Conference" banner
    /// isn't an hour of the day; Outlook's read already leaves them out). Solo blocks (nobody invited, so `HasAttendees` is false) block like any meeting, cancelled and declined ones, ones empty in
    /// length, and ones shown as Free or Working elsewhere. Tentative, not-yet-answered and Out of office still block:
    /// planning work into time that may be taken is the worse mistake.
    /// </summary>
    public static BusyInterval? Busy(CalendarMeeting m)
    {
        if (m.AllDay || m.Cancelled || m.Attendance == MeetingAttendance.Declined) return null;
        if (m.ShowAs is MeetingBusy.Free or MeetingBusy.WorkingElsewhere) return null;
        if (m.End <= m.Start) return null;
        var title = m.Subject.ReplaceLineEndings(" ").Trim();
        return new BusyInterval(title.Length == 0 ? "Meeting" : title, m.Start, m.End);
    }
}
