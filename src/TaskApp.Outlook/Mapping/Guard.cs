using System.Reflection;
using System.Runtime.ExceptionServices;
using TaskApp.Core;

namespace TaskApp.Outlook.Mapping;

// Outlook's Object Model Guard and how the sources stay usable when a company policy blocks or prompts on it. COM-free
// (no Outlook types), so it is unit-tested on Mac.
//
// GUARDED members (reading them may show the "A program is trying to access e-mail address information" prompt, or
// fail with E_ABORT / E_ACCESSDENIED when policy is "Automatically deny"). The sources read these only through
// GuardGate.TryRead:
//   MailItem:        SenderEmailAddress, SenderName, Sender, Body, HTMLBody, RTFBody, Recipients (and Count), To, CC,
//                    BCC, ReplyRecipients, ReplyRecipientNames, SentOnBehalfOfName, ReceivedByName
//   AppointmentItem: Organizer, Recipients (and Count), RequiredAttendees, OptionalAttendees, Body
//   Recipient / AddressEntry: Address, Name, AddressEntry, GetExchangeUser(), GetExchangeDistributionList()
//   PropertyAccessor reads of address properties (PR_SENDER_SMTP_ADDRESS, PR_SMTP_ADDRESS,
//                    PR_SENT_REPRESENTING_SMTP_ADDRESS / _EMAIL_ADDRESS, ...)
// Only the FIRST guarded read of an item (MailItem.SenderEmailAddress, AppointmentItem.Organizer) decides about the
// guard (GuardGate.ReadFirst). Later guarded reads (GuardGate.ReadMore) fail per item without closing the gate:
// Outlook also returns E_ACCESSDENIED for IRM / "Do Not Forward" / sensitivity-labelled mail and for shared mailboxes
// without permission, and one such item must not switch the whole app to degraded mode.
// PropertyAccessor ITSELF is on Microsoft's protected list for MailItem, so even a harmless property read through it
// (PR_MESSAGE_DELIVERY_TIME, the UTC delivery time) is guarded. It is read only for a mail whose own guarded reads just
// succeeded (so its timed sender read came first) while AllowedSeen is true; every other item (degraded mail, meeting
// requests, reports, unreadable ones) uses ReceivedTime (unguarded). So it adds no untimed prompt to a poll.
// UNGUARDED members (always read, also in degraded mode): Class, EntryID, Subject, ReceivedTime, ConversationID,
// Start, End, IsRecurring, AllDayEvent, MeetingStatus, ResponseStatus, BusyStatus. UnRead maps to AlreadyRead for
// received mail. FlagStatus, Importance and Categories are unguarded but unmapped. BodyFormat isn't guarded either, but Sent Items
// reads it through GuardGate.ReadMore like the body it describes (GuardedMailReader.ReadSent). Namespace, folders, Items, Restrict and
// GetFirst/GetNext are unguarded.

/// <summary>What one guarded read told us about the Object Model Guard.</summary>
public enum GuardOutcome
{
    /// <summary>Read quickly: no guard in the way.</summary>
    Allowed,
    /// <summary>
    /// Read succeeded but slowly: Outlook may have shown a security prompt that the user allowed, or its UI just stalled
    /// for a moment. Weak evidence on its own: <see cref="GuardGate"/> pauses guarded reads and tests once more.
    /// </summary>
    Prompted,
    /// <summary>Failed with a guard error after a long wait: a prompt was shown and the user denied it.</summary>
    PromptDenied,
    /// <summary>
    /// Failed with a guard error at once: policy "Automatically deny", or a prompt the user denied quickly (Outlook
    /// enables Deny at once). Only a readable auto-deny policy tells the two apart.
    /// </summary>
    Denied,
    /// <summary>Failed for a reason unrelated to the guard (IRM, corrupt item). Says nothing about the guard.</summary>
    OtherError,
    /// <summary>Outlook itself was too slow (unguarded baseline over <see cref="GuardRules.BusyBaseline"/>) to judge.</summary>
    Inconclusive,
}

public static class GuardRules
{
    /// <summary>
    /// A guarded read this much slower than the unguarded read just before it is taken as "a prompt was on screen".
    /// Normal reads take milliseconds; comparing with an unguarded read keeps a busy Outlook from looking like a prompt.
    /// </summary>
    public static readonly TimeSpan PromptThreshold = TimeSpan.FromSeconds(2);

