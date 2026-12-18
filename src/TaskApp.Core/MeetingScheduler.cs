namespace TaskApp.Core;

/// <summary>
/// What "Schedule meeting…" puts in a new meeting invite. Nothing here is sent: the invite opens as an unsent draft
/// for the owner to finish, send or close.
/// </summary>
/// <param name="Subject">The invite's subject (the task's summary).</param>
/// <param name="MailEntryId">The task's mail (bare EntryID); its sender and recipients become the attendees.</param>
/// <param name="FallbackAttendeeEmail">Invited when the mail gives nobody (no mail, moved or deleted): the requester's address.</param>
/// <param name="Body">The invite's notes (the owner's own comments), or null for none.</param>
/// <param name="OwnerAddresses">The owner's own addresses, never invited.</param>
public sealed record MeetingDraftRequest(
    string Subject,
    string? MailEntryId,
    string? FallbackAttendeeEmail,
    string? Body,
    IReadOnlyList<string> OwnerAddresses);

/// <summary>
/// Opens a pre-filled meeting invite in the owner's mail program, in front, never sending it. The Outlook
/// implementation is <c>TaskApp.Outlook.Com.OutlookMeetingScheduler</c>.
/// </summary>
public interface IMeetingScheduler
{
    /// <summary>
    /// Shows the draft invite. Never throws except for the caller's own cancellation: every miss is a
    /// <see cref="MailOpenResult"/>. Must not start Outlook.
    /// </summary>
    Task<MailOpenResult> OpenMeetingDraftAsync(MeetingDraftRequest request, CancellationToken cancellationToken);
}
