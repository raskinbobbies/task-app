using System.Globalization;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

/// <summary>An empty forward (docs/EXTRACTION.md, "Empty forwards"): the first forwarded message under a fixed note.</summary>
public class EmptyForwardCleanerTests
{
    private static readonly CultureInfo Us = new("en-US");

    private const string Header =
        "________________________________\nFrom: Lena Fischer <lena@example.com>\nSent: Wednesday, December 9, 2026 3:14 PM\n"
        + "To: Sam Okafor <sam@example.com>\nSubject: Venue list\n\n";

    private const string Forwarded = "Hi Sam,\n\nCould you send me the venue list by Friday?\n\nThanks,\nLena";

    private static string Clean(string body, string subject = "FW: Venue list") => BodyCleaner.Clean(body, subject, Us);

    [Theory]
    [InlineData("FW: Venue list")]
    [InlineData("Fwd: Venue list")]
    [InlineData("fw: Venue list")]
    [InlineData("WG: Venue list")]
    [InlineData("TR : Venue list")]
    [InlineData("RE: FW: Venue list")]
    [InlineData("AW: WG: Venue list")]
    public void A_forward_with_nothing_typed_keeps_the_forwarded_message_under_the_note(string subject) =>
        Assert.Equal(
            "[The sender forwarded this without a comment. It was first sent on 2026-12-09 15:14.]\n"
            + "[Forwarded message from: Lena Fischer <lena@example.com>]\n\n" + Forwarded,
            Clean(Header + Forwarded, subject));

    [Fact]
    public void A_forward_of_a_thread_keeps_only_the_first_message()
    {
        var older = "\n\nFrom: Sam Okafor <sam@example.com>\nSent: Monday, December 7, 2026 9:00 AM\nTo: Lena Fischer\nSubject: Venue list\n\n"
            + "Lena, please book the hall by tomorrow.";
        // No sign-off in the first message, so the signature cut can't be what stops it.
        var first = "Hi Sam,\n\nCould you send me the venue list by Friday?";
        var body = Clean(Header + first + older);
        Assert.EndsWith(first, body);
        Assert.DoesNotContain("book the hall", body);
    }

    [Fact]
    public void The_forwarded_text_is_capped()
    {
        var body = Clean(Header + string.Join("\n", Enumerable.Repeat("Please check the seating plan for row twelve again.", 100)));
        var text = body[(body.IndexOf("\n\n", StringComparison.Ordinal) + 2)..];
        Assert.Equal(BodyCleaner.ForwardMaxLength + 1, text.Length);
        Assert.EndsWith("…", text);
    }

    [Fact]
    public void A_gmail_style_forward_and_a_header_date_it_cannot_read()
    {
        var gmail = "---------- Forwarded message ---------\nFrom: Lena Fischer <lena@example.com>\nDate: Wed, Dec 9, 2026 at 3:14 PM\n"
            + "Subject: Venue list\nTo: <sam@example.com>\n\n" + Forwarded;
        Assert.StartsWith("[The sender forwarded this without a comment. It was first sent on 2026-12-09 15:14.]\n[Forwarded message from: Lena", Clean(gmail));
        Assert.StartsWith("[The sender forwarded this without a comment.]\n[Forwarded message from: Lena Fischer <lena@example.com>]\n\nHi Sam",
            Clean(Header.Replace("Wednesday, December 9, 2026 3:14 PM", "sometime last week") + Forwarded));
    }

    [Theory]
    [InlineData("en-GB", "Wed 09/12/2026 15:14", "2026-12-09 15:14")]
    // The user's month-first reading is a Saturday: the weekday settles it.
    [InlineData("en-US", "Wed 09/12/2026 15:14", "2026-12-09 15:14")]
    [InlineData("de-DE", "Wed 09/12/2026 3:14 PM", "2026-12-09 15:14")]
    [InlineData("en-US", "09/12/2026 15:14", "2026-09-12 15:14")]
    [InlineData("en-US", "13/12/2026 15:14", "2026-12-13 15:14")]
    [InlineData("en-US", "Tue 09/12/2026 15:14", null)]
    [InlineData("en-GB", "Tue, December 9, 2026 3:14 PM", null)]
    // A dotted time is not a numeric date ("Mar" would also pass for a French Tuesday there).
    [InlineData("da-DK", "Wednesday, December 9, 2026 15.14.30", "2026-12-09 15:14")]
    [InlineData("fi-FI", "9 December 2026 15.14.30", "2026-12-09 15:14")]
    [InlineData("da-DK", "Mar 11, 2026 15.14.30", "2026-03-11 15:14")]
    public void An_all_number_header_date_is_read_in_the_user_s_order_or_not_at_all(string culture, string sent, string? read) =>
        AssertSent(CultureInfo.GetCultureInfo(culture), sent, read);

    [Fact]
    public void A_date_the_user_s_culture_cannot_read_is_never_guessed_month_first()
    {
        // Hijri calendar: it can't read a 2026 date at all. Set it explicitly because Linux ICU defaults ar-SA to Gregorian.
        var culture = new CultureInfo("ar-SA");
        culture.DateTimeFormat.Calendar = new UmAlQuraCalendar();
        AssertSent(culture, "09/12/2026 3:14 PM", null);
        AssertSent(culture, "23/09/2026 3:14 PM", "2026-09-23 15:14");
        AssertSent(culture, "Wed 09/12/2026 3:14 PM", "2026-12-09 15:14");
    }