    /// <summary>An unguarded baseline read this slow means Outlook is too busy to tell a prompt from a slow read.</summary>
    public static readonly TimeSpan BusyBaseline = TimeSpan.FromSeconds(5);

    // OlPermission: olUnrestricted = 0; olDoNotForward / olPermissionTemplate restrict the item (IRM).
    /// <summary>
    /// Rights-protected (IRM, "Do Not Forward", sensitivity label) or signed/encrypted mail, from unguarded members.
    /// Access errors on these items are about the item, so they never count as the guard.
    /// </summary>
    public static bool IsRestrictedItem(int permission, string? messageClass) =>
        permission != 0 || (messageClass ?? "").Contains("SMIME", StringComparison.OrdinalIgnoreCase)
        || (messageClass ?? "").Contains("rpmsg", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Rights-managed (IRM, "Do Not Forward", sensitivity label with protection): reading it may first fetch a license
    /// from the rights server, which can take as long as a prompt. So a slow read of one is never taken as the guard.
    /// </summary>
    public static bool IsRightsManaged(int permission, string? messageClass) =>
        permission != 0 || (messageClass ?? "").Contains("rpmsg", StringComparison.OrdinalIgnoreCase);

    // Office policy (ADMX outlk16, "Configure Outlook object model prompt when reading address information"), values of
    // PromptOOMAddressInformationAccess: 0 = prompt user, 1 = automatically approve, 2 = automatically deny,
    // 3 = prompt user based on computer security (antivirus). It applies only when AdminSecurityMode is 3 ("Use Outlook
    // Security Group Policy"). The connection reads HKCU\Software\Policies\Microsoft\Office\16.0\Outlook\Security
    // only; Cloud Policy and HKLM aren't read, which is safe because a missing value means "not certain".
    public const int AdminSecurityModeGroupPolicy = 3, PromptOomAutoDeny = 2;

    /// <summary>
    /// True only when the policy values certainly mean "Automatically deny" (no prompt can appear): AdminSecurityMode 3
    /// and PromptOOMAddressInformationAccess 2. Missing or other values are not certain.
    /// </summary>
    public static bool IsCertainAutoDeny(int? adminSecurityMode, int? promptOomAddressInformationAccess) =>
        adminSecurityMode == AdminSecurityModeGroupPolicy && promptOomAddressInformationAccess == PromptOomAutoDeny;

    private const int EAccessDenied = unchecked((int)0x80070005), EAbort = unchecked((int)0x80004004);

    public static bool IsGuardHResult(int hr) => hr is EAccessDenied or EAbort;

    /// <summary>True for guard refusals (E_ABORT, E_ACCESSDENIED), also when wrapped by late binding.</summary>
    public static bool IsGuardError(Exception e)
    {
        while (e is TargetInvocationException { InnerException: { } inner }) e = inner;
        return e is UnauthorizedAccessException || IsGuardHResult(e.HResult);
    }

    /// <param name="baseline">How long an unguarded read of the same item took just before (Outlook's current speed).</param>
    public static GuardOutcome Classify(Exception? error, TimeSpan elapsed, TimeSpan baseline = default)
    {
        if (error is not null && !IsGuardError(error)) return GuardOutcome.OtherError;
        if (baseline >= BusyBaseline) return GuardOutcome.Inconclusive;
        var slow = elapsed - baseline >= PromptThreshold;
        if (error is null) return slow ? GuardOutcome.Prompted : GuardOutcome.Allowed;
        if (!IsGuardError(error)) return GuardOutcome.OtherError;
        return slow ? GuardOutcome.PromptDenied : GuardOutcome.Denied;
    }

    public static OutlookStatus StatusFor(GuardOutcome outcome) => outcome switch
    {
        GuardOutcome.Prompted or GuardOutcome.PromptDenied => OutlookStatus.GuardPrompting,
        GuardOutcome.Denied => OutlookStatus.GuardDenied,
        _ => OutlookStatus.Ready,
    };

    public const string DeniedMessage =
        "Your company's Outlook policy blocks other programs from reading sender details. Task will still use subjects and "
        + "times, but not senders, recipients or message text. In Outlook, File > Options > Trust Center > Trust Center "
        + "Settings > Programmatic Access shows the setting; if it is locked or says antivirus is invalid, ask IT.";

    /// <summary>A denial the registry doesn't confirm as policy: most likely the user chose Deny on the prompt.</summary>
    public const string DeclinedMessage = "Outlook access was declined. Choose Try again to allow it.";

    /// <summary>Confirmed (slow again on the retry, or a slow denial): stays until Try again, so no retry is promised.</summary>
    public const string PromptingMessage =
        "Outlook asks for permission each time another program reads sender details. So the prompt doesn't keep coming "
        + "back, Task is using subjects and times only until you choose Try again. In Outlook, File > Options > Trust Center > "
        + "Trust Center Settings > Programmatic Access shows the setting; if it is locked or says antivirus is invalid, ask IT.";

    /// <summary>Suspect (one slow read): Outlook may just have been busy, so no blame and one automatic retry.</summary>
    public const string SlowMessage = "Outlook was slow to answer. Task will try again in about 15 minutes.";

    /// <summary>A guarded read is stuck right now; nothing is known yet about why.</summary>
    public const string StalledMessage =
        "Outlook isn't answering. It may be busy or showing a dialog, for example asking for permission.";

    /// <param name="policyConfirmed">The registry confirms an auto-deny policy; only then is policy wording shown.</param>
    /// <param name="suspect">Only one slow read so far (a retry is scheduled): no Trust Center wording.</param>
    public static string MessageFor(OutlookStatus status, bool policyConfirmed = false, bool suspect = false) => status switch
    {
        OutlookStatus.GuardDenied => policyConfirmed ? DeniedMessage : DeclinedMessage,
        OutlookStatus.GuardPrompting => suspect ? SlowMessage : PromptingMessage,
        _ => "Connected to Outlook.",
    };
}

/// <summary>
/// Decides whether guarded members may be touched, shared by the connection check, mail and calendar. Thread-safe.
/// States: Open, Suspect (one slow read), then Prompting (confirmed) or Denied.
/// <list type="bullet">
/// <item>Confirmed (any guard error, or a second slow read): closed until <see cref="Reset"/> ("Try again", wired by
/// the app), never reopened on a timer: Outlook's "Allow" only lasts its own 1-10 minute window, a quick Deny looks
/// like a policy denial, and a timer would bring the prompt back. Only when <paramref name="autoDenyPolicy"/> says
/// the policy is certainly "Automatically deny" (no prompt possible) does a denial reopen after <see cref="Backoff"/>.</item>
/// <item>Suspect: a slow successful read (<see cref="GuardOutcome.Prompted"/>) is only timing, and a brief Outlook
/// stall looks the same. The gate closes at once (no more guarded members in this poll, so at most one prompt) and
/// reopens ONCE after <see cref="PromptRetry"/>, longer than Outlook's Allow window so the next first read is a clean
/// test: fast means it was a stall (Open again), slow means a prompt (confirmed). Unattended prompts are capped at
/// two: the suspicion never expires by itself, so the first read after a long gap (the laptop slept, Outlook was
/// closed) is still the retry. Only a fast read, <see cref="Reset"/> or an app restart clears it.</item>
/// </list>
/// Recorded in docs/PLAN.md (Sources, "Outlook guard"). Changed 2026-12-10 (PR 34): the Suspect state and its one retry are new. Before, one slow read was final until
/// Try again, so a few seconds of Outlook stalling degraded the app for the rest of the session.
/// Changed 2026-12-10 (PR 34 follow-up): the suspicion no longer expires after an hour, which allowed a third prompt.
/// The state is in memory, so an app restart tries once again.
/// </summary>
public sealed class GuardGate(TimeProvider? clock = null, TimeSpan? backoff = null, Func<bool>? autoDenyPolicy = null)
{
    private long _guardedReadStart; // clock timestamp of the first guarded read in progress, 0 when none
    private bool _allowedSeen;      // a normal item's first guarded read was Allowed since the gate last changed state

