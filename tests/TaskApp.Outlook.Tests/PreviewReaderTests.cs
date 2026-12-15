using System.Runtime.InteropServices;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

public sealed class PreviewReaderTests
{
    private sealed class Item(FakeClock clock) : IPreviewItem
    {
        public int SenderReads, BodyReads;
        public bool Restricted;
        public Exception? SenderError, BodyError;
        public TimeSpan SenderTakes;
        public DateTime ReceivedLocal { get; } = new(2026, 12, 10, 7, 42, 0, DateTimeKind.Local);
        public bool IsRestricted => Restricted;
        public string? SenderName
        {
            get
            {
                SenderReads++;
                clock.Advance(SenderTakes);
                return SenderError is { } e ? throw e : "Jordan Lee";
            }
        }
        public string? Body
        {
            get
            {
                BodyReads++;
                return BodyError is { } e ? throw e : "Hi Alex,\r\nPlease approve by Friday.\r\n\r\nKind regards,\r\nJordan";
            }
        }
    }

    private static readonly COMException Aborted = new("Operation aborted", unchecked((int)0x80004004));

    private readonly FakeClock _clock = new();
    private GuardGate OpenGate()
    {
        var gate = new GuardGate(_clock);
        gate.RecordFirst(GuardOutcome.Allowed); // mail sync has read a mail's sender without a prompt
        return gate;
    }

    [Fact]
    public void With_the_gate_open_and_proven_the_sender_time_and_cleaned_lines_are_read()
    {
        var item = new Item(_clock);

        var preview = PreviewReader.Read(item, OpenGate());

        Assert.NotNull(preview);
        Assert.Equal("Jordan Lee", preview.From);
        Assert.Equal(new DateTimeOffset(item.ReceivedLocal), preview.Received);
        Assert.Equal(["Hi Alex,", "Please approve by Friday."], preview.Lines);
    }

    [Fact]
    public void A_gate_that_has_not_yet_seen_a_successful_read_reads_nothing()
    {
        var item = new Item(_clock);

        Assert.Null(PreviewReader.Read(item, new GuardGate(_clock)));
        Assert.Equal((0, 0), (item.SenderReads, item.BodyReads));
    }

    [Theory]
    [InlineData(GuardOutcome.PromptDenied)]
    [InlineData(GuardOutcome.Prompted)]
    public void A_closed_gate_reduced_mode_reads_nothing(GuardOutcome why)
    {
        var gate = OpenGate();
        gate.Record(why);
        Assert.False(gate.IsOpen);
        var item = new Item(_clock);

        Assert.Null(PreviewReader.Read(item, gate));
        Assert.Equal((0, 0), (item.SenderReads, item.BodyReads));
    }

    [Fact]
    public void Rights_protected_or_encrypted_mail_is_never_read()
    {
        var item = new Item(_clock) { Restricted = true };

        Assert.Null(PreviewReader.Read(item, OpenGate()));
        Assert.Equal((0, 0), (item.SenderReads, item.BodyReads));
    }

    [Fact]
    public void A_refused_sender_read_gives_nothing_and_the_body_is_not_touched()
    {
        var item = new Item(_clock) { SenderError = Aborted };

        Assert.Null(PreviewReader.Read(item, OpenGate()));
        Assert.Equal(0, item.BodyReads);
    }

    [Fact]
    public void A_refused_body_read_gives_nothing()
    {
        var item = new Item(_clock) { BodyError = Aborted };

        Assert.Null(PreviewReader.Read(item, OpenGate()));
    }

    [Fact]
    public void A_sender_read_that_stalls_closes_the_gate_and_the_body_is_not_read()
    {
        var gate = OpenGate();
        var item = new Item(_clock) { SenderTakes = TimeSpan.FromSeconds(8) }; // a prompt sat on screen

        Assert.Null(PreviewReader.Read(item, gate));
        Assert.False(gate.IsOpen); // so mail sync stops asking too
        Assert.Equal(0, item.BodyReads);
    }

    [Fact]
    public void An_error_that_is_not_the_guard_is_not_hidden()
    {
        var item = new Item(_clock) { BodyError = new InvalidOperationException("x") };

        Assert.Throws<InvalidOperationException>(() => PreviewReader.Read(item, OpenGate()));
    }
}
