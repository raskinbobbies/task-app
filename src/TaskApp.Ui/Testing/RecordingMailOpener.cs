using TaskApp.Core;

namespace TaskApp.Ui.Testing;

/// <summary>
/// "Show my reply" under <c>--fake-mail</c>: there is no mailbox, so instead of Outlook it appends the entry id it was
/// asked to open to <c>opened.txt</c> in the fake-mail folder (one id per line) and answers <see cref="MailOpenResult.Opened"/>,
/// so a UI test can see the click arrive. Never touches Outlook.
/// </summary>
public sealed class RecordingMailOpener(string folder) : IMailOpener
{
    public const string OpenedFile = "opened.txt";

    public async Task<MailOpenResult> OpenAsync(string entryId, CancellationToken cancellationToken)
    {
        try
        {
            await File.AppendAllLinesAsync(Path.Combine(folder, OpenedFile), [entryId], cancellationToken);
            return MailOpenResult.Opened;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return MailOpenResult.Unavailable;
        }
    }
}
