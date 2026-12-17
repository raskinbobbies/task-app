namespace TaskApp.Core;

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
}
