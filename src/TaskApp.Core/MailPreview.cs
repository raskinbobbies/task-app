namespace TaskApp.Core;

/// <summary>
/// What the triage card shows of a mail, read live from Outlook and kept in memory for that one card only: nothing is
/// stored, written to the database, a log or settings.
/// </summary>
/// <param name="From">The sender's display name; empty when Outlook gave none.</param>
/// <param name="Received">When the mail arrived (UTC instant).</param>
/// <param name="Lines">The first few lines of the new text (<see cref="MailPreviewText.Clean"/>); may be empty.</param>
public sealed record MailPreview(string From, DateTimeOffset? Received, IReadOnlyList<string> Lines);

/// <summary>
/// Reads a few lines of a mail for the triage card. Read-only. The Outlook implementation is
/// <c>TaskApp.Outlook.Com.OutlookMailPreview</c>.
/// </summary>
public interface IMailPreview
{
    /// <summary>
    /// The preview of the mail with this bare EntryID, or null when it can't be had (Outlook isn't running, the mail is
    /// gone, Outlook is busy or slow, anything else). Never throws except for the caller's own cancellation. Must not
    /// start Outlook and must not keep the body.
    /// </summary>
    Task<MailPreview?> GetAsync(string entryId, CancellationToken cancellationToken);
}
