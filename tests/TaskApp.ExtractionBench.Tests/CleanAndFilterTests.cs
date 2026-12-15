using TaskApp.Core;
using TaskApp.Extraction.Filtering;
using TaskApp.Outlook.Mapping;

namespace TaskApp.ExtractionBench.Tests;

/// <summary>Received mail through the cleaner and then the filter, as the app does (<c>MailMapper</c>, then the pipeline).
/// Here because the bench is the one place that compiles both.</summary>
public class CleanAndFilterTests
{
    private static (string Body, FilterDecision Decision) Run(string body, string subject = "Contract")
    {
        var clean = BodyCleaner.Clean(body);
        return (clean, new RuleMessageFilter().Evaluate(new SourceMessage("m1", SourceKind.Email, "Sam Lee", "sam@x.example",
            ["alex@x.example"], [], subject, clean, new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero), null)));
    }

    private const string Leave = "I am out of the office from 22 December until 2 January. For urgent matters contact Lena.";
    private const string Mailing = "You received this email because you are a Fabrikam customer. To unsubscribe, click here.";

    [Theory]
    [InlineData("We need the signed contract by Friday.", Leave)]
    [InlineData("Send it to me by Friday.", Leave)]
    [InlineData("Bitte bis Freitag schicken.", Leave)]
    [InlineData("Send it to me by Friday.", "PS: I will be out of the office until Monday.")]
    [InlineData("Send it to me by Friday.", "I am out of the office until Monday.\nFor urgent matters please contact Lena.")]
    [InlineData("Please fill in the attached form by Friday.", Mailing)]
    [InlineData("Please fill in the attached form by Friday.", "View this email in your browser.\nTo unsubscribe, please click here.")]
    public void A_notice_under_the_signature_does_not_drop_the_mail(string ask, string notice)
    {
        var (_, decision) = Run($"{ask}\n\nThanks,\nSam\n\n{notice}");
        Assert.True(decision.Keep, decision.Reason);

        (var body, decision) = Run($"{ask}\n\nThanks,\nSam\n{notice}\nPS: the room still needs booking");
        Assert.EndsWith("\nPS: the room still needs booking", body);
        Assert.True(decision.Keep, decision.Reason);
    }

    [Theory]
    [InlineData("Please return the signed contract by Friday.\n\nBest regards,\nSam Lee\n\nYou are receiving this email because you are a customer of Fabrikam. If you no longer wish to receive our emails, please unsubscribe here.")]
    [InlineData("I'm on leave next week, so the report has to reach me by Friday.\n\nThanks,\nSam\n\nPS: the meeting room is booked until Monday.")]
    [InlineData("I'm on leave from Thursday. Send me the final numbers before then.\n\nThanks,\nSam\n\nPS: Lena will get back to you about the venue.")]
    public void Half_a_notice_above_the_name_and_half_below_does_not_drop_the_mail(string body)
    {
        var decision = Run(body).Decision;
        Assert.True(decision.Keep, decision.Reason);
    }

    /// <summary>Text below the name may keep a mail, never drop it: every mix of request, notice, PS line and sign-off that
    /// the filter keeps when it ends at the name is kept with the text below it too.</summary>
    [Fact]
    public void Text_below_the_name_never_causes_a_drop()
    {
        string[] above =
        [
            "Send it to me by Friday.", "Please return the signed contract by Friday.", "The deck is fine.",
            "I'm on leave next week, so the report has to reach me by Friday.",
            "I'm on leave from Thursday. Send me the final numbers before then.",
            "I will be out of the office next week.\n\nThe Acme call is on Thursday, take it over.",
            "You are subscribed to the Acme list. Take us off it by Friday.",
            "Bitte bis Freitag schicken.", "Ich bin ab Donnerstag im Urlaub. Schick mir vorher die Zahlen.",
            "I am out of the office until 2 January.",  // dropped either way, or kept by a request below
        ];
        string[] notices =
        [
            "", Leave, Mailing, "I am on leave until Monday. Lena will reply in my absence.", "View this email in your browser.\nManage your preferences.",
            "You are receiving this email because you are a customer. If you no longer wish to receive our emails, please unsubscribe here.",
            "Ich bin bis Montag nicht im Büro.", "Diese E-Mail ist vertraulich.", "Sie erhalten diese E-Mail als Kunde. Newsletter abbestellen: unsubscribe.",
        ];
        string[] lines =
        [
            "", "PS: the meeting room is booked until Monday.", "PS: Lena will get back to you about the venue.", "P.S. I'm on leave from Monday.",
            "PS: you are subscribed to the Acme list, so unsubscribe.", "PS: Der Raum ist bis Montag gebucht.", "PS: I have limited access to the new folder.",
        ];
        string[] signOffs = ["Thanks,\nSam", "Thanks!\n\nSam", "Best regards,\nSam Lee", "Kind regards\nSam", "Cheers,\nSam", "Mit freundlichen Grüßen\nSam", "Viele Grüße,\nSam"];
        string[] subjects = ["Contract", "Automatic reply: Contract"];

        var mails = 0;
        foreach (var subject in subjects)
        foreach (var signOff in signOffs)
        foreach (var ask in above)
        {
            var upToName = $"{ask}\n\n{signOff}";
            if (!Run(upToName, subject).Decision.Keep)
                continue;
            foreach (var notice in notices)
            foreach (var line in lines)
            foreach (var below in new[] { $"{notice}\n{line}", $"{line}\n\n{notice}" })
            {
                mails++;
                var mail = $"{upToName}\n\n{below}";
                var decision = Run(mail, subject).Decision;
                Assert.True(decision.Keep, $"{decision.Reason}: {subject}\n{mail}");
            }
        }
        Assert.True(mails > 1000, $"only {mails} mails checked");
    }

    [Theory]
    [InlineData("PS: I'm on leave from Monday until 2 January. Please take over the Acme call.")]
    [InlineData("PS: I'm on leave until 2 January, can you cover the Acme call?")]
    [InlineData("PS: can you unsubscribe us from the Acme list?")]
    public void A_request_next_to_a_notice_is_kept(string line)
    {
        var (body, decision) = Run("The deck is fine.\n\nThanks,\nSam\n\n" + line);
        Assert.EndsWith(line, body);
        Assert.True(decision.Keep, decision.Reason);
    }

    [Theory]
    [InlineData("I am out of the office until 2 January. For urgent matters please contact Lena.\n\nKind regards,\nSam")]
    [InlineData("I am on leave until 2 January with limited access to email.\n\nThanks,\nSam\n\nThis email is confidential.")]
    public void A_real_auto_reply_is_still_dropped(string body) => Assert.Equal("out-of-office reply", Run(body).Decision.Reason);
}
