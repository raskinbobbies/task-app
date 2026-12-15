using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shell;
using TaskApp.App.Shell;
using TaskApp.Ui;

namespace TaskApp.App.Controls;

/// <summary>
/// What a window with our own title bar needs to maximise properly (<see cref="WindowFrame.CanMaximiseProperty"/>):
/// <list type="bullet">
/// <item>Windows makes a maximised window larger than the screen by its sizing frame, and with our frame that is content.
/// The client area is cut back to the work area, with a sliver left for an auto-hide taskbar.</item>
/// <item>The maximise button answers HTMAXBUTTON, so Windows 11 offers its snap menu. The mouse is then the frame's, not
/// WPF's, so hover, press and click are done here.</item>
/// </list>
/// </summary>
internal static class MaximiseFrame
{
    /// <summary>Call from <c>OnSourceInitialized</c>, after the base call: the hook added last runs first, and this one must
    /// run before WindowChrome's.</summary>
    public static void Attach(Window window)
    {
        window.CommandBindings.Add(new CommandBinding(SystemCommands.MaximizeWindowCommand, (_, _) => SystemCommands.MaximizeWindow(window)));
        window.CommandBindings.Add(new CommandBinding(SystemCommands.RestoreWindowCommand, (_, _) => SystemCommands.RestoreWindow(window)));
        Button? button = null;
        HwndSource.FromHwnd(new WindowInteropHelper(window).Handle)?.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg == WmNcCalcSize && IsZoomed(hwnd) && !IsIconic(hwnd))
            {
                // The first rectangle is the window's on the way in and its client area on the way out.
                if (ScreenPlacement.MaximisedBounds(Marshal.PtrToStructure<PixelRect>(lParam)) is not { } client) return IntPtr.Zero;
                Marshal.StructureToPtr(client, lParam, false);
                handled = true;
                return IntPtr.Zero;
            }
            // Looked up late: the template is applied on the first layout, after this hook is added.
            button ??= window.Template?.FindName("MaximiseButton", window) as Button;
            var result = button is null ? IntPtr.Zero : Mouse(hwnd, msg, wParam, lParam, button, ref handled);
            if (handled || msg != WmNcHitTest || !IsZoomed(hwnd) || IsIconic(hwnd) || PresentationSource.FromVisual(window) is null) return result;
            handled = true;
            return MaximisedHit(window, lParam);
        });
    }

    /// <summary>WindowChrome measures from the window's corner, which is off the screen when maximised, so it looks a few
    /// pixels down and right of the mouse: Close would be dead in the screen's corner. Maximised, no edge resizes, so this is
    /// all there is to answer.</summary>
    private static IntPtr MaximisedHit(Window window, IntPtr lParam)
    {
        var at = window.PointFromScreen(ScreenPoint(lParam));
        if (window.InputHitTest(at) is { } hit && WindowChrome.GetIsHitTestVisibleInChrome(hit)) return HtClient;
        var chrome = WindowChrome.GetWindowChrome(window);
        return at.Y < chrome.ResizeBorderThickness.Top + chrome.CaptionHeight ? HtCaption : HtClient;
    }

    private static IntPtr Mouse(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, Button button, ref bool handled)
    {
        var onButton = wParam.ToInt64() == HtMaxButton;
        switch (msg)
        {
            case WmNcHitTest when IsOver(button, lParam):
                handled = true;
                return HtMaxButton;
            case WmNcMouseMove:
                if (onButton) TrackLeave(hwnd, button);
                Show(button, onButton, onButton && WindowFrame.GetIsFramePressed(button));
                break;
            case WmNcMouseLeave or WmCancelMode:
            case WmActivate when (wParam.ToInt64() & 0xFFFF) == 0: // another window is active now: the release may never come
                Show(button, false, false);
                break;
            case WmNcLButtonDown or WmNcLButtonDblClk when onButton:
                TrackLeave(hwnd, button); // a click can come without a move first
                Show(button, true, true);
                handled = true; // Windows would draw its own button and wait in a loop for the release
                break;
            case WmNcLButtonUp when onButton:
                var pressed = WindowFrame.GetIsFramePressed(button);
                Show(button, false, false); // the button moves away from under the mouse
                handled = true;
                if (pressed && button.Command is RoutedCommand command) command.Execute(null, button);
                break;
        }
        return IntPtr.Zero;
    }

    /// <summary>Asks for WM_NCMOUSELEAVE when the mouse comes onto the button: without it the hover and press stick.</summary>
    private static void TrackLeave(IntPtr hwnd, Button button)
    {
        if (WindowFrame.GetIsFrameHover(button)) return;
        var track = new TrackMouse { Size = Marshal.SizeOf<TrackMouse>(), Flags = TmeLeave | TmeNonClient, Hwnd = hwnd };
        TrackMouseEvent(ref track);
    }

    private static void Show(Button button, bool hover, bool pressed)
    {
        WindowFrame.SetIsFrameHover(button, hover);
        WindowFrame.SetIsFramePressed(button, pressed);
    }

    private static bool IsOver(Button button, IntPtr lParam)
    {
        if (!button.IsVisible || PresentationSource.FromVisual(button) is null) return false;
        var at = button.PointFromScreen(ScreenPoint(lParam));
        return at.X >= 0 && at.Y >= 0 && at.X < button.ActualWidth && at.Y < button.ActualHeight;
    }

    private static Point ScreenPoint(IntPtr lParam)
    {
        var packed = lParam.ToInt64();
        return new Point((short)(packed & 0xFFFF), (short)((packed >> 16) & 0xFFFF));
    }

    private const int WmNcCalcSize = 0x0083, WmNcHitTest = 0x0084, WmNcMouseMove = 0x00A0, WmNcMouseLeave = 0x02A2;
    private const int WmNcLButtonDown = 0x00A1, WmNcLButtonUp = 0x00A2, WmNcLButtonDblClk = 0x00A3;
    private const int WmActivate = 0x0006, WmCancelMode = 0x001F;
    private const int HtClient = 1, HtCaption = 2, HtMaxButton = 9;
    private const uint TmeLeave = 0x2, TmeNonClient = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouse
    {
        public int Size;
        public uint Flags;
        public IntPtr Hwnd;
        public uint HoverTime;
    }

    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref TrackMouse track);
}
