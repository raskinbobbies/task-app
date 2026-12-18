namespace TaskApp.Ui;

/// <summary>Guesses where clipboard text came from (Teams, Email or Other) from the foreground window at the moment of
/// the clipboard hotkey. Pure: the caller reads the process name and title. A guess only pre-selects the source; the
/// owner can change it in one click. Titles can hold work data, so they are matched here and never stored or logged.</summary>
public static class ForegroundOrigin
{
    private static readonly string[] TeamsProcesses = ["ms-teams", "teams", "msteams"];
    private static readonly string[] MailProcesses = ["outlook", "olk", "hxmail", "hxoutlook"];
    private static readonly string[] Browsers = ["msedge", "chrome", "firefox", "brave", "opera", "vivaldi", "arc"];

    public static CaptureOrigin Classify(string? processName, string? windowTitle, bool isTaskItself = false)
    {
        if (isTaskItself) return CaptureOrigin.Other;
        var process = Normalize(processName);
        var title = windowTitle ?? string.Empty;

        if (Contains(TeamsProcesses, process)) return CaptureOrigin.Teams;
        if (Contains(MailProcesses, process)) return CaptureOrigin.Email;

        // Web apps: only a browser's tab title says what is open.
        if (Contains(Browsers, process) || process.Length == 0)
        {
            if (Has(title, "Microsoft Teams") || Has(title, "| Teams")) return CaptureOrigin.Teams;
            if (Has(title, "Outlook") || Has(title, "Gmail") || Has(title, "Mail - ")) return CaptureOrigin.Email;
        }
        return CaptureOrigin.Other;
    }

    private static string Normalize(string? name)
    {
        var n = (name ?? string.Empty).Trim();
        return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;
    }

    private static bool Contains(string[] names, string process) =>
        names.Any(n => string.Equals(n, process, StringComparison.OrdinalIgnoreCase));

    private static bool Has(string title, string part) => title.Contains(part, StringComparison.OrdinalIgnoreCase);
}