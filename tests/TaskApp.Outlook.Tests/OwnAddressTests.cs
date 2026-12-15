using System.Runtime.InteropServices;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

/// <summary>"Use my Outlook address" reads only through the Object Model Guard: a denial is final, and no read runs while it is closed.</summary>
public class OwnAddressTests
{
    private static readonly COMException Abort = new("denied", unchecked((int)0x80004004));
    private readonly FakeClock _clock = new();
    private GuardGate NewGate() => new(_clock);

    [Fact]
    public void A_closed_gate_reads_nothing_so_there_is_no_second_prompt()
    {
        var gate = NewGate();
        gate.Record(GuardOutcome.Denied); // the owner said no earlier
        var calls = 0;

        var address = OwnAddress.Find(gate, () => calls++, [() => { calls++; return "alex@example.test"; }]);

        Assert.Null(address);
        Assert.Equal(0, calls); // not even the unguarded probe
    }

    [Fact]
    public void A_denial_on_the_first_read_closes_the_gate_and_stops_the_search()
    {
        var gate = NewGate();
        var later = 0;

        var address = OwnAddress.Find(gate, () => { }, [() => throw Abort, () => { later++; return "alex@example.test"; }]);

        Assert.Null(address);
        Assert.Equal(0, later);
        Assert.False(gate.IsOpen); // the mail reads see it too
    }

    [Fact]
    public void A_prompt_that_was_answered_still_gives_the_address_and_closes_the_gate()
    {
        var gate = NewGate();

        var address = OwnAddress.Find(gate, () => { }, [() => { _clock.Advance(TimeSpan.FromSeconds(8)); return " alex@example.test "; }]);

        Assert.Equal("alex@example.test", address);
        Assert.False(gate.IsOpen); // no further prompts follow
    }

    [Fact]
    public void A_lookup_that_fails_for_another_reason_or_gives_a_DN_falls_through_to_the_next()
    {
        var gate = NewGate();

        var address = OwnAddress.Find(gate, () => { }, [
            () => "/O=EXCHANGELABS/OU=X/CN=RECIPIENTS/CN=alex", // an EX entry's Address
            () => throw new InvalidOperationException("not an Exchange user"),
            () => "alex@example.test"]);

        Assert.Equal("alex@example.test", address);
        Assert.True(gate.IsOpen);
    }

    [Fact]
    public void No_lookup_giving_an_address_gives_null()
    {
        Assert.Null(OwnAddress.Find(NewGate(), () => { }, [() => null, () => ""]));
    }

    [Fact]
    public void A_slow_later_lookup_is_no_prompt_and_leaves_the_gate_open()
    {
        var gate = NewGate();

        var address = OwnAddress.Find(gate, () => { }, [
            () => "/O=EXCHANGELABS/OU=X/CN=RECIPIENTS/CN=alex", // fast: the first guarded read is Allowed
            () => { _clock.Advance(TimeSpan.FromSeconds(3)); return "alex@example.test"; }]); // a directory lookup on a VPN

        Assert.Equal("alex@example.test", address);
        Assert.True(gate.IsOpen); // mail reads stay on
    }

    [Fact]
    public void A_refusal_from_a_later_lookup_skips_it_and_never_closes_the_gate()
    {
        var gate = NewGate();

        var address = OwnAddress.Find(gate, () => { }, [
            () => "/O=EXCHANGELABS/OU=X/CN=RECIPIENTS/CN=alex",
            () => throw Abort, // a shared store without permission also says E_ACCESSDENIED
            () => "alex@example.test"]);

        Assert.Equal("alex@example.test", address);
        Assert.True(gate.IsOpen);
    }

    [Fact]
    public void When_the_first_lookups_say_nothing_about_the_guard_the_next_one_decides()
    {
        var gate = NewGate();

        Assert.Null(OwnAddress.Find(gate, () => { }, [() => throw new InvalidOperationException("no entry"), () => throw Abort]));
        Assert.False(gate.IsOpen);
    }
}
