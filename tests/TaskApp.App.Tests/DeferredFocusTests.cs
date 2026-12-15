using System.Windows;
using System.Windows.Controls;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using TaskApp.App.Shell;

namespace TaskApp.App.Tests;

/// <summary>A focus move queued by a view must not take the activation (quick capture hid itself when the main
/// window's queued focus ran after the shortcut had opened it).</summary>
public class DeferredFocusTests
{
    [Fact]
    public void A_queued_focus_move_does_not_activate_a_window_that_is_not_active()
    {
        var (active, focused) = WpfHost.Run(() =>
        {
            var button = new Button { Content = "Start" };
            // Shown far off-screen and without activation: a window of this thread that isn't the active one.
            var window = new Window
            {
                Content = button, Width = 120, Height = 80, Left = -32000, Top = -32000,
                ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
            };
            window.Show();
            try
            {
                DeferredFocus.InActiveWindow(button, button);
                RunQueued();
                return (window.IsActive, button.IsKeyboardFocused);
            }
            finally { window.Close(); }
        });

        Assert.False(active, "the queued focus move activated its window");
        Assert.False(focused);
    }

    [SkippableFact]
    public void A_queued_focus_move_focuses_its_target_in_the_active_window()
    {
        var (active, focused, laterFocused, foreground) = WpfHost.Run(() =>
        {
            var first = new Button { Content = "First" };
            var second = new Button { Content = "Second" };
            var window = new Window
            {
                Content = new StackPanel { Children = { first, second } }, Width = 120, Height = 80,
                Left = -32000, Top = -32000, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
            };
            window.Show();
            try
            {
                MarkActive(window);
                DeferredFocus.InActiveWindow(first, first);
                RunQueued();
                var firstFocused = first.IsKeyboardFocused;
                // The overload for a target only known when it runs, and the later priority a layout change needs.
                DeferredFocus.InActiveWindow(second, () => Keyboard.Focus(second), DispatcherPriority.Background);
                RunQueued();
                return (window.IsActive, firstFocused, second.IsKeyboardFocused, ProcessOwnsForeground());
            }
            finally { window.Close(); }
        });

        // A busy desktop (a full-screen game, another app holding the foreground) is the machine's state, not a product
        // bug: report these as skipped, never as failed. On a quiet desktop both guards pass and the asserts run.
        Skip.IfNot(active, "the test could not mark its window active (WM_ACTIVATE was ignored, e.g. another app owns the desktop), so it proves nothing");
        Skip.If(!(focused && laterFocused) && !foreground,
            "keyboard focus could not be taken because another process holds the foreground window");
        Assert.True(focused);
        Assert.True(laterFocused);
    }

    /// <summary>True when the foreground window belongs to this process. Only reads it: the test never takes the foreground.</summary>
    private static bool ProcessOwnsForeground()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0) return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid == Environment.ProcessId;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out int processId);

    /// <summary>Tells the window it is active by sending it WM_ACTIVATE, as Windows would. <c>Activate()</c> would take
    /// the foreground from whatever the person is using; this touches only the window of the test.</summary>
    private static void MarkActive(Window window)
    {
        const uint WM_ACTIVATE = 0x0006;
        const nint WA_ACTIVE = 1;
        SendMessage(new WindowInteropHelper(window).Handle, WM_ACTIVATE, WA_ACTIVE, 0);
    }

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint hWnd, uint msg, nint wParam, nint lParam);

    private static void RunQueued()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false, DispatcherPriority.ContextIdle);
        Dispatcher.PushFrame(frame);
    }
}
