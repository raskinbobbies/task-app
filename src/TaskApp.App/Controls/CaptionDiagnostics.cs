using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TaskApp.App.Controls;

/// <summary>
/// One app.log line per <c>Window.Panel</c> window about its title-bar minimise and close glyphs: when the window
/// first shows and after each DPI change. The owner's laptop showed blank glyphs that no test here reproduces; the
/// line tells whether WPF itself draws them (<c>ink</c>: pixels the glyph alone renders) or something covers them.
/// No user data.
/// </summary>
public static class CaptionDiagnostics
{
    /// <summary>Where the line goes; tests swap it so they never write the real log.</summary>
    public static Action<string> Log { get; set; } = AppLog.Write;

    internal static void Attach(Window window)
    {
        // Once, after the first layout and render pass (ContentRendered isn't raised for every window, e.g. off screen).
        RoutedEventHandler? loaded = null;
        loaded = (_, _) =>
        {
            window.Loaded -= loaded;
            window.Dispatcher.BeginInvoke(() => Write(window, "first show"), System.Windows.Threading.DispatcherPriority.ContextIdle);
        };
        window.Loaded += loaded;
        // After the layout pass for the new scale.
        window.DpiChanged += (_, e) => window.Dispatcher.BeginInvoke(
            () => Write(window, $"dpi {e.OldDpi.PixelsPerInchX:0}->{e.NewDpi.PixelsPerInchX:0}"),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    private static void Write(Window window, string when)
    {
        try { Log($"caption glyphs ({when}): {Report(window)}"); }
        catch (Exception ex) { AppLog.Error("caption diagnostics", ex); }
    }

    /// <summary>The state of both caption glyphs in a <c>Window.Panel</c> window, for the log.</summary>
    public static string Report(Window window)
    {
        var dpi = VisualTreeHelper.GetDpi(window);
        var parts = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture,
                $"dpi={dpi.PixelsPerInchX:0} window={window.ActualWidth:0.#}x{window.ActualHeight:0.#} tier={RenderCapability.Tier >> 16}"),
        };
        parts.Add($"minimise: {Describe(window, CaptionButton(window, SystemCommands.MinimizeWindowCommand))}");
        parts.Add($"close: {Describe(window, CaptionButton(window, SystemCommands.CloseWindowCommand))}");
        return string.Join("; ", parts);
    }

    /// <summary>The title-bar button that sends <paramref name="command"/> (the close button stays unnamed, see
    /// <c>WindowFrameTests</c>).</summary>
    public static Button? CaptionButton(DependencyObject root, ICommand command)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button b && ReferenceEquals(b.Command, command)) return b;
            if (child is ContentPresenter) continue; // the window's content, not its frame
            if (CaptionButton(child, command) is { } found) return found;
        }
        return null;
    }

    private static string Describe(Window window, Button? button)
    {
        if (button is null) return "missing";
        if (button.Template?.FindName("Glyph", button) is not Icon glyph) return $"no glyph (visible={button.IsVisible})";
        var data = glyph.Data is { } g ? $"bounds={Format(g.Bounds)}" : "data=null";
        var brush = glyph.Foreground is SolidColorBrush s ? $"#{s.Color.A:X2}{s.Color.R:X2}{s.Color.G:X2}{s.Color.B:X2}@{s.Opacity:0.##}"
            : glyph.Foreground?.GetType().Name ?? "null";
        var at = glyph.IsVisible ? Format(glyph.TransformToAncestor(window).TransformBounds(new Rect(glyph.RenderSize))) : "-";
        return string.Create(CultureInfo.InvariantCulture,
            $"size={glyph.ActualWidth:0.#}x{glyph.ActualHeight:0.#} {data} fg={brush} visible={glyph.IsVisible} opacity={glyph.Opacity:0.##} at={at} ink={Ink(glyph)}");
    }

    /// <summary>Pixels the glyph's own drawing covers when rendered alone at its DPI (0: nothing drawn).</summary>
    internal static int Ink(Icon glyph)
    {
        if (glyph.ActualWidth <= 0 || glyph.ActualHeight <= 0) return 0;
        var dpi = VisualTreeHelper.GetDpi(glyph);
        var w = (int)Math.Ceiling(glyph.ActualWidth * dpi.DpiScaleX);
        var h = (int)Math.Ceiling(glyph.ActualHeight * dpi.DpiScaleY);
        // What the glyph's OnRender produced, in its own coordinates.
        if (VisualTreeHelper.GetDrawing(glyph) is not { } drawing) return 0;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) dc.DrawDrawing(drawing);
        var bitmap = new RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixels = new byte[w * h * 4];
        bitmap.CopyPixels(pixels, w * 4, 0);
        var ink = 0;
        for (var i = 3; i < pixels.Length; i += 4)
            if (pixels[i] > 0x40) ink++;
        return ink;
    }

    private static string Format(Rect r) => r.IsEmpty ? "empty"
        : string.Create(CultureInfo.InvariantCulture, $"{r.X:0.##},{r.Y:0.##} {r.Width:0.##}x{r.Height:0.##}");
}
