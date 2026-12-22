using System.Globalization;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

public class BodyCleanerTests
{
    [Fact]
    public void Cuts_outlook_reply_header_and_signature()
    {
        var body = "Hi Jordan,\r\n\r\nCan you review the draft by Tuesday?\r\n\r\nKind regards,\r\nAlex Rivera\r\nSenior Analyst | Fabrikam\r\n+1 555 0100\r\n\r\n"
            + "From: Jordan Lee <jordan@example.com>\r\nSent: Monday, 7 December 2026 09:00\r\nTo: Alex Rivera\r\nSubject: Draft\r\n\r\nOld text";
        Assert.Equal("Hi Jordan,\n\nCan you review the draft by Tuesday?\n\nKind regards,\nAlex Rivera", BodyCleaner.Clean(body));
    }

    [Theory]
    [InlineData("Please call me.\nOn Mon, 7 Dec 2026 at 09:00, Jordan Lee <jordan@example.com> wrote:\n> earlier")]
    [InlineData("Please call me.\n-----Original Message-----\nFrom: someone")]
    [InlineData("Please call me.\n________________________________\nFrom: someone")]
    [InlineData("Please call me.\n\n\n\n--\nSam\nSent with love")]
    [InlineData("Please call me.[cid:image001.png@01DA]\nSent from my iPhone")]
    [InlineData("> quoted line\nPlease call me.")]
    public void Keeps_only_new_text(string body) => Assert.Equal("Please call me.", BodyCleaner.Clean(body));

    [Theory]
    [InlineData("Hi Alex,\nThanks!\nFor Friday:\n- review the deck\n- book the room")]
    [InlineData("Thanks!\nTwo things\n\u2022\tReview the deck\n\u2022\tBook the room")]
    [InlineData("Thanks!\nTwo things\n1. Review the deck\n2. Book the room")]
    [InlineData("Thanks!\nAll received here.\nCan you review the deck?")]
    [InlineData("Thanks!\nCould you look at these:\nBudget deck\nVenue list")]
    [InlineData("Thanks!\nOn the deck\ncould you fix the title by Friday")]
    [InlineData("The deck is fine.\n\nThanks,\nSam\n\nPS: could you also book the room")]
    [InlineData("The deck is fine.\n\nThanks,\nSam\nP.S. the room still needs booking")]
    [InlineData("The deck is fine.\n\nThanks,\nSam\n\nPS: I sent the last email by mistake, please use the new file and book the room.")]
    [InlineData("The deck is fine.\n\nKind regards,\nSam\n\nBook the room as well.")]
    [InlineData("The deck is fine.\n\nKind regards,\nSam\n\nSend the quote to Fabrikam Ltd.")]
    [InlineData("The deck is fine.\n\nKind regards,\nSam\n\nWe go with plan B.")]
    public void Text_below_a_sign_off_that_is_not_a_signature_is_kept(string body)
    {
        Assert.Equal(body, BodyCleaner.Clean(body));
        Assert.Equal(body, BodyCleaner.CleanSent(body, plainText: false));
    }

    [Theory]
    [InlineData("PS: could you also book the room?\n\nSenior Analyst | Fabrikam\n+1 555 0100", "PS: could you also book the room?")]
    [InlineData("PS: could you also check:\nBudget deck\nVenue list", "PS: could you also check:\nBudget deck\nVenue list")]
    [InlineData("PS: could you also book the room\nand send the list to Lena\n+1 555 0100", "PS: could you also book the room\nand send the list to Lena")]
    [InlineData("This email is confidential.\nPS: the room still needs booking\nFollow us on LinkedIn!", "PS: the room still needs booking")]
    public void Below_a_sign_off_only_the_signature_lines_go(string tail, string kept) =>
        Assert.Equal("It is fine.\n\nThanks,\nSam\n" + kept, BodyCleaner.Clean("It is fine.\n\nThanks,\nSam\n" + tail));

