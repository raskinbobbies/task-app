using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using TaskApp.Core.ScreenCapture;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using GdiPixelFormat = System.Drawing.Imaging.PixelFormat;

namespace TaskApp.App.ScreenCapture;

/// <summary>Reads text from an image, on the device.</summary>
public interface IOcrService
{
    /// <summary>Returns the text with one line per OCR line, top-to-bottom then left-to-right, and a blank line
    /// between blocks. Throws when OCR isn't available on this machine.</summary>
    Task<string> RecognizeAsync(Bitmap image, CancellationToken cancellationToken);
}

/// <summary>OCR can't run on this machine (no recognition language). The message is shown to the owner.</summary>
public sealed class OcrUnavailableException(string message) : InvalidOperationException(message);

/// <summary>OCR with the built-in Windows engine (Windows.Media.Ocr): offline, no download, no network.</summary>
internal sealed class WindowsOcrService : IOcrService
{
    // Small UI text (12–14 px) reads much better at 2x.
    private const double UpscaleBelowPixels = 1_500_000;
    private readonly Lazy<OcrEngine?> _engine = new(CreateEngine);

    /// <summary>The owner's Windows display languages first, then English, then any installed OCR language.</summary>
    private static OcrEngine? CreateEngine()
    {
        var engine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine is not null) return engine;
        var english = new Language("en-US");
        if (OcrEngine.IsLanguageSupported(english)) return OcrEngine.TryCreateFromLanguage(english);
        return OcrEngine.AvailableRecognizerLanguages.Select(OcrEngine.TryCreateFromLanguage).FirstOrDefault(e => e is not null);
    }

    public async Task<string> RecognizeAsync(Bitmap image, CancellationToken cancellationToken)
    {
        var engine = _engine.Value ?? throw new OcrUnavailableException(
            "Windows has no text recognition language installed. Add English in Settings › Time & language › Language.");

        var scale = Scale(image.Width, image.Height);
        using var scaled = scale == 1 ? null : Resize(image, scale);
        using var software = ToSoftwareBitmap(scaled ?? image);
        var result = await engine.RecognizeAsync(software).AsTask(cancellationToken);

        var lines = result.Lines
            .Where(l => l.Words.Count > 0)
            .Select(l => new TaskApp.Core.ScreenCapture.OcrLine(
                l.Text,
                l.Words.Min(w => w.BoundingRect.X),
                l.Words.Min(w => w.BoundingRect.Y),
                l.Words.Max(w => w.BoundingRect.Height)));
        return ScreenText.JoinLines(lines);
    }

    private static double Scale(int width, int height)
    {
        const int max = ScreenGrabber.MaxOcrSide;
        var longest = Math.Max(width, height);
        if (longest > max) return (double)max / longest;
        if ((double)width * height < UpscaleBelowPixels && longest * 2 <= max) return 2;
        return 1;
    }

    private static Bitmap Resize(Bitmap source, double scale)
    {
        var target = new Bitmap(Math.Max(1, (int)(source.Width * scale)), Math.Max(1, (int)(source.Height * scale)),
            GdiPixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(target);
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.DrawImage(source, 0, 0, target.Width, target.Height);
        return target;
    }

    /// <summary>Copies the pixels into a WinRT bitmap in memory and wipes the intermediate buffer.</summary>
    private static SoftwareBitmap ToSoftwareBitmap(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, GdiPixelFormat.Format32bppPArgb);
        var pixels = new byte[bitmap.Width * bitmap.Height * 4];
        try
        {
            for (var row = 0; row < bitmap.Height; row++)
                Marshal.Copy(data.Scan0 + row * data.Stride, pixels, row * bitmap.Width * 4, bitmap.Width * 4);
            return SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8,
                bitmap.Width, bitmap.Height, BitmapAlphaMode.Premultiplied);
        }
        finally
        {
            bitmap.UnlockBits(data);
            Array.Clear(pixels);
        }
    }
}
