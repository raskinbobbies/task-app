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
    public const string OpenedLatestFile = "opened-latest.txt";

    public List<string> OpenedLatest { get; } = [];

    public Task<MailOpenResult> OpenAsync(string entryId, CancellationToken cancellationToken) =>
        RecordAsync(OpenedFile, entryId, cancellationToken);

    public async Task<MailOpenResult> OpenLatestInThreadAsync(string entryId, CancellationToken cancellationToken)
    {
        OpenedLatest.Add(entryId);
        return await RecordAsync(OpenedLatestFile, entryId, cancellationToken);
    }

    private async Task<MailOpenResult> RecordAsync(string file, string entryId, CancellationToken cancellationToken)
    {
        try
        {
            await File.AppendAllLinesAsync(Path.Combine(folder, file), [entryId], cancellationToken);
            return MailOpenResult.Opened;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return MailOpenResult.Unavailable;
        }
    }
}