    /// <summary>
    /// How long the FIRST guarded read of an item now in progress has been running (null when none): a stall there means
    /// a prompt. Later reads (<see cref="ReadMore{T}"/>, e.g. a big body) are not tracked, so their slowness never counts.
    /// </summary>
    public TimeSpan? GuardedReadRunning
    {
        get { var t = Interlocked.Read(ref _guardedReadStart); return t == 0 ? null : _clock.GetElapsedTime(t); }
    }

    public static readonly TimeSpan DefaultBackoff = TimeSpan.FromHours(1);
    /// <summary>The one automatic retry after a single slow read; longer than Outlook's longest "Allow" (10 minutes).</summary>
    public static readonly TimeSpan PromptRetry = TimeSpan.FromMinutes(15);

    /// <summary>Changes on <see cref="Reset"/>. Take it before a read and give it to Record, so a read still running
    /// when the owner chose Try again can't close the gate again with its old result.</summary>
    public int Generation { get { lock (_lock) return _generation; } }
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _lock = new();
    private (GuardOutcome Outcome, DateTimeOffset Until, bool Policy)? _problem;
    private bool _suspect;              // one slow read seen; the next first read decides, however much later
    private int _generation;            // bumped by Reset: results of reads started before it are ignored

    public TimeSpan Backoff { get; } = backoff ?? DefaultBackoff;

