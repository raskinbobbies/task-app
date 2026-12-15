using System.Windows;
using TaskApp.Core;
using TaskApp.Core.ScreenCapture;
using TaskApp.Ui;

namespace TaskApp.App.ScreenCapture;

/// <summary>Hotkey → select a region → OCR in memory → the owner checks the text → <see cref="IScreenCaptureSink"/>.</summary>
public sealed class ScreenCaptureFlow(IOcrService ocr, IScreenCaptureSink sink, TimeProvider? clock = null)
{
    private const string NoText = "No readable text found. Type the task, or press Esc.";
    private const string OcrFailed = "Couldn't read text from that area. Type the task, or press Esc.";
    private bool _busy;

    /// <summary>Starts a capture. Ignored while one is being selected, read or confirmed.</summary>
    public async void Start()
    {
        if (_busy) return;
        _busy = true;
        var confirming = false;
        try
        {
            // Before the overlay: it covers every window, and the owner's windows are what we want to see.
            var windows = OpenWindows.Take();
            var region = await RegionSelectOverlay.SelectAsync();
            if (region is not { } r) return;
            var source = OpenWindows.Resolve(windows, r);

            // Let the overlay leave the screen before copying pixels.
            await Task.Delay(120);
            string? text = null, problem = null;
            // Copied at most 4000 px on the long side (ScreenGrabber.MaxOcrSide), so a large multi-monitor selection
            // never sits in memory at full size.
            using (var bitmap = ScreenGrabber.Capture(r))
            {
                try
                {
                    text = await ocr.RecognizeAsync(bitmap, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    AppLog.Error("screen capture ocr", ex);
                    problem = ex is OcrUnavailableException ? ex.Message : OcrFailed;
                }
            } // The pixels are gone from here on; only the text remains.

            var draft = ScreenText.Clean(text);
            problem ??= draft is null ? NoText : null;
            var window = new ScreenCaptureConfirmWindow(draft ?? new ScreenTextDraft(string.Empty, null, string.Empty), problem, sink, source, clock);
            window.Closed += (_, _) => _busy = false; // One capture at a time, until this box closes.
            window.ShowAndFocus();
            confirming = true; // Only once the box is up; if showing it throws, finally frees the hotkey.
        }
        catch (Exception ex)
        {
            AppLog.Error("screen capture", ex);
        }
        finally
        {
            if (!confirming) _busy = false;
        }
    }
}

/// <summary>Makes the task straight away through Core, so the Now view refreshes. The pipeline hookup replaces this
/// with a sink that queues the message for the extractor.</summary>
public sealed class GatewayScreenCaptureSink(CoreGateway core) : IScreenCaptureSink
{
    public Task SaveAsync(SourceMessage message, CancellationToken cancellationToken) =>
        core.ActAsync(s => s.Ingest(message, ScreenCaptureTaskSink.ToAsk(message)));
}
