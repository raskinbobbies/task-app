using System.Reflection;
using System.Runtime.InteropServices;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

internal sealed class FakeClock : TimeProvider
{
    private long _ticks = 1_000; // real timestamps are never 0
    public DateTimeOffset Now { get; private set; } = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
    public void Advance(TimeSpan by) { Now += by; _ticks += by.Ticks; }
    public override DateTimeOffset GetUtcNow() => Now;
    public override long GetTimestamp() => _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
}

public class GuardRulesTests
{
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(30), Slow = TimeSpan.FromSeconds(8);

    [Theory]
    [InlineData(unchecked((int)0x80004004), true)]  // E_ABORT: guard refused
    [InlineData(unchecked((int)0x80070005), true)]  // E_ACCESSDENIED
    [InlineData(unchecked((int)0x80004005), false)] // E_FAIL
    [InlineData(unchecked((int)0x80010108), false)] // RPC_E_DISCONNECTED
    [InlineData(unchecked((int)0x8004010F), false)] // MAPI_E_NOT_FOUND
    public void Guard_hresults(int hr, bool guard) => Assert.Equal(guard, GuardRules.IsGuardError(new COMException("x", hr)));

    [Fact]
    public void Unauthorized_and_wrapped_errors_are_guard()
    {
        Assert.True(GuardRules.IsGuardError(new UnauthorizedAccessException()));
        Assert.True(GuardRules.IsGuardError(new TargetInvocationException(new COMException("x", unchecked((int)0x80004004)))));
    }

    [Fact]
    public void Classification_by_error_and_time()
    {
        var abort = new COMException("Operation aborted", unchecked((int)0x80004004));
        Assert.Equal(GuardOutcome.Allowed, GuardRules.Classify(null, Fast));
        Assert.Equal(GuardOutcome.Prompted, GuardRules.Classify(null, Slow));
        Assert.Equal(GuardOutcome.Denied, GuardRules.Classify(abort, Fast));
        Assert.Equal(GuardOutcome.PromptDenied, GuardRules.Classify(abort, Slow));
        Assert.Equal(GuardOutcome.OtherError, GuardRules.Classify(new COMException("IRM", unchecked((int)0x80004005)), Slow));
    }

    [Theory]
    [InlineData(GuardOutcome.Allowed, OutlookStatus.Ready)]
    [InlineData(GuardOutcome.OtherError, OutlookStatus.Ready)]
    [InlineData(GuardOutcome.Prompted, OutlookStatus.GuardPrompting)]
    [InlineData(GuardOutcome.PromptDenied, OutlookStatus.GuardPrompting)]
    [InlineData(GuardOutcome.Denied, OutlookStatus.GuardDenied)]
    public void Status_for_outcome(GuardOutcome outcome, OutlookStatus status) => Assert.Equal(status, GuardRules.StatusFor(outcome));

    [Fact]
    public void Guard_statuses_still_sync_degraded()
    {
        Assert.True(OutlookStatus.GuardDenied.CanSync());
        Assert.True(OutlookStatus.GuardPrompting.CanSync());
        Assert.False(OutlookStatus.NewOutlookActive.CanSync());
        Assert.StartsWith("Your company's Outlook policy blocks", GuardRules.MessageFor(OutlookStatus.GuardDenied, policyConfirmed: true));
        Assert.Equal("Outlook access was declined. Choose Try again to allow it.", GuardRules.MessageFor(OutlookStatus.GuardDenied));
    }

    // PromptOOMAddressInformationAccess: 0 = prompt, 1 = auto-approve, 2 = auto-deny, 3 = prompt based on antivirus.
    [Theory]
    [InlineData(3, 0, false)]
    [InlineData(3, 1, false)]
    [InlineData(3, 2, true)]
    [InlineData(3, 3, false)]
    [InlineData(2, 2, false)]    // AdminSecurityMode not "Use Outlook Security Group Policy": the value doesn't apply
    [InlineData(null, 2, false)]
    [InlineData(3, null, false)] // unreadable: not certain
    public void Certain_auto_deny_only_for_group_policy_mode_and_value_2(int? mode, int? value, bool certain) =>
        Assert.Equal(certain, GuardRules.IsCertainAutoDeny(mode, value));
}

public class GuardGateTests
{
    private static readonly COMException Abort = new("Operation aborted", unchecked((int)0x80004004));
    private static readonly COMException AccessDenied = new("Access denied", unchecked((int)0x80070005));