    /// <summary>Took 49 s with the footer patterns run over the whole line. The limit is generous: it runs in milliseconds.</summary>
    [Theory]
    [InlineData("this email ")]
    [InlineData("Diese Nachricht ")]
    [InlineData("denken Sie ")]
    [InlineData("see you there: ")]
    [InlineData("Gesendet: 2026 ")]
    public void A_very_long_line_below_a_sign_off_does_not_stall(string words)
    {
        var line = string.Concat(Enumerable.Repeat(words, 100_000 / words.Length)) + "x";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.StartsWith("It is fine.\n\nThanks,\nSam\n" + words, BodyCleaner.Clean($"It is fine.\n\nThanks,\nSam\n{line}"));
        BodyCleaner.Clean($"It is fine.\n\nThanks,\nSam\nVon: Lena <lena@x.example>\n{line}");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    [Theory]
    [InlineData("Senior Analyst | Fabrikam\n+1 555 0100\nwww.fabrikam.example")]
    [InlineData("Head of Finance\nFabrikam Holdings Pte. Ltd.\nTel. +1 555 0100")]
    [InlineData("Analyst, Fabrikam Inc.\n12 Example St.\nSpringfield, U.S.A.")]
    [InlineData("Fabrikam\n\nOp do 16 apr 2026 om 13:02 schreef Bram <bram@x.example>:\n> Hoi")]
    [InlineData("If you have received this email in error, please delete it immediately.")]
    [InlineData("This message may contain privileged information.\nAny unauthorised use, copying or disclosure is prohibited.")]
    [InlineData("Diese E-Mail enthält vertrauliche Informationen. Wenn Sie nicht der richtige Adressat sind, informieren Sie bitte den Absender.")]
    [InlineData("Fabrikam GmbH, Sitz der Gesellschaft: Musterstadt.\nGeschäftsführer: Lena Fischer.\nBitte denken Sie an die Umwelt, bevor Sie diese E-Mail ausdrucken.")]
    [InlineData("Please note my working days are Monday to Thursday.")]
    [InlineData("Meine Arbeitstage sind Montag bis Donnerstag.")]
    [InlineData("Need help? Visit our support page")]
    [InlineData("Follow us on LinkedIn!")]
    [InlineData("Folgen Sie uns auf LinkedIn!")]
    [InlineData("Fabrikam\nRegistered in England, company number 0000000.")]
    [InlineData("Fabrikam\n\nThis email and any attachments are confidential and for the intended recipient only.\nPlease consider the environment before printing this email.")]
    public void Real_signature_blocks_still_go(string block) =>
        Assert.Equal("Can you review it?\n\nKind regards,\nSam Lee", BodyCleaner.Clean("Can you review it?\n\nKind regards,\nSam Lee\n" + block));

    [Fact]
    public void From_line_without_header_block_is_kept() =>
        Assert.Equal("From: the finance team, a request.\nPlease file.", BodyCleaner.Clean("From: the finance team, a request.\nPlease file."));

    [Fact]
    public void Long_body_is_capped() => Assert.Equal(BodyCleaner.MaxLength + 1, BodyCleaner.Clean(new string('x', 10_000)).Length);
}

public class SmtpResolverTests
{
    private const string LegacyDn = "/O=EXCHANGELABS/OU=EXCHANGE ADMINISTRATIVE GROUP/CN=RECIPIENTS/CN=ALEX";

    [Fact]
    public void Smtp_address_is_used_without_lookups() =>
        Assert.Equal("alex@example.com", SmtpResolver.Resolve(" alex@example.com ", () => throw new InvalidOperationException()));

    [Fact]
    public void Exchange_dn_uses_first_lookup_that_gives_an_address()
    {
        var calls = 0;
        var result = SmtpResolver.Resolve(LegacyDn, () => { calls++; return null; }, () => { calls++; return "alex@example.com"; }, () => throw new InvalidOperationException());
        Assert.Equal("alex@example.com", result);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Unresolvable_is_null() => Assert.Null(SmtpResolver.Resolve(LegacyDn, () => LegacyDn, () => ""));
}

public class MailMapperTests
{
    internal static readonly TimeZoneInfo Plus10 = TimeZoneInfo.CreateCustomTimeZone("Test+10", TimeSpan.FromHours(10), "Test+10", "Test+10");

    internal static RawMail Mail(string? smtp = "alex@example.com", string? html = null) => new(
        "entry-1", "Alex Rivera", smtp,
        [new("Jordan Lee", "jordan@example.com", RecipientType.To), new("Team List", null, RecipientType.To), new("Sam Okafor", "sam@example.com", RecipientType.Cc)],
        "Draft", "Please review.\n> old", html, new DateTimeOffset(2026, 12, 9, 23, 30, 0, TimeSpan.Zero), "conv-1");

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(null, false)]
    public void Only_explicitly_read_mail_maps_to_already_read(bool? isUnread, bool alreadyRead)
    {
        Assert.Equal(alreadyRead, MailMapper.Map(Mail() with { IsUnread = isUnread }, Plus10).AlreadyRead);
    }

