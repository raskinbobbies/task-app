using TaskApp.Core;
using TaskApp.Extraction.Eval;
using TaskApp.Extraction.Filtering;

namespace TaskApp.Extraction.Tests;

public class FilterTests
{
    private static readonly EvalFile Eval = EvalFile.Load(EvalFile.DefaultPath);

    public static TheoryData<string> CaseIds()
    {
        var data = new TheoryData<string>();
        foreach (var c in Eval.Cases) data.Add(c.Id);
        return data;
    }

    [Theory]
    [MemberData(nameof(CaseIds))]
    public void Eval_set_case_matches_expected_keep(string id)
    {
        var c = Eval.Cases.Single(x => x.Id == id);
        var decision = Eval.CreateFilter().Evaluate(c.ToMessage());
        Assert.True(c.Expected.Keep == decision.Keep, $"{id}: expected keep={c.Expected.Keep}, got {decision.Keep} ({decision.Reason})");
    }

    [Fact]
    public void Eval_set_has_enough_cases_of_every_kind()
    {
        Assert.InRange(Eval.Cases.Length, 80, 120);
        foreach (var kind in new[] { "Email", "TeamsDigest", "Meeting", "ManualCapture" })
            Assert.Contains(Eval.Cases, c => c.Kind == kind);
    }

    [Theory]
    [InlineData("noreply@x.example", "automated sender")]
    [InlineData("do-not-reply@x.example", "automated sender")]
    [InlineData("notifications+abc@x.example", "automated sender")]
    [InlineData("MAILER-DAEMON@x.example", "automated sender")]
    public void Drops_automated_senders(string from, string reason)
    {
        var d = new RuleMessageFilter().Evaluate(Mail(fromAddress: from));
        Assert.False(d.Keep);
        Assert.StartsWith(reason, d.Reason);
    }

    [Theory]
    [InlineData("Automatic reply: Budget", "out-of-office reply")]
    [InlineData("Auto-Reply: Budget", "out-of-office reply")]
    [InlineData("Accepted: Weekly sync", "calendar response")]
    [InlineData("Tentative: Weekly sync", "calendar response")]
    [InlineData("Cancelled: Weekly sync", "calendar response")]
    [InlineData("Undeliverable: Hello", "delivery failure notice")]
    public void Drops_by_subject(string subject, string reason)
    {
        var d = new RuleMessageFilter().Evaluate(Mail(subject: subject, body: "Thank you for your message."));
        Assert.Equal(new FilterDecision(false, reason), d);
    }

    [Fact]
    public void Drops_out_of_office_by_body()
    {
        var d = new RuleMessageFilter().Evaluate(Mail(body: "Hi, I'm currently out of the office until Monday."));
        Assert.False(d.Keep);
    }

    [Fact]
    public void Drops_newsletters()
    {
        Assert.False(new RuleMessageFilter().Evaluate(Mail(body: "Big news!\nManage your preferences or click here to unsubscribe.")).Keep);
        Assert.False(new RuleMessageFilter().Evaluate(Mail(body: "Spring sale!\nView this email in your browser.\nManage your preferences.")).Keep);
    }

    [Fact]
    public void Legal_footer_alone_is_not_bulk()
    {
        var body = "Hi Alex, could you send a quote for 40 units?\n\nThis email is confidential. Privacy policy. © 2026 Example Ltd. All rights reserved.";
        Assert.True(new RuleMessageFilter().Evaluate(Mail(body: body)).Keep);
    }

    [Fact]
    public void Body_rules_ignore_forwarded_and_quoted_parts()
    {
        var forwarded = "Can you register us by Friday?\n\n---------- Forwarded message ---------\nFrom: Events <events@x.example>\nView this email in your browser\nClick to unsubscribe.";
        Assert.True(new RuleMessageFilter().Evaluate(Mail(body: forwarded)).Keep);

        var quotedAutoReply = "Can you resend the file?\n\nOn Tue, 10 Mar 2026 at 09:00, Sam <sam@x.example> wrote:\n> I'm currently out of the office until Monday.";
        Assert.True(new RuleMessageFilter().Evaluate(Mail(body: quotedAutoReply)).Keep);

        var outlookQuote = "Thanks, please action.\n\n-----Original Message-----\nFrom: News\nUnsubscribe here";
        Assert.True(new RuleMessageFilter().Evaluate(Mail(body: outlookQuote)).Keep);

        Assert.False(new RuleMessageFilter().Evaluate(Mail(body: "Weekly digest\nManage your preferences | Unsubscribe\n-----Original Message-----\nhi")).Keep);
    }