    [Fact]
    public void Certain_auto_deny_policy_closes_gate_for_backoff_then_reopens()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock, autoDenyPolicy: () => true);
        Assert.False(gate.ReadFirst<string>(() => throw Abort, TimeSpan.Zero, out _));
        Assert.Equal(OutlookStatus.GuardDenied, gate.Status);

        var calls = 0;
        Assert.False(gate.ReadFirst(() => ++calls, TimeSpan.Zero, out _));
        Assert.False(gate.ReadMore(() => ++calls, out _));
        Assert.Equal(0, calls); // closed: guarded members not touched at all
        Assert.Equal(clock.Now + GuardGate.DefaultBackoff, gate.ClosedUntil);

        clock.Advance(GuardGate.DefaultBackoff - TimeSpan.FromSeconds(1));
        Assert.False(gate.IsOpen);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(gate.IsOpen);
        Assert.Equal(OutlookStatus.Ready, gate.Status);
        Assert.True(gate.ReadFirst(() => ++calls, TimeSpan.Zero, out var value));
        Assert.Equal(1, value);
    }

    [Fact]
    public void Quick_denial_shows_policy_wording_only_when_registry_confirms()
    {
        var userDeny = new GuardGate(new FakeClock());
        userDeny.ReadFirst<string>(() => throw Abort, TimeSpan.Zero, out _);
        Assert.Equal(GuardRules.DeclinedMessage, userDeny.Message);
        Assert.Equal(GuardRules.DeclinedMessage, userDeny.DenialMessage);

        var policy = new GuardGate(new FakeClock(), autoDenyPolicy: () => true);
        policy.ReadFirst<string>(() => throw Abort, TimeSpan.Zero, out _);
        Assert.Equal(GuardRules.DeniedMessage, policy.Message);
        Assert.Equal(GuardRules.DeniedMessage, policy.DenialMessage);
    }

    [Fact]
    public void Slow_later_read_is_not_tracked_as_a_stalled_prompt()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        TimeSpan? during = TimeSpan.MaxValue;
        Assert.True(gate.ReadMore(() => { clock.Advance(TimeSpan.FromSeconds(30)); during = gate.GuardedReadRunning; return 1; }, out _));
        Assert.Null(during); // a big body, not a prompt: the connection's timeout must not record Prompted
        Assert.Equal(OutlookStatus.Ready, gate.Status);
    }

    [Fact]
    public void Quick_denial_without_known_policy_stays_closed_until_reset()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock, autoDenyPolicy: () => throw new InvalidOperationException("registry unreadable"));
        Assert.False(gate.ReadFirst<string>(() => throw Abort, TimeSpan.Zero, out _)); // may have been a user's quick Deny
        Assert.Equal(OutlookStatus.GuardDenied, gate.Status);
        Assert.Equal(DateTimeOffset.MaxValue, gate.ClosedUntil);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.False(gate.IsOpen);
    }

    [Fact]
    public void Very_slow_baseline_is_inconclusive_and_records_nothing()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        Assert.False(gate.ReadFirst<string>(() => { clock.Advance(TimeSpan.FromSeconds(9)); throw Abort; }, TimeSpan.FromSeconds(6), out _));
        Assert.True(gate.ReadFirst(() => "a@example.com", TimeSpan.FromSeconds(6), out _));
        Assert.True(gate.IsOpen);
        Assert.Equal(GuardOutcome.Inconclusive, GuardRules.Classify(null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5)));
        Assert.Equal(GuardOutcome.OtherError, GuardRules.Classify(new COMException("x", unchecked((int)0x80004005)), default, TimeSpan.FromSeconds(9)));
    }

    [Fact]
    public void Running_guarded_read_is_visible_while_it_stalls()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        TimeSpan? during = null;
        gate.ReadFirst(() => { clock.Advance(TimeSpan.FromSeconds(3)); during = gate.GuardedReadRunning; return 1; }, TimeSpan.Zero, out _);
        Assert.Equal(TimeSpan.FromSeconds(3), during);
        Assert.Null(gate.GuardedReadRunning);
    }

    private static bool SlowRead(GuardGate gate, FakeClock clock) =>
        gate.ReadFirst(() => { clock.Advance(TimeSpan.FromSeconds(5)); return "a@example.com"; }, TimeSpan.Zero, out _);
    private static bool FastRead(GuardGate gate) => gate.ReadFirst(() => "a@example.com", TimeSpan.Zero, out _);

    [Fact]
    public void One_slow_read_is_a_suspicion_with_one_retry_and_a_fast_retry_reopens()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        Assert.True(gate.ReadFirst(() => { clock.Advance(TimeSpan.FromSeconds(5)); return "a@example.com"; }, TimeSpan.Zero, out var v));
        Assert.Equal("a@example.com", v);
        Assert.Equal(OutlookStatus.GuardPrompting, gate.Status); // closed at once: no more guarded reads this poll
        Assert.Equal(clock.Now + GuardGate.PromptRetry, gate.ClosedUntil);
        Assert.Equal("Outlook was slow to answer. Task will try again in about 15 minutes.", gate.Message);
        Assert.False(FastRead(gate));
        clock.Advance(GuardGate.PromptRetry);
        Assert.True(FastRead(gate)); // the retry: fast, so it was a stall
        Assert.Equal((OutlookStatus.Ready, "Connected to Outlook."), (gate.Status, gate.Message));
        Assert.True(gate.AllowedSeen);
        SlowRead(gate, clock); // a later stall is a first slow read again, not a confirmation
        Assert.Equal(clock.Now + GuardGate.PromptRetry, gate.ClosedUntil);
    }

    [Fact]
    public void Slow_retry_confirms_the_prompt_and_never_reopens_on_a_timer()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        SlowRead(gate, clock);
        clock.Advance(GuardGate.PromptRetry);
        SlowRead(gate, clock); // the one retry prompts again
        Assert.Equal(OutlookStatus.GuardPrompting, gate.Status);
        Assert.Equal(DateTimeOffset.MaxValue, gate.ClosedUntil);
        Assert.Equal(GuardRules.PromptingMessage, gate.Message);
        Assert.Contains("Trust Center", gate.Message);
        Assert.Contains("until you choose Try again", gate.Message);
        Assert.DoesNotContain("try again in", gate.Message); // no self-retry promise
        clock.Advance(TimeSpan.FromDays(2));
        Assert.False(gate.IsOpen);
        gate.Reset(); // Try again opens it at once, with a clean slate
        SlowRead(gate, clock);
        Assert.Equal(clock.Now + GuardGate.PromptRetry, gate.ClosedUntil);
    }

    [Fact]
    public void Read_still_running_when_the_owner_chose_try_again_cannot_close_the_gate_again()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        SlowRead(gate, clock);
        clock.Advance(GuardGate.PromptRetry);
        // The retry read stalls; the owner chooses Try again while it runs. Its old result must not count.
        Assert.True(gate.ReadFirst(() => { clock.Advance(TimeSpan.FromSeconds(5)); gate.Reset(); return "a@example.com"; }, TimeSpan.Zero, out _));
        Assert.True(gate.IsOpen);
        SlowRead(gate, clock); // and Suspect was not re-armed: this is a first slow read
        Assert.Equal(clock.Now + GuardGate.PromptRetry, gate.ClosedUntil);
    }

    [Fact]
    public void Suspicion_survives_a_long_gap_so_the_next_read_is_still_the_retry()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        SlowRead(gate, clock);                 // prompt 1
        clock.Advance(TimeSpan.FromHours(9));  // no reads: the laptop slept overnight
        Assert.True(gate.IsOpen);
        SlowRead(gate, clock);                 // prompt 2, on waking: the retry, so confirmed
        Assert.Equal(DateTimeOffset.MaxValue, gate.ClosedUntil);
        clock.Advance(TimeSpan.FromDays(2));
        Assert.False(gate.IsOpen);             // never a third unattended prompt
    }

    [Fact]
    public void Fast_read_after_a_long_gap_clears_the_suspicion()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        SlowRead(gate, clock);
        clock.Advance(TimeSpan.FromHours(9));
        Assert.True(gate.ReadFirst(() => "a@example.com", TimeSpan.Zero, out _)); // it was a stall
        SlowRead(gate, clock);
        Assert.Equal(clock.Now + GuardGate.PromptRetry, gate.ClosedUntil); // a first slow read again, not confirmed
    }

    [Fact]
    public void Denial_on_the_retry_is_confirmed_until_reset()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        SlowRead(gate, clock);
        clock.Advance(GuardGate.PromptRetry);
        Assert.False(gate.ReadFirst<string>(() => throw Abort, TimeSpan.Zero, out _));
        Assert.Equal((OutlookStatus.GuardDenied, GuardRules.DeclinedMessage), (gate.Status, gate.Message));
        Assert.Equal(DateTimeOffset.MaxValue, gate.ClosedUntil);
    }

    [Fact]
    public void Slow_denial_stays_closed_until_reset_not_on_a_timer()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        Assert.False(gate.ReadFirst<string>(() => { clock.Advance(TimeSpan.FromSeconds(5)); throw Abort; }, TimeSpan.Zero, out _));
        Assert.Equal(OutlookStatus.GuardPrompting, gate.Status); // a guard error is strong evidence on its own
        Assert.Equal(DateTimeOffset.MaxValue, gate.ClosedUntil);
        Assert.Equal(GuardRules.PromptingMessage, gate.Message); // it never retries, so the text must not say it will
        clock.Advance(TimeSpan.FromDays(2));
        Assert.False(gate.IsOpen);
        gate.Reset();
        Assert.True(gate.IsOpen);
    }

    [Fact]
    public void Slow_read_when_outlook_is_busy_is_not_a_prompt()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        var (_, baseline) = gate.Time(() => { clock.Advance(TimeSpan.FromSeconds(4)); return "Subject"; });
        Assert.True(gate.ReadFirst(() => { clock.Advance(TimeSpan.FromSeconds(5)); return "a@example.com"; }, baseline, out _));
        Assert.True(gate.IsOpen);
    }

    [Fact]
    public void Later_access_errors_fail_the_item_but_never_close_the_gate()
    {
        var gate = new GuardGate(new FakeClock());
        Assert.False(gate.ReadMore<string>(() => throw AccessDenied, out _));
        Assert.False(gate.ReadMore<string>(() => throw Abort, out _));
        Assert.True(gate.IsOpen);
        Assert.Throws<InvalidOperationException>(() => gate.ReadMore<int>(() => throw new InvalidOperationException(), out _));
    }

    [Fact]
    public void Non_guard_error_on_first_read_propagates_and_keeps_gate_open()
    {
        var gate = new GuardGate(new FakeClock());
        Assert.Throws<COMException>(() => gate.ReadFirst<int>(() => throw new COMException("IRM", unchecked((int)0x80004005)), TimeSpan.Zero, out _));
        Assert.True(gate.IsOpen);
    }

    [Fact]
    public void ReadFirst_rethrows_the_very_exception_and_records_nothing()
    {
        var gate = new GuardGate(new FakeClock());
        var irm = new COMException("IRM", unchecked((int)0x80004005));
        var thrown = Assert.Throws<COMException>(() => gate.ReadFirst<int>(() => throw irm, TimeSpan.Zero, out _));
        Assert.Same(irm, thrown);
        Assert.True(gate.IsOpen);
        Assert.True(gate.ReadFirst(() => 1, TimeSpan.Zero, out var v) && v == 1); // the next item is read as if nothing happened
    }

    [Fact]
    public void Measure_ignores_gate_and_never_throws()
    {
        var gate = new GuardGate(new FakeClock());
        gate.Record(GuardOutcome.Denied);
        var (outcome, _, _, error) = gate.Measure<int>(() => throw Abort);
        Assert.Equal(GuardOutcome.Denied, outcome);
        Assert.Same(Abort, error);
    }
}

