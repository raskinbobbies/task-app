using System.Reflection;
using System.Windows;
using System.Windows.Threading;

namespace TaskApp.App.Tests;

/// <summary>The shared Application must outlive a test that pumps the dispatcher.</summary>
public class WpfHostTests
{
    /// <summary>WPF queues <c>OnStartup</c> in the Application constructor. Left alone, the first test to pump the
    /// dispatcher ran the real start-up: with a Task already running it handed over and called <c>Shutdown()</c> (the
    /// only Application of the process was gone and every later WPF test failed with "Cannot create more than one
    /// System.Windows.Application instance"); with none running it took the single-instance mutex, made the tray icon
    /// and so on. So this checks that start-up did not run, whether or not a Task is running on the machine:
    /// <c>OnStartup</c> assigns <c>_instance</c> first thing.</summary>
    [Fact]
    public void Pumping_the_dispatcher_does_not_start_or_shut_down_the_app() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        for (var i = 0; i < 5; i++)
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        var app = Application.Current;
        Assert.NotNull(app);
        var instance = typeof(App).GetField("_instance", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("App._instance is gone; update this test.");
        Assert.Null(instance.GetValue(app));  // OnStartup ran if the single-instance guard exists
        Assert.False(Dispatcher.CurrentDispatcher.HasShutdownStarted);
        return 0;
    });
}
