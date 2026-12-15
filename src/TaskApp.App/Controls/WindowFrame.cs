using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using TaskApp.App.Theme;

namespace TaskApp.App.Controls;

/// <summary>
/// The app's own window frame, switched on by the <c>Window.Panel</c> style (<c>Styles/Controls.xaml</c>), which
/// draws the title bar and the minimise / close buttons. This class does the parts XAML can't:
/// <list type="bullet">
/// <item>No maximise: the maximise box is removed, SC_MAXIMIZE is ignored and a double-click on the title does
/// nothing. Panels are fixed width; Win+arrow snapping and Alt+F4 / Alt+Space still work. Only the main window sets
/// <see cref="CanMaximiseProperty"/> and keeps all that (<see cref="MaximiseFrame"/>).</item>
/// <item>Windows 11: rounded corners, a dark or light frame to match the app, and the 1 px frame border in the
/// <c>Brush.Line</c> token. Older Windows ignores these attributes.</item>
/// <item>The minimise and close commands the title-bar buttons send.</item>
/// </list>
/// </summary>
public static class WindowFrame
{
    public static readonly DependencyProperty IsPanelProperty = DependencyProperty.RegisterAttached(
        "IsPanel", typeof(bool), typeof(WindowFrame), new PropertyMetadata(false, OnIsPanelChanged));

    public static bool GetIsPanel(DependencyObject element) => (bool)element.GetValue(IsPanelProperty);
    public static void SetIsPanel(DependencyObject element, bool value) => element.SetValue(IsPanelProperty, value);

    /// <summary>The window may be maximised: its title bar has the button.</summary>
    public static readonly DependencyProperty CanMaximiseProperty = DependencyProperty.RegisterAttached(
        "CanMaximise", typeof(bool), typeof(WindowFrame), new PropertyMetadata(false));

    public static bool GetCanMaximise(DependencyObject element) => (bool)element.GetValue(CanMaximiseProperty);
    public static void SetCanMaximise(DependencyObject element, bool value) => element.SetValue(CanMaximiseProperty, value);

    /// <summary>The mouse is over, or pressing, a caption button that Windows treats as its own, so WPF's IsMouseOver and
    /// IsPressed stay false (<see cref="MaximiseFrame"/>).</summary>
    public static readonly DependencyProperty IsFrameHoverProperty = DependencyProperty.RegisterAttached(
        "IsFrameHover", typeof(bool), typeof(WindowFrame), new PropertyMetadata(false));

    public static bool GetIsFrameHover(DependencyObject element) => (bool)element.GetValue(IsFrameHoverProperty);
    public static void SetIsFrameHover(DependencyObject element, bool value) => element.SetValue(IsFrameHoverProperty, value);

    public static readonly DependencyProperty IsFramePressedProperty = DependencyProperty.RegisterAttached(
        "IsFramePressed", typeof(bool), typeof(WindowFrame), new PropertyMetadata(false));

    public static bool GetIsFramePressed(DependencyObject element) => (bool)element.GetValue(IsFramePressedProperty);
    public static void SetIsFramePressed(DependencyObject element, bool value) => element.SetValue(IsFramePressedProperty, value);

    private static void OnIsPanelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Window window || e.NewValue is not true) return;
        window.CommandBindings.Add(new CommandBinding(SystemCommands.MinimizeWindowCommand,
            (_, _) => SystemCommands.MinimizeWindow(window)));
        window.CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand,
            (_, _) => SystemCommands.CloseWindow(window)));

        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) Attach(window);
        else window.SourceInitialized += (_, _) => Attach(window);
    }

    private static void Attach(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (!GetCanMaximise(window))
        {
            SetWindowLong(hwnd, GWL_STYLE, GetWindowLong(hwnd, GWL_STYLE) & ~WS_MAXIMIZEBOX);
            HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
            window.StateChanged += (_, _) =>
            {
                if (window.WindowState == WindowState.Maximized) window.WindowState = WindowState.Normal;
            };
        }

        ApplyFrame(window);
        CaptionDiagnostics.Attach(window);
        UserPreferenceChangedEventHandler onTheme = (_, _) =>
            // After ThemeManager has republished the brushes (it uses Normal priority).
            window.Dispatcher.BeginInvoke(() => ApplyFrame(window), DispatcherPriority.Background);
        Action onApplied = () => ApplyFrame(window);
        SystemEvents.UserPreferenceChanged += onTheme;
        ThemeManager.Applied += onApplied;
        window.Closed += (_, _) =>
        {
            SystemEvents.UserPreferenceChanged -= onTheme;
            ThemeManager.Applied -= onApplied;
        };
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_NCLBUTTONDBLCLK) handled = true;
        else if (msg == WM_SYSCOMMAND && (wParam.ToInt64() & 0xFFF0) == SC_MAXIMIZE) handled = true;
        return IntPtr.Zero;
    }

    /// <summary>Rounded corners, dark/light frame and border colour (DWM, Windows 11 22000+).</summary>
    public static void ApplyFrame(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        var corner = DWMWCP_ROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

        var background = (window.TryFindResource("Brush.Bg") as SolidColorBrush)?.Color ?? Colors.White;
        var dark = Luminance(background) < 0.5 ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

        // High contrast keeps the system's own frame colours.
        var border = SystemParameters.HighContrast
            ? DWMWA_COLOR_DEFAULT
            : (window.TryFindResource("Brush.Line") as SolidColorBrush)?.Color is { } line ? ColorRef(line) : DWMWA_COLOR_DEFAULT;
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
    }

    internal static double Luminance(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    private static int ColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);

    private const int GWL_STYLE = -16;
    private const int WS_MAXIMIZEBOX = 0x00010000;
    private const int WM_NCLBUTTONDBLCLK = 0x00A3;
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_MAXIMIZE = 0xF030;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWCP_ROUND = 2;
    private const int DWMWA_COLOR_DEFAULT = unchecked((int)0xFFFFFFFF);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
