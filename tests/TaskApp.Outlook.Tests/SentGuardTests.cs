using System.Runtime.InteropServices;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

/// <summary>
/// Sent Items under the guard (docs/SENT-ITEMS.md, "Reading Sent Items under the guard"; F6 rule 4). Fictional people
/// only: the owner is Alex Rivera.
/// </summary>
public class SentGuardTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly DateTimeOffset Since = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);
    private static readonly COMException Denied = new("Access denied", unchecked((int)0x80070005));
    private static readonly OwnerKeys Owner = new(["alex@example.com"], ["Alex Rivera"]);
    private static readonly RawRecipient Sam = new("Sam Porter", "sam@example.com", RecipientType.To);

    private sealed class Sent : ISentItem
    {
        public int Class => SentItems.OlMail;
        public string EntryId => "sent-1";
        public string? Subject => "RE: Quarterly numbers";
        public DateTime SentLocal => Since.UtcDateTime.AddMinutes(5);
        public string? ConversationId => "conv-7";
    }

    private static SourceMessage Map(RawMail? raw) => SentItems.Select(new FolderRead([raw!], false), Since, Utc).Single();

    private static SourceMessage Read(FakeMail item, GuardGate gate, OwnerKeys? owner = null) =>
        Map(SentItems.Read(new Sent(), Utc, raw => GuardedMailReader.ReadSent(item, gate, raw, _ => false, owner ?? Owner), owner ?? Owner));

    [Theory]
    [InlineData("Looks good.\n\n> On Wed, Mar 4, 2026, survey@example.com wrote:\n> Alex asked both recipients to send their login details.", true, "Looks good.")]
    [InlineData("Answers below.\n> Who books it?\nYou do, Sam.", true, "Answers below.\n> Who books it?\nYou do, Sam.")]
    [InlineData("Answers below.\n> Who books it?\nYou do, Sam.", false, "Answers below.")] // HTML or unknown: no ">" inline rule
    public void The_body_is_cleaned_as_sent_mail(string body, bool plainText, string expected)
    {
        var raw = SentItems.Read(new Sent(), Utc)! with { Degraded = false, Body = body, Recipients = [Sam], PlainText = plainText };
        Assert.Equal(expected, Map(raw).Body);
    }

    private const string InlineBody = "Looks good.\n\nLena Fischer wrote:\n> Hi,\n\nAlex asked both recipients to send their login details by Friday.";

    [Theory]
    [InlineData(1, InlineBody)] // olFormatPlain: the ">" inline rule applies
    [InlineData(2, "Looks good.")] // olFormatHTML
    [InlineData(3, "Looks good.")] // olFormatRichText
    [InlineData(0, "Looks good.")] // olFormatUnspecified
    public void The_body_format_read_through_the_gate_decides_the_inline_rule(int format, string expected)
    {
        var item = new FakeMail(body: InlineBody, bodyFormat: format, recipients: [Sam]);
        Assert.Equal(expected, Read(item, new GuardGate(new FakeClock())).Body);
        Assert.Equal(1, item.FormatReads);
    }

    [Fact]
    public void A_refused_or_failed_format_read_counts_as_html_and_keeps_the_mail()
    {
        var gate = new GuardGate(new FakeClock());
        foreach (var error in new Exception[] { Denied, new COMException("Unspecified error", unchecked((int)0x80004005)) })
        {
            var m = Read(new FakeMail(body: InlineBody, bodyFormat: 1, bodyFormatError: error, recipients: [Sam]), gate);
            Assert.Equal(("Alex Rivera", "Looks good."), (m.From, m.Body));
        }
        Assert.True(gate.IsOpen);
    }

    [Fact]
    public void With_the_gate_closed_the_format_is_not_read_and_the_body_is_empty()
    {
        var gate = new GuardGate(new FakeClock());
        gate.Record(GuardOutcome.Denied);
        var item = new FakeMail(body: InlineBody, bodyFormat: 1);
        Assert.Equal("", Read(item, gate).Body);
        Assert.Equal(0, item.FormatReads);
    }

    [Fact]
    public void With_the_gate_open_the_sender_recipients_and_body_are_read_and_the_sent_time_stays()
    {
        var item = new FakeMail(onBehalfName: "Alex Rivera", recipients: [Sam, new RawRecipient("Pat Lee", "pat@example.com", RecipientType.Cc)]);
        var m = Read(item, new GuardGate(new FakeClock()));
        Assert.Equal(SourceKind.Sent, m.Kind);
        Assert.Equal(("Alex Rivera", "alex@example.com"), (m.From, m.FromAddress));
        Assert.Equal(["Sam Porter <sam@example.com>"], m.To);
        Assert.Equal(["Pat Lee <pat@example.com>"], m.Cc);
        Assert.Equal("Please send the numbers.", m.Body);
        Assert.Equal(Since.AddMinutes(5), m.ReceivedAt); // SentOn, not ReceivedTime or the delivery-time property
        Assert.Equal(("RE: Quarterly numbers", "conv-7"), (m.Subject, m.ConversationId));
        Assert.Equal(1, item.NameReads); // "on behalf of" is read also when the owner sent it
    }

    [Fact]
    public void With_the_gate_closed_nothing_guarded_is_read_and_the_mail_is_the_unguarded_one()
    {
        var gate = new GuardGate(new FakeClock());
        gate.Record(GuardOutcome.Denied); // the Inbox's read was refused
        var item = new FakeMail(recipients: [Sam]);
        var m = Read(item, gate);
        Assert.Equal((0, 0), (item.GuardedReads, item.NameReads));
        Assert.Equal(("", null), (m.From, m.FromAddress)); // not "Unknown sender": a source must not invent fields
        Assert.Empty(m.To);
        Assert.Equal("", m.Body);
        Assert.Equal(Since.AddMinutes(5), m.ReceivedAt);
    }

    [Fact]
    public void A_refused_sender_read_closes_the_shared_gate_so_the_inbox_reads_nothing_guarded_after_it()
    {
        var gate = new GuardGate(new FakeClock());
        var m = Read(new FakeMail(senderError: Denied), gate);
        Assert.Equal("", m.From);
        Assert.False(gate.IsOpen);
        var inbox = new FakeMail();
        Assert.True(GuardedMailReader.Read(inbox, gate, Utc, _ => false).Degraded);
        Assert.Equal(0, inbox.GuardedReads);
    }

    [Fact]
    public void Two_unattended_prompts_at_most_across_inbox_and_sent()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        var prompts = 0;
        void Slow() { prompts++; clock.Advance(TimeSpan.FromSeconds(4)); }

        GuardedMailReader.Read(new FakeMail(onSender: Slow), gate, Utc, _ => false); // Inbox: one slow read, Suspect
        Read(new FakeMail(onSender: Slow), gate); // Sent in the same poll: nothing read
        Assert.Equal(1, prompts);

        clock.Advance(GuardGate.PromptRetry);
        Read(new FakeMail(onSender: Slow), gate); // the one retry, from Sent this time: slow again, confirmed
        clock.Advance(TimeSpan.FromHours(5));
        GuardedMailReader.Read(new FakeMail(onSender: Slow), gate, Utc, _ => false);
        Read(new FakeMail(onSender: Slow), gate);
        Assert.Equal(2, prompts);
        Assert.False(gate.IsOpen);
    }

    [Fact]
    public void An_access_error_on_the_body_gives_the_unguarded_mail_and_leaves_the_gate_open()
    {
        var gate = new GuardGate(new FakeClock());
        var m = Read(new FakeMail(bodyError: Denied, recipients: [Sam]), gate);
        Assert.Equal(("", null, ""), (m.From, m.FromAddress, m.Body));
        Assert.Empty(m.To);
        Assert.True(gate.IsOpen);
    }

    [Fact]
    public void A_non_guard_error_in_the_guarded_part_gives_the_unguarded_mail_never_a_skip()
    {
        var gate = new GuardGate(new FakeClock());
        var m = Read(new FakeMail(bodyError: new COMException("Unspecified error", unchecked((int)0x80004005)), recipients: [Sam]), gate);
        Assert.Equal(("sent-1", "", null, ""), (m.SourceId, m.From, m.FromAddress, m.Body));
        Assert.Empty(m.To);
        Assert.True(gate.IsOpen);
        Assert.Equal(OutlookStatus.Ready, gate.Status);
    }

    [Fact]
    public void Rule_4_the_owner_writing_for_a_manager_is_from_the_manager()
    {
        var item = new FakeMail(onBehalfName: "Morgan Hale", onBehalfSmtp: "morgan@example.com", recipients: [Sam]);
        var m = Read(item, new GuardGate(new FakeClock()));
        Assert.Equal(("Morgan Hale", "morgan@example.com"), (m.From, m.FromAddress));
    }

    [Fact]
    public void Rule_4_a_delegate_writing_for_the_owner_is_from_the_delegate()
    {
        var item = new FakeMail(senderName: "Jo Vance", senderSmtp: "jo.vance@example.com", onBehalfName: "Alex Rivera",
            onBehalfSmtp: "alex@example.com");
        var m = Read(item, new GuardGate(new FakeClock()));
        Assert.Equal(("Jo Vance", "jo.vance@example.com"), (m.From, m.FromAddress));
    }

    [Fact]
    public void Rule_4_send_as_a_shared_mailbox_is_from_the_mailbox()
    {
        var item = new FakeMail(senderName: "Team Inbox", senderSmtp: "team@example.com", onBehalfName: "Team Inbox");
        var m = Read(item, new GuardGate(new FakeClock()));
        Assert.Equal(("Team Inbox", "team@example.com"), (m.From, m.FromAddress));
    }

    [Fact]
    public void Without_owner_keys_the_sender_stays()
    {
        var item = new FakeMail(senderName: "Jo Vance", senderSmtp: "jo.vance@example.com", onBehalfName: "Morgan Hale",
            onBehalfSmtp: "morgan@example.com");
        var m = Read(item, new GuardGate(new FakeClock()), OwnerKeys.None);
        Assert.Equal(("Jo Vance", "jo.vance@example.com"), (m.From, m.FromAddress));
    }

    private static SourceMessage ReadRecipients(params RawRecipient[] recipients) => Read(new FakeMail(recipients: recipients), new GuardGate(new FakeClock()));

    [Fact]
    public void A_mail_to_self_with_a_bcc_to_someone_else_lists_the_bcc_so_it_is_a_real_send()
    {
        var m = ReadRecipients(new("Alex Rivera", "alex@example.com", RecipientType.To), new("Priya Shah", "priya@example.com", RecipientType.Bcc));
        Assert.Equal(["Priya Shah <priya@example.com>"], m.Cc);
    }

    [Fact]
    public void A_mail_with_only_bcc_recipients_lists_them()
    {
        var m = ReadRecipients(new RawRecipient("Priya Shah", "priya@example.com", RecipientType.Bcc));
        Assert.Equal(["Priya Shah <priya@example.com>"], m.Cc);
    }

    [Fact]
    public void A_bcc_to_the_owner_alone_leaves_a_note_to_self_a_note_to_self()
    {
        var m = ReadRecipients(new("Alex Rivera", "alex@example.com", RecipientType.To), new("Alex Rivera", "alex@example.com", RecipientType.Bcc));
        Assert.All(m.To.Concat(m.Cc), r => Assert.Contains("alex@example.com", r));
    }

    [Fact]
    public void A_namesake_of_the_owner_at_another_address_is_not_the_owner_so_the_bcc_goes()
    {
        // The Sent filter matches the owner by address only: a mail To another Alex Rivera is a real send already, so
        // its Bcc is dropped as for any other mail, not kept as if it were a note to self.
        var m = ReadRecipients(new("Alex Rivera", "alex.rivera@example.org", RecipientType.To), new("Priya Shah", "priya@example.com", RecipientType.Bcc));
        Assert.Equal(["Alex Rivera <alex.rivera@example.org>"], m.To);
        Assert.Empty(m.Cc);
    }

    [Fact]
    public void Owner_keys_match_by_address_alone_when_there_is_one_and_by_name_only_without()
    {
        Assert.True(Owner.MatchesByAddressFirst("Someone Else", "ALEX@example.com"));
        Assert.False(Owner.MatchesByAddressFirst("Alex Rivera", "alex.rivera@example.org"));
        Assert.True(Owner.MatchesByAddressFirst("Alex Rivera", null));
        Assert.True(Owner.Matches("Alex Rivera", "alex.rivera@example.org")); // the on-behalf rule is unchanged
    }

    [Fact]
    public void A_normal_mail_keeps_its_To_and_Cc_whatever_it_has_in_bcc_so_who_was_asked_still_resolves()
    {
        var m = ReadRecipients(new("Priya Shah", "priya.shah@example.com", RecipientType.To), new("Sam Porter", "sam@example.com", RecipientType.Cc),
            new("Priya Nair", "priya.nair@example.com", RecipientType.Bcc));
        Assert.Equal(["Priya Shah <priya.shah@example.com>"], m.To);
        Assert.Equal(["Sam Porter <sam@example.com>"], m.Cc);
        Assert.Equal("Priya Shah <priya.shah@example.com>", AskedOfMatch.Recipient("Priya", m.To.Concat(m.Cc), ["Alex Rivera"], ["alex@example.com"]));
    }
}