/// <summary>Fake Outlook mail item. Guarded members throw what the test asks for.</summary>
internal sealed class FakeMail(Exception? senderError = null, Exception? bodyError = null, Action? onSender = null, bool restricted = false, Action? onBody = null, bool rightsManaged = false,
    string? onBehalfName = null, string? onBehalfSmtp = null, Exception? onBehalfNameError = null, Exception? onBehalfSmtpError = null,
    string senderName = "Alex Rivera", string senderSmtp = "alex@example.com", IReadOnlyList<RawRecipient>? recipients = null,
    string body = "Please send the numbers.", int bodyFormat = 2, Exception? bodyFormatError = null) : IMailItem
{
    /// <summary>Reads of BodyFormat (2 = HTML, Outlook's default); not part of <see cref="GuardedReads"/>.</summary>
    public int FormatReads { get; private set; }
    public int BodyFormat { get { FormatReads++; return bodyFormatError is null ? bodyFormat : throw bodyFormatError; } }
    /// <summary>Reads of the represented sender (name, address); not part of <see cref="GuardedReads"/>.</summary>
    public int NameReads { get; private set; }
    public int SmtpReads { get; private set; }
    public string? SentOnBehalfOfName { get { NameReads++; return onBehalfNameError is null ? onBehalfName : throw onBehalfNameError; } }
    public string? SentOnBehalfOfSmtp { get { SmtpReads++; return onBehalfSmtpError is null ? onBehalfSmtp : throw onBehalfSmtpError; } }
    public bool IsRestricted => restricted || rightsManaged;
    public bool IsRightsManaged => rightsManaged;
    public int GuardedReads { get; private set; }
    public string EntryId => "entry-7";
    public string? Subject => "Quarterly numbers";
    public DateTime ReceivedLocal => new(2026, 12, 10, 8, 0, 0);
    public object? DeliveryTimeProperty => null;
    public string? ConversationId => "conv-7";
    public string? SenderEmailAddress
    {
        get { GuardedReads++; onSender?.Invoke(); return senderError is null ? senderSmtp : throw senderError; }
    }
    public RawMail ReadRest(RawMail unguarded, string? senderAddress)
    {
        GuardedReads++;
        onBody?.Invoke();
        if (bodyError is not null) throw bodyError; // e.g. Body on IRM / "Do Not Forward" mail
        return unguarded with { Degraded = false, SenderName = senderName, SenderSmtp = senderAddress, Recipients = recipients ?? [], Body = body };
    }
}

