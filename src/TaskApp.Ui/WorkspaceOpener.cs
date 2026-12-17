using System.Text;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui;

/// <summary>What happened when Task asked Focus to open a task's view.</summary>
public enum WorkspaceOpenResult
{
    /// <summary>Focus opened the linked view ("opened") or showed its choice box ("asking").</summary>
    Opened,

    /// <summary>Focus wasn't listening on the pipe (or replied "quitting"). Task never starts it.</summary>
    NotRunning,

    /// <summary>Connected, then timed out, disconnected without a reply, or sent a reply Task couldn't read.</summary>
    NoAnswer,

    /// <summary>Focus declined because a Hands off app or full-screen game is in front ("busy").</summary>
    Busy,

    /// <summary>Focus replied "version" (protocol version mismatch).</summary>
    VersionMismatch,
}

/// <summary>Active focus-timer state pushed from Task to Focus.</summary>
public enum TaskStateKind
{
    Idle,
    Running,
    Ended,
}

/// <summary>Snapshot of the active focus timer sent over the local Focus pipe.</summary>
public sealed record TaskStateUpdate(
    TaskStateKind State,
    Guid? TaskId,
    string? Title = null,
    DateTimeOffset? EndsAt = null,
    string? NextStep = null);

/// <summary>
/// Asks Focus on this PC to open the workspace view for a task and pushes active timer state. Cross-platform contract;
/// the Windows named-pipe implementation lives in <c>TaskApp.App.Shell.FocusPipeOpener</c>.
/// </summary>
public interface IWorkspaceOpener
{
    /// <summary>
    /// Fast, non-blocking check for whether Focus is currently listening on its local named pipe.
    /// Never connects to the pipe, never blocks, and never starts Focus.
    /// </summary>
    bool IsAvailable => false;

    /// <summary>
    /// Asks Focus to open or create a view for <paramref name="taskId"/>. Never throws except for the caller's own
    /// cancellation: every failure maps to a <see cref="WorkspaceOpenResult"/>.
    /// </summary>
    Task<WorkspaceOpenResult> OpenTaskAsync(Guid taskId, string title, string? mailId, CancellationToken cancellationToken);

    /// <summary>
    /// Best-effort push of the active focus timer state to Focus. Never throws on pipe errors, timeouts, or cancellation.
    /// </summary>
    Task SendTaskStateAsync(TaskStateUpdate update, CancellationToken cancellationToken);

    /// <summary>
    /// Best-effort notification to Focus that <paramref name="taskId"/> was marked Done. Never throws.
    /// </summary>
    Task SendTaskDoneAsync(Guid taskId, CancellationToken cancellationToken);

    /// <summary>
    /// Best-effort notification to Focus that a Done task was undone or reopened. Never throws.
    /// </summary>
    Task SendTaskReopenedAsync(Guid taskId, CancellationToken cancellationToken);

    /// <summary>
    /// Best-effort notification to Focus that the user changed Appearance in Settings. Never throws.
    /// </summary>
    Task SendThemeAsync(ThemeMode theme, CancellationToken cancellationToken);
}

/// <summary>Title sanitization and running-card message mapping for <see cref="IWorkspaceOpener"/>.</summary>
public static class WorkspaceOpen
{
    /// <summary>Maximum task title length sent to Focus (keeps requests well under Focus's 4 KiB frame limit).</summary>
    public const int MaxTitleLength = 100;

    /// <summary>Maximum next-step note length sent to Focus.</summary>
    public const int MaxNextStepLength = 200;

    /// <summary>Removes line breaks and control characters and trims/truncates to <see cref="MaxTitleLength"/>.</summary>
    public static string SanitizeTitle(string? title) => SanitizeLine(title, MaxTitleLength);

    /// <summary>Removes line breaks and control characters and trims/truncates to <see cref="MaxNextStepLength"/>; null when empty.</summary>
    public static string? SanitizeNextStep(string? text)
    {
        var clean = SanitizeLine(text, MaxNextStepLength);
        return clean.Length == 0 ? null : clean;
    }

    private static string SanitizeLine(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(Math.Min(text.Length, maxLength));
        var prevSpace = true;
        foreach (var c in text)
        {
            if (c is '\r' or '\n' or '\t')
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }
            if (char.IsControl(c)) continue;
            sb.Append(c);
            prevSpace = c == ' ';
        }
        var clean = sb.ToString().Trim();
        if (clean.Length <= maxLength) return clean;
        var cut = char.IsHighSurrogate(clean[maxLength - 1]) ? maxLength - 1 : maxLength;
        return clean[..cut].TrimEnd();
    }

    /// <summary>Maps a <see cref="ThemeMode"/> to its canonical wire string ("system", "light", or "dark").</summary>
    public static string FormatTheme(ThemeMode mode) => mode switch
    {
        ThemeMode.Light => "light",
        ThemeMode.Dark => "dark",
        _ => "system",
    };

    /// <summary>Parses a canonical wire theme string ("system", "light", or "dark") into <see cref="ThemeMode"/>.</summary>
    public static bool TryParseTheme(string? value, out ThemeMode mode)
    {
        switch (value)
        {
            case "system":
                mode = ThemeMode.System;
                return true;
            case "light":
                mode = ThemeMode.Light;
                return true;
            case "dark":
                mode = ThemeMode.Dark;
                return true;
            default:
                mode = default;
                return false;
        }
    }

    /// <summary>The quiet line for the running focus card, or null when Focus opened or was busy.</summary>
    public static string? Message(WorkspaceOpenResult result) => result switch
    {
        WorkspaceOpenResult.Opened or WorkspaceOpenResult.Busy => null,
        WorkspaceOpenResult.NotRunning => "Focus isn't running.",
        WorkspaceOpenResult.VersionMismatch => "Update Task or Focus to open views.",
        _ => "Focus didn't answer.",
    };
}
