using System.Globalization;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

public class TeamsDigestParserTests
{
    [Fact]
    public void Parses_fictional_digest_into_chats_and_messages()
    {
        var html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Samples", "teams-digest-fictional.html"));
        Assert.Equal("""
            Teams missed activity: 2 chat(s), 3 message(s).

            Chat: Q3 budget review
            - Alex Rivera (10:42 AM): Can you send the Fabrikam numbers by Friday?
            - Sam Okafor (10:45 AM): Also the slide deck, please & thanks

            Chat: Lunch plans
            - Taylor Kim (Yesterday 4:15 PM): Pizza on Thursday?
            """.ReplaceLineEndings("\n"), TeamsDigestParser.Parse(html));
    }

    [Fact]
    public void Unknown_layout_falls_back_to_plain_text() =>
        Assert.Equal("Teams notification (layout not recognised):\nYour team has a new post\nSee what's new",
            TeamsDigestParser.Parse("<p>Your team has a new post</p><p>See what&#39;s new</p><p>Unsubscribe</p>"));

    [Theory]
    [InlineData("noreply@email.teams.microsoft.com", true)]
    [InlineData("alex@example.com", false)]
    [InlineData(null, false)]
    public void Detects_teams_sender(string? smtp, bool expected) => Assert.Equal(expected, TeamsDigestParser.IsDigest(smtp));

    [Fact]
    public void Teams_sender_becomes_digest_from_html()
    {
        var m = MailMapper.Map(MailMapperTests.Mail("noreply@email.teams.microsoft.com", "<p>Pat Doe</p><p>9:00 AM</p><p>Ping</p>"), MailMapperTests.Plus10);
        Assert.Equal(SourceKind.TeamsDigest, m.Kind);
        Assert.Contains("- Pat Doe (9:00 AM): Ping", m.Body);
    }

}