public class GuardedMailReaderTests
{
    private static RawMail Read(IMailItem item, GuardGate gate) =>
        GuardedMailReader.Read(item, gate, MailMapperTests.Plus10, _ => false);

    [Fact]
    public void Full_read_when_guard_allows()
    {
        var gate = new GuardGate(new FakeClock());
        var m = Read(new FakeMail(), gate);
        Assert.False(m.Degraded);
        Assert.Equal(("Alex Rivera", "alex@example.com", "Please send the numbers."), (m.SenderName, m.SenderSmtp, m.Body));
    }

    [Fact]
    public void Access_denied_on_body_only_degrades_that_item_and_keeps_status_ready()
    {
        var gate = new GuardGate(new FakeClock());
        var irm = Read(new FakeMail(bodyError: new COMException("Access denied", unchecked((int)0x80070005))), gate);
        Assert.True(irm.Degraded);
        Assert.Equal((RawMail.UnknownSender, "Quarterly numbers"), (irm.SenderName, irm.Subject));
        Assert.True(gate.IsOpen);
        Assert.Equal(OutlookStatus.Ready, gate.Status);
        Assert.False(Read(new FakeMail(), gate).Degraded); // the next mail is read in full
    }

    [Fact]
    public void Access_denied_on_sender_of_rights_protected_mail_never_closes_the_gate()
    {
        var gate = new GuardGate(new FakeClock());
        Read(new FakeMail(), gate); // a normal item's read was Allowed
        var irm = new FakeMail(senderError: new COMException("Access denied", unchecked((int)0x80070005)), restricted: true);
        Assert.True(Read(irm, gate).Degraded);
        Assert.Equal(OutlookStatus.Ready, gate.Status);
        Assert.True(GuardRules.IsRestrictedItem(1, "IPM.Note"));                        // Do Not Forward
        Assert.True(GuardRules.IsRestrictedItem(0, "IPM.Note.SMIME"));
        Assert.False(GuardRules.IsRestrictedItem(0, "IPM.Note"));
    }

