using System.Collections.Concurrent;
using System.Windows;

namespace TaskApp.App.Tests;

/// <summary>
/// One <see cref="Application"/> per process (WPF allows no more) and one STA thread that owns every WPF object the
/// tests make. The Application is the real <c>App</c> with its generated <c>InitializeComponent()</c>, which merges
/// App.xaml's dictionaries exactly as at start-up; <c>OnStartup</c> is aborted (see <see cref="AppResources"/>), so no tray, window or single-instance
/// mutex is touched.
/// </summary>
internal static class WpfHost
{
    private static readonly BlockingCollection<Action> Work = new();
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);
    private static volatile bool _timedOut;

    static WpfHost()
    {
        var thread = new Thread(() => { foreach (var job in Work.GetConsumingEnumerable()) job(); }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>Runs <paramref name="work"/> on the WPF thread and returns its result; rethrows its exception; fails
    /// (instead of hanging the run) if it takes longer than a minute.</summary>
    public static T Run<T>(Func<T> work)
    {
        // After one timeout the thread is still stuck in that job: fail the rest at once instead of waiting a minute each.
        if (_timedOut) throw new TimeoutException("An earlier WPF job timed out and the WPF thread is still blocked.");
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Work.Add(() =>
        {
            try { done.SetResult(work()); }
            catch (Exception e) { done.SetException(e); }
        });
        if (!done.Task.Wait(Limit))
        {
            _timedOut = true;
            throw new TimeoutException($"The WPF job did not finish in {Limit.TotalSeconds:0} s (the thread is blocked).");
        }
        return done.Task.GetAwaiter().GetResult();
    }

    /// <summary>The application resources, loaded by the real <c>App</c>. Call only inside <see cref="Run{T}"/>.</summary>
    public static ResourceDictionary AppResources()
    {
        if (Application.Current is null)
        {
            if (_failed is not null) throw new InvalidOperationException("The shared Application could not be set up (an earlier test hit this first).", _failed);
            if (_created) throw new InvalidOperationException("The shared Application was shut down by an earlier test; no other can be made in this process.");
            _created = true;
            // WPF's Application constructor queues OnStartup on the dispatcher, so the first test that pumps it would run
            // the real App's start-up: hand over to a running Task (or start a second one) and then Shutdown(), which
            // closes every test window and ends the only Application this process can have, failing every later test.
            // Abort that queued call (and anything else the constructor queues) before it can run.
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            void Abort(object? _, System.Windows.Threading.DispatcherHookEventArgs e) => e.Operation.Abort();
            dispatcher.Hooks.OperationPosted += Abort;
            try
            {
                var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.InitializeComponent();
            }
            catch (Exception e)
            {
                _failed = e;  // Application.Current may be set but half-loaded: every later call gets this error, not that.
                throw;
            }
            finally { dispatcher.Hooks.OperationPosted -= Abort; }
        }
        return Application.Current!.Resources;
    }

    private static bool _created;
    private static Exception? _failed;
}
