namespace TaskApp.Ui.Settings;

/// <summary>
/// Whether "Track what I ask others" (waiting on others, docs/SENT-ITEMS.md F7) is offered at all. Released on 2026-12-13
/// (owner decision, on by default): the switch and the waiting screens show for everyone. <see cref="Released"/> stays as
/// the one place to turn it off again; while it is false the switch is not in Settings and a <c>TrackWaiting</c> typed
/// into settings.json is ignored. The <c>TASK_SHOW_WAITING</c> test override is gone: it only mattered while this was off.
/// </summary>
public static class WaitingSwitch
{
    /// <summary>The switch ships.</summary>
    public const bool Released = true;

    public static bool Shown => Released;
}