    [Fact]
    public void Restricted_items_get_no_guarded_reads_until_a_normal_read_was_allowed()
    {
        var gate = new GuardGate(new FakeClock());
        var smime = new FakeMail(restricted: true);
        Assert.True(Read(smime, gate).Degraded); // start of a sync: no prompt per S/MIME item
        Assert.Equal(0, smime.GuardedReads);
        Assert.Equal(OutlookStatus.Ready, gate.Status);

        Assert.False(Read(new FakeMail(), gate).Degraded); // normal item: Allowed
        var later = new FakeMail(restricted: true);
        Assert.False(Read(later, gate).Degraded);
        Assert.Equal(2, later.GuardedReads);

        gate.Reset(); // a new gate state needs a new Allowed read
        var afterReset = new FakeMail(restricted: true);
        Read(afterReset, gate);
        Assert.Equal(0, afterReset.GuardedReads);
    }

    [Fact]
    public void Restricted_items_stay_subject_only_after_a_denial()
    {
        var gate = new GuardGate(new FakeClock());
        Read(new FakeMail(senderError: new COMException("Operation aborted", unchecked((int)0x80004004))), gate);
        var irm = new FakeMail(restricted: true);
        Assert.True(Read(irm, gate).Degraded);
        Assert.Equal(0, irm.GuardedReads); // the Deny is honoured, not bypassed through restricted items
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Slow_read_of_restricted_item_records_prompted(bool denied)
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        Read(new FakeMail(), gate);
        var irm = new FakeMail(restricted: true, onSender: () => clock.Advance(TimeSpan.FromSeconds(6)),
            senderError: denied ? new COMException("Operation aborted", unchecked((int)0x80004004)) : null);
        Assert.True(Read(irm, gate).Degraded);
        Assert.Equal(OutlookStatus.GuardPrompting, gate.Status);
        // A slow denial is a guard error: confirmed at once. A slow success may be a stall: one retry.
        Assert.Equal(denied ? DateTimeOffset.MaxValue : clock.Now + GuardGate.PromptRetry, gate.ClosedUntil);
        var next = new FakeMail(restricted: true);
        Read(next, gate);
        Assert.Equal(0, next.GuardedReads);
    }

