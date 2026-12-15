namespace TaskApp.Ui;

/// <summary>A rectangle in physical pixels (virtual-screen coordinates, so a monitor left of the primary is negative).</summary>
public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

/// <summary>
/// Where a window goes so that all of it, title bar and close button included, is inside a monitor's work area.
/// Pure arithmetic in pixels; the WPF shell (<c>ScreenPlacement</c>) reads the real rectangles and applies the result.
/// </summary>
public static class WorkAreaFit
{
    /// <summary>The window's rectangle moved and shrunk to lie inside <paramref name="work"/>, or centred in it.
    /// Never larger than the work area, so the top-left corner (the title bar) is always reachable.</summary>
    public static PixelRect Place(PixelRect window, PixelRect work, bool center = false)
    {
        var width = Math.Min(window.Width, work.Width);
        var height = Math.Min(window.Height, work.Height);
        var left = center ? work.Left + (work.Width - width) / 2 : Math.Clamp(window.Left, work.Left, work.Right - width);
        var top = center ? work.Top + (work.Height - height) / 2 : Math.Clamp(window.Top, work.Top, work.Bottom - height);
        return new PixelRect(left, top, left + width, top + height);
    }

    /// <summary>What a maximised window may show: the work area. An auto-hide taskbar takes nothing from that, and Windows
    /// doesn't slide it in over a window that fills the whole screen, so its edge keeps a 2 px sliver.</summary>
    public static PixelRect Maximised(PixelRect work, bool hidesLeft, bool hidesTop, bool hidesRight, bool hidesBottom) => new(
        work.Left + (hidesLeft ? 2 : 0), work.Top + (hidesTop ? 2 : 0), work.Right - (hidesRight ? 2 : 0), work.Bottom - (hidesBottom ? 2 : 0));

    /// <summary>An edge drag stopped at the work area's size: the dragged edge (<paramref name="left"/> or the right one,
    /// <paramref name="top"/> or the bottom one) stops, the opposite one stays.</summary>
    public static PixelRect CapSizing(PixelRect window, PixelRect work, bool left, bool top)
    {
        var (width, height) = (Math.Min(window.Width, work.Width), Math.Min(window.Height, work.Height));
        return new PixelRect(
            left ? window.Right - width : window.Left, top ? window.Bottom - height : window.Top,
            left ? window.Right : window.Left + width, top ? window.Bottom : window.Top + height);
    }

    /// <summary>The left edge of a window about to widen to <paramref name="width"/>, moved only as far as keeps its right edge,
    /// with the close button, in the work area.</summary>
    public static int LeftToWiden(PixelRect window, int width, PixelRect work) => Math.Min(window.Left, work.Right - width);

    /// <summary>Whether the window is in the work area, or past it by no more than <paramref name="margin"/> on any side.</summary>
    public static bool IsInside(PixelRect window, PixelRect work, int margin) =>
        window.Left >= work.Left - margin && window.Top >= work.Top - margin
        && window.Right <= work.Right + margin && window.Bottom <= work.Bottom + margin;

    /// <summary>The largest whole device-independent size that fits <paramref name="pixels"/> at <paramref name="dpi"/>.</summary>
    public static double ToDip(int pixels, int dpi) => Math.Floor(pixels * 96.0 / Math.Max(dpi, 1));

    /// <summary>A window's MinHeight / MinWidth, lowered when the work area is smaller than it. Windows refuses to size
    /// a window below its minimum, so a minimum taller than the work area pushes the window off the screen.</summary>
    public static double FitMinimum(double minimumDip, int workPixels, int dpi) =>
        Math.Min(minimumDip, ToDip(workPixels, dpi));
}

/// <summary>
/// The height a window takes when its work area is shorter than it: shrinks to fit, remembers the height from before,
/// and grows back to it only where the caller allows (a new monitor, a scale change, a display change), never while the
/// user is dragging an edge, and not at all once the user has chosen a height themselves. The main window, which is
/// as free in width, has a second one for its width.
/// </summary>
public sealed class HeightFitter(double height)
{
    private double _preferred = height;
    private bool _shrunk;

    /// <summary>The height saved from last time. Windows may open the window smaller on a small desktop, so it is told,
    /// not read from the window.</summary>
    public void Restore(double height) => (_preferred, _shrunk) = (height, true);

    /// <param name="current">The window's height now.</param>
    /// <param name="available">The work area's height.</param>
    /// <param name="mayGrow">False while the window is being moved by hand: only ever shrinks then.</param>
    public double Fit(double current, double available, bool mayGrow)
    {
        if (current > available)
        {
            if (!_shrunk) _preferred = current;
            _shrunk = true;
            return available;
        }
        if (!_shrunk || !mayGrow) return current;
        var target = Math.Min(_preferred, available);
        _shrunk = target < _preferred;
        return Math.Max(current, target);
    }

    /// <summary>The height the user last dragged the window to; null until they have. A height the fitter set
    /// itself (shrunk to a short work area) is never this.</summary>
    public double? UserHeight { get; private set; }

    /// <summary>The user resized the window: that height is theirs, so nothing grows it back.</summary>
    /// <param name="height">The height they dragged to, for <see cref="UserHeight"/>.</param>
    public void UserResized(double? height = null)
    {
        _shrunk = false;
        if (height is not null) UserHeight = height;
    }
}
