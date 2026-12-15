using System.Runtime.InteropServices;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

/// <summary>"Jo on behalf of Sam": the requester is Sam. Fictional people only.</summary>
public class OnBehalfTests
{
    private static readonly COMException Denied = new("Access denied", unchecked((int)0x80070005));
    private static readonly COMException Aborted = new("Operation aborted", unchecked((int)0x80004004));
    private static readonly COMException Other = new("Something else", unchecked((int)0x80004005));

    private static FakeMail Jo(string? name = "Sam Porter", string? smtp = "sam.porter@example.com", Exception? nameError = null, Exception? smtpError = null, Action? onBody = null,
        string senderName = "Jo Vance", string senderSmtp = "jo.vance@example.com", bool restricted = false) =>
        new(onBehalfName: name, onBehalfSmtp: smtp, onBehalfNameError: nameError, onBehalfSmtpError: smtpError, onBody: onBody,
            senderName: senderName, senderSmtp: senderSmtp, restricted: restricted);

    private static RawMail Read(IMailItem item, GuardGate gate, OwnerKeys? owner = null) =>
        GuardedMailReader.Read(item, gate, MailMapperTests.Plus10, _ => false, owner);

    private static GuardGate NewGate() => new(new FakeClock());

    [Fact]
    public void Delegate_mail_is_Sams_by_name_and_address()
    {
        var raw = Read(Jo(), NewGate());
        Assert.False(raw.Degraded);
        var m = MailMapper.Map(raw, MailMapperTests.Plus10);
        Assert.Equal(("Sam Porter", "sam.porter@example.com"), (m.From, m.FromAddress));
    }