    /// <summary>True when guarded members may be read.</summary>
    public bool IsOpen => Problem is null;

    /// <summary><see cref="OutlookStatus.Ready"/> while open, else why it is closed.</summary>
    public OutlookStatus Status => Problem is { } p ? GuardRules.StatusFor(p) : OutlookStatus.Ready;

    /// <summary>When the gate reopens by itself; <see cref="DateTimeOffset.MaxValue"/> means only on <see cref="Reset"/> (confirmed).</summary>
    public DateTimeOffset? ClosedUntil { get { lock (_lock) return Problem is null ? null : _problem?.Until; } }

    /// <summary>The message for <see cref="Status"/>; policy wording only when the registry confirmed auto-deny.</summary>
    public string Message
    {
        get { var status = Status; lock (_lock) return GuardRules.MessageFor(status, _problem?.Policy == true, _problem?.Until != DateTimeOffset.MaxValue); }
    }

    /// <summary>Message for a guard refusal seen outside the gate (policy wording only when the registry confirms it).</summary>
    public string DenialMessage => GuardRules.MessageFor(OutlookStatus.GuardDenied, CertainAutoDeny());

    private GuardOutcome? Problem
    {
        get
        {
            lock (_lock)
            {
                if (_problem is { } p && _clock.GetUtcNow() >= p.Until) _problem = null;
                return _problem?.Outcome;
            }
        }
    }

    /// <param name="generation">The <see cref="Generation"/> taken before the read; a result from before a Reset is ignored.</param>
    public void Record(GuardOutcome outcome, int? generation = null)
    {
        if (outcome is GuardOutcome.OtherError or GuardOutcome.Inconclusive) return;
        var now = _clock.GetUtcNow();
        var policy = outcome == GuardOutcome.Denied && CertainAutoDeny();
        lock (_lock)
        {
            if (generation is { } g && g != _generation) return;
            var closed = _problem is { } p && now < p.Until;
            if (outcome == GuardOutcome.Allowed)
            {
                if (!closed) _suspect = false; // the retry read was fast: it was a stall
                return;
            }
            if (outcome == GuardOutcome.Prompted)
            {
                if (closed) return; // a read that was in flight when the gate closed
                // First slow read: Suspect, one retry. Slow again on the retry: confirmed, until Try again.
                _problem = (outcome, _suspect ? DateTimeOffset.MaxValue : now + PromptRetry, false);
                (_suspect, _allowedSeen) = (true, false);
                return;
            }
            _problem = (outcome, policy ? now + Backoff : DateTimeOffset.MaxValue, policy);
            _allowedSeen = false;
        }
    }

    /// <summary>
    /// <see cref="Record"/> for the first guarded read of a normal (unrestricted) item; an Allowed one also sets
    /// <see cref="AllowedSeen"/>.
    /// </summary>
    public void RecordFirst(GuardOutcome outcome, int? generation = null)
    {
        Record(outcome, generation);
        if (outcome == GuardOutcome.Allowed) lock (_lock) if (generation is null || generation == _generation) _allowedSeen = _problem is null;
    }

    private bool CertainAutoDeny()
    {
        try { return autoDenyPolicy?.Invoke() == true; }
        catch (Exception) { return false; } // unreadable policy: not certain
    }

    /// <summary>Opens the gate now (the owner changed the Trust Center setting and chose "Try again").</summary>
    public void Reset() { lock (_lock) { _problem = null; _allowedSeen = false; _suspect = false; _generation++; } }

