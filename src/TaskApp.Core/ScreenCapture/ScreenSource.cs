using System.Text;
using System.Text.RegularExpressions;

namespace TaskApp.Core.ScreenCapture;

/// <summary>A rectangle in physical screen pixels (virtual-screen coordinates, may be negative).</summary>
public readonly record struct ScreenRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;

    public ScreenRect? Intersect(ScreenRect other)
    {
        int left = Math.Max(X, other.X), top = Math.Max(Y, other.Y);
        int right = Math.Min(Right, other.Right), bottom = Math.Min(Bottom, other.Bottom);
        return right > left && bottom > top ? new ScreenRect(left, top, right - left, bottom - top) : null;
    }
}

/// <summary>A top-level window seen before the capture overlay went up. Its title may hold work data: show it to the
/// owner, never log it. <paramref name="Cover"/> marks windows that hide what is behind them but are never "the app"
/// (Task's own windows, tool windows, desktop and taskbar). The process name and description are read at snapshot
/// time, so a process id reused while the overlay is open can't change them.</summary>
public sealed record WindowSnapshot(int ProcessId, string Title, ScreenRect Bounds, string ProcessName = "", string AppDescription = "", bool Cover = false);

/// <summary>The app a capture was taken from: a friendly app name (empty when unknown) and the trimmed window title (a
/// chat or mail subject).</summary>
public sealed partial record ScreenSource(string App, string Title)
{
    private const int TitleLength = 60;
    private const int DescriptionLength = 40;

    /// <summary>The muted line in the confirmation box: "From Teams · Project sync"; with the sender OCR found,
    /// "From Ana Lima in Teams · Project sync". The sender is left out when the title already names them.</summary>
    public string Caption(string sender = "")
    {
        sender = sender.Trim();
        if (sender.Length > 0 && Title.Contains(sender, StringComparison.OrdinalIgnoreCase)) sender = string.Empty;
        var where = string.Join(" · ", new[] { App, Title }.Where(s => s.Length > 0));
        if (sender.Length == 0) return "From " + where;
        return App.Length > 0
            ? $"From {sender} in {where}"
            : $"From {sender}" + (where.Length > 0 ? " · " + where : string.Empty);
    }

    /// <summary>The first line of the message body: "[Screen: Teams · Project sync]". The extraction prompt knows it.</summary>
    public string ContextLine => $"{ContextPrefix}{string.Join(" · ", new[] { App, Title }.Where(s => s.Length > 0))}]";

    public const string ContextPrefix = "[Screen: ";

    [GeneratedRegex(@"^\s*(?:\[Screen:[^\]\r\n]*\]\s*)+")]
    private static partial Regex LeadingContext();

    /// <summary>Removes a leading "[Screen: …]" line, so it can never become a task summary (the extractor might echo it).</summary>
    public static string StripContextLine(string? text) => LeadingContext().Replace(text ?? string.Empty, string.Empty).Trim();

    /// <summary>Builds the source from the process name ("OUTLOOK.EXE", "ms-teams"), the file description for apps we
    /// don't name ("Notepad") and the raw window title. Null when neither an app nor a title is left. Never a raw exe name.</summary>
    public static ScreenSource? From(string? processName, string? description, string? windowTitle)
    {
        var app = FriendlyName(processName, description);
        var title = TrimTitle(windowTitle, app);
        return app.Length == 0 && title.Length == 0 ? null : new ScreenSource(app, title);
    }

    private static string Bare(string? processName)
    {
        var name = (processName ?? string.Empty).Trim();
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    /// <summary>The friendly name of a well-known app, or null. A UWP frame host never counts as an app.</summary>
    public static string? KnownApp(string? processName) => Bare(processName).ToLowerInvariant() switch
    {
        "outlook" or "olk" => "Outlook",
        "ms-teams" or "teams" or "msteams" => "Teams",
        "chrome" => "Chrome",
        "msedge" => "Edge",
        "slack" => "Slack",
        "firefox" => "Firefox",
        "winword" => "Word",
        "excel" => "Excel",
        "powerpnt" => "PowerPoint",
        "onenote" => "OneNote",
        "code" => "VS Code",
        "explorer" => "File Explorer",
        _ => null,
    };

    /// <summary>True for the process that hosts UWP windows; the real app is its child window's process.</summary>
    public static bool IsFrameHost(string? processName) =>
        Bare(processName).Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase);

