namespace TaskApp.Outlook.Mapping;

// COM-free shapes. The COM layer copies Outlook items into these on the STA thread; everything after that is pure
// and unit-tested on Mac (see tests/TaskApp.Outlook.Tests).

public enum RecipientType { To = 1, Cc = 2, Bcc = 3 }

public sealed record RawRecipient(string Name, string? Smtp, RecipientType Type);

/// <summary>A mail item as read from Outlook. <see cref="ReceivedAt"/> is an instant: see <see cref="DeliveryTime"/>.</summary>
public sealed record RawMail(
    string EntryId,
    string SenderName,
    string? SenderSmtp,
    IReadOnlyList<RawRecipient> Recipients,
    string Subject,
    string? Body,
    string? HtmlBody,
    DateTimeOffset ReceivedAt,
    string? ConversationId,
    bool? IsUnread = null)
{
    /// <summary>Core reads this as a degraded read's marker (<see cref="TaskApp.Core.TaskService.UnknownSender"/>), so they are one string.</summary>
    public const string UnknownSender = TaskApp.Core.TaskService.UnknownSender;

    /// <summary>
    /// Degraded mode: only unguarded members could be read (the Object Model Guard denied or prompted), so no sender,
    /// recipients or body. Teams digests can't be recognised without the sender, so they come through as plain mail.
    /// </summary>
    public static RawMail Unguarded(string entryId, string? subject, DateTimeOffset receivedAt, string? conversationId) =>
        new(entryId, UnknownSender, null, [], subject ?? "", null, null, receivedAt, conversationId) { Degraded = true };

    /// <summary>Only unguarded members were read. TODO(contract): carry this on SourceMessage in the follow-up
    /// contract-change PR; until then degraded mail is recognisable only by <see cref="UnknownSender"/>.</summary>
    public bool Degraded { get; init; }

    /// <summary>
    /// The mail was written as plain text (MailItem.BodyFormat is olFormatPlain). Read only for Sent Items
    /// (<see cref="GuardedMailReader.ReadSent"/>); false for HTML, RTF and whenever the format is unknown (a degraded
    /// read, or the format read failed). <see cref="BodyCleaner.CleanSent(string?, bool)"/> uses it.
    /// </summary>
    public bool PlainText { get; init; }

    /// <summary>
    /// Set only for "Jo on behalf of Sam" mail (a delegate sent it; <see cref="SenderName"/> is Jo): the person
    /// represented. Null for ordinary mail, "send as" mail, and when the read was refused or failed. Its address is
    /// null when it couldn't be read as SMTP.
    /// </summary>
    public string? RepresentedName { get; init; }
    public string? RepresentedSmtp { get; init; }

    /// <summary>Set when <see cref="ReceivedAt"/> came from ReceivedTime: the earlier instant it can mean (they differ
    /// only in the DST fall-back hour). A folder read's cut-off and resume point use it, so they don't pass unread mail.</summary>
    public DateTimeOffset? EarliestAt { get; init; }
}

/// <summary>Outlook's OlResponseStatus values.</summary>
public enum MeetingResponse { None = 0, Organized = 1, Tentative = 2, Accepted = 3, Declined = 4, NotResponded = 5 }

/// <summary>Outlook's OlBusyStatus values ("Show as").</summary>
public enum MeetingShowAs { Free = 0, Tentative = 1, Busy = 2, OutOfOffice = 3, WorkingElsewhere = 4 }

/// <summary>
/// A calendar item as read from Outlook (one occurrence for recurring meetings). Times are Outlook's StartUTC/EndUTC,
/// so a time-zone change on the machine (travel, DST) can't move a meeting; the local time is derived for display.
/// </summary>
public sealed record RawMeeting(
    string EntryId,
    string Subject,
    DateTime StartUtc,
    DateTime EndUtc,
    string? Organizer,
    int AttendeeCount,
    bool IsRecurring,
    bool AllDay,
    int MeetingStatus,
    int ResponseStatus,
    int BusyStatus = (int)MeetingShowAs.Busy);

/// <summary>
/// A calendar occurrence. <see cref="Solo"/> is an appointment with nobody invited (a focus block, "Lunch", a personal
/// hold): busy time, but never a meeting to prompt about. It comes from Outlook's MeetingStatus (unguarded), so it
/// holds whether or not the Object Model Guard refused the organizer and recipients; a refused read of a real
/// meeting is NOT solo.
/// </summary>
public sealed record Meeting(
    string Id,
    string Subject,
    DateTimeOffset Start,
    DateTimeOffset End,
    string? Organizer,
    int AttendeeCount,
    bool IsRecurring,
    MeetingResponse Response,
    MeetingShowAs ShowAs = MeetingShowAs.Busy,
    bool Solo = false);
