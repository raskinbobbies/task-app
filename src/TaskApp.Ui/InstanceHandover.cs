namespace TaskApp.Ui;

/// <summary>How long each time-limited step of quitting may take before Task closes anyway.</summary>
public static class ExitTimeouts
{
    /// <summary>Stopping a voice recording and the speech model.</summary>
    public static readonly TimeSpan Speech = TimeSpan.FromSeconds(3);
    /// <summary>Stopping sync and the extraction model.</summary>
    public static readonly TimeSpan Sync = TimeSpan.FromSeconds(8);
    /// <summary>A capture that is still being saved.</summary>
    public static readonly TimeSpan PendingWrites = TimeSpan.FromSeconds(3);
    public static TimeSpan Total => Speech + Sync + PendingWrites;
    /// <summary>The limit for one step: a quarter when Windows ends the session, which allows an app about 5 s before it
    /// calls it unresponsive. Mail being read is cancelled well within it (<see cref="DrainFor"/>) and read again next
    /// time, with none of its tries used up.</summary>
    public static TimeSpan For(TimeSpan step, bool sessionEnding) => sessionEnding ? step / 4 : step;
    /// <summary>How long stopping sync lets the mail in flight finish before it cancels it, and then waits for other work.
    /// Part of <see cref="Sync"/>: the cancel and releasing the model must still fit in that step's limit.</summary>
    public static TimeSpan DrainFor(bool sessionEnding) => sessionEnding ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(3);
    /// <summary>For the exit steps with no time limit.</summary>
    public static readonly TimeSpan Margin = TimeSpan.FromSeconds(11);
}

/// <summary>How a launch that found Task already running ends (see <see cref="InstanceHandover"/>).</summary>
public enum InstanceStart
{
    /// <summary>No other copy (or the old one finished closing): this one runs.</summary>
    Primary,
    /// <summary>The running copy answered and took the command: this one exits.</summary>
    HandedOver,
    /// <summary>The old copy still holds the single-instance name but no longer answers (it is closing, or hung):
    /// this one tells the owner and exits.</summary>
    StillClosing,
}

/// <summary>
/// A launch while another copy holds the single-instance name. A copy that is quitting stops answering first and
/// gives the name up last (after sync and the store close, several seconds). So a relaunch that gets no answer
/// keeps trying, for up to <see cref="Wait"/>: it runs as soon as the name is free, hands over if the old copy
/// answers after all, and otherwise says Task is still closing instead of exiting without a word.
/// </summary>
public static class InstanceHandover
{
    /// <summary>Longer than a quit can take with every time-limited exit step running out
    /// (<see cref="ExitTimeouts.Total"/>), plus <see cref="ExitTimeouts.Margin"/> for the steps that have no limit
    /// (saving settings, closing the store, letting go of the model and Outlook).</summary>
    public static readonly TimeSpan Wait = ExitTimeouts.Total + ExitTimeouts.Margin;
    public static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(250);

    /// <summary>The message for <see cref="InstanceStart.StillClosing"/>.</summary>
    public const string StillClosingTitle = "Task is still closing";
    public const string StillClosingText = "Try again in a moment.";
    /// <summary>The only (disabled) item in the tray menu while that message shows.</summary>
    public const string StillClosingMenu = "Task is still closing…";

    /// <param name="tryClaim">Takes the single-instance name if it is free; true when this copy now holds it.</param>
    /// <param name="trySend">Sends the launch's command (one quick try); true when the running copy answered.</param>
    /// <param name="pause">Waits between tries (the real one sleeps; tests move a clock).</param>
    public static InstanceStart Resolve(Func<bool> tryClaim, Func<bool> trySend, TimeProvider clock, Action<TimeSpan> pause,
        TimeSpan? wait = null)
    {
        var deadline = clock.GetUtcNow() + (wait ?? Wait);
        while (true)
        {
            if (tryClaim()) return InstanceStart.Primary;
            if (trySend()) return InstanceStart.HandedOver;
            if (clock.GetUtcNow() >= deadline) return InstanceStart.StillClosing;
            pause(Pause);
        }
    }
}

/// <summary>
/// How long the single-instance listener waits after a failure. One bad launch costs 100 ms; failures in a row without
/// a launch getting through (the pipe can't be opened) double the wait up to <see cref="Longest"/>, and once there they
/// are no longer logged.
/// </summary>
public sealed class ListenRetry
{
    public static readonly TimeSpan First = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan Longest = TimeSpan.FromSeconds(30);
    private TimeSpan _next = First;

    /// <summary>A launch got through: the next failure is a first one again.</summary>
    public void Connected() => _next = First;

    public (TimeSpan Wait, bool Log) Failed()
    {
        var wait = _next;
        _next = wait * 2 < Longest ? wait * 2 : Longest;
        return (wait, wait < Longest);
    }
}