    [Fact]
    public void Maps_email_fields()
    {
        var m = MailMapper.Map(Mail(), Plus10);
        Assert.Equal(SourceKind.Email, m.Kind);
        Assert.Equal(("entry-1", "Alex Rivera", "alex@example.com", "Draft", "Please review.", "conv-1"), (m.SourceId, m.From, m.FromAddress, m.Subject, m.Body, m.ConversationId));
        Assert.Equal(["Jordan Lee <jordan@example.com>", "Team List"], m.To);
        Assert.Equal(["Sam Okafor <sam@example.com>"], m.Cc);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.FromHours(10)), m.ReceivedAt);
    }

    /// <summary>Fictional zone: UTC+0, summer +1 from 29 Mar 01:00 to 25 Oct 02:00 (01:00–02:00 on 25 Oct happens twice).</summary>
    internal static readonly TimeZoneInfo Dst = TimeZoneInfo.CreateCustomTimeZone("TestDst", TimeSpan.Zero, "TestDst", "TestDst", "TestDst Summer",
        [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 1, 0, 0), 3, 29),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 2, 0, 0), 10, 25))]);

    [Fact]
    public void Both_passes_of_the_fall_back_hour_keep_their_own_instant_and_offset()
    {
        foreach (var (utcHour, offset) in new[] { (0, 1), (1, 0) })
        {
            var m = MailMapper.Map(Mail() with { ReceivedAt = new DateTimeOffset(2026, 10, 25, utcHour, 30, 0, TimeSpan.Zero) }, Dst);
            Assert.Equal((new DateTime(2026, 10, 25, 1, 30, 0), TimeSpan.FromHours(offset)), (m.ReceivedAt.DateTime, m.ReceivedAt.Offset));
        }
    }

    [Fact]
    public void Local_time_uses_dst_offset_of_that_date()
    {
        var london = TimeZoneInfo.TryFindSystemTimeZoneById("Europe/London", out var z) ? z : TimeZoneInfo.FindSystemTimeZoneById("GMT Standard Time");
        Assert.Equal(TimeSpan.FromHours(1), MailMapper.ToOffset(new DateTime(2026, 7, 1, 12, 0, 0), london).Offset);
        Assert.Equal(TimeSpan.Zero, MailMapper.ToOffset(new DateTime(2026, 12, 1, 12, 0, 0), london).Offset);
    }

    // 2026-12-10 09:30:45 +10:00 is 2026-12-09 23:30 UTC. ICU data differs slightly between platforms (am/pm case,
    // leading zeros), so the day/month order and the 12/24-hour clock are what's pinned down.
    [Theory]
    [InlineData("en-US", @"^12/9/2026 11:30 PM$")]
    [InlineData("en-GB", @"^09/12/2026 23:30$")]
    [InlineData("en-AU", @"^0?9/12/2026 (11:30 pm|23:30)$")]
    [InlineData("en-SG", @"^0?9/12/2026 (11:30 pm|23:30)$")]
    public void Received_filter_is_utc_in_given_locale(string locale, string datePattern)
    {
        var since = new DateTimeOffset(2026, 12, 10, 9, 30, 45, TimeSpan.FromHours(10));
        var filter = MailMapper.ReceivedFilter(since, CultureInfo.GetCultureInfo(locale));
        Assert.StartsWith("@SQL=\"urn:schemas:httpmail:datereceived\" > '", filter);
        Assert.Matches(new System.Text.RegularExpressions.Regex(datePattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase), filter[filter.IndexOf('\'')..].Trim('\''));
        Assert.DoesNotContain('\u202F', filter);
    }

    [Fact]
    public void Flagged_filter_has_no_date() => Assert.DoesNotContain("datereceived", MailMapper.FlaggedFilter);
}


public class OptionalReadTests
{
    private static bool IsFatal(Exception e) => e is OperationCanceledException;

    [Fact]
    public void Failed_read_is_noted_and_falls_back()
    {
        var skipped = new List<string>();
        var result = OptionalRead.Run<List<int>>(() => throw new InvalidOperationException("no To-Do folder"), [], IsFatal, skipped, "Flagged mail");
        Assert.Empty(result);
        Assert.Equal(["Flagged mail: InvalidOperationException: no To-Do folder"], skipped);
    }

    [Fact]
    public void Fatal_error_propagates() =>
        Assert.Throws<OperationCanceledException>(() => OptionalRead.Run(() => throw new OperationCanceledException(), 0, IsFatal, [], "x"));

    [Fact]
    public void Successful_read_is_returned() => Assert.Equal(3, OptionalRead.Run(() => 3, 0, IsFatal, [], "x"));
}
