namespace TaskApp.Ui.Tests;

/// <summary>Where a window goes so its title bar and close button stay on screen, at the work areas laptops really
/// have. A 440 x 600 DIP main window is 660 x 900 px at 150 % (144 dpi).</summary>
public class WorkAreaFitTests
{
    private static int Px(double dip, int dpi) => (int)Math.Round(dip * dpi / 96.0);

    private static PixelRect Window(int left, int top, double widthDip, double heightDip, int dpi) =>
        new(left, top, left + Px(widthDip, dpi), top + Px(heightDip, dpi));

    private static void AssertInside(PixelRect window, PixelRect work)
    {
        Assert.True(window.Left >= work.Left && window.Top >= work.Top && window.Right <= work.Right && window.Bottom <= work.Bottom,
            $"{window} is not inside {work}");
    }

    [Fact]
    public void A_1366_by_768_laptop_at_150_percent_shrinks_the_600_DIP_window_to_the_work_area()
    {
        // 768 px minus a 60 px taskbar at the bottom: 708 px, 472 DIP. CenterScreen would have put the window at y = -96.
        var work = new PixelRect(0, 0, 1366, 708);
        var placed = WorkAreaFit.Place(Window(353, -96, 440, 600, 144), work);
        AssertInside(placed, work);
        Assert.Equal(0, placed.Top);
        Assert.Equal(708, placed.Height);
        Assert.Equal(660, placed.Width);
    }

    [Fact]
    public void A_1280_by_720_laptop_at_125_percent_keeps_the_window_whole()
    {
        var work = new PixelRect(0, 0, 1280, 720 - 50); // 670 px = 536 DIP: the 600 DIP (750 px) window is too tall
        var placed = WorkAreaFit.Place(Window(365, -40, 440, 600, 120), work);
        AssertInside(placed, work);
        Assert.Equal(0, placed.Top);
        Assert.Equal(670, placed.Height);
    }

    [Fact]
    public void A_window_that_fits_is_left_where_it_is()
    {
        var work = new PixelRect(0, 0, 1920, 1040);
        var window = Window(500, 100, 440, 600, 96);
        Assert.Equal(window, WorkAreaFit.Place(window, work));
    }

    [Fact]
    public void A_window_remembered_on_a_second_monitor_that_is_gone_comes_back_to_the_one_left()
    {
        var work = new PixelRect(0, 0, 1366, 708);
        var placed = WorkAreaFit.Place(Window(2300, 200, 440, 600, 144), work); // was on a monitor right of the laptop
        AssertInside(placed, work);
        Assert.Equal(work.Right, placed.Right);
    }

    [Fact]
    public void A_monitor_left_of_the_primary_at_negative_coordinates_keeps_a_window_on_it_whole()
    {
        var work = new PixelRect(-1920, 0, 0, 1040);
        var placed = WorkAreaFit.Place(Window(-2100, 1000, 440, 600, 96), work); // off its left edge and bottom
        AssertInside(placed, work);
        Assert.Equal(-1920, placed.Left);
        Assert.Equal(1040 - 600, placed.Top);
    }

    [Fact]
    public void A_taskbar_at_the_top_keeps_the_title_bar_below_it()
    {
        var work = new PixelRect(0, 48, 1366, 768); // 48 px taskbar on top
        var placed = WorkAreaFit.Place(Window(300, 0, 440, 600, 100), work);
        AssertInside(placed, work);
        Assert.Equal(48, placed.Top);
    }

    [Fact]
    public void Centring_uses_the_work_area_not_the_screen()
    {
        var work = new PixelRect(0, 48, 1366, 768);
        var placed = WorkAreaFit.Place(new PixelRect(0, 0, 400, 200), work, center: true);
        Assert.Equal(new PixelRect(483, 308, 883, 508), placed);
    }

    [Theory]
    [InlineData(420, 708, 144, 420)]   // 150 %: 472 DIP of work area, the 420 DIP minimum stays
    [InlineData(420, 640, 192, 320)]   // 200 %: 320 DIP of work area, the minimum comes down so the window can shrink to it
    [InlineData(420, 640, 168, 365)]   // 175 %
    public void The_minimum_height_never_exceeds_the_work_area(double minimumDip, int workPixels, int dpi, double expected)
    {
        var fitted = WorkAreaFit.FitMinimum(minimumDip, workPixels, dpi);
        Assert.Equal(expected, fitted);
        Assert.True(Px(fitted, dpi) <= workPixels);
    }

    [Fact]
    public void A_height_the_user_drags_to_is_not_grown_back_to_the_fitted_one()
    {
        // 1366x768 at 150 %: 472 DIP of work area, window 600. Shrunk to 472, then the user drags the top edge down to 430.
        var fitter = new HeightFitter(600);
        Assert.Equal(472, fitter.Fit(600, 472, mayGrow: true));
        fitter.UserResized();
        Assert.Equal(430, fitter.Fit(430, 472, mayGrow: true));
        Assert.Equal(430, fitter.Fit(430, 472, mayGrow: false));
    }

