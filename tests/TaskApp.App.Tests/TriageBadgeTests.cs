using System.Drawing;
using System.Windows.Media;
using TaskApp.App.Shell;

namespace TaskApp.App.Tests;

public class TriageBadgeTests
{
    [Theory]
    [InlineData(-5, null)]
    [InlineData(0, null)]
    [InlineData(1, "1")]
    [InlineData(5, "5")]
    [InlineData(9, "9")]
    [InlineData(10, "9+")]
    [InlineData(42, "9+")]
    public void FormatCount_formats_compact_badge_labels(int count, string? expected) =>
        Assert.Equal(expected, TriageBadge.FormatCount(count));

    [Fact]
    public void CreateOverlay_returns_null_for_zero_and_frozen_image_for_positive()
    {
        var result = WpfHost.Run(() =>
        {
            var zero = TriageBadge.CreateOverlay(0);
            var negative = TriageBadge.CreateOverlay(-1);
            var three = TriageBadge.CreateOverlay(3);
            var ten = TriageBadge.CreateOverlay(10);
            return (zero, negative, three, ten);
        });

        Assert.Null(result.zero);
        Assert.Null(result.negative);
        Assert.NotNull(result.three);
        Assert.True(result.three!.IsFrozen);
        Assert.IsType<DrawingImage>(result.three);
        Assert.NotNull(result.ten);
        Assert.True(result.ten!.IsFrozen);
    }

    [Fact]
    public void CreateTrayIcon_returns_owned_disposable_icon()
    {
        using var baseIcon = SystemIcons.Application;
        using var badged = TriageBadge.CreateTrayIcon(baseIcon, "3");
        Assert.NotEqual(IntPtr.Zero, badged.Handle);
        Assert.True(badged.Width >= 16);
        Assert.Equal(badged.Width, badged.Height);
    }

    [Fact]
    public void ScanNotifier_ignores_initial_load_and_fires_only_for_newly_added_ids()
    {
        var notifier = new TriageScanNotifier();
        var existing1 = Guid.NewGuid();
        var existing2 = Guid.NewGuid();
        var added1 = Guid.NewGuid();
        var added2 = Guid.NewGuid();
        var added3 = Guid.NewGuid();

        // Initial startup with existing triage items must not notify.
        Assert.Null(notifier.Observe([existing1, existing2], viewingActiveTriage: false));

        // Same set again: no notification.
        Assert.Null(notifier.Observe([existing1, existing2], viewingActiveTriage: false));

        // Count decreases (existing1 triaged): no notification.
        Assert.Null(notifier.Observe([existing2], viewingActiveTriage: false));

        // Already-seen item returns (e.g. undo): no notification.
        Assert.Null(notifier.Observe([existing1, existing2], viewingActiveTriage: false));

        // One newly extracted item arrives: singular copy.
        Assert.Equal("1 new ask to triage", notifier.Observe([existing1, existing2, added1], viewingActiveTriage: false));

        // Two more arrive together: plural copy.
        Assert.Equal("2 new asks to triage", notifier.Observe([existing1, existing2, added1, added2, added3], viewingActiveTriage: false));
    }

    [Fact]
    public void ScanNotifier_suppresses_when_already_on_active_triage_and_does_not_replay_later()
    {
        var notifier = new TriageScanNotifier();
        var initial = Guid.NewGuid();
        var arrivedOnTriage = Guid.NewGuid();

        Assert.Null(notifier.Observe([initial], viewingActiveTriage: false));

        // Arrives while user is actively viewing Triage: suppressed.
        Assert.Null(notifier.Observe([initial, arrivedOnTriage], viewingActiveTriage: true));

        // Later refresh after user leaves Triage: still no notification for that already-seen item.
        Assert.Null(notifier.Observe([initial, arrivedOnTriage], viewingActiveTriage: false));
    }
}