    [Fact]
    public void Slow_read_of_rights_managed_item_is_unreadable_not_a_prompt()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        Read(new FakeMail(), gate); // a normal item's read was Allowed
        TimeSpan? during = null;
        var irm = new FakeMail(rightsManaged: true, onSender: () => { clock.Advance(TimeSpan.FromSeconds(6)); during = gate.GuardedReadRunning; });
        var m = Read(irm, gate); // slow license fetch that completes
        Assert.True(m.Degraded);
        Assert.Equal("Quarterly numbers", m.Subject);
        Assert.Equal(1, irm.GuardedReads);        // no body read after a slow sender read
        Assert.Equal(TimeSpan.FromSeconds(6), during); // still tracked, so a real prompt stalls visibly
        Assert.Equal(OutlookStatus.Ready, gate.Status);
        Assert.True(gate.AllowedSeen);
        Assert.False(Read(new FakeMail(rightsManaged: true), gate).Degraded); // a fast IRM read is full
        Assert.False(Read(new FakeMail(), gate).Degraded);
    }

    [Fact]
    public void Slow_denial_on_rights_managed_item_still_records_prompted()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        Read(new FakeMail(), gate);
        var irm = new FakeMail(rightsManaged: true, onSender: () => clock.Advance(TimeSpan.FromSeconds(6)),
            senderError: new COMException("Operation aborted", unchecked((int)0x80004004)));
        Assert.True(Read(irm, gate).Degraded);
        Assert.Equal(OutlookStatus.GuardPrompting, gate.Status);
    }

    [Fact]
    public void Rights_managed_is_permission_or_rpmsg_but_not_smime()
    {
        Assert.True(GuardRules.IsRightsManaged(2, "IPM.Note"));
        Assert.True(GuardRules.IsRightsManaged(0, "IPM.Note.rpmsg.Microsoft.Voicemail.UM"));
        Assert.False(GuardRules.IsRightsManaged(0, "IPM.Note.SMIME"));
        Assert.False(GuardRules.IsRightsManaged(0, "IPM.Note"));
    }

    [Fact]
    public void Slow_body_read_is_not_a_prompt()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        var big = new FakeMail(onBody: () => clock.Advance(TimeSpan.FromSeconds(20)));
        Assert.False(Read(big, gate).Degraded);
        Assert.Equal(OutlookStatus.Ready, gate.Status);
    }

    [Fact]
    public void Guard_denial_degrades_and_stops_guarded_reads_for_the_rest_of_the_run()
    {
        var gate = new GuardGate(new FakeClock());
        var first = new FakeMail(senderError: new COMException("Operation aborted", unchecked((int)0x80004004)));
        Assert.True(Read(first, gate).Degraded);
        var second = new FakeMail();
        var m = Read(second, gate);
        Assert.True(m.Degraded);
        Assert.Equal(0, second.GuardedReads);
        Assert.Equal(OutlookStatus.GuardDenied, gate.Status);
    }

    [Fact]
    public void Slow_first_read_means_no_more_guarded_reads_in_that_poll()
    {
        var clock = new FakeClock();
        var gate = new GuardGate(clock);
        var first = new FakeMail(onSender: () => clock.Advance(TimeSpan.FromSeconds(6)));
        Assert.True(Read(first, gate).Degraded); // sender read, but the rest is not attempted
        Assert.Equal(1, first.GuardedReads); // no ReadRest: sender name, recipients and body could each prompt
        var rest = new[] { new FakeMail(), new FakeMail(restricted: true), new FakeMail(rightsManaged: true) };
        foreach (var mail in rest) Assert.True(Read(mail, gate).Degraded);
        Assert.Equal(0, rest.Sum(m => m.GuardedReads));
        Assert.Equal((OutlookStatus.GuardPrompting, GuardRules.SlowMessage), (gate.Status, gate.Message));
    }
}

public class DegradedAndConnectionTests
{
    [Fact]
    public void Unguarded_mail_maps_with_unknown_sender_and_empty_body()
    {
        var raw = RawMail.Unguarded("entry-9", "Budget sign-off", new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.FromHours(10)), "conv-9");
        var m = MailMapper.Map(raw, MailMapperTests.Plus10);
        Assert.Equal(("entry-9", SourceKind.Email, "Unknown sender", null, "Budget sign-off", "", "conv-9"),
            (m.SourceId, m.Kind, m.From, m.FromAddress, m.Subject, m.Body, m.ConversationId));
        Assert.Empty(m.To);
        Assert.Empty(m.Cc);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.FromHours(10)), m.ReceivedAt);
    }

    [Fact]
    public void Busy_outlook_is_not_a_prompt() =>
        Assert.Equal(GuardOutcome.Allowed, GuardRules.Classify(null, TimeSpan.FromSeconds(5), baseline: TimeSpan.FromSeconds(4)));

    [Fact]
    public void Unguarded_mail_with_null_subject() => Assert.Equal("", RawMail.Unguarded("e", null, default, null).Subject);

    [Theory]
    [InlineData(true, true, true, true, false, null)]                                 // classic running wins
    [InlineData(true, false, true, false, false, OutlookStatus.NotRunning)]          // background olk.exe only
    [InlineData(true, false, true, false, true, null)]                               // ... and launch classic
    [InlineData(true, false, false, true, true, OutlookStatus.NewOutlookActive)]     // owner switched: don't launch
    [InlineData(false, false, true, false, false, OutlookStatus.NewOutlookActive)]   // only the new Outlook installed
    [InlineData(false, false, false, false, false, OutlookStatus.NotInstalled)]
    [InlineData(true, false, false, false, false, OutlookStatus.NotRunning)]
    public void Before_attach(bool installed, bool classic, bool olk, bool selected, bool launch, OutlookStatus? expected)
    {
        var result = ConnectionRules.BeforeAttach(installed, classic, olk, selected, launch);
        Assert.Equal(expected, result?.Status);
        if (expected == OutlookStatus.NewOutlookActive) Assert.Contains("Turn off 'New Outlook'", result!.Value.Message);
    }
}

