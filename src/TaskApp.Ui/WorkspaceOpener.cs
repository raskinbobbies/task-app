using System.Text;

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

/// <summary>
/// Asks Focus on this PC to open the workspace view for a task. Cross-platform contract; the Windows named-pipe
/// implementation lives in <c>TaskApp.App.Shell.FocusPipeOpener</c>.
/// </summary>
public interface IWorkspaceOpener
{
    /// <summary>
    /// Asks Focus to open or create a view for <paramref name="taskId"/>. Never throws except for the caller's own
    /// cancellation: every failure maps to a <see cref="WorkspaceOpenResult"/>.
    /// </summary>
    Task<WorkspaceOpenResult> OpenTaskAsync(Guid taskId, string title, string? mailId, CancellationToken cancellationToken);
}

/// <summary>Title sanitization and running-card message mapping for <see cref="IWorkspaceOpener"/>.</summary>
public static class WorkspaceOpen
{
    /// <summary>Maximum task title length sent to Focus (keeps requests well under Focus's 4 KiB frame limit).</summary>
    public const int MaxTitleLength = 100;

    /// <summary>Removes line breaks and control characters and trims/truncates to <see cref="MaxTitleLength"/>.</summary>
    public static string SanitizeTitle(string? title)
    {
        if (string.IsNullOrEmpty(title)) return string.Empty;
        var sb = new StringBuilder(Math.Min(title.Length, MaxTitleLength));
        var prevSpace = true;
        foreach (var c in title)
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
        if (clean.Length <= MaxTitleLength) return clean;
        var cut = char.IsHighSurrogate(clean[MaxTitleLength - 1]) ? MaxTitleLength - 1 : MaxTitleLength;
        return clean[..cut].TrimEnd();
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
