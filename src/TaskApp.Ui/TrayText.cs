namespace TaskApp.Ui;

public static class TrayText
{
    /// <summary>Windows caps tray tooltips at 127 characters.</summary>
    public const int MaxLength = 127;

    /// <summary>The tray tooltip for the current Now task; while a focus runs, the time left comes first.</summary>
    public static string Tooltip(string? nowSummary, TimeSpan? left = null)
    {
        if (string.IsNullOrWhiteSpace(nowSummary)) return "Task · nothing right now";
        var head = left is { } l ? $"{(int)l.TotalMinutes}:{l.Seconds:00} left: " : "Now: ";
        var text = head + nowSummary.Trim();
        return text.Length <= MaxLength ? text : text[..(MaxLength - 1)] + "…";
    }
}
