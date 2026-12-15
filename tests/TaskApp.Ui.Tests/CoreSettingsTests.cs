using TaskApp.Core;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Tests;

public class CoreSettingsTests
{
    [Fact]
    public void Owner_fields_come_from_settings_trimmed_and_other_options_are_kept()
    {
        var settings = new AppSettings
        {
            OwnerName = "  Alex Rivera ",
            OwnerAliases = ["Lex", " ", "lex", null!],
            OwnerAddresses = [" alex.rivera@example.test "],
        };
        var current = new CoreOptions { MorningHour = 8 };

        var options = CoreSettings.OptionsFor(settings, current);

        Assert.Equal("Alex Rivera", options.OwnerName);
        Assert.Equal(["Lex"], options.OwnerAliases);
        Assert.Equal(["alex.rivera@example.test"], options.OwnerAddresses);
        Assert.Equal(8, options.MorningHour);
    }

    [Fact]
    public void A_hand_edited_null_name_is_empty()
    {
        var options = CoreSettings.OptionsFor(new AppSettings { OwnerName = null!, OwnerAliases = null!, OwnerAddresses = null! });
        Assert.Equal("", options.OwnerName);
        Assert.Empty(options.OwnerAliases);
        Assert.Empty(options.OwnerAddresses);
    }

    [Fact]
    public void Offer_done_switched_on_by_hand_gets_the_load_time_never_no_limit()
    {
        var now = new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero);
        var earlier = now.AddDays(-2);

        // settings.json edited while Task was closed: on, no time. It gets now, so no reply sent before counts.
        var handEdited = new AppSettings { OfferDoneOnReply = true };
        var stamped = CoreSettings.WithReplySwitchTime(handEdited, now);
        Assert.Equal(now, stamped.OfferDoneOnReplySince);
        Assert.Equal(now, CoreSettings.OptionsFor(stamped).OfferDoneOnReplySince);

        // A time already kept, or the switch off: the same settings back, so nothing is saved.
        var kept = handEdited with { OfferDoneOnReplySince = earlier };
        Assert.Same(kept, CoreSettings.WithReplySwitchTime(kept, now));
        var off = new AppSettings();
        Assert.Same(off, CoreSettings.WithReplySwitchTime(off, now));
    }

    [Fact]
    public void A_removed_address_leaves_every_owner_use_at_once_while_waiting_is_off_or_on()
    {
        var both = new AppSettings { OwnerAddresses = ["alex.rivera@example.test", "alex@work.example.test"] };
        var one = both with { OwnerAddresses = ["alex.rivera@example.test"] };

        foreach (var track in new[] { false, true })
        {
            var first = CoreSettings.OptionsFor(both with { TrackWaiting = track }, switchShown: true);
            Assert.Equal(track, first.TrackWaiting);

            var after = CoreSettings.OptionsFor(one with { TrackWaiting = track }, first, switchShown: true);

            Assert.Equal(["alex.rivera@example.test"], after.OwnerAddresses); // the removed one is no longer the owner's
            Assert.Equal(track ? ["alex.rivera@example.test"] : [], after.LastOwnerAddresses); // the fallback follows the list while tracking
        }
    }

    [Fact]
    public void Removing_the_last_address_while_tracking_keeps_a_fallback_for_the_sent_owner_check_only()
    {
        var started = CoreSettings.OptionsFor(new AppSettings { TrackWaiting = true, OwnerAddresses = ["alex.rivera@example.test"] }, switchShown: true);
        Assert.True(started.TrackWaiting);

        var emptied = CoreSettings.OptionsFor(new AppSettings { TrackWaiting = true, OwnerAddresses = [] }, started, switchShown: true);

        Assert.Empty(emptied.OwnerAddresses); // the owner contact, replies and the rest see none
        Assert.Equal(["alex.rivera@example.test"], emptied.LastOwnerAddresses);
        // And a new one replaces the fallback.
        var other = CoreSettings.OptionsFor(new AppSettings { TrackWaiting = true, OwnerAddresses = ["alex@work.example.test"] }, emptied, switchShown: true);
        Assert.Equal(["alex@work.example.test"], other.OwnerAddresses);
        Assert.Equal(["alex@work.example.test"], other.LastOwnerAddresses);
    }

    [Fact]
    public void Without_tracking_there_is_no_fallback()
    {
        var first = CoreSettings.OptionsFor(new AppSettings { TrackWaiting = false, OwnerAddresses = ["alex.rivera@example.test"] }, switchShown: true);

        var emptied = CoreSettings.OptionsFor(new AppSettings { TrackWaiting = false }, first, switchShown: true);

        Assert.Empty(emptied.OwnerAddresses);
        Assert.Empty(emptied.LastOwnerAddresses);
    }
}
