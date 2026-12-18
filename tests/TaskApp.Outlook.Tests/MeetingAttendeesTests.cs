using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

public class MeetingAttendeesTests
{
    [Fact]
    public void Each_person_comes_once_whatever_the_case_and_the_owner_never()
    {
        var list = MeetingAttendees.Pick(
            ["sam@example.test", "Alex@Example.test", "SAM@example.test", " priya@example.test ", null, "", "/O=EXCHANGELABS/OU=X"],
            fallback: "jonas@example.test", ownerAddresses: ["alex@example.test"]);

        Assert.Equal(["sam@example.test", "priya@example.test"], list);
    }

    [Fact]
    public void The_fallback_stands_in_only_when_the_mail_gives_nobody()
    {
        Assert.Equal(["sam@example.test"], MeetingAttendees.Pick([], "sam@example.test", []));
        Assert.Equal(["sam@example.test"], MeetingAttendees.Pick(["alex@example.test"], "mailto:sam@example.test", ["alex@example.test"]));
        Assert.Equal(["priya@example.test"], MeetingAttendees.Pick(["priya@example.test"], "sam@example.test", []));
    }

    [Fact]
    public void The_owner_as_fallback_or_a_blank_fallback_gives_an_empty_invite()
    {
        Assert.Empty(MeetingAttendees.Pick([], "ALEX@example.test", ["alex@example.test"]));
        Assert.Empty(MeetingAttendees.Pick([], "  ", []));
        Assert.Empty(MeetingAttendees.Pick([], null, []));
    }

    [Fact]
    public void A_mail_to_a_big_list_is_capped()
    {
        var many = Enumerable.Range(0, 500).Select(i => $"p{i}@example.test");
        Assert.Equal(MeetingAttendees.MaxAttendees, MeetingAttendees.Pick(many, null, []).Count);
    }
}
