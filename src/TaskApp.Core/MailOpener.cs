namespace TaskApp.Core;

/// <summary>Why <see cref="IMailOpener.OpenAsync"/> did or didn't show the mail.</summary>
public enum MailOpenResult
{
    Opened,

    /// <summary>Outlook answered but has no mail with that id (moved to a PST/archive, deleted).</summary>
    NotFound,

    /// <summary>Outlook isn't running (or was closed). Task never starts it for this.</summary>
    NotRunning,

    /// <summary>Anything else: Outlook busy or on a dialog, timed out, blocked, or failed.</summary>
    Unavailable,
}

/// <summary>
/// Shows the source mail of a task in the owner's mail program, so the full message is read there and Task never has
/// to keep or show the body (bodies are purged after extraction). The Outlook implementation is
/// <c>TaskApp.Outlook.Com.OutlookMailOpener</c>.
/// </summary>
public interface IMailOpener
{
    /// <summary>
    /// Opens the mail with this bare EntryID (no store id), in front. Never throws except for the caller's own
    /// cancellation: every miss is a <see cref="MailOpenResult"/>. Must not start Outlook.
    /// </summary>
    Task<MailOpenResult> OpenAsync(string entryId, CancellationToken cancellationToken);

    /// <summary>
    /// Opens the newest mail in the same Outlook conversation as <paramref name="entryId"/>, in front. Falls back to
    /// <paramref name="entryId"/> when the conversation can't be read or has no newer mail. Never throws except for the
    /// caller's own cancellation. Must not start Outlook.
    /// </summary>
    Task<MailOpenResult> OpenLatestInThreadAsync(string entryId, CancellationToken cancellationToken) =>
        OpenAsync(entryId, cancellationToken);

    /// <summary>
    /// Opens the mail with this EntryID in the store <paramref name="storeId"/> names (a thread mail filed in another store
    /// or folder), falling back to the bare id. Same rules as <see cref="OpenAsync(string, CancellationToken)"/>.
    /// </summary>
    Task<MailOpenResult> OpenAsync(string entryId, string? storeId, CancellationToken cancellationToken) =>
        OpenAsync(entryId, cancellationToken);

    /// <summary>
    /// Lists the mails in the same Outlook conversation as <paramref name="entryId"/>, oldest first: sender, subject and
    /// time only, read live and kept in memory (never a body, never stored). Empty when Outlook is closed, slow or the
    /// thread can't be read. Never throws except for the caller's own cancellation. Must not start Outlook.
    /// </summary>
    Task<IReadOnlyList<ThreadEmail>> GetThreadEmailsAsync(string entryId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ThreadEmail>>([]);
}

/// <summary>One mail of a task's Outlook conversation, as the timeline shows it (no body, held in memory only).</summary>
/// <param name="IsSent">The owner sent it (it sits in Sent Items).</param>
public sealed record ThreadEmail(string EntryId, string? StoreId, string Sender, string Subject, DateTimeOffset ReceivedAt, bool IsSent);