    /// <summary>
    /// True once a normal (unrestricted) item's first guarded read was Allowed while the gate is in its current state.
    /// Until then restricted items get no guarded reads: each could show a prompt, and their errors can't tell a Deny.
    /// </summary>
    public bool AllowedSeen { get { lock (_lock) return _allowedSeen && Problem is null; } }

    /// <summary>Times an unguarded read, as the baseline for <see cref="ReadFirst{T}"/>.</summary>
    public (T Value, TimeSpan Elapsed) Time<T>(Func<T> unguarded)
    {
        var start = _clock.GetTimestamp();
        var value = unguarded();
        return (value, _clock.GetElapsedTime(start));
    }

    /// <summary>Runs <paramref name="read"/> and classifies it, without checking or changing the gate. Never throws.</summary>
    public (GuardOutcome Outcome, TimeSpan Elapsed, T? Value, Exception? Error) Measure<T>(Func<T> read, TimeSpan baseline = default)
    {
        var start = _clock.GetTimestamp();
        Interlocked.Exchange(ref _guardedReadStart, start == 0 ? 1 : start);
        try
        {
            var value = read();
            var elapsed = _clock.GetElapsedTime(start);
            return (GuardRules.Classify(null, elapsed, baseline), elapsed, value, null);
        }
        catch (Exception e)
        {
            var elapsed = _clock.GetElapsedTime(start);
            return (GuardRules.Classify(e, elapsed, baseline), elapsed, default, e);
        }
        finally { Interlocked.Exchange(ref _guardedReadStart, 0); }
    }

    /// <summary>
    /// The first guarded read of an item: the only one that decides about the guard. Skipped (false) while the gate is
    /// closed. A guard refusal closes the gate and returns false; a slow success (a prompt, or a stall) returns the
    /// value and closes the gate, so no further prompts follow. Non-guard errors propagate (the caller skips the item).
    /// </summary>
    public bool ReadFirst<T>(Func<T> read, TimeSpan baseline, out T? value)
    {
        value = default;
        if (!IsOpen) return false;
        var gen = Generation;
        var (outcome, _, result, error) = Measure(read, baseline);
        if (outcome == GuardOutcome.OtherError) ExceptionDispatchInfo.Capture(error!).Throw();
        RecordFirst(outcome, gen);
        if (error is not null) return false;
        value = result;
        return true;
    }

    /// <summary>
    /// The first guarded read of a rights-protected or signed/encrypted item (whose access errors are about the item).
    /// Skipped (false) until <see cref="AllowedSeen"/>. Fast access errors fail only this item. A slow read closes
    /// the gate, so no more prompts follow: a slow success records <see cref="GuardOutcome.Prompted"/> (Suspect, one
    /// retry) and a slow denial <see cref="GuardOutcome.PromptDenied"/> (confirmed at once). Other errors propagate.
    /// When <paramref name="rightsManaged"/>, a slow read that completes is most likely the IRM license fetch, so it
    /// records nothing and fails only this item (unreadable: subject only). The read is still tracked in
    /// <see cref="GuardedReadRunning"/> and a slow denial still records PromptDenied: a real prompt there must count.
    /// </summary>
    public bool ReadRestricted<T>(Func<T> read, TimeSpan baseline, out T? value, bool rightsManaged = false)
    {
        value = default;
        if (!AllowedSeen) return false;
        var gen = Generation;
        var (outcome, _, result, error) = Measure(read, baseline);
        if (outcome == GuardOutcome.OtherError) ExceptionDispatchInfo.Capture(error!).Throw();
        if (outcome == GuardOutcome.Prompted && rightsManaged) return false;
        // A slow denial is a guard error after a prompt: confirmed at once. A slow success may be a stall: Suspect.
        if (outcome is GuardOutcome.Prompted or GuardOutcome.PromptDenied) Record(outcome, gen);
        if (error is not null) return false;
        value = result;
        return true;
    }

