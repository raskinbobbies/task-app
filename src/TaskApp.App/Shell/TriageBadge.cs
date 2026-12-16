using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using DrawingBitmap = System.Drawing.Bitmap;
using DrawingColor = System.Drawing.Color;
using DrawingFont = System.Drawing.Font;
using DrawingFontStyle = System.Drawing.FontStyle;
using DrawingGraphics = System.Drawing.Graphics;
using DrawingGraphicsUnit = System.Drawing.GraphicsUnit;
using DrawingIcon = System.Drawing.Icon;
using DrawingPixelFormat = System.Drawing.Imaging.PixelFormat;
using DrawingRectangle = System.Drawing.Rectangle;
using DrawingRectangleF = System.Drawing.RectangleF;
using DrawingSolidBrush = System.Drawing.SolidBrush;
using DrawingStringAlignment = System.Drawing.StringAlignment;
using DrawingStringFormat = System.Drawing.StringFormat;
using DrawingStringFormatFlags = System.Drawing.StringFormatFlags;
using DrawingSmoothingMode = System.Drawing.Drawing2D.SmoothingMode;
using DrawingInterpolationMode = System.Drawing.Drawing2D.InterpolationMode;
using DrawingPixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode;
using DrawingTextRenderingHint = System.Drawing.Text.TextRenderingHint;

namespace TaskApp.App.Shell;

/// <summary>
/// Renders triage count badges for the Windows taskbar overlay (<see cref="CreateOverlay"/>)
/// and the system tray icon (<see cref="CreateTrayIcon"/>).
/// </summary>
public static class TriageBadge
{
    private const double OverlaySize = 16.0;
    private static readonly Color AccentColor = Color.FromRgb(0x25, 0x63, 0xEB);
    private static readonly DrawingColor AccentDrawingColor = DrawingColor.FromArgb(0x25, 0x63, 0xEB);
    private static readonly SolidColorBrush AccentBrush = Freeze(new SolidColorBrush(AccentColor));
    private static readonly Pen RingPen = Freeze(new Pen(Brushes.White, 0.75));
    private static readonly Typeface BadgeTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly ConcurrentDictionary<string, ImageSource> OverlayCache = new(StringComparer.Ordinal);

    /// <summary>Formats a triage count for a compact icon badge: <c>null</c> for 0 or less, "1"–"9", or "9+".</summary>
    public static string? FormatCount(int count) => count switch
    {
        <= 0 => null,
        <= 9 => count.ToString(CultureInfo.InvariantCulture),
        _ => "9+",
    };

    /// <summary>
    /// Creates a crisp, frozen 16×16 vector <see cref="DrawingImage"/> suitable for <c>TaskbarItemInfo.Overlay</c>,
    /// or <c>null</c> when <paramref name="count"/> is 0 or less.
    /// </summary>
    public static ImageSource? CreateOverlay(int count)
    {
        if (FormatCount(count) is not { } label) return null;
        return OverlayCache.GetOrAdd(label, BuildOverlay);
    }

    private static ImageSource BuildOverlay(string label)
    {
        var group = new DrawingGroup();
        // Fixed 16x16 bounds so Windows scales the overlay consistently across DPIs.
        group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, OverlaySize, OverlaySize))));
        group.Children.Add(new GeometryDrawing(AccentBrush, RingPen, new EllipseGeometry(new Point(8, 8), 7.25, 7.25)));

        var fontSize = label.Length == 1 ? 10.5 : 8.2;
        var text = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            BadgeTypeface, fontSize, Brushes.White, pixelsPerDip: 1.0);
        var origin = new Point((OverlaySize - text.Width) / 2.0, (OverlaySize - text.Height) / 2.0 - 0.3);
        var textGeometry = text.BuildGeometry(origin);
        group.Children.Add(new GeometryDrawing(Brushes.White, null, textGeometry));

        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    /// <summary>
    /// Renders <paramref name="baseIcon"/> with a bottom-right cobalt badge showing <paramref name="label"/>.
    /// Returns an owned <see cref="DrawingIcon"/> whose <c>Dispose()</c> frees its GDI handle; the temporary
    /// <c>HICON</c> from <c>Bitmap.GetHicon()</c> is destroyed immediately via <c>DestroyIcon</c>.
    /// </summary>
    public static DrawingIcon CreateTrayIcon(DrawingIcon baseIcon, string label)
    {
        var size = Math.Max(16, baseIcon.Width);
        using var bitmap = new DrawingBitmap(size, size, DrawingPixelFormat.Format32bppArgb);
        using (var g = DrawingGraphics.FromImage(bitmap))
        {
            g.SmoothingMode = DrawingSmoothingMode.AntiAlias;
            g.InterpolationMode = DrawingInterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = DrawingPixelOffsetMode.HighQuality;
            g.TextRenderingHint = DrawingTextRenderingHint.AntiAliasGridFit;
            g.Clear(DrawingColor.Transparent);
            g.DrawIcon(baseIcon, new DrawingRectangle(0, 0, size, size));

            var badgeSize = Math.Max(10f, size * 0.66f);
            var x = size - badgeSize;
            var y = size - badgeSize;
            var badgeRect = new DrawingRectangleF(x, y, badgeSize, badgeSize);

            using var fill = new DrawingSolidBrush(AccentDrawingColor);
            g.FillEllipse(fill, badgeRect);

            var fontSize = (label.Length == 1 ? 0.68f : 0.52f) * badgeSize;
            using var font = new DrawingFont("Segoe UI", fontSize, DrawingFontStyle.Bold, DrawingGraphicsUnit.Pixel);
            using var textBrush = new DrawingSolidBrush(DrawingColor.White);
            using var format = new DrawingStringFormat
            {
                Alignment = DrawingStringAlignment.Center,
                LineAlignment = DrawingStringAlignment.Center,
                FormatFlags = DrawingStringFormatFlags.NoClip,
            };
            g.DrawString(label, font, textBrush, new DrawingRectangleF(x, y + 0.5f, badgeSize, badgeSize), format);
        }

        var hIcon = bitmap.GetHicon();
        try
        {
            using var temp = DrawingIcon.FromHandle(hIcon);
            return (DrawingIcon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}

/// <summary>
/// Tracks previously seen triage task IDs so background mail scans raise a quiet tray notification
/// only when newly extracted triage items arrive after initial startup settles.
/// </summary>
public sealed class TriageScanNotifier
{
    private readonly HashSet<Guid> _seen = [];
    private bool _initialized;

    /// <summary>
    /// Updates the seen set with <paramref name="currentTriageIds"/> and returns the quiet notification body
    /// when newly added items should notify, or <c>null</c> on initial startup, when nothing new arrived,
    /// or while active Triage is already shown.
    /// </summary>
    public string? Observe(IEnumerable<Guid> currentTriageIds, bool viewingActiveTriage)
    {
        if (!_initialized)
        {
            foreach (var id in currentTriageIds) _seen.Add(id);
            _initialized = true;
            return null;
        }

        var added = 0;
        foreach (var id in currentTriageIds)
        {
            if (_seen.Add(id)) added++;
        }

        if (added <= 0 || viewingActiveTriage) return null;
        return FormatMessage(added);
    }

    /// <summary>Singular/plural body for a quiet background-scan notification.</summary>
    public static string FormatMessage(int added) =>
        added == 1 ? "1 new ask to triage" : $"{added} new asks to triage";
}