    [Theory]
    [InlineData("Can you unsubscribe us from the Acme vendor list by Friday?")]
    [InlineData("Please unsubscribe from the old distribution list and join the new one.")]
    [InlineData("Unsubscribe")]
    [InlineData("Can you send me the unsubscribe link for the Acme list?")]
    [InlineData("Big news!\nClick here to unsubscribe. Unsubscribe here.")] // one kind of signal, however often
    [InlineData("You are subscribed to the Acme list. Can you unsubscribe us?")] // a request vetoes bulk
    public void Unsubscribe_alone_is_not_bulk(string body) =>
        Assert.True(new RuleMessageFilter().Evaluate(Mail(body: body)).Keep);

    [Theory]
    [InlineData("OOO next week - can you cover Acme?", "I'm out next week. Can you cover the Acme call?", true)]
    [InlineData("Out of office next week: handover", "Handover notes attached. Please review before Friday.", true)]
    [InlineData("Out of Office: Budget", "I am out of the office until Monday with limited access to email.", false)]
    [InlineData("Automatic reply: Budget", "I'm away. Could you send it to Sam instead?", true)]
    [InlineData("Automatic reply: Budget", "I am on leave until 20 March. Can you resend after that?", true)]
    public void Out_of_office_needs_an_auto_reply_and_no_request(string subject, string body, bool keep) =>
        Assert.Equal(keep, new RuleMessageFilter().Evaluate(Mail(subject: subject, body: body)).Keep);

    [Theory]
    [InlineData("Automatic reply: Budget", "I am on leave until 5 January.\n\nKind regards,\nSam Lee\nQuestions? Visit our help pages.")]
    [InlineData("Automatic reply: Budget", "I am on leave until 5 January.\n\nThanks,\nSam\n\nhttps://fabrikam.example/book?who=sam")]
    [InlineData("Automatic reply: Budget", "I am on leave until 5 January.\n\nSam Lee\nCan you spare a minute? Rate our service.")] // no sign-off
    [InlineData("Automatic reply: Budget", "I am on leave until 5 January.\n<https://fabrikam.example/book?who=sam>")]
    [InlineData("Out of Office: Budget", "I am out of the office until Monday.\n\nKind regards,\nSam Lee\nQuestions? Visit www.fabrikam.example/help?x=1")]
    [InlineData("Out of Office AutoReply: Budget", "I am out of the office until Monday.\nwww.fabrikam.example/help?x=1")]
    public void A_signature_does_not_keep_a_marked_auto_reply(string subject, string body) =>
        Assert.Equal("out-of-office reply", new RuleMessageFilter().Evaluate(Mail(subject: subject, body: body) with { From = "Lee, Sam (Finance)" }).Reason);

    [Theory]
    [InlineData("Automatic reply: Budget", "I'm away. Did you see https://fabrikam.example/plan?")]
    [InlineData("Out of Office: Budget", "I am out of the office until Monday.\n\nThanks,\nSam\nPS: can you cover the Acme call?")]
    [InlineData("Out of Office: Budget", "I am out of the office until Monday.\n\nSam Lee\nPS: please finish the Acme report.")]
    [InlineData("Budget", "I am out of the office until Monday.\n\nThanks,\nSam\nWho can take the Acme call?")]
    public void A_question_that_may_be_the_writers_still_keeps_the_mail(string subject, string body) =>
        Assert.True(new RuleMessageFilter().Evaluate(Mail(subject: subject, body: body) with { From = "Sam Lee" }).Keep);

