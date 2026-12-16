using System.Windows.Threading;
using TaskApp.App.Meetings;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Meetings;

namespace TaskApp.App.Tests;

/// <summary>Meeting prompt auto-hide and close-notification behavior without ever showing a window.</summary>
public class MeetingPromptWindowTests
{
    private sealed class NoSink : ICaptureSink
    {
        public Task SaveAsync(SourceMessage message, CaptureOrigin origin, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private static readonly MeetingEnded Sample = new(
        "m1@20261210T090000Z",
        "Design review",
        new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero));

    [Fact]
    public void AutoHideAfter_is_fifteen_minutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(15), MeetingPromptWindow.AutoHideAfter);
    }

    [Fact]
    public void AutoHide_uses_fifteen_minute_interval_skips_when_busy_and_raises_PromptClosed_when_idle() => WpfHost.Run(() =>
    {
        _ = WpfHost.AppResources();
        var vm = new MeetingPromptViewModel(new NoSink(), voice: null, TimeProvider.System);
        var window = new MeetingPromptWindow(vm);
        Assert.Equal(TimeSpan.FromMinutes(15), window.AutoHideInterval);

        var closedCount = 0;
        window.PromptClosed += () => closedCount++;

        Assert.True(vm.ShowAsync(Sample).GetAwaiter().GetResult());
        Assert.True(vm.IsOpen);

        // Busy (typed text): auto-hide keeps the prompt open.
        vm.Text = "Draft action";
        window.TryAutoHide();
        PumpDispatcher();
        Assert.True(vm.IsOpen);
        Assert.Equal(0, closedCount);

        // Idle (no text, no focus): auto-hide dismisses and raises PromptClosed so a queued meeting can open.
        vm.Text = "";
        window.TryAutoHide();
        PumpDispatcher();
        Assert.False(vm.IsOpen);
        Assert.Equal(1, closedCount);
        return 0;
    });

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}