public class PartialReadTests
{
    private static readonly DateTimeOffset Since = new(2026, 12, 10, 8, 0, 0, TimeSpan.FromHours(10));

    private static RawMail Mail(string id, int minute) => RawMail.Unguarded(id, id, new DateTimeOffset(2026, 12, 10, 8, minute, 0, TimeSpan.FromHours(10)), null);

    [Fact]
    public void Budget_is_spent_after_its_limit()
    {
        var clock = new FakeClock();
        var budget = new ReadBudget(TimeSpan.FromMinutes(5), clock);
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.False(budget.Spent);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(budget.Spent);
    }

    [Fact]
    public void Full_read_returns_inbox_after_since_and_flagged_oldest_first()
    {
        var inbox = new FolderRead([Mail("old", 0), Mail("a", 5), Mail("b", 10)], false);
        var got = MailMerge.Select(inbox, [Mail("flag", 30), Mail("a", 5)], Since, MailMapperTests.Plus10, 500);
        Assert.Equal(["a", "b", "flag"], got.Select(m => m.SourceId));
    }

    [Fact]
    public void Partial_inbox_returns_only_mail_older_than_the_last_item_read()
    {
        // Timed out after reading up to 08:10; mail at 08:10 may be unread, so it and newer flagged mail wait.
        var inbox = new FolderRead([Mail("a", 5), Mail("b", 10)], true);
        var got = MailMerge.Select(inbox, [Mail("flag-old", 2), Mail("flag-new", 30)], Since, MailMapperTests.Plus10, 500);
        Assert.Equal(["flag-old", "a"], got.Select(m => m.SourceId));
        // A watermark at the newest returned mail never passes Inbox mail that wasn't read.
        Assert.True(got.Max(m => m.ReceivedAt) < new DateTimeOffset(2026, 12, 10, 8, 10, 0, TimeSpan.FromHours(10)));
    }

    [Fact]
    public void Partial_inbox_with_nothing_read_returns_nothing_newer_than_since()
    {
        var got = MailMerge.Select(new FolderRead([], true), [Mail("flag-new", 30)], Since, MailMapperTests.Plus10, 500);
        Assert.Empty(got);
    }

    [Fact]
    public void Read_cap_with_mail_left_is_partial_so_the_watermark_cannot_pass_unread_mail()
    {
        // Inbox mail at 08:01..08:05, cap 3: 08:04 and 08:05 are unread. Flagged mail at 08:30 must wait, or the
        // caller's watermark (newest returned) would move to 08:30 and skip them.
        var items = Enumerable.Range(1, 5).Select(m => Mail($"m{m}", m)).ToList();
        var inbox = FolderScan.Run(items, m => m, m => m.ReceivedAt, 3, 1000, new ReadBudget(TimeSpan.FromMinutes(5)), [],
            _ => false, _ => { }, CancellationToken.None);
        Assert.True(inbox.Partial && inbox.Capped);
        var got = MailMerge.Select(inbox, [Mail("flag-new", 30)], Since, MailMapperTests.Plus10, 3);
        Assert.Equal(["m1", "m2"], got.Select(m => m.SourceId)); // 08:03 waits too: more mail may share its time

        var exact = FolderScan.Run(items.Take(3).ToList(), m => m, m => m.ReceivedAt, 3, 1000, new ReadBudget(TimeSpan.FromMinutes(5)), [],
            _ => false, _ => { }, CancellationToken.None);
        Assert.False(exact.Partial || exact.Capped); // exactly the cap and nothing left: a complete read
        // The source reports a capped Inbox read as not complete (ReadComplete false), a complete one as complete,
        // and a flagged read that only hit its by-design cap doesn't make it partial.
        var cappedFlags = new FolderRead([], true, null, Capped: true);
        Assert.True(MailMerge.IsPartial(inbox, new FolderRead([], false)));
        Assert.False(MailMerge.IsPartial(exact, cappedFlags));
        Assert.True(MailMerge.IsPartial(exact, new FolderRead([], true)));
    }