    [Fact]
    public void Only_a_height_the_user_dragged_to_counts_as_theirs()
    {
        var fitter = new HeightFitter(680);
        Assert.Null(fitter.UserHeight);
        Assert.Equal(560, fitter.Fit(680, 560, mayGrow: true)); // shrunk to a short work area: not the user's
        Assert.Null(fitter.UserHeight);

        fitter.UserResized(520);
        Assert.Equal(520, fitter.UserHeight);
        Assert.Equal(520, fitter.Fit(520, 900, mayGrow: true));
        Assert.Equal(480, fitter.Fit(520, 480, mayGrow: true)); // shrunk again later: still 520 is theirs
        Assert.Equal(520, fitter.UserHeight);
    }

    [Fact]
    public void Moving_the_window_only_shrinks_it_never_grows_it()
    {
        var fitter = new HeightFitter(600);
        Assert.Equal(472, fitter.Fit(600, 472, mayGrow: true));
        Assert.Equal(472, fitter.Fit(472, 900, mayGrow: false)); // LocationChanged on a bigger monitor: no change
        Assert.Equal(300, fitter.Fit(300, 900, mayGrow: false));
    }

    [Fact]
    public void A_shrunk_window_grows_back_to_the_height_it_had_before_not_the_XAML_one()
    {
        var fitter = new HeightFitter(600);
        Assert.Equal(472, fitter.Fit(560, 472, mayGrow: true)); // the user had made it 560 before it was shrunk
        Assert.Equal(560, fitter.Fit(472, 900, mayGrow: true)); // docked again: back to 560
        Assert.Equal(560, fitter.Fit(560, 900, mayGrow: true)); // and stays
    }

    [Fact]
    public void A_window_that_fits_is_left_alone_on_every_path()
    {
        var fitter = new HeightFitter(600);
        Assert.Equal(550, fitter.Fit(550, 900, mayGrow: true));
        Assert.Equal(550, fitter.Fit(550, 900, mayGrow: false));
    }

    [Fact]
    public void A_second_shrink_after_the_user_resized_grows_back_to_the_users_height()
    {
        var fitter = new HeightFitter(600);
        Assert.Equal(472, fitter.Fit(600, 472, mayGrow: true));
        fitter.UserResized();                                    // the user dragged it to 430
        Assert.Equal(400, fitter.Fit(430, 400, mayGrow: false)); // a smaller monitor: shrinks again
        Assert.Equal(430, fitter.Fit(400, 900, mayGrow: true));  // back on a big one: 430, theirs, not 600
    }

    [Fact]
    public void A_drag_onto_the_small_panel_and_back_returns_to_600()
    {
        // A move is not a resize (UserResized is not called): the window shrinks to 472 and grows back to 600.
        var fitter = new HeightFitter(600);
        Assert.Equal(472, fitter.Fit(600, 472, mayGrow: false));
        Assert.Equal(600, fitter.Fit(472, 1000, mayGrow: true));
    }

    [Fact]
    public void Maximised_leaves_a_sliver_only_where_a_taskbar_hides()
    {
        var laptop = new PixelRect(0, 0, 1920, 1008);
        Assert.Equal(laptop, WorkAreaFit.Maximised(laptop, false, false, false, false));
        Assert.Equal(new PixelRect(0, 0, 1920, 1006), WorkAreaFit.Maximised(laptop, false, false, false, hidesBottom: true));
        Assert.Equal(new PixelRect(1922, -198, 4478, 1192), WorkAreaFit.Maximised(new PixelRect(1920, -200, 4480, 1192), true, true, true, false));
    }

    [Fact]
    public void A_window_that_grows_back_keeps_its_right_edge_on_the_monitor()
    {
        var wide = new PixelRect(0, 0, 2560, 1392);
        Assert.Equal(360, WorkAreaFit.LeftToWiden(new PixelRect(800, 100, 2720, 900), 2200, wide)); // shrunk to 1920, dropped at 800
        Assert.Equal(100, WorkAreaFit.LeftToWiden(new PixelRect(100, 100, 2020, 900), 2200, wide)); // fits where it is
        Assert.Equal(-300, WorkAreaFit.LeftToWiden(new PixelRect(-300, 100, 1620, 900), 2200, wide)); // half off to the left: theirs
    }

    [Fact]
    public void A_snapped_window_may_reach_past_the_work_area_by_its_frame()
    {
        var work = new PixelRect(0, 0, 1920, 1032);
        Assert.True(WorkAreaFit.IsInside(new PixelRect(-8, 0, 968, 1040), work, 8)); // the left half
        Assert.False(WorkAreaFit.IsInside(new PixelRect(1912, 0, 2888, 1040), work, 8)); // snapped on a monitor that is gone
    }

    [Fact]
    public void An_edge_drag_stops_at_the_work_area_size_on_the_dragged_side()
    {
        var laptop = new PixelRect(0, 0, 1920, 1008);
        var window = new PixelRect(-400, -100, 1800, 1000); // 2200 wide, 1100 high
        Assert.Equal(new PixelRect(-120, -8, 1800, 1000), WorkAreaFit.CapSizing(window, laptop, left: true, top: true));
        Assert.Equal(new PixelRect(-400, -100, 1520, 908), WorkAreaFit.CapSizing(window, laptop, left: false, top: false));
    }
}