public class MeetingRulesTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    private static RawMeeting Raw(int status = 3, int response = 3, bool allDay = false, int endHour = 10) => new(
        "appt-1", "Planning", new DateTime(2026, 12, 10, 9, 0, 0), new DateTime(2026, 12, 10, endHour, 0, 0), "Alex Rivera", 4, true, allDay, status, response);

    [Theory]
    [InlineData(5, 3, false)] // cancelled
    [InlineData(7, 3, false)] // received and cancelled
    [InlineData(3, 4, false)] // declined
    [InlineData(3, 3, true)]  // all-day
    public void Excludes_items_owner_is_not_attending(int status, int response, bool allDay) =>
        Assert.Null(MeetingRules.ToMeeting(Raw(status, response, allDay), Utc));

    [Fact]
    public void Solo_block_is_kept_as_busy_time_but_is_not_a_meeting_to_ask_about()
    {
        // MeetingStatus 0 (olNonMeeting): a focus block. The read skips the guarded organizer/count for it (NeedsGuardedRead).
        var raw = Raw(status: 0, response: 1) with { Subject = "Focus block", Organizer = null, AttendeeCount = 0 };
        var m = MeetingRules.ToMeeting(raw, Utc)!;
        Assert.NotNull(m);
        Assert.True(m.Solo);
        Assert.Equal((MeetingShowAs.Busy, raw.StartUtc, raw.EndUtc), (m.ShowAs, m.Start.UtcDateTime, m.End.UtcDateTime));
        Assert.False(MeetingRules.HasOtherAttendees(m));
        var now = new DateTimeOffset(2026, 12, 10, 10, 5, 0, TimeSpan.Zero);
        Assert.Empty(MeetingRules.EndedWithin([m], now, TimeSpan.FromMinutes(15)));
    }

    [Theory]
    [InlineData(0, false)] // olNonMeeting
    [InlineData(1, true)]  // organized
    [InlineData(3, true)]  // received
    public void Only_real_meetings_need_the_guarded_read(int meetingStatus, bool expected) =>
        Assert.Equal(expected, MeetingRules.NeedsGuardedRead(meetingStatus));

    [Fact]
    public void Meeting_organised_with_only_the_owner_is_not_solo_and_still_ends_through_EndedWithin()
    {
        var m = MeetingRules.ToMeeting(Raw(status: 1, response: 1) with { Organizer = "Alex Rivera", AttendeeCount = 1 }, Utc)!;
        Assert.False(m.Solo);
        Assert.False(MeetingRules.HasOtherAttendees(m));
        var now = new DateTimeOffset(2026, 12, 10, 10, 5, 0, TimeSpan.Zero);
        Assert.Equal([m], MeetingRules.EndedWithin([m], now, TimeSpan.FromMinutes(15)));
    }

    [Fact]
    public void Solo_wins_over_a_stray_organizer_and_count()
    {
        var m = MeetingRules.ToMeeting(Raw(status: 0, response: 1) with { Organizer = "Alex Rivera", AttendeeCount = 2 }, Utc)!;
        Assert.True(m.Solo);
        Assert.False(MeetingRules.HasOtherAttendees(m));
    }

    [Fact]
    public void Refused_guard_read_is_not_solo_and_still_prompts()
    {
        // A real meeting (MeetingStatus Meeting/Received) with the organizer and recipients refused: unknown, assume others.
        foreach (var status in new[] { 1, 3 })
        {
            var m = MeetingRules.ToMeeting(Raw(status: status) with { Organizer = null, AttendeeCount = 0 }, Utc)!;
            Assert.False(m.Solo);
            Assert.True(MeetingRules.HasOtherAttendees(m));
            var now = new DateTimeOffset(2026, 12, 10, 10, 5, 0, TimeSpan.Zero);
            Assert.Equal([m], MeetingRules.EndedWithin([m], now, TimeSpan.FromMinutes(15)));
        }
    }

    [Theory]
    [InlineData(0, MeetingShowAs.Free)]
    [InlineData(2, MeetingShowAs.Busy)]
    public void Solo_block_keeps_its_show_as_so_free_time_can_be_told_apart(int busyStatus, MeetingShowAs expected) =>
        Assert.Equal(expected, MeetingRules.ToMeeting(Raw(status: 0) with { BusyStatus = busyStatus }, Utc)!.ShowAs);

    [Fact]
    public void Declined_and_cancelled_solo_items_are_still_dropped()
    {
        Assert.Null(MeetingRules.ToMeeting(Raw(status: 0, response: 4), Utc));
        Assert.Null(MeetingRules.ToMeeting(Raw(status: 5, response: 1), Utc));
        Assert.Null(MeetingRules.ToMeeting(Raw(status: 0, response: 1, allDay: true), Utc));
    }

    [Fact]
    public void Maps_meeting_with_occurrence_id()
    {
        var m = MeetingRules.ToMeeting(Raw(status: 1, response: 1), Utc)!;
        Assert.Equal(("appt-1@20261210T090000Z", MeetingResponse.Organized, 4, true), (m.Id, m.Response, m.AttendeeCount, m.IsRecurring));
    }

    [Theory]
    [InlineData(1, MeetingShowAs.Tentative)]
    [InlineData(0, MeetingShowAs.Free)]
    [InlineData(9, MeetingShowAs.Busy)] // unknown value
    public void Maps_show_as(int busyStatus, MeetingShowAs expected) =>
        Assert.Equal(expected, MeetingRules.ToMeeting(Raw() with { BusyStatus = busyStatus }, Utc)!.ShowAs);

    [Theory]
    [InlineData("Alex Rivera", 4, true)]
    [InlineData("Alex Rivera", 1, false)] // only the organizer
    [InlineData(null, 0, true)]           // guard refused: unknown, assume others
    [InlineData("Alex Rivera", 0, true)]  // organizer read, count refused: unknown, a real meeting has a recipient
    [InlineData(null, 1, true)]           // organizer refused: unknown
    public void Other_attendees(string? organizer, int count, bool expected) =>
        Assert.Equal(expected, MeetingRules.HasOtherAttendees(MeetingRules.ToMeeting(Raw(), Utc)! with { Organizer = organizer, AttendeeCount = count }));

    [Fact]
    public void Ended_within_window()
    {
        var all = new[] { 10, 11, 12 }.Select(h => MeetingRules.ToMeeting(Raw(endHour: h), Utc)!).ToList();
        var now = new DateTimeOffset(2026, 12, 10, 11, 10, 0, TimeSpan.Zero);
        Assert.Equal([all[1]], MeetingRules.EndedWithin(all, now, TimeSpan.FromMinutes(15)));
    }

    [Fact]
    public void Utc_times_are_shown_in_the_local_zone()
    {
        // StartUTC/EndUTC come over COM with Kind Unspecified.
        var m = MeetingRules.ToMeeting(Raw() with { StartUtc = new DateTime(2026, 12, 9, 23, 0, 0), EndUtc = new DateTime(2026, 12, 10, 0, 0, 0) },
            MailMapperTests.Plus10)!;
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.FromHours(10)), m.Start);
        Assert.Equal((TimeSpan.FromHours(10), TimeSpan.FromHours(10)), (m.Start.Offset, m.End.Offset));
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero), m.End);
        Assert.Equal("appt-1@20261209T230000Z", m.Id);
    }

    [Fact]
    public void Zone_change_does_not_move_a_meeting()
    {
        // Travel: the same occurrence read in another zone is the same instant and the same id.
        var raw = Raw() with { StartUtc = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc) };
        var home = MeetingRules.ToMeeting(raw, Utc)!;
        var away = MeetingRules.ToMeeting(raw, MailMapperTests.Plus10)!;
        Assert.Equal((home.Start, home.End, home.Id), (away.Start, away.End, away.Id));
        Assert.Equal(new DateTime(2026, 12, 10, 19, 0, 0), away.Start.DateTime);
    }

    [Fact]
    public void Dst_offset_follows_the_meeting_date()
    {
        // 09:00 UTC is 10:00 summer time the day before fall-back and 09:00 the day after.
        var before = MeetingRules.ToMeeting(Raw() with { StartUtc = new DateTime(2026, 10, 24, 9, 0, 0), EndUtc = new DateTime(2026, 10, 24, 10, 0, 0) }, MailMapperTests.Dst)!;
        var after = MeetingRules.ToMeeting(Raw() with { StartUtc = new DateTime(2026, 10, 26, 9, 0, 0), EndUtc = new DateTime(2026, 10, 26, 10, 0, 0) }, MailMapperTests.Dst)!;
        Assert.Equal((new DateTime(2026, 10, 24, 10, 0, 0), TimeSpan.FromHours(1)), (before.Start.DateTime, before.Start.Offset));
        Assert.Equal((new DateTime(2026, 10, 26, 9, 0, 0), TimeSpan.Zero), (after.Start.DateTime, after.Start.Offset));
    }

    [Fact]
    public void Overlap_filter_uses_local_times() =>
        Assert.Equal("[Start] < '12/12/2026 12:00 AM' AND [End] > '12/10/2026 12:00 AM'",
            MeetingRules.OverlapFilter(new DateTime(2026, 12, 10), new DateTime(2026, 12, 12), CultureInfo.GetCultureInfo("en-US")));
}

