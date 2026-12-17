using System.Diagnostics;
using TaskApp.Ui.Copilot;
using TaskApp.Ui.Settings;

namespace TaskApp.App.Copilot;

/// <summary>The From Copilot page's seam to Windows: the clipboard, the browser and two settings. Paste reads the
/// clipboard only when the owner presses it; Open hands the browser the parsed address and nothing else.
/// <paramref name="readForWrite"/> is the settings after a hand edit of settings.json is taken in, so a write never undoes one.
/// <paramref name="start"/> and <paramref name="log"/> are for tests: Windows and app.log otherwise.</summary>
public sealed class AppCopilotHost(Func<AppSettings> read, Func<AppSettings> readForWrite, Action<AppSettings> write,
    Action<ProcessStartInfo>? start = null, Action<string, Exception>? log = null) : ICopilotHost
{
    public string? ReadClipboardText() => PrivateClipboard.GetText();

    public bool CopyToClipboard(string text) => PrivateClipboard.SetText(text);

    public bool OpenInBrowser(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("https" or "http")) return false;
        try
        {
            (start ?? Start)(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            (log ?? AppLog.Error)("copilot open link", new LinkOpenException(ex)); // ex names the whole link
            return false;
        }
    }

    private static void Start(ProcessStartInfo info) => Process.Start(info)?.Dispose();

    public IReadOnlyList<string> TenantHosts => read().CopilotTenantHosts;

    public void ConfirmTenantHost(string host)
    {
        var settings = readForWrite();
        var lower = host.Trim().ToLowerInvariant();
        if (settings.CopilotTenantHosts.Contains(lower)) return;
        write(settings with { CopilotTenantHosts = [.. settings.CopilotTenantHosts, lower] });
    }

    public DateOnly? LastImportOn => read().CopilotLastImportOn;

    public void RecordImport(DateOnly day) => write(readForWrite() with { CopilotLastImportOn = day });
}
