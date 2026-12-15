namespace TaskApp.Ui.Tests;

/// <summary>The meeting prompt (552 DIP wide, about 180 DIP tall) next to the tray, on monitor layouts a laptop with an
/// external screen really has. Rectangles are physical pixels in virtual-screen coordinates.</summary>
public class TrayCornerPlacementTests
{
    private const double W = 552, H = 180;

    private static void AssertInside(PixelRect window, PixelRect work) =>
        Assert.True(window.Left >= work.Left && window.Top >= work.Top && window.Right <= work.Right && window.Bottom <= work.Bottom,
            $"{window} is not inside {work}");

    [Fact]
    public void Taskbar_at_the_bottom_at_100_percent_puts_it_bottom_right()
    {
        var work = new PixelRect(0, 0, 1920, 1032);
        var tray = new PixelRect(1700, 1032, 1920, 1080);
        Assert.Equal(new PixelRect(1368, 852, 1920, 1032), TrayCornerPlacement.Place(W, H, 96, work, tray));
    }

    [Fact]
    public void At_150_percent_the_size_is_in_that_monitors_pixels()
    {
        // 552 x 180 DIP is 828 x 270 px at 144 dpi.
        var work = new PixelRect(0, 0, 2880, 1728);
        var tray = new PixelRect(2500, 1728, 2880, 1800);
        var placed = TrayCornerPlacement.Place(W, H, 144, work, tray);
        Assert.Equal(new PixelRect(2052, 1458, 2880, 1728), placed);
    }

    [Fact]
    public void Tray_on_a_monitor_left_of_the_primary_uses_negative_coordinates()
    {
        // The laptop panel at 150 % sits left of a 100 % external screen; the taskbar's tray is on the laptop.
        var work = new PixelRect(-1920, 0, 0, 1128);
        var tray = new PixelRect(-400, 1128, 0, 1200);
        var placed = TrayCornerPlacement.Place(W, H, 144, work, tray);
        Assert.Equal(new PixelRect(-828, 858, 0, 1128), placed);
        AssertInside(placed, work);
    }

    [Fact]
    public void Tray_on_a_monitor_above_the_primary_uses_negative_coordinates()
    {
        var work = new PixelRect(-200, -1440, 2360, -48);
        var tray = new PixelRect(2000, -48, 2360, 0);
        var placed = TrayCornerPlacement.Place(W, H, 120, work, tray);
        // 690 x 225 px at 125 %.
        Assert.Equal(new PixelRect(1670, -273, 2360, -48), placed);
    }

    [Fact]
    public void Size_comes_from_the_tray_monitors_scale_not_the_one_the_window_is_on()
    {
        // The window is on a 100 % screen now; the tray is on a 175 % panel. Placing it with its 100 % pixel size
        // would leave its bottom below the work area once Windows rescales it.
        var work = new PixelRect(0, 0, 2560, 1536);
        var tray = new PixelRect(2200, 1536, 2560, 1600);
        var placed = TrayCornerPlacement.Place(W, H, 168, work, tray);
        Assert.Equal(new PixelRect(2560 - 966, 1536 - 315, 2560, 1536), placed);
    }

    [Fact]
    public void Taskbar_at_the_top_puts_it_top_right()
    {
        var work = new PixelRect(0, 48, 1920, 1080);
        var tray = new PixelRect(1700, 0, 1920, 48);
        Assert.Equal(new PixelRect(1368, 48, 1920, 228), TrayCornerPlacement.Place(W, H, 96, work, tray));
    }

    [Fact]
    public void Taskbar_at_the_left_puts_it_bottom_left()
    {
        var work = new PixelRect(62, 0, 1920, 1080);
        var tray = new PixelRect(0, 800, 62, 1080);
        Assert.Equal(new PixelRect(62, 900, 614, 1080), TrayCornerPlacement.Place(W, H, 96, work, tray));
    }

    [Fact]
    public void Taskbar_at_the_right_puts_it_bottom_right()
    {
        var work = new PixelRect(0, 0, 1858, 1080);
        var tray = new PixelRect(1858, 800, 1920, 1080);
        Assert.Equal(new PixelRect(1306, 900, 1858, 1080), TrayCornerPlacement.Place(W, H, 96, work, tray));
    }

