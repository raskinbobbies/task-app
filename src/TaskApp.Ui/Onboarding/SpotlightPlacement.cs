namespace TaskApp.Ui.Onboarding;

/// <summary>Axis-aligned rectangle in overlay DIP coordinates.</summary>
public readonly record struct SpotlightRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// <summary>Computed spotlight cutout bounds and adjacent callout card coordinates inside the overlay.</summary>
public readonly record struct SpotlightLayout(SpotlightRect Cutout, double CalloutLeft, double CalloutTop, bool HasCutout);

/// <summary>
/// Pure-math helper that computes a padded spotlight cutout around a live UI target and places the
/// floating tour callout card adjacent to it (below, above, right, or left) without covering the target.
/// </summary>
public static class SpotlightPlacement
{
    public const double DefaultPadding = 8;
    public const double DefaultGap = 16;
    public const double DefaultMargin = 20;

    public static SpotlightLayout Compute(
        double overlayWidth,
        double overlayHeight,
        SpotlightRect? target,
        double cardWidth,
        double cardHeight,
        double padding = DefaultPadding,
        double gap = DefaultGap,
        double margin = DefaultMargin)
    {
        if (overlayWidth <= 0 || overlayHeight <= 0)
            return new SpotlightLayout(default, margin, margin, HasCutout: false);

        var maxLeft = Math.Max(margin, overlayWidth - margin - cardWidth);
        var maxTop = Math.Max(margin, overlayHeight - margin - cardHeight);

        if (target is not { IsEmpty: false } raw)
            return new SpotlightLayout(default, maxLeft, maxTop, HasCutout: false);

        var cx = Math.Max(0, raw.X - padding);
        var cy = Math.Max(0, raw.Y - padding);
        var cr = Math.Min(overlayWidth, raw.Right + padding);
        var cb = Math.Min(overlayHeight, raw.Bottom + padding);
        var cutout = new SpotlightRect(cx, cy, Math.Max(0, cr - cx), Math.Max(0, cb - cy));
        if (cutout.IsEmpty)
            return new SpotlightLayout(default, maxLeft, maxTop, HasCutout: false);

        double ClampX(double x) => Math.Clamp(x, margin, maxLeft);
        double ClampY(double y) => Math.Clamp(y, margin, maxTop);

        var centeredX = ClampX(cutout.X + (cutout.Width - cardWidth) / 2);
        var centeredY = ClampY(cutout.Y + (cutout.Height - cardHeight) / 2);

        // 1. Below the cutout
        var belowTop = cutout.Bottom + gap;
        if (belowTop + cardHeight + margin <= overlayHeight)
            return new SpotlightLayout(cutout, centeredX, belowTop, HasCutout: true);

        // 2. Above the cutout
        var aboveTop = cutout.Y - gap - cardHeight;
        if (aboveTop >= margin)
            return new SpotlightLayout(cutout, centeredX, aboveTop, HasCutout: true);

        // 3. To the right of the cutout
        var rightLeft = cutout.Right + gap;
        if (rightLeft + cardWidth + margin <= overlayWidth)
            return new SpotlightLayout(cutout, rightLeft, centeredY, HasCutout: true);

        // 4. To the left of the cutout
        var leftLeft = cutout.X - gap - cardWidth;
        if (leftLeft >= margin)
            return new SpotlightLayout(cutout, leftLeft, centeredY, HasCutout: true);

        // Fallback when the target leaves no side with full margin: choose the side with the most room and clamp.
        var spaceBelow = overlayHeight - cutout.Bottom;
        var spaceAbove = cutout.Y;
        var spaceRight = overlayWidth - cutout.Right;
        var spaceLeft = cutout.X;
        var maxSpace = Math.Max(Math.Max(spaceBelow, spaceAbove), Math.Max(spaceRight, spaceLeft));

        if (maxSpace == spaceBelow)
            return new SpotlightLayout(cutout, centeredX, ClampY(belowTop), HasCutout: true);
        if (maxSpace == spaceAbove)
            return new SpotlightLayout(cutout, centeredX, ClampY(aboveTop), HasCutout: true);
        if (maxSpace == spaceRight)
            return new SpotlightLayout(cutout, ClampX(rightLeft), centeredY, HasCutout: true);

        return new SpotlightLayout(cutout, ClampX(leftLeft), centeredY, HasCutout: true);
    }
}
