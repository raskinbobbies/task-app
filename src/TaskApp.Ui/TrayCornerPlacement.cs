namespace TaskApp.Ui;

/// <summary>
/// Where a small window goes "next to the tray": in the corner of the tray monitor's work area nearest the
/// notification area. With the taskbar at the bottom that is bottom-right, at the top top-right, at the left
/// bottom-left, at the right bottom-right. Pure arithmetic in physical pixels; <c>ScreenPlacement</c> reads the real
/// rectangles and the monitor's scale and applies the result.
/// </summary>
public static class TrayCornerPlacement
{
    /// <summary>The largest size, in device-independent units, the window may take on this work area: its
    /// MaxWidth / MaxHeight there. A window that sizes to its content can't be shrunk by moving it, so the caller sets
    /// these, and the window then never reaches past the work area at this scale.</summary>
    public static (double Width, double Height) MaxSize(PixelRect work, int dpi) =>
        (WorkAreaFit.ToDip(work.Width, dpi), WorkAreaFit.ToDip(work.Height, dpi));

    /// <summary>The window's rectangle in the corner of <paramref name="work"/> nearest <paramref name="tray"/>, at the
    /// size it takes once capped to <see cref="MaxSize"/>.</summary>
    /// <param name="widthDip">The window's width in device-independent units.</param>
    /// <param name="heightDip">The window's height in device-independent units.</param>
    /// <param name="dpi">The tray monitor's scale: the window takes this size in pixels once it is there, even when it
    /// is on a monitor at another scale now.</param>
    /// <param name="work">The tray monitor's work area.</param>
    /// <param name="tray">The notification area (or the whole taskbar), or null when there is none: bottom-right then.
    /// A centre on the work area's middle line counts as the right or bottom side, so a whole taskbar gives the same
    /// corner as its notification area.</param>
    public static PixelRect Place(double widthDip, double heightDip, int dpi, PixelRect work, PixelRect? tray)
    {
        var (maxWidth, maxHeight) = MaxSize(work, dpi);
        var width = ToPixels(Math.Min(widthDip, maxWidth), dpi);
        var height = ToPixels(Math.Min(heightDip, maxHeight), dpi);
        var (right, bottom) = (true, true);
        if (tray is { } t)
        {
            // Doubled centres keep the comparison exact in whole pixels.
            right = t.Left + t.Right >= work.Left + work.Right;
            bottom = t.Top + t.Bottom >= work.Top + work.Bottom;
        }
        var left = right ? work.Right - width : work.Left;
        var top = bottom ? work.Bottom - height : work.Top;
        return new PixelRect(left, top, left + width, top + height);
    }

    /// <summary>A size in device-independent units as whole pixels at <paramref name="dpi"/>, rounded up so the window
    /// never reaches past the work area's edge. An unknown scale (0) counts as 100 %.</summary>
    public static int ToPixels(double dip, int dpi) =>
        (int)Math.Ceiling(Math.Round(dip * (dpi > 0 ? dpi : 96) / 96.0, 3));
}
