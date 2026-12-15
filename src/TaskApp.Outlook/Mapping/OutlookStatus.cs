namespace TaskApp.Outlook.Mapping;

public enum OutlookStatus
{
    Ready,
    /// <summary>Classic Outlook isn't installed (the new Outlook has no COM API).</summary>
    NotInstalled,
    NotRunning,
    /// <summary>The new Outlook (olk.exe) is running instead of classic Outlook.</summary>
    NewOutlookActive,
    /// <summary>Outlook shows a security prompt for guarded reads. Sources run degraded (subjects and times only).</summary>
    GuardPrompting,
    /// <summary>Policy denies guarded reads. Sources run degraded (subjects and times only).</summary>
    GuardDenied,
    /// <summary>Outlook didn't answer in time (busy, or a dialog open). Try again later.</summary>
    Busy,
    Failed,
}

public static class ConnectionRules
{
    public const string NewOutlookMessage =
        "Task works with classic Outlook. Turn off 'New Outlook' (top-right toggle) to connect.";

    /// <summary>True when the sources can read (possibly degraded: subjects and times only).</summary>
    public static bool CanSync(this OutlookStatus status) =>
        status is OutlookStatus.Ready or OutlookStatus.GuardPrompting or OutlookStatus.GuardDenied;

    /// <summary>
    /// Why Outlook can't be attached to, or null to go ahead and attach. Prefers classic: a background olk.exe only
    /// matters when classic isn't installed or the owner has switched to the new Outlook.
    /// </summary>
    public static (OutlookStatus Status, string Message)? BeforeAttach(bool classicInstalled, bool classicRunning,
        bool newOutlookRunning, bool newOutlookSelected, bool launchIfNotRunning)
    {
        if (classicRunning) return null;
        if (!classicInstalled)
            return newOutlookRunning || newOutlookSelected
                ? (OutlookStatus.NewOutlookActive, NewOutlookMessage)
                : (OutlookStatus.NotInstalled, "Classic Outlook is not installed.");
        if (newOutlookSelected) return (OutlookStatus.NewOutlookActive, NewOutlookMessage);
        return launchIfNotRunning ? null : (OutlookStatus.NotRunning, "Outlook is not running.");
    }
}
