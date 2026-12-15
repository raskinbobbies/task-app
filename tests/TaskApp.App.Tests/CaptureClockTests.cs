using TaskApp.App.ScreenCapture;
using TaskApp.Core;
using TaskApp.Core.ScreenCapture;
using TaskApp.Ui;
using TaskApp.Ui.Testing;

namespace TaskApp.App.Tests;

/// <summary>Quick capture and screen capture stamp the app's clock (TASK_NOW in the UI tests), not the real time.</summary>
public class CaptureClockTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    private sealed class Capture : ICaptureSink, IScreenCaptureSink
    {
        public SourceMessage? Saved { get; private set; }
        public Task SaveAsync(SourceMessage message, CaptureOrigin origin, CancellationToken cancellationToken) => Save(message);
        public Task SaveAsync(SourceMessage message, CancellationToken cancellationToken) => Save(message);
        private Task Save(SourceMessage message) { Saved = message; return Task.CompletedTask; }
    }

    private static void AssertNearTestClock(SourceMessage? saved)
    {
        Assert.NotNull(saved);
        // The clock runs at real speed from Start, so "near" it, nowhere near the real time.
        Assert.InRange(saved.ReceivedAt, Start, Start.AddMinutes(1));
    }

    [Fact]
    public void Quick_capture_is_stamped_with_the_app_clock()
    {
        var sink = new Capture();
        WpfHost.Run(() =>
        {
            WpfHost.AppResources();
            var window = new QuickCaptureWindow(sink, () => { }, new ShiftedClock(Start, TimeProvider.System));
            window.CaptureText.Text = "Send the venue shortlist";
            window.SaveAsync().GetAwaiter().GetResult();
            return 0;
        });
        AssertNearTestClock(sink.Saved);
    }

    [Fact]
    public void Screen_capture_is_stamped_with_the_app_clock()
    {
        var sink = new Capture();
        WpfHost.Run(() =>
        {
            WpfHost.AppResources();
            var window = new ScreenCaptureConfirmWindow(new ScreenTextDraft("", null, "Send the venue shortlist"), null, sink,
                clock: new ShiftedClock(Start, TimeProvider.System));
            window.AddAsync().GetAwaiter().GetResult();
            return 0;
        });
        AssertNearTestClock(sink.Saved);
    }
}
