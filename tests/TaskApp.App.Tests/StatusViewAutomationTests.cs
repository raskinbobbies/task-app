using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using TaskApp.App.Status;
using TaskApp.Extraction;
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