    /// <summary>A known app's name, else the file description ("Notepad"), else empty (the title stands alone).</summary>
    public static string FriendlyName(string? processName, string? description = null)
    {
        if (KnownApp(processName) is { } known) return known;
        if (IsFrameHost(processName)) return string.Empty;
        var text = Regex.Replace(description ?? string.Empty, @"\s+", " ").Trim();
        return text.Length is > 0 and <= DescriptionLength && text.All(c => !char.IsControl(c) && c is not ('[' or ']')) ? text : string.Empty;
    }

    // Trailing " | Microsoft Teams", " - Outlook", " - Slack"…; Edge writes "Microsoft<ZWSP> Edge" and, with several
    // profiles, " - Profile 1 - Microsoft Edge"; Chrome " - Google Chrome - Profile 1".
    private const string Sep = @"[|\-–—·]";
    [GeneratedRegex(
        $@"\s+{Sep}\s+(?:Microsoft[\s​]*)?(?:Teams|Outlook)$" +
        $@"|\s+{Sep}\s+(?:Mozilla Firefox|Slack)$" +
        $@"|\s+{Sep}\s+(?:[^|\-–—·]{{1,24}}\s+{Sep}\s+)?Microsoft[\s​]*Edge$" +
        $@"|\s+{Sep}\s+Google Chrome(?:\s+{Sep}\s+[^|\-–—·]{{1,24}})?$",
        RegexOptions.IgnoreCase)]
    private static partial Regex AppSuffix();

    [GeneratedRegex(@"^\(\d+\)\s*")]
    private static partial Regex UnreadCount();

    [GeneratedRegex(@"\s+and \d+ more pages?$", RegexOptions.IgnoreCase)]
    private static partial Regex MorePages();

    /// <summary>Strips the app suffix and an unread count ("(3) "), flattens whitespace and control characters,
    /// removes square brackets (so the context line stays one clean line) and cuts to 60 characters.</summary>
    public static string TrimTitle(string? title, string app = "")
    {
        var sb = new StringBuilder();
        foreach (var c in title ?? string.Empty)
            sb.Append(c is '[' or ']' or '​' || char.IsControl(c) ? ' ' : c);
        var text = Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        text = MorePages().Replace(AppSuffix().Replace(text, string.Empty), string.Empty);
        text = UnreadCount().Replace(text, string.Empty).Trim();
        // The title is only the app's name ("Microsoft Teams").
        if (app.Length > 0 && (text.Equals(app, StringComparison.OrdinalIgnoreCase) || text.Equals("Microsoft " + app, StringComparison.OrdinalIgnoreCase)))
            return string.Empty;
        if (text.Length <= TitleLength) return text;
        var cut = TitleLength - 1;
        if (char.IsHighSurrogate(text[cut - 1])) cut--; // Never leave half an emoji.
        return text[..cut].TrimEnd() + "…";
    }
}

public static class SourceWindowPicker
{
    /// <summary>
    /// The window that shows the most of <paramref name="selection"/>. <paramref name="windows"/> is in z-order, top
    /// first. Each window counts only the part of the selection it actually shows, so a window hidden behind another
    /// doesn't win. Ties go to the higher window. Null when no window is under the box (desktop only) or when the winner is
    /// a cover window (Task's own, a tool window, the taskbar): nothing sensible to name.
    /// </summary>
    public static WindowSnapshot? Pick(IReadOnlyList<WindowSnapshot> windows, ScreenRect selection)
    {
        var parts = new List<(int Order, ScreenRect Rect)>();
        for (var i = 0; i < windows.Count; i++)
            if (windows[i].Bounds.Intersect(selection) is { } part) parts.Add((i, part));
        if (parts.Count == 0) return null;

        // Cut the selection into cells along every edge; the topmost window over a cell owns it.
        var xs = parts.SelectMany(p => new[] { p.Rect.X, p.Rect.Right }).Distinct().Order().ToArray();
        var ys = parts.SelectMany(p => new[] { p.Rect.Y, p.Rect.Bottom }).Distinct().Order().ToArray();
        var area = new Dictionary<int, long>();
        for (var xi = 0; xi + 1 < xs.Length; xi++)
        for (var yi = 0; yi + 1 < ys.Length; yi++)
        {
            int cx = xs[xi], cy = ys[yi];
            var owner = -1;
            foreach (var (order, rect) in parts)
                if (cx >= rect.X && cx < rect.Right && cy >= rect.Y && cy < rect.Bottom && (owner < 0 || order < owner)) owner = order;
            if (owner >= 0) area[owner] = area.GetValueOrDefault(owner) + (long)(xs[xi + 1] - cx) * (ys[yi + 1] - cy);
        }
        if (area.Count == 0) return null;
        var winner = windows[area.OrderByDescending(a => a.Value).ThenBy(a => a.Key).First().Key];
        return winner.Cover ? null : winner;
    }
}