    [Theory]
    [InlineData("Handover", "I'm on leave from tomorrow until 5 January. Please take over the Acme call on Thursday and finish the report.")]
    [InlineData("Handover", "I'm on leave until 5 January. Pls finish the report.")]
    [InlineData("Handover", "I am on leave until 5 January. Kindly take over the Acme call.")]
    [InlineData("Handover", "I'm on leave until 5 January. I need the report finished by Thursday.")]
    [InlineData("Handover", "I'm on leave until 5 January, so I'll need you to finish the report.")]
    [InlineData("Handover", "I'm on leave until 5 January. In my absence, please take over the Acme call.")]
    [InlineData("Handover", "I'm on leave until 5 January. For urgent matters please contact Lena. Please finish the Acme report.")]
    [InlineData("Handover", "I'm on leave until 5 January. Please email the Acme deck to Lena.")]
    [InlineData("Handover", "I'm on leave until 5 January. Please contact Acme by Thursday about the renewal.")]
    [InlineData("Handover", "I'm on leave until 5 January. Please ask Acme for help with the report.")]
    [InlineData("Handover", "I'm on leave until 5 January. Take over the Acme call please.")]
    [InlineData("Out of office: Acme", "I will be out of the office until Monday. Please don't forget to finish the Acme report.")]
    public void A_handover_from_a_colleague_going_on_leave_is_kept(string subject, string body) =>
        Assert.True(new RuleMessageFilter().Evaluate(Mail(subject: subject, body: body)).Keep);

    [Fact]
    public void A_handover_request_far_down_a_long_mail_is_kept()
    {
        var body = "I'm on leave until 5 January.\n\n" + string.Concat(Enumerable.Repeat("The Acme notes are in the shared folder.\n", 20)) + "\nPlease finish the report.";
        Assert.True(new RuleMessageFilter().Evaluate(Mail(subject: "Handover", body: body)).Keep);
    }

    [Theory]
    [InlineData("Budget", "I am out of the office until Monday. Please contact Lena Fischer for anything urgent.")]
    [InlineData("Budget", "I am out of the office until Monday. For urgent matters please email lena@x.example.")]
    [InlineData("Budget", "I'm on annual leave until 5 January. If you need immediate assistance, please email Lena.")]
    [InlineData("Budget", "I'm on leave until 5 January with limited access to email. Please expect a delay in my reply.")]
    [InlineData("Budget", "I'm on leave, returning 5 January. Please note that I will not be checking email.")]
    [InlineData("Budget", "I'm away from the office until 5 January. Please direct all queries to the finance team.")]
    [InlineData("Budget", "I'm on leave until 5 January. In my absence, kindly reach out to Lena. Please bear with me.")]
    [InlineData("Budget", "I'm on leave until 5 January.\n\nLena Fischer\nPlease consider the environment before printing this email.")]
    [InlineData("Automatic reply: Budget", "I'm on leave until 5 January. Please take any questions to Lena.")]
    [InlineData("Automatic reply: Handover", "Thank you for your message. I need to be offline until Monday.")]
    public void A_stock_auto_reply_that_says_please_is_still_dropped(string subject, string body) =>
        Assert.Equal("out-of-office reply", new RuleMessageFilter().Evaluate(Mail(subject: subject, body: body)).Reason);

    [Fact]
    public void Leave_mentioned_in_a_real_ask_is_not_an_auto_reply()
    {
        Assert.True(new RuleMessageFilter().Evaluate(Mail(body: "I'm on leave next week, can you cover the Acme call by Friday?")).Keep);
        Assert.False(new RuleMessageFilter().Evaluate(Mail(body: "I am on annual leave until 20 March with limited access to email.")).Keep);
    }