    /// <summary>
    /// A later guarded read of the same item. Skipped (false) while the gate is closed. Access errors fail only this
    /// item (false) and never close the gate (IRM / labelled mail, shared mailboxes). Other errors propagate.
    /// </summary>
    public bool ReadMore<T>(Func<T> read, out T? value)
    {
        value = default;
        if (!IsOpen) return false;
        // Not tracked in GuardedReadRunning: after an Allowed first read a slow read here is a big item, not a prompt.
        try { value = read(); return true; }
        catch (Exception e) when (GuardRules.IsGuardError(e)) { return false; }
    }
}

/// <summary>The members of one mail item the reader needs; the COM layer wraps an Outlook MailItem in this.</summary>
public interface IMailItem : IItemTime
{
    // Unguarded
    string EntryId { get; }
    string? Subject { get; }
    string? ConversationId { get; }
    bool? IsUnread => null;
    /// <summary>From Permission and MessageClass (unguarded); see <see cref="GuardRules.IsRestrictedItem"/>.</summary>
    bool IsRestricted { get; }
    /// <summary>From Permission and MessageClass (unguarded); see <see cref="GuardRules.IsRightsManaged"/>.</summary>
    bool IsRightsManaged { get; }
    // Guarded: the first read, then the rest (sender name and SMTP lookups, recipients, body)
    string? SenderEmailAddress { get; }
    RawMail ReadRest(RawMail unguarded, string? senderAddress);
    // Guarded, read after ReadRest and on their own (GuardGate.ReadMore), so a refusal here never costs the mail its
    // sender, recipients or body.
    /// <summary>MailItem.SentOnBehalfOfName: the person a delegate sent this for; empty for ordinary mail.</summary>
    string? SentOnBehalfOfName { get; }
    /// <summary>That person's SMTP address from the representing properties (PropertyAccessor), null when only an
    /// Exchange DN is there. Read only for on-behalf mail, and no address-book lookup is made.</summary>
    string? SentOnBehalfOfSmtp { get; }
    /// <summary>MailItem.BodyFormat (OlBodyFormat: 1 plain, 2 HTML, 3 RTF). Not on Microsoft's guarded list, but read
    /// through <see cref="GuardGate.ReadMore"/> after the body anyway, and only for Sent Items.</summary>
    int BodyFormat { get; }
}

public static class GuardedMailReader
{
    /// <summary>
    /// Reads unguarded members, then guarded ones while the gate allows. Falls back to <see cref="RawMail.Unguarded"/>
    /// when the guard refuses (gate closes) or a later guarded read hits an access error (this item only).
    /// </summary>
    public static RawMail Read(IMailItem item, GuardGate gate, TimeZoneInfo zone, Func<Exception, bool> isFatal, OwnerKeys? owner = null)
    {
        var local = item.ReceivedLocal;
        var mail = ReadFields(item, gate, DeliveryTime.FromLocal(local, zone), isFatal, owner ?? OwnerKeys.None)
            with { IsUnread = item.IsUnread };
        // Last: this mail's own sender read above is what shows the guard is still open for the delivery time.
        if (!mail.Degraded && DeliveryTime.FromProperty(item, gate, isFatal) is { } utc) return mail with { ReceivedAt = utc };
        return mail with { EarliestAt = MailMapper.EarliestUtc(local, zone) };
    }

    /// <summary>
    /// A mail in Sent Items (docs/SENT-ITEMS.md, "Reading Sent Items under the guard"): the same guarded reads as
    /// <see cref="Read"/>, through the same gate (the sender first and timed, then recipients and body, then "on behalf
    /// of"), over <paramref name="unguarded"/> (<see cref="SentItems.Read(ISentItem, TimeZoneInfo)"/>), whose sent time
    /// stays: no delivery-time property is read. The "on behalf of" name is read also when the owner is the sender (the
    /// owner writing for a manager), because F6 rule 4 needs both halves. When the gate is closed, the guard refuses or
    /// a guarded read fails (also with a non-guard error, which the Inbox read would let skip the item), <paramref name="unguarded"/>
    /// comes back unchanged, so F6 sees what it sees without the guarded read and never loses an item the unguarded read gave.
    /// </summary>
    public static RawMail ReadSent(IMailItem item, GuardGate gate, RawMail unguarded, Func<Exception, bool> isFatal, OwnerKeys? owner = null)
    {
        RawMail mail;
        try { mail = ReadFields(item, gate, unguarded.ReceivedAt, isFatal, owner ?? OwnerKeys.None, sent: true); }
        catch (Exception e) when (!isFatal(e)) { return unguarded; } // OtherError: never recorded, so the gate is as it was
        return mail.Degraded ? unguarded
            : mail with { Subject = unguarded.Subject, ConversationId = unguarded.ConversationId, EarliestAt = unguarded.EarliestAt,
                PlainText = IsPlainText(item, gate, isFatal) };
    }

