using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.App.Status;
using TaskApp.Extraction;
using TaskApp.Pipeline;
using TaskApp.Ui.Sync;

namespace TaskApp.App.Tests;

/// <summary>
/// A status line that goes away must leave the UI Automation tree too, or Narrator can still reach it (PR #98 review:
/// after Clear, "Task skipped 1 message..." stayed with a real rectangle: the announcer still held its text).
/// </summary>
public class StatusViewAutomationTests
{
    private sealed class NoActions : IStatusActions
    {
        public void OpenOutlook() { }
        public Task TryOutlookAgainAsync() => Task.CompletedTask;
        public string? PickModelFile() => null;
        public Task UseModelAsync(string path) => Task.CompletedTask;
        public Task RetrySkippedAsync() => Task.CompletedTask;
        public void ReadNow() { }
        public Task ClearSkippedAsync() => Task.CompletedTask;
    }

    private sealed class NoModel : IModelSetup
    {
        public long SizeBytes => 1;
        public void Dispose() { }
        public string? Installed { get; init; }
        public Task<string?> FindInstalledAsync(CancellationToken cancellationToken) => Task.FromResult(Installed);
        public Task<string> DownloadAsync(IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken) => Task.FromResult("m");
        public Task<string> ImportAsync(string file, IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken) => Task.FromResult("m");
    }

    [Fact]
    public void A_line_that_goes_away_leaves_the_automation_tree()
    {
        var (before, after) = WpfHost.Run(() =>
        {
            WpfHost.AppResources();
            var vm = new StatusViewModel(new NoActions(), new NoModel());
            var view = new StatusView { DataContext = vm };
            // Far off-screen and never activated, so a test run doesn't disturb the desktop.
            var window = new Window
            {
                Content = view, Width = 600, Height = 400, Left = -32000, Top = -32000,
                ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
            };
            window.Show();
            try
            {
                var peer = UIElementAutomationPeer.CreatePeerForElement(window);
                vm.SyncOff = true;
                RunQueued();
                var before = Names(peer);
                vm.SyncOff = false;
                RunQueued();
                return (before, Names(peer));
            }
            finally { window.Close(); }
        });

        Assert.Contains(before, n => n.Contains("Mail isn't syncing", StringComparison.Ordinal));
        Assert.DoesNotContain(after, n => n.Contains("Mail isn't syncing", StringComparison.Ordinal));
    }

    [Fact]
    public void An_announcement_that_stays_has_no_bounds_a_screen_reader_could_reach()
    {
        var (held, live, names) = WpfHost.Run(() =>
        {
            WpfHost.AppResources();
            var vm = new StatusViewModel(new NoActions(), new NoModel { Installed = "model.gguf" });
            var view = new StatusView { DataContext = vm };
            var window = new Window
            {
                Content = view, Width = 600, Height = 400, Left = -32000, Top = -32000,
                ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
            };
            window.Show();
            try
            {
                vm.CheckModelAsync().GetAwaiter().GetResult(); // the fakes finish at once: "Model ready.", tied to no line
                RunQueued();
                var announcer = (TextBlock)view.FindName("Announcer");
                var own = UIElementAutomationPeer.CreatePeerForElement(announcer);
                // Still what Narrator reads on the live-region event: its name, as a polite live region.
                return ($"{announcer.Text}|{own.GetName()}", own.GetLiveSetting(), Names(UIElementAutomationPeer.CreatePeerForElement(window)));
            }
            finally { window.Close(); }
        });

        Assert.Equal("Model ready.|Model ready.", held);
        Assert.Equal(System.Windows.Automation.AutomationLiveSetting.Polite, live);
        Assert.DoesNotContain("Model ready.", names);
    }

    [Fact]
    public void Pause_button_sits_inline_to_the_right_of_reading_text_and_above_progress_bar()
    {
        var (textRect, pauseRect, progressRect) = WpfHost.Run(() =>
        {
            WpfHost.AppResources();
            var vm = new StatusViewModel(new NoActions(), new NoModel { Installed = "model.gguf" });
            var reading = new ReadingViewModel(TimeProvider.System, _ => { }, _ => { }, (_, _) => new NoHandle());
            vm.UseReading(reading);
            var view = new StatusView { DataContext = vm };
            var window = new Window
            {
                Content = view, Width = 600, Height = 400, Left = -32000, Top = -32000,
                ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
            };
            window.Show();
            try
            {
                vm.CheckModelAsync().GetAwaiter().GetResult();
                reading.Update(new PipelineStatus([], QueueDepth: 5, LastRunAt: null, FailedCount: 0, Running: true, PausedReason: null, DueCount: 5), 1);
                reading.Update(new PipelineStatus([], QueueDepth: 3, LastRunAt: null, FailedCount: 0, Running: true, PausedReason: null, DueCount: 3), 2);
                RunQueued();
                view.UpdateLayout();

                var text = FindVisual<TextBlock>(view, t => t.IsVisible && t.Text.StartsWith("Reading mail", StringComparison.Ordinal));
                var pause = FindVisual<Button>(view, b => b.IsVisible && AutomationProperties.GetAutomationId(b) == "Status.PauseReading");
                var progress = FindVisual<ProgressBar>(view, p => p.IsVisible);

                Assert.NotNull(text);
                Assert.NotNull(pause);
                Assert.NotNull(progress);

                return (BoundsOf(text!, view), BoundsOf(pause!, view), BoundsOf(progress!, view));
            }
            finally { window.Close(); }
        });

        Assert.True(pauseRect.Left >= textRect.Right, $"Expected Pause button ({pauseRect}) to the right of reading text ({textRect}).");
        Assert.True(pauseRect.Bottom <= progressRect.Top, $"Expected Pause button ({pauseRect}) above ProgressBar ({progressRect}).");
        Assert.True(pauseRect.Top < textRect.Bottom && textRect.Top < pauseRect.Bottom,
            $"Expected Pause button ({pauseRect}) on the same row as reading text ({textRect}).");
    }

    private sealed class NoHandle : IDisposable { public void Dispose() { } }

    private static Rect BoundsOf(FrameworkElement element, UIElement relativeTo) =>
        new(element.TranslatePoint(new Point(0, 0), relativeTo), new Size(element.ActualWidth, element.ActualHeight));

    private static T? FindVisual<T>(DependencyObject root, Func<T, bool> match) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t && match(t)) return t;
            if (FindVisual(child, match) is { } found) return found;
        }
        return null;
    }

    /// <summary>The name of everything a UI Automation client walking the tree would find with a size. The announcer is
    /// zero-height, but its bounds are those of its text, which overflows it.</summary>
    private static List<string> Names(AutomationPeer root)
    {
        var names = new List<string>();
        void Walk(AutomationPeer peer)
        {
            if (peer.GetBoundingRectangle() is { IsEmpty: false, Height: > 0 }) names.Add(peer.GetName());
            foreach (var child in peer.GetChildren() ?? []) Walk(child);
        }
        Walk(root);
        return names;
    }

    private static void RunQueued()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false, DispatcherPriority.ContextIdle);
        Dispatcher.PushFrame(frame);
    }
}