    [Fact]
    public async Task Capped_read_that_cannot_move_the_watermark_is_read_again_with_a_bigger_cap()
    {
        // 700 mails in the minute after since (same ReceivedTime), then one later mail. Cap 500 reads only that
        // minute, nothing can be returned, and the next poll would read the same 500 again, forever.
        var items = Enumerable.Range(0, 700).Select(i => Mail($"burst{i}", 1)).Append(Mail("later", 9)).ToList();
        var caps = new List<int>();
        Task<FolderRead> Read(int cap)
        {
            caps.Add(cap);
            return Task.FromResult(FolderScan.Run(items, m => m, m => m.ReceivedAt, cap, FolderScan.MaxExamined(cap),
                new ReadBudget(TimeSpan.FromMinutes(5)), [], _ => false, _ => { }, CancellationToken.None));
        }
        Assert.True(MailMerge.Stuck(await Read(500), Since, MailMapperTests.Plus10));
        caps.Clear();
        var (inbox, used, _) = await MailMerge.ReadAdvancingAsync(Read, Since, MailMapperTests.Plus10, 500);
        Assert.Equal([500, 1000], caps);
        Assert.Equal(1000, used);
        Assert.Equal(701, MailMerge.Select(inbox, [], Since, MailMapperTests.Plus10, used).Count); // all of it: the watermark moves

        // Never past the examined cap (5,000 for 500): 6,000 in one minute stays the documented limit.
        var huge = Enumerable.Range(0, 6000).Select(i => Mail($"h{i}", 1)).ToList();
        caps.Clear();
        var (stuck, cap, gaveUp) = await MailMerge.ReadAdvancingAsync(c => { caps.Add(c); return Task.FromResult(new FolderRead(huge.Take(c).ToList(), true, huge[0].ReceivedAt, true)); }, Since, MailMapperTests.Plus10, 500);
        Assert.Equal([500, 1000, 2000, 4000, 5000], caps);
        // Giving up: all that was read is returned, so the watermark moves past that minute instead of re-reading it every poll.
        Assert.True(gaveUp);
        Assert.Equal(5000, MailMerge.Select(stuck, [], Since, MailMapperTests.Plus10, cap).Count);
        // But the source's read is partial (ReadComplete false): the rest of that minute was never read, so the
        // pipeline must not count a miss on it. The note says so, with counts.
        var noFlags = new FolderRead([], false);
        Assert.True(MailMerge.IsPartial(stuck, noFlags, gaveUp));
        Assert.False(MailMerge.IsPartial(stuck, noFlags)); // only the give-up makes it so
        Assert.Equal("Outlook read: over 5000 mails arrived in one minute; 5000 were read and the rest of that minute is skipped.",
            MailMerge.PartialNote(stuck, noFlags, gaveUp, cap, 5000, TimeSpan.FromMinutes(5)));
        Assert.Null(MailMerge.PartialNote(noFlags, noFlags, false, 500, 0, TimeSpan.FromMinutes(5)));
        // The flagged read ran out of time in the same read: both are said.
        Assert.Equal("Outlook read: over 5000 mails arrived in one minute; 5000 were read and the rest of that minute is skipped. "
            + "Outlook read stopped after 5 minutes (flagged mail): returned 5000 of 5000 Inbox and 2 flagged items read; the rest comes in the next sync.",
            MailMerge.PartialNote(stuck, new FolderRead(huge.Take(2).ToList(), true), gaveUp, cap, 5000, TimeSpan.FromMinutes(5)));
        Assert.Equal("Outlook read stopped at 500 items (Inbox): returned 3 of 500 Inbox and 2 flagged items read; the rest comes in the next sync.",
            MailMerge.PartialNote(new FolderRead(huge.Take(500).ToList(), true, null, true), new FolderRead(huge.Take(2).ToList(), false), false, 500, 3, TimeSpan.FromMinutes(5)));
        var cursor = new ReadCursor();
        cursor.SkipPast(Since, stuck);
        Assert.Equal(Since.AddMinutes(2), cursor.FilterFrom(Since)); // mail is at since + 1 minute: the next read starts after it
    }

    [Fact]
    public void Urgent_work_between_items_is_not_charged_to_the_read_budget()
    {
        var clock = new FakeClock();
        var items = Enumerable.Range(1, 4).Select(m => Mail($"m{m}", m)).ToList();
        // A nested calendar read of 3 minutes before each item: 12 minutes in all, against a 5 minute budget.
        var read = FolderScan.Run(items, m => { clock.Advance(TimeSpan.FromMinutes(1)); return m; }, m => m.ReceivedAt, 10, 100,
            new ReadBudget(TimeSpan.FromMinutes(5), clock), [], _ => false, _ => { }, CancellationToken.None, () => clock.Advance(TimeSpan.FromMinutes(3)));
        Assert.False(read.Partial);
        Assert.Equal(4, read.Items.Count);
    }
}
