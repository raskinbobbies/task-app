namespace TaskApp.Core;

public enum MailReadStatus { Ok, NotRunning, Unavailable }

public sealed record MailReadResult(MailReadStatus Status, IReadOnlyList<string> ChangedIds,
    IReadOnlyList<string> AlreadyInStateIds, IReadOnlyList<string> MissingIds, IReadOnlyList<string> FailedIds);

/// <summary>
/// Marks one or more Outlook emails as Read (<c>UnRead = false; Save()</c>) on behalf of an explicit user triage or
/// task action when the opt-in setting is enabled. The Outlook implementation is
/// <c>TaskApp.Outlook.Com.OutlookMailReadMarker</c>.
/// </summary>
public interface IMailReadMarker
{
    /// <summary>
    /// Best-effort marks each bare EntryID as Read in the running Outlook instance. Never starts Outlook and never
    /// throws for missing items, closed Outlook, timeouts, or non-fatal COM errors.
    /// </summary>
    Task MarkReadAsync(IReadOnlyList<string> entryIds, CancellationToken cancellationToken = default);

    Task<MailReadResult> MarkReadWithResultAsync(IReadOnlyList<string> entryIds, CancellationToken cancellationToken = default)
        => Task.FromResult(new MailReadResult(MailReadStatus.Unavailable, [], [], [], entryIds));

    Task<MailReadResult> MarkUnreadAsync(IReadOnlyList<string> entryIds, CancellationToken cancellationToken = default)
        => Task.FromResult(new MailReadResult(MailReadStatus.Unavailable, [], [], [], entryIds));
}