// Fictional layout variants for the Teams digest parser. Real digest HTML still needs the owner's check.
public class TeamsDigestVariantTests
{
    [Fact]
    public void Bold_chat_headers_split_chats_without_reply_links() => Assert.Equal("""
        Teams missed activity: 2 chat(s), 2 message(s).

        Chat: Q3 budget review
        - Alex Rivera (10:42 AM): Numbers by Friday? Thanks!

        Chat: Lunch plans
        - Taylor Kim (11:05 AM): Pizza?
        """.ReplaceLineEndings("\n"), TeamsDigestParser.Parse("""
        <table><tr><td><b>Q3 budget review</b></td></tr>
        <tr><td>Alex Rivera</td></tr><tr><td>10:42 AM</td></tr><tr><td>Numbers by <b>Friday</b>?</td></tr><tr><td>Thanks!</td></tr>
        <tr><td><strong>Lunch plans</strong></td></tr>
        <tr><td>Taylor Kim</td></tr><tr><td>11:05 AM</td></tr><tr><td>Pizza?</td></tr></table>
        """));

    [Fact]
    public void Sender_and_time_in_one_cell_with_spans() =>
        Assert.Contains("- Alex Rivera (Yesterday at 4:15 PM): Can you review the deck?", TeamsDigestParser.Parse(
            "<table><tr><td><b>Deck</b></td></tr><tr><td><span style=\"font-weight:600\">Alex Rivera</span><span>Yesterday at 4:15 PM</span></td></tr><tr><td>Can you review the deck?</td></tr></table>"));

    [Fact]
    public void Outlook_conditional_blocks_and_comments_are_dropped()
    {
        var result = TeamsDigestParser.Parse(
            "<!--[if mso]><table><tr><td>Outlook only spacer</td></tr></table><![endif]--><!-- tracking --><p><b>Ops</b></p><p>Sam Okafor</p><p>9:05</p><p>Server is down</p>");
        Assert.DoesNotContain("spacer", result);
        Assert.Contains("Chat: Ops\n- Sam Okafor (9:05): Server is down", result);
    }

    [Theory]
    [InlineData("Yesterday at 4:15 PM")]
    [InlineData("Dec 10, 4:15 PM")]
    [InlineData("December 10, 2026 at 4:15 pm")]
    [InlineData("10 Dec, 16:15")]
    [InlineData("10/12 4:15 PM")]
    [InlineData("Thursday 09:05")]
    public void Accepts_time_formats(string time) =>
        Assert.Contains($"- Pat Doe ({time}): Ping", TeamsDigestParser.Parse($"<p>Pat Doe</p><p>{time}</p><p>Ping</p>"));

    [Fact]
    public void Digest_without_html_uses_plain_body()
    {
        var m = MailMapper.Map(MailMapperTests.Mail("noreply@email.teams.microsoft.com", html: ""), MailMapperTests.Plus10);
        Assert.Equal((SourceKind.TeamsDigest, "Please review."), (m.Kind, m.Body));
    }

    [Fact]
    public void Time_inside_a_sentence_is_not_a_sender() =>
        Assert.Contains("- Pat Doe (9:00 AM): Can we meet at 4:15 PM", TeamsDigestParser.Parse("<p>Pat Doe</p><p>9:00 AM</p><p>Can we meet at 4:15 PM</p>"));
}