    [Theory]
    [InlineData("Hi Alex,\nCan you check the numbers?", false)]
    [InlineData("Hello team, @Alex please confirm the venue.", false)]
    [InlineData("Morning all. Alex, could you send the deck?", false)]
    [InlineData("alex rivera - can you take this one?", false)]
    [InlineData("Alex\n\nPlease review.", false)]
    [InlineData("Hi Sam and Alex,\nCan you check the numbers?", false)]
    [InlineData("Alex\r\n\r\nPlease review", false)]
    [InlineData("Alex and Priya, can you both join the call?", false)]
    [InlineData("Hi Sam,\nCan you check the numbers? Alex has the file.", false)] // a mention: keep, the model decides
    [InlineData("Hi Sam,\nCan you check the numbers? Alex copied for visibility.", true)]
    [InlineData("Hi Sam,\nCan you check the numbers? cc Alex", true)]
    [InlineData("Hi Sam,\nNumbers attached.\ncc: Alex Rivera, can you check the totals?", false)]
    [InlineData("Hi Sam,\nSee below.\n\nThanks,\nLena Fischer\nHead of Finance | Brightwater\n\nOn Mon, Sam wrote:\n> numbers attached\n\nAlex, can you double-check these?", false)] // top is only greeting + signature
    [InlineData("Hi Sam,\nPlease send it to alex.rivera@x.example and me.", true)]
    [InlineData("Hi Sam,\nCan you check the numbers?\nAlexander", true)]
    [InlineData("Hi Sam,\nThanks for the update, all clear on my side.\n\nOn Mon, Sam wrote:\n> Hi Alex, can you", false)] // named anywhere: kept
    [InlineData("Hi Sam, thanks for the numbers.\nLena Fischer\nHead of Finance | Brightwater Holdings Pte Ltd\n\nOn Mon, Sam wrote:\n> attached\n\nAlex, can you double-check these?", false)]
    [InlineData("Hi Sam,\nThanks for the update, all clear on my side.\n\nOn Mon, Sam wrote:\n> numbers attached", true)]
    [InlineData("Hi Sam,\nThanks.\n\nOn Mon, Sam wrote:\n> Hi Alex, can you", false)] // top too short to judge: whole mail read, kept
    [InlineData("On Mon, Sam wrote:\n> Hi Sam, numbers attached.\n\nAlex, can you double-check these?", false)] // reply below the quote
    public void Cc_only_is_kept_when_the_owner_is_addressed(string body, bool dropped)
    {
        var f = new RuleMessageFilter(new FilterOptions { OwnerAddresses = ["alex@x.example"], OwnerNames = ["Alex", "Alex Rivera"] });
        var d = f.Evaluate(Mail(body: body, to: ["sam@x.example"], cc: ["alex@x.example"]));
        Assert.Equal(dropped, !d.Keep);
    }

    [Fact]
    public void One_bulk_phrase_alone_is_not_enough()
    {
        Assert.True(new RuleMessageFilter().Evaluate(Mail(body: "Please read the privacy policy draft and send comments.")).Keep);
    }

    [Fact]
    public void Cc_only_needs_owner_addresses()
    {
        var m = Mail(to: ["sam@x.example"], cc: ["Alex <ALEX@x.example>"]);
        Assert.True(new RuleMessageFilter().Evaluate(m).Keep);
        var withOwner = new RuleMessageFilter(new FilterOptions { OwnerAddresses = ["alex@x.example"] });
        Assert.Equal("owner only on CC", withOwner.Evaluate(m).Reason);
        Assert.True(withOwner.Evaluate(m with { To = ["alex@x.example"] }).Keep);
        Assert.True(new RuleMessageFilter(new FilterOptions { OwnerAddresses = ["alex@x.example"], DropCcOnly = false }).Evaluate(m).Keep);
    }

    [Theory]
    [InlineData(SourceKind.TeamsDigest)]
    [InlineData(SourceKind.Meeting)]
    [InlineData(SourceKind.ManualCapture)]
    [InlineData(SourceKind.Voice)]
    public void Non_email_sources_always_pass(SourceKind kind)
    {
        var m = Mail(fromAddress: "noreply@email.teams.example", subject: "Automatic reply: x") with { Kind = kind };
        Assert.True(new RuleMessageFilter().Evaluate(m).Keep);
    }

    private static SourceMessage Mail(
        string fromAddress = "priya@x.example", string subject = "Hello", string body = "Can you send the file?",
        string[]? to = null, string[]? cc = null) =>
        new("id", SourceKind.Email, "Priya", fromAddress, to ?? ["alex@x.example"], cc ?? [], subject, body,
            new DateTimeOffset(2026, 3, 11, 9, 0, 0, TimeSpan.Zero), null);
}
