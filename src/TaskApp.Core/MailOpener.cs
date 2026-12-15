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
}
