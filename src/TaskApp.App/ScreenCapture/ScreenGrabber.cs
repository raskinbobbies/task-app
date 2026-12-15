using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace TaskApp.App.ScreenCapture;

/// <summary>A rectangle in physical screen pixels (virtual-screen coordinates, may be negative).</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public static PixelRect FromCorners(int x1, int y1, int x2, int y2) =>
        new(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));
}

/// <summary>Copies screen pixels with GDI. The app is per-monitor DPI aware (app.manifest), so every coordinate
/// here is a physical pixel on any monitor.</summary>
internal static class ScreenGrabber
{
    /// <summary>The longest side of an image sent to OCR. Our own cap, not <c>OcrEngine.MaxImageDimension</c>: the
    /// engine's reported limit isn't reliable across Windows builds, and 4000 px keeps the copy small (64 MB at 32 bpp
    /// for a square) while staying sharp enough for UI text on a 4K or multi-monitor selection.</summary>
    public const int MaxOcrSide = 4000;

    /// <summary>The bounding box of all monitors.</summary>
    public static PixelRect VirtualScreen() => new(
        GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));

    /// <summary>Copies <paramref name="region"/> into a new in-memory bitmap, scaled down in the copy itself so its
    /// longest side is at most <see cref="MaxOcrSide"/>. The caller disposes it; it is never written to disk.
    /// </summary>
    public static Bitmap Capture(PixelRect region)
    {
        var scale = Math.Min(1.0, (double)MaxOcrSide / Math.Max(region.Width, region.Height));
        var width = Math.Max(1, (int)(region.Width * scale));
        var height = Math.Max(1, (int)(region.Height * scale));
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        try
        {
            using var graphics = Graphics.FromImage(bitmap);
            var target = graphics.GetHdc();
            var screen = GetDC(IntPtr.Zero);
            try
            {
                SetStretchBltMode(target, 4 /* HALFTONE */);
                if (!StretchBlt(target, 0, 0, width, height, screen, region.X, region.Y, region.Width, region.Height,
                        0x00CC0020 | 0x40000000 /* SRCCOPY | CAPTUREBLT */))
                    throw new System.ComponentModel.Win32Exception();
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screen);
                graphics.ReleaseHdc(target);
            }
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool StretchBlt(IntPtr dest, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, uint rop);
}