    [Fact]
    public void Jo_is_dropped_and_Jos_address_never_stays_with_Sams_name()
    {
        var m = MailMapper.Map(Read(Jo(smtp: null), NewGate()), MailMapperTests.Plus10); // address only an Exchange DN
        Assert.Equal(("Sam Porter", null), (m.From, m.FromAddress));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_failed_address_read_keeps_Sam_by_name_and_the_gate_open(bool guardError)
    {
        var gate = NewGate();
        var m = MailMapper.Map(Read(Jo(smtpError: guardError ? Denied : Other), gate), MailMapperTests.Plus10);
        Assert.Equal(("Sam Porter", null), (m.From, m.FromAddress));
        Assert.True(gate.IsOpen);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void A_failed_name_read_leaves_the_mail_as_today_never_dropped(int kind)
    {
        var gate = NewGate();
        var item = Jo(nameError: kind == 0 ? Denied : kind == 1 ? Aborted : Other);
        var raw = Read(item, gate);
        Assert.False(raw.Degraded);
        var m = MailMapper.Map(raw, MailMapperTests.Plus10);
        Assert.Equal(("Jo Vance", "jo.vance@example.com", "Please send the numbers."), (m.From, m.FromAddress, m.Body));
        Assert.Equal(0, item.SmtpReads);
        Assert.True(gate.IsOpen); // not the read that decides about the guard
        Assert.Equal(OutlookStatus.Ready, gate.Status);
    }

    [Fact]
    public void Ordinary_mail_costs_one_more_guarded_read_and_changes_nothing()
    {
        var item = new FakeMail(onBehalfName: "");
        var raw = Read(item, NewGate());
        Assert.Equal((2, 1, 0), (item.GuardedReads, item.NameReads, item.SmtpReads)); // sender + the rest, as before; one name read
        Assert.Equal((null, null), (raw.RepresentedName, raw.RepresentedSmtp));
        var m = MailMapper.Map(raw, MailMapperTests.Plus10);
        Assert.Equal(("Alex Rivera", "alex@example.com"), (m.From, m.FromAddress));
    }

    [Fact]
    public void An_on_behalf_mail_costs_one_name_read_and_one_address_read()
    {
        var item = Jo();
        Read(item, NewGate());
        Assert.Equal((2, 1, 1), (item.GuardedReads, item.NameReads, item.SmtpReads));
    }

    [Theory]
    [InlineData("Jo Vance", null, 0)]                       // send as: the name is the sender's
    [InlineData("  jo vance ", null, 0)]
    [InlineData("", null, 0)]
    [InlineData(null, null, 0)]
    [InlineData("Vance, Jo", null, 0)]                      // the same name as Exchange writes it
    [InlineData("Shared Desk", "JO.VANCE@example.com", 1)]  // the same address under another display name
    public void Send_as_and_empty_names_are_unchanged(string? name, string? smtp, int addressReads)
    {
        var item = Jo(name, smtp);
        var m = MailMapper.Map(Read(item, NewGate()), MailMapperTests.Plus10);
        Assert.Equal(("Jo Vance", "jo.vance@example.com"), (m.From, m.FromAddress));
        Assert.Equal(addressReads, item.SmtpReads);
    }

    [Theory]
    [InlineData("Sam Porter", "sam.porter@example.com")] // by address
    [InlineData("Sam Porter", null)]                     // address unreadable: by name
    [InlineData("S. Porter", "SAM.PORTER@example.com")]  // another display name, owner's address
    [InlineData("sam", null)]                            // an alias
    [InlineData("Porter, Sam", null)]                    // "Last, First": the same name as Core compares it
    [InlineData("Sam Porter (Sales)", null)]
    public void A_delegate_writing_for_the_owner_keeps_the_delegate_as_the_sender(string name, string? smtp)
    {
        var owner = new OwnerKeys(["sam.porter@example.com"], ["Sam Porter", "Sam"]);
        var m = MailMapper.Map(Read(Jo(name, smtp), NewGate(), owner), MailMapperTests.Plus10);
        Assert.Equal(("Jo Vance", "jo.vance@example.com"), (m.From, m.FromAddress)); // not "asked by the owner"
    }

    [Fact]
    public void Ordinary_mail_whose_on_behalf_name_is_the_senders_own_name_changes_nothing()
    {
        var item = new FakeMail(onBehalfName: "Alex Rivera"); // what Outlook returns when nobody was represented
        var m = MailMapper.Map(Read(item, NewGate()), MailMapperTests.Plus10);
        Assert.Equal(("Alex Rivera", "alex@example.com", 0), (m.From, m.FromAddress, item.SmtpReads));
    }

    [Fact]
    public void The_owner_sending_as_a_delegate_stays_the_sender_without_extra_reads()
    {
        var owner = new OwnerKeys(["jo.vance@example.com"], ["Jo Vance"]);
        var item = Jo(name: "Their Manager", smtp: "manager@example.com");
        var m = MailMapper.Map(Read(item, NewGate(), owner), MailMapperTests.Plus10);
        Assert.Equal(("Jo Vance", "jo.vance@example.com", 0, 0), (m.From, m.FromAddress, item.NameReads, item.SmtpReads));
        var byName = Jo(name: "Their Manager", smtp: "manager@example.com", senderSmtp: "jo.vance.alias@example.com");
        Assert.Equal("Jo Vance", MailMapper.Map(Read(byName, NewGate(), new OwnerKeys([], ["Vance, Jo"])), MailMapperTests.Plus10).From);
    }

    [Theory]
    [InlineData("no-reply@example.com")]
    [InlineData("Notifications@example.com")]
    public void An_automated_sender_stays_the_sender_so_the_rule_filter_still_sees_it(string address)
    {
        var item = Jo(senderName: "Share Service", senderSmtp: address);
        var m = MailMapper.Map(Read(item, NewGate()), MailMapperTests.Plus10);
        Assert.Equal(("Share Service", address, 0), (m.From, m.FromAddress, item.NameReads));
        Assert.True(AutomatedSender.IsAutomated(m.FromAddress!));
    }

    [Fact]
    public void Rights_protected_on_behalf_mail_is_read_once_a_normal_read_was_allowed()
    {
        var gate = NewGate();
        Read(new FakeMail(), gate); // a normal item's first read was Allowed
        var m = MailMapper.Map(Read(Jo(restricted: true), gate), MailMapperTests.Plus10);
        Assert.Equal("Sam Porter", m.From);
        var first = Jo(restricted: true); // at the start of a sync: subject only, no on-behalf read either
        Assert.True(Read(first, NewGate()).Degraded);
        Assert.Equal(0, first.NameReads);
    }

    [Fact]
    public void The_delivery_time_is_still_read_after_the_new_reads()
    {
        var log = new List<string>();
        var raw = GuardedMailReader.Read(new Ordered(log), NewGate(), MailMapperTests.Plus10, _ => false);
        Assert.Equal(["sender", "rest", "name", "smtp", "delivery"], log);
        Assert.Equal("Sam Porter", raw.RepresentedName);
    }

    [Fact]
    public void Someone_else_than_the_owner_is_still_the_requester()
    {
        var owner = new OwnerKeys(["alex@example.com"], ["Alex Rivera"]);
        var m = MailMapper.Map(Read(Jo(), NewGate(), owner), MailMapperTests.Plus10);
        Assert.Equal("Sam Porter", m.From);
    }

    [Fact]
    public void Nothing_is_read_while_the_gate_is_closed()
    {
        var gate = NewGate();
        var item = Jo(onBody: () => gate.Record(GuardOutcome.Denied)); // closes between the rest and the name
        var raw = Read(item, gate);
        Assert.Equal((0, 0, "Jo Vance"), (item.NameReads, item.SmtpReads, raw.SenderName));
        var denied = Jo();
        gate.Reset();
        gate.Record(GuardOutcome.Denied);
        Assert.True(Read(denied, gate).Degraded);
        Assert.Equal(0, denied.NameReads);
    }

    [Fact]
    public void A_slow_name_read_does_not_close_the_gate_or_count_as_a_prompt()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        var raw = GuardedMailReader.Read(new SlowName(clock), gate, MailMapperTests.Plus10, _ => false);
        Assert.Equal("Sam Porter", raw.RepresentedName);
        Assert.True(gate.IsOpen);
        Assert.Equal(OutlookStatus.Ready, gate.Status);
    }

    [Fact]
    public void A_degraded_mail_has_no_represented_sender()
    {
        var m = MailMapper.Map(RawMail.Unguarded("e", "Figures", DateTimeOffset.UnixEpoch, null), MailMapperTests.Plus10);
        Assert.Equal(RawMail.UnknownSender, m.From);
    }

    private sealed class Ordered(List<string> log) : IMailItem
    {
        public string EntryId => "e";
        public string? Subject => "Figures";
        public string? ConversationId => null;
        public bool IsRestricted => false;
        public bool IsRightsManaged => false;
        public string? SenderEmailAddress { get { log.Add("sender"); return "jo.vance@example.com"; } }
        public DateTime ReceivedLocal => new(2026, 12, 10, 18, 0, 0);
        public object? DeliveryTimeProperty { get { log.Add("delivery"); return null; } }
        public RawMail ReadRest(RawMail unguarded, string? senderAddress)
        {
            log.Add("rest");
            return unguarded with { Degraded = false, SenderName = "Jo Vance", SenderSmtp = senderAddress };
        }
        public string? SentOnBehalfOfName { get { log.Add("name"); return "Sam Porter"; } }
        public string? SentOnBehalfOfSmtp { get { log.Add("smtp"); return "sam.porter@example.com"; } }
        public int BodyFormat => 2;
    }

    private sealed class SlowName(FakeClock clock) : IMailItem
    {
        public string EntryId => "e";
        public string? Subject => "Figures";
        public string? ConversationId => null;
        public bool IsRestricted => false;
        public bool IsRightsManaged => false;
        public string? SenderEmailAddress => "jo.vance@example.com";
        public DateTime ReceivedLocal => new(2026, 12, 10, 18, 0, 0);
        public object? DeliveryTimeProperty => null;
        public RawMail ReadRest(RawMail unguarded, string? senderAddress) =>
            unguarded with { Degraded = false, SenderName = "Jo Vance", SenderSmtp = senderAddress };
        public string? SentOnBehalfOfName { get { clock.Advance(TimeSpan.FromSeconds(30)); return "Sam Porter"; } }
        public string? SentOnBehalfOfSmtp => null;
        public int BodyFormat => 2;
    }
}
