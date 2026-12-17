using TaskApp.Ui.Onboarding;

namespace TaskApp.Ui.Tests;

public sealed class SpotlightPlacementTests
{
    [Fact]
    public void Places_callout_below_target_when_room_exists_and_pads_cutout()
    {
        var target = new SpotlightRect(260, 80, 480, 52);
        var layout = SpotlightPlacement.Compute(1160, 720, target, cardWidth: 400, cardHeight: 220);

        Assert.True(layout.HasCutout);
        Assert.Equal(new SpotlightRect(252, 72, 496, 68), layout.Cutout);
        Assert.True(layout.CalloutTop >= layout.Cutout.Bottom + SpotlightPlacement.DefaultGap);
        Assert.InRange(layout.CalloutLeft, SpotlightPlacement.DefaultMargin, 1160 - SpotlightPlacement.DefaultMargin - 400);
        Assert.False(Overlaps(layout.Cutout, new SpotlightRect(layout.CalloutLeft, layout.CalloutTop, 400, 220)));
    }

    [Fact]
    public void Places_callout_above_target_when_near_bottom_edge()
    {
        var target = new SpotlightRect(260, 560, 480, 60);
        var layout = SpotlightPlacement.Compute(1160, 720, target, cardWidth: 400, cardHeight: 220);

        Assert.True(layout.HasCutout);
        Assert.True(layout.CalloutTop + 220 <= layout.Cutout.Y - SpotlightPlacement.DefaultGap);
        Assert.True(layout.CalloutTop >= SpotlightPlacement.DefaultMargin);
        Assert.False(Overlaps(layout.Cutout, new SpotlightRect(layout.CalloutLeft, layout.CalloutTop, 400, 220)));
    }

    [Fact]
    public void Places_callout_to_the_left_when_tall_target_is_on_right_column()
    {
        // Today's plan column on the right side of Now
        var target = new SpotlightRect(760, 80, 340, 560);
        var layout = SpotlightPlacement.Compute(1160, 720, target, cardWidth: 400, cardHeight: 220);

        Assert.True(layout.HasCutout);
        Assert.True(layout.CalloutLeft + 400 <= layout.Cutout.X - SpotlightPlacement.DefaultGap);
        Assert.True(layout.CalloutLeft >= SpotlightPlacement.DefaultMargin);
        Assert.False(Overlaps(layout.Cutout, new SpotlightRect(layout.CalloutLeft, layout.CalloutTop, 400, 220)));
    }

    [Fact]
    public void Places_callout_to_the_right_when_tall_target_is_on_left_side()
    {
        // Sidebar / left column target
        var target = new SpotlightRect(16, 60, 200, 580);
        var layout = SpotlightPlacement.Compute(1160, 720, target, cardWidth: 400, cardHeight: 220);

        Assert.True(layout.HasCutout);
        Assert.True(layout.CalloutLeft >= layout.Cutout.Right + SpotlightPlacement.DefaultGap);
        Assert.True(layout.CalloutLeft + 400 <= 1160 - SpotlightPlacement.DefaultMargin);
        Assert.False(Overlaps(layout.Cutout, new SpotlightRect(layout.CalloutLeft, layout.CalloutTop, 400, 220)));
    }

    [Fact]
    public void Clamps_callout_inside_window_for_top_right_refresh_button()
    {
        var target = new SpotlightRect(1090, 24, 32, 32);
        var layout = SpotlightPlacement.Compute(1160, 720, target, cardWidth: 400, cardHeight: 210);

        Assert.True(layout.HasCutout);
        Assert.True(layout.CalloutLeft + 400 <= 1160 - SpotlightPlacement.DefaultMargin);
        Assert.True(layout.CalloutTop >= layout.Cutout.Bottom + SpotlightPlacement.DefaultGap);
        Assert.False(Overlaps(layout.Cutout, new SpotlightRect(layout.CalloutLeft, layout.CalloutTop, 400, 210)));
    }

    [Fact]
    public void Falls_back_to_bottom_right_without_cutout_when_target_is_missing()
    {
        var layout = SpotlightPlacement.Compute(1160, 720, null, cardWidth: 400, cardHeight: 220);

        Assert.False(layout.HasCutout);
        Assert.True(layout.Cutout.IsEmpty);
        Assert.Equal(1160 - SpotlightPlacement.DefaultMargin - 400, layout.CalloutLeft);
        Assert.Equal(720 - SpotlightPlacement.DefaultMargin - 220, layout.CalloutTop);
    }

    private static bool Overlaps(SpotlightRect a, SpotlightRect b) =>
        a.X < b.Right && a.Right > b.X && a.Y < b.Bottom && a.Bottom > b.Y;
}
