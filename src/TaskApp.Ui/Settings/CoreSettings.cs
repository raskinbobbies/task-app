using TaskApp.Core;

namespace TaskApp.Ui.Settings;

/// <summary>Core's options from settings: who the owner is, for the owner contact (contacts rule 1), and the reply offer.</summary>
public static class CoreSettings
{
    /// <summary><paramref name="current"/> with the owner's name, aliases and addresses from settings, trimmed and
    /// without blanks or repeats. A hand-edited settings.json can hold nulls.</summary>
    public static CoreOptions OptionsFor(AppSettings settings, CoreOptions? current = null, bool? switchShown = null)
    {
        // Fixed when the app starts (the sources are wired then): a later call keeps what the first one gave.
        var tracking = current?.TrackWaiting ?? WaitingOn(settings, switchShown);
        var addresses = Clean(settings.OwnerAddresses);
        return (current ?? new CoreOptions()) with
        {
            TrackWaiting = tracking,
            OwnerName = (settings.OwnerName ?? "").Trim(),
            OwnerAliases = Clean(settings.OwnerAliases),
            // A removed address is gone from every use at once, as an added one is. Only the waiting owner check keeps a
            // fallback: while tracking (fixed at start) and with no address left, it uses the last list there was, because
            // the Sent Items source stays wired and, with none, every sent mail would read "not the owner's" and the
            // watermark would pass them for good.
            OwnerAddresses = addresses,
            LastOwnerAddresses = !tracking ? [] : addresses.Length > 0 ? addresses : [.. current?.LastOwnerAddresses ?? []],
            OfferDoneOnReply = settings.OfferDoneOnReply,
            OfferDoneOnReplySince = settings.OfferDoneOnReply ? settings.OfferDoneOnReplySince : null,
        };
    }

    /// <summary>
    /// Settings as loaded (at start or after a hand edit), with <see cref="AppSettings.OfferDoneOnReplySince"/> set to
    /// <paramref name="now"/> when "Offer Done" is on with no time: switched on by editing settings.json. Missing must not
    /// mean "no limit", or with waiting on (no start-over) the next sweep would offer Done on replies sent while it was
    /// off. The same instance when nothing changes; the caller saves a changed one.
    /// </summary>
    public static AppSettings WithReplySwitchTime(AppSettings settings, DateTimeOffset now) =>
        settings.OfferDoneOnReply && settings.OfferDoneOnReplySince is null
            ? settings with { OfferDoneOnReplySince = now }
            : settings;

    /// <summary>
    /// Settings as loaded, with "Track what I ask others" turned on once for a file written before the release, when the
    /// switch was hidden and a stored <c>false</c> was only the default (<see cref="AppSettings.WaitingDefaultApplied"/>).
    /// From then on the file's value stands. The same instance when nothing changes; the caller saves a changed one.
    /// </summary>
    public static AppSettings WithWaitingDefault(AppSettings settings) =>
        settings.WaitingDefaultApplied ? settings : settings with { TrackWaiting = true, WaitingDefaultApplied = true };

    /// <summary>
    /// Tracking is on at this start and Sent Items hasn't been started over for it yet (<see cref="AppSettings.WaitingStartedOver"/>):
    /// the sent source starts at now, once, and the app then sets the marker. With no address tracking isn't on, so the start
    /// stays pending until one is added (in a session or later) and Task starts with it.
    /// </summary>
    public static bool WaitingNeedsStart(AppSettings settings, bool? switchShown = null) =>
        WaitingOn(settings, switchShown) && !settings.WaitingStartedOver;

    /// <summary>Waiting on others is on: the switch is offered, set, and there is an address to tell the owner's mail by.</summary>
    public static bool WaitingOn(AppSettings settings, bool? switchShown = null) =>
        (switchShown ?? WaitingSwitch.Shown) && settings.TrackWaiting && Clean(settings.OwnerAddresses).Length > 0;

    private static string[] Clean(IReadOnlyList<string>? values) =>
        (values ?? []).Select(v => (v ?? "").Trim()).Where(v => v.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
}
