using System.Runtime.InteropServices;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

public class DeliveryTimeTests
{
    private sealed class Item(Func<object?> property, DateTime? local = null) : IItemTime
    {
        public int PropertyReads { get; private set; }
        public DateTime ReceivedLocal => local ?? new DateTime(2026, 12, 10, 18, 0, 0);
        public object? DeliveryTimeProperty { get { PropertyReads++; return property(); } }
    }

    // COM dates arrive with no Kind.
    private static readonly DateTime Property = new(2026, 12, 10, 8, 0, 5);
    private static readonly DateTimeOffset FromProperty = new(2026, 12, 10, 8, 0, 5, TimeSpan.Zero);
    private static readonly DateTimeOffset FromLocal = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero); // 18:00 +10

    private static GuardGate Open()
    {
        var gate = new GuardGate(new FakeClock());
        gate.RecordFirst(GuardOutcome.Allowed);
        return gate;
    }

    // What a mail ends up stamped with, given the property or else its ReceivedTime.
    private static DateTimeOffset Stamp(IItemTime item, GuardGate gate) =>
        DeliveryTime.FromProperty(item, gate, e => e is OperationCanceledException)
        ?? DeliveryTime.FromLocal(item.ReceivedLocal, MailMapperTests.Plus10);

    [Fact]
    public void Uses_the_utc_property_whatever_the_zone_says()
    {
        var got = Stamp(new Item(() => Property), Open());
        Assert.Equal((FromProperty, TimeSpan.Zero), (got, got.Offset));
    }

    [Fact]
    public void Property_is_not_touched_until_the_guard_is_known_open()
    {
        var item = new Item(() => Property);
        Assert.Equal(FromLocal, Stamp(item, new GuardGate(new FakeClock()))); // nothing proven yet
        var denied = Open();
        denied.Record(GuardOutcome.Denied);
        Assert.Equal(FromLocal, Stamp(item, denied));
        Assert.Equal(0, item.PropertyReads);
    }

    [Fact]
    public void Falls_back_when_the_property_is_blocked_missing_or_not_a_date()
    {
        var gate = Open();
        Func<object?>[] bad =
        [
            () => throw new COMException("Access denied", unchecked((int)0x80070005)),
            () => throw new COMException("Property not found", unchecked((int)0x8004010F)),
            () => null,
            () => "2026-12-10",
            () => new DateTime(4501, 1, 1),
            () => new DateTime(1601, 1, 1),
        ];
        foreach (var property in bad) Assert.Equal(FromLocal, Stamp(new Item(property), gate));
        Assert.True(gate.AllowedSeen); // one item's failure never closes the gate
    }

    [Fact]
    public void Fatal_errors_propagate() =>
        Assert.Throws<OperationCanceledException>(() => Stamp(new Item(() => throw new OperationCanceledException()), Open()));

    [Fact]
    public void Property_is_cut_to_whole_seconds_like_ReceivedTime()
    {
        var got = Stamp(new Item(() => Property.AddMilliseconds(999.9)), Open());
        Assert.Equal(FromProperty, got);
    }

    [Fact]
    public void Fall_back_hour_without_the_property_stamps_late_and_examines_early()
    {
        var local = new DateTime(2026, 10, 25, 1, 30, 0);
        var early = new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero);
        var late = early.AddHours(1);
        Assert.Equal(late, DeliveryTime.FromLocal(local, MailMapperTests.Dst));
        Assert.Equal(early, DeliveryTime.WithoutMail(new Item(() => null, local), MailMapperTests.Dst));
        var gate = new GuardGate(new FakeClock());
        var mail = GuardedMailReader.Read(new Mail(local: local, property: null), gate, MailMapperTests.Dst, _ => false);
        Assert.Equal((late, early), (mail.ReceivedAt, mail.EarliestAt));
        var read = FolderScan.Run([mail], m => m, _ => null, 10, 100, new ReadBudget(TimeSpan.FromMinutes(5)), [], _ => false,
            _ => { }, CancellationToken.None);
        Assert.Equal(early, read.ReadThrough);
    }

    private sealed class Mail(DateTime? local = null, DateTime? property = null, bool bodyDenied = false) : IMailItem
    {
        public int PropertyReads { get; private set; }
        public string EntryId => "entry-1";
        public string? Subject => "Figures";
        public string? ConversationId => null;
        public bool IsRestricted => false;
        public bool IsRightsManaged => false;
        public string? SenderEmailAddress => "alex@example.com";
        public string? SentOnBehalfOfName => null;
        public string? SentOnBehalfOfSmtp => null;
        public int BodyFormat => 2;
        public DateTime ReceivedLocal => local ?? new(2026, 12, 10, 18, 0, 0);
        public object? DeliveryTimeProperty { get { PropertyReads++; return property; } }
        public RawMail ReadRest(RawMail unguarded, string? senderAddress) => bodyDenied
            ? throw new COMException("Access denied", unchecked((int)0x80070005))
            : unguarded with { Degraded = false };
    }

    [Fact]
    public void The_first_mail_of_a_run_already_gets_the_utc_time()
    {
        var mail = GuardedMailReader.Read(new Mail(property: Property), new GuardGate(new FakeClock()), MailMapperTests.Plus10, _ => false);
        Assert.Equal((FromProperty, null), (mail.ReceivedAt, mail.EarliestAt));
    }

    [Fact]
    public void Degraded_mail_never_touches_the_accessor()
    {
        var item = new Mail(property: Property, bodyDenied: true);
        var mail = GuardedMailReader.Read(item, Open(), MailMapperTests.Plus10, _ => false);
        Assert.Equal((true, FromLocal, 0), (mail.Degraded, mail.ReceivedAt, item.PropertyReads));
    }

    [Fact]
    public void A_folder_read_reads_the_property_once_per_mail_and_never_for_other_items()
    {
        var gate = Open(); // already open from an earlier poll
        var meeting = new Mail(property: Property);
        var mail = new Mail(property: Property);
        var read = FolderScan.Run([meeting, mail],
            i => i == meeting ? null : GuardedMailReader.Read(i, gate, MailMapperTests.Plus10, _ => false),
            i => DeliveryTime.WithoutMail(i, MailMapperTests.Plus10), 10, 100, new ReadBudget(TimeSpan.FromMinutes(5)), [],
            _ => false, _ => { }, CancellationToken.None);
        Assert.Equal((0, 1), (meeting.PropertyReads, mail.PropertyReads));
        Assert.Equal(FromProperty, read.ReadThrough);
    }
}
