using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using TaskApp.App.Shell;
using TaskApp.Ui;

namespace TaskApp.App.Tests;

/// <summary>The messages Windows sends at a sign-out, sent here to this test's own hidden windows from another thread. No
/// session is ended.</summary>
public class SessionEndTests
{
    private const int WM_QUERYENDSESSION = 0x0011, WM_ENDSESSION = 0x0016, ENDSESSION_CLOSEAPP = 1;

    [Fact]
    public void Asked_to_end_the_session_Task_agrees_but_stays() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var app = (App)Application.Current;
        var quits = 0;
        using var end = new SessionEnd(() => quits++);
        var field = Member<FieldInfo>(typeof(App), "_sessionEnd");
        field.SetValue(app, end);
        try
        {
            // WPF's own hidden window, which Run() makes: the one that quits the app at the question.
            Member<MethodInfo>(typeof(Application), "EnsureHwndSource").Invoke(app, null);
            var parking = Member<FieldInfo>(typeof(Application), "_parkingHwnd").GetValue(app)!;
            var hwnd = (IntPtr)parking.GetType().GetProperty("Handle")!.GetValue(parking)!;

            Assert.Equal((IntPtr)1, Send(hwnd, WM_QUERYENDSESSION, 0, 0)); // yes: Windows isn't held up
            Assert.Equal((IntPtr)1, Send(end.Handle, WM_QUERYENDSESSION, 0, 0));
            Assert.False((bool)Member<PropertyInfo>(typeof(Application), "IsShuttingDown").GetValue(null)!);

            Send(end.Handle, WM_ENDSESSION, 0, 0); // another app stopped it
            Assert.Equal(0, quits);
            Assert.False(app.IsQuitting);
        }
        finally { field.SetValue(app, null); }
        return 0;
    });

    [Theory]
    [InlineData(0)]
    [InlineData(ENDSESSION_CLOSEAPP)] // the installer's Restart Manager
    public void When_the_session_ends_Task_has_closed_down_before_it_answers(int reason) => WpfHost.Run(() =>
    {
        var closed = false;
        // As Application.Shutdown() does: the closing down is queued, not run.
        using var end = new SessionEnd(() => Dispatcher.CurrentDispatcher.BeginInvoke(() => closed = true, DispatcherPriority.Normal));
        var closedAtAnswer = false;
        Send(end.Handle, WM_ENDSESSION, 1, reason, () => closedAtAnswer = closed);
        Assert.True(closedAtAnswer);
        return 0;
    });

    [Fact]
    public void A_real_session_end_shortens_the_exit_limits() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var app = (App)Application.Current;
        var (quitting, ending) = (Member<FieldInfo>(typeof(App), "_quitting"), Member<FieldInfo>(typeof(App), "_sessionEnding"));
        quitting.SetValue(app, true); // already quitting: the shared App of these tests isn't shut down
        try
        {
            Assert.Equal(ExitTimeouts.Sync, app.ExitLimit(ExitTimeouts.Sync));
            app.EndSession();
            Assert.Equal(ExitTimeouts.Sync / 4, app.ExitLimit(ExitTimeouts.Sync));
        }
        finally
        {
            quitting.SetValue(app, false);
            ending.SetValue(app, false);
        }
        return 0;
    });

    /// <summary>Sends from another thread, as Windows does, while this one runs its message loop.</summary>
    private static IntPtr Send(IntPtr hwnd, int msg, nint wParam, nint lParam, Action? answered = null)
    {
        var frame = new DispatcherFrame();
        IntPtr result = 0;
        var sent = false;
        var thread = new Thread(() =>
        {
            sent = SendMessageTimeout(hwnd, msg, wParam, lParam, 0, 10_000, out result) != 0;
            answered?.Invoke();
            frame.Continue = false;
        }) { IsBackground = true };
        thread.Start();
        Dispatcher.PushFrame(frame);
        Assert.True(sent);
        return result;
    }

    private static T Member<T>(Type type, string name) where T : MemberInfo =>
        type.GetMember(name, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static).OfType<T>().FirstOrDefault()
        ?? throw new InvalidOperationException($"{type.Name}.{name} is gone; update this test.");

    [DllImport("user32.dll")]
    private static extern nint SendMessageTimeout(IntPtr hwnd, int msg, nint wParam, nint lParam, int flags, int timeout, out IntPtr result);
}
