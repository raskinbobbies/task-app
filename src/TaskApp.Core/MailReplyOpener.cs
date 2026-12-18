namespace TaskApp.Core;

/// <summary>A reply (or reply all) to a task's mail, with files attached, shown unsent for the owner to finish.</summary>
/// <param name="MailEntryId">The bare EntryID of the task's mail; the reply goes to the newest mail of its thread.</param>
/// <param name="FilePaths">Rooted local paths of files that exist; each is attached by value.</param>
public sealed record MailReplyRequest(string MailEntryId, bool ReplyAll, IReadOnlyList<string> FilePaths);

/// <summary>What <see cref="IMailReplyOpener.OpenReplyWithAttachmentsAsync"/> did: <see cref="MailOpenResult.Opened"/>
/// when the draft is shown, with how many files it carries.</summary>
public sealed record MailReplyResult(MailOpenResult Status, int AttachedCount);

/// <summary>
/// Opens a reply draft to a task's mail with files attached, in front, and never sends it: the owner reads, edits and
/// sends it in the mail program. The Outlook implementation is <c>TaskApp.Outlook.Com.OutlookMailOpener</c>.
/// </summary>
public interface IMailReplyOpener
{
    /// <summary>Never throws except for the caller's own cancellation: every miss is a <see cref="MailOpenResult"/>.
    /// Must not start Outlook.</summary>
    Task<MailReplyResult> OpenReplyWithAttachmentsAsync(MailReplyRequest request, CancellationToken cancellationToken);
}