    private static void AssertSent(CultureInfo culture, string sent, string? read) =>
        Assert.StartsWith(
            "[The sender forwarded this without a comment." + (read is null ? "]" : $" It was first sent on {read}.]"),
            BodyCleaner.Clean(Header.Replace("Wednesday, December 9, 2026 3:14 PM", sent) + Forwarded, "FW: Venue list", culture));

    [Fact]
    public void Nothing_but_a_mobile_footer_above_still_counts_as_nothing_typed() =>
        Assert.StartsWith("[The sender forwarded this", Clean("Sent from my iPhone\n\n" + Header + Forwarded));

    [Fact]
    public void An_empty_reply_stays_empty() =>
        Assert.Equal("", Clean(Header + Forwarded, "RE: Venue list"));

    [Fact]
    public void A_forward_with_typed_text_is_cleaned_as_before()
    {
        var body = "FYI, see below.\n\n" + Header + Forwarded;
        Assert.Equal("FYI, see below.", Clean(body));
        Assert.Equal(BodyCleaner.Clean(body), Clean(body));
    }

    [Fact]
    public void A_forward_whose_message_is_empty_stays_empty() => Assert.Equal("", Clean(Header + "> old\n"));

    [Fact]
    public void A_sent_forward_is_cleaned_as_before() =>
        Assert.Equal("", BodyCleaner.CleanSent(Header + Forwarded, plainText: false));

    [Fact]
    public void The_mapper_reads_the_subject()
    {
        var raw = MailMapperTests.Mail() with { Subject = "FW: Venue list", Body = Header.Replace("Wednesday, December 9, 2026 3:14 PM", "2026-12-09 15:14") + Forwarded };
        var m = MailMapper.Map(raw, MailMapperTests.Plus10);
        Assert.True(EmptyForward.Is(m));
        Assert.EndsWith(Forwarded, m.Body);
    }

    private static readonly CoreOptions Owner = new() { OwnerName = "Alex Rivera", OwnerAddresses = ["alex@example.com"] };

    private static SourceMessage Read(string subject, string body, string from = "Sam Okafor", string smtp = "sam@example.com") =>
        EmptyForward.WithoutOwnForward(MailMapper.Map(MailMapperTests.Mail(smtp) with { SenderName = from, Subject = subject, Body = body },
            MailMapperTests.Plus10), Owner);

    [Fact]
    public void The_pipeline_takes_the_author_line_out_so_the_model_sees_only_the_note_and_the_text() =>
        Assert.Equal("[The sender forwarded this without a comment. It was first sent on 2026-12-09 15:14.]\n\n" + Forwarded,
            Read("FW: Venue list", Header.Replace("Wednesday, December 9, 2026 3:14 PM", "2026-12-09 15:14") + Forwarded).Body);

    [Theory]
    // An empty reply to a forward whose first quoted message is the owner's own request.
    [InlineData("RE: FW: Venue list", "From: Alex Rivera <alex@example.com>")]
    // A colleague forwards the owner's own mail back, by address or by name only ("Last, First" as Outlook writes it).
    [InlineData("FW: Venue list", "From: Someone Else [mailto:Alex@Example.com]")]
    [InlineData("FW: Venue list", "From: Rivera, Alex")]
    public void The_owner_s_own_forwarded_text_stays_withheld(string subject, string from)
    {
        var body = Header.Replace("From: Lena Fischer <lena@example.com>", from) + "Sam, could you book the hall by Friday?";
        Assert.Equal("", Read(subject, body).Body);
    }

    [Theory]
    // An empty reply to a forward whose quote has an "On … wrote:" header (no "From:" line), unquoted as in plain text of HTML mail.
    [InlineData("On Wed, Dec 9, 2026 at 3:14 PM, Alex Rivera <alex@example.com> wrote:")]
    [InlineData("On 9 Dec 2026, at 15:14, Alex Rivera wrote:")]
    public void The_owner_s_own_text_under_an_on_wrote_line_stays_withheld(string wrote) =>
        Assert.Equal("", Read("RE: FW: Venue list", wrote + "\nSam, could you book the hall by Friday?").Body);

    [Fact]
    public void Someone_else_s_text_under_an_on_wrote_line_is_read() =>
        Assert.EndsWith("could you book the hall by Friday?",
            Read("RE: FW: Venue list", "On Wed, Dec 9, 2026 at 3:14 PM, Lena Fischer <lena@example.com> wrote:\nSam, could you book the hall by Friday?").Body);

    [Fact]
    public void The_owner_s_own_empty_forward_to_themselves_stays_withheld_without_an_owner_address() =>
        Assert.Equal("", EmptyForward.WithoutOwnForward(MailMapper.Map(MailMapperTests.Mail(null) with
            { Subject = "FW: Venue list", Body = Header + Forwarded }, MailMapperTests.Plus10), new CoreOptions { OwnerName = "Alex Rivera" }).Body);
}