    /// <summary>
    /// Whether a sent mail was written as plain text (<see cref="RawMail.PlainText"/>). A refused or failed read is
    /// "not plain": unknown counts as HTML, the side where quoted text is cut (BodyCleaner.CleanSent).
    /// </summary>
    private static bool IsPlainText(IMailItem item, GuardGate gate, Func<Exception, bool> isFatal)
    {
        try { return gate.ReadMore(() => item.BodyFormat, out var format) && format == OlFormatPlain; }
        catch (Exception e) when (!isFatal(e)) { return false; }
    }

    private const int OlFormatPlain = 1;

    private static RawMail ReadFields(IMailItem item, GuardGate gate, DateTimeOffset receivedAt, Func<Exception, bool> isFatal, OwnerKeys owner,
        bool sent = false)
    {
        var entryId = item.EntryId;
        var (subject, baseline) = gate.Time(() => item.Subject); // unguarded, timed: Outlook's current speed
        var degraded = RawMail.Unguarded(entryId, subject, receivedAt, item.ConversationId);
        // A rights-protected item's access errors are about the item, so it never decides about the guard; it gets guarded
        // reads only after a normal item's read was Allowed (else each one at the start of a sync could show a prompt).
        string? senderAddress;
        if (item.IsRestricted ? !gate.ReadRestricted(() => item.SenderEmailAddress, baseline, out senderAddress, item.IsRightsManaged)
            : !gate.ReadFirst(() => item.SenderEmailAddress, baseline, out senderAddress)) return degraded;
        if (!gate.IsOpen) return degraded;
        return gate.ReadMore(() => item.ReadRest(degraded, senderAddress), out var full) ? ReadRepresented(item, gate, full!, isFatal, owner, sent) : degraded;
    }

    /// <summary>
    /// "Jo on behalf of Sam": the person represented, as one more read after the mail was read in full (so never the
    /// read that decides about the guard). It is skipped when the gate is closed, and a refusal or any other
    /// non-fatal failure of it leaves the mail as it is (Jo as the sender), never degraded or dropped. The name is
    /// read for every mail except the owner's own and an automated sender's (no read at all); the address whenever the
    /// name differs from the sender's (also list mail with a "Sender:" header). Unchanged, with Jo as the sender:
    /// "send as" mail (the name or address is the sender's), mail the owner sends as a delegate (the owner is Jo:
    /// their own words are not an ask from the person they write for), mail from a no-reply system, and mail a
    /// delegate sends for the owner (not an ask from the owner). With <paramref name="sent"/> (Sent Items) the name is
    /// read also when the owner is the sender: there "the owner for a manager" is what F6 rule 4 has to see.
    /// </summary>
    private static RawMail ReadRepresented(IMailItem item, GuardGate gate, RawMail mail, Func<Exception, bool> isFatal, OwnerKeys owner,
        bool sent)
    {
        try
        {
            if (!sent && owner.Matches(mail.SenderName, mail.SenderSmtp)) return mail;
            if (mail.SenderSmtp is { } jo && AutomatedSender.IsAutomated(jo)) return mail;
            if (!gate.ReadMore(() => item.SentOnBehalfOfName, out var name) || string.IsNullOrWhiteSpace(name)) return mail;
            name = name.Trim();
            if (SameName(name, mail.SenderName)) return mail;
            string? smtp = null;
            try { gate.ReadMore(() => item.SentOnBehalfOfSmtp, out smtp); }
            catch (Exception e) when (!isFatal(e)) { smtp = null; } // keep Sam by name
            if (smtp is not null && string.Equals(smtp, mail.SenderSmtp, StringComparison.OrdinalIgnoreCase)) return mail;
            if (owner.Matches(name, smtp)) return mail;
            return mail with { RepresentedName = name, RepresentedSmtp = smtp };
        }
        catch (Exception e) when (!isFatal(e)) { return mail; }
    }

    private static bool SameName(string a, string b) =>
        ContactKeys.NormalizeName(a) is { } x && x == ContactKeys.NormalizeName(b);
}