    [Theory]
    [InlineData(0, 1032, 1920, 1080, 0, 0, 1920, 1032, true, true)] // bottom
    [InlineData(0, 0, 1920, 48, 0, 48, 1920, 1080, true, false)] // top
    [InlineData(0, 0, 62, 1080, 62, 0, 1920, 1080, false, true)] // left
    [InlineData(1858, 0, 1920, 1080, 0, 0, 1858, 1080, true, true)] // right
    public void A_whole_taskbar_gives_the_same_corner_as_its_tray(
        int l, int t, int r, int b, int wl, int wt, int wr, int wb, bool right, bool bottom)
    {
        var work = new PixelRect(wl, wt, wr, wb);
        var placed = TrayCornerPlacement.Place(W, H, 96, work, new PixelRect(l, t, r, b));
        AssertInside(placed, work);
        Assert.Equal(right, placed.Right == work.Right);
        Assert.Equal(bottom, placed.Bottom == work.Bottom);
    }

    [Fact]
    public void An_auto_hidden_taskbar_leaves_the_work_area_whole_and_still_goes_bottom_right()
    {
        var work = new PixelRect(0, 0, 1920, 1080);
        var tray = new PixelRect(1700, 1078, 1920, 1080); // the two-pixel strip Windows keeps on screen
        Assert.Equal(new PixelRect(1368, 900, 1920, 1080), TrayCornerPlacement.Place(W, H, 96, work, tray));
    }

    [Fact]
    public void No_tray_goes_bottom_right()
    {
        var work = new PixelRect(-1280, 0, 0, 984);
        Assert.Equal(new PixelRect(-552, 804, 0, 984), TrayCornerPlacement.Place(W, H, 96, work, tray: null));
    }

    [Fact]
    public void A_work_area_smaller_than_the_window_keeps_it_inside()
    {
        // 552 x 180 DIP at 200 % is 1104 x 360 px, larger than an 801 x 301 px work area. The window is capped to
        // 400 x 150 DIP (MaxWidth / MaxHeight), which it really takes: 800 x 300 px, inside the work area.
        var work = new PixelRect(100, 100, 901, 401);
        var (maxWidth, maxHeight) = TrayCornerPlacement.MaxSize(work, 192);
        Assert.Equal((400.0, 150.0), (maxWidth, maxHeight));
        var placed = TrayCornerPlacement.Place(W, H, 192, work, new PixelRect(800, 401, 901, 440));
        Assert.Equal(new PixelRect(101, 101, 901, 401), placed);
        Assert.Equal(TrayCornerPlacement.ToPixels(Math.Min(W, maxWidth), 192), placed.Width);
        Assert.Equal(TrayCornerPlacement.ToPixels(Math.Min(H, maxHeight), 192), placed.Height);
    }

    [Theory]
    [InlineData(96, 701)]
    [InlineData(120, 701)]
    [InlineData(144, 701)]
    [InlineData(168, 701)]
    [InlineData(144, 299)]
    public void A_window_capped_to_the_work_area_never_reaches_past_it(int dpi, int workHeight)
    {
        // A tall prompt (larger text, long transcript) on a short work area: whatever scale, the capped height in
        // pixels fits.
        var work = new PixelRect(0, 0, 1366, workHeight);
        var (_, maxHeight) = TrayCornerPlacement.MaxSize(work, dpi);
        Assert.True(TrayCornerPlacement.ToPixels(maxHeight, dpi) <= workHeight);
        AssertInside(TrayCornerPlacement.Place(W, 2000, dpi, work, tray: null), work);
    }

    [Theory]
    [InlineData(552, 96, 552)]
    [InlineData(552, 120, 690)]
    [InlineData(552, 144, 828)]
    [InlineData(552, 168, 966)]
    [InlineData(180.5, 144, 271)] // 270.75 rounds up, so the window never spills past the edge
    [InlineData(100, 0, 100)] // an unknown scale counts as 100 %
    public void Sizes_round_up_to_whole_pixels(double dip, int dpi, int pixels) =>
        Assert.Equal(pixels, TrayCornerPlacement.ToPixels(dip, dpi));
}
