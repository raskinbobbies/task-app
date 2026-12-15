using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;

namespace TaskApp.App.Shell;

/// <summary>
/// Keeps Task open until a sign-out, shutdown or restart really happens. Windows ends a session in two steps: it asks
/// every app (WM_QUERYENDSESSION), then says whether it goes ahead (WM_ENDSESSION). WPF quits at the question, so a
/// restart cancelled because another app had unsaved work closed Task for good. With this, Task says yes
/// (<see cref="AgreeAndStay"/>) and quits at the second message. The installer's Restart Manager sends the same two
/// messages, so it still closes Task.
/// </summary>
internal sealed class SessionEnd : IDisposable
{
    private const int WM_ENDSESSION = 0x0016;

    private readonly HwndSource _window;
    private readonly Action _quit;

    /// <param name="quit">Saves and quits (ending in <c>Shutdown()</c>); called when the session does end.</param>
    public SessionEnd(Action quit)
    {
        _quit = quit;
        // A hidden top-level window: a message-only one doesn't get these messages.
        _window = new HwndSource(new HwndSourceParameters("Task session end")
        {
            Width = 0, Height = 0, WindowStyle = unchecked((int)0x80000000), // WS_POPUP, never shown
        });
        _window.AddHook(WndProc);
    }

    /// <summary>
    /// Call while WPF handles the question: answers yes right away. True means Windows has that answer, so WPF's own (its
    /// <c>Cancel</c>, which keeps the app running) no longer reaches it. False means there was no question from outside
    /// to answer.
    /// </summary>
    public static bool AgreeAndStay() => ReplyMessage(1);

    internal IntPtr Handle => _window.Handle;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_ENDSESSION || wParam == IntPtr.Zero) return IntPtr.Zero; // zero: the sign-out was cancelled
        handled = true;
        _quit();
        // Shutdown() only queues the closing down, and Windows may end the process as soon as this returns: run it now.
        try { Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.Normal); }
        catch (OperationCanceledException) { } // the dispatcher has shut down: done
        return IntPtr.Zero;
    }

    public void Dispose() => _window.Dispose();

    [DllImport("user32.dll")] private static extern bool ReplyMessage(IntPtr result);
}
