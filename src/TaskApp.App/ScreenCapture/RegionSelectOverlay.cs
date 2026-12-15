using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace TaskApp.App.ScreenCapture;

/// <summary>
/// A dark scrim over every monitor. Drag to select; mouse-up confirms, Esc or switching away cancels.
/// Positions come from the physical cursor, so a selection that crosses monitors with different scaling is still
/// exact in screen pixels.
/// </summary>
internal sealed class RegionSelectOverlay : Window
{
    private const int MinSize = 8;
    private const int WmDpiChanged = 0x02E0;

    private readonly PixelRect _screen = ScreenGrabber.VirtualScreen();
    private readonly TaskCompletionSource<PixelRect?> _result = new();
    private readonly Path _dim = new();
    private readonly Rectangle _frame = new() { StrokeThickness = 1.5, Visibility = Visibility.Collapsed };
    private readonly Border _hint = new();
    private POINT? _start;
    private PixelRect? _selection;

    private RegionSelectOverlay()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        // Nearly transparent, not transparent: the selected hole must still take mouse input.
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Cursor = Cursors.Cross;
        Title = "Select an area to capture";
        System.Windows.Automation.AutomationProperties.SetAutomationId(this, "ScreenCaptureOverlay");
        ScreenCaptureStyles.Apply(this);
        this.Styled(FontFamilyProperty, "Face.Text").Styled(FontSizeProperty, "Font.Body");
        _dim.Styled(Shape.FillProperty, "Sc.Scrim");
        _frame.Styled(Shape.StrokeProperty, "Brush.Accent");
        _hint.Child = HintRow();
        _hint.Styled(Border.BackgroundProperty, "Brush.Card").Styled(Border.BorderBrushProperty, "Brush.Line")
            .Styled(Border.CornerRadiusProperty, "Radius.Control").Styled(Border.PaddingProperty, "Sc.PillPadding");
        _hint.BorderThickness = new Thickness(1);
        var canvas = new Canvas();
        foreach (var child in new UIElement[] { _dim, _frame, _hint }) canvas.Children.Add(child);
        Content = canvas;

        SourceInitialized += (_, _) => CoverAllMonitors();
        Loaded += (_, _) => { PlaceHint(); UpdateVisuals(); };
        MouseLeftButtonDown += OnMouseDown;
        MouseMove += (_, _) => { if (_start is not null) UpdateSelection(); };
        MouseLeftButtonUp += (_, _) => { if (_start is not null) { UpdateSelection(); _start = null; Finish(_selection); } };
        PreviewKeyDown += OnKeyDown;
        Deactivated += (_, _) => Finish(null);
        Closed += (_, _) => _result.TrySetResult(null);
    }

    /// <summary>"Drag to select" is plain text: dragging isn't a key, so it gets no keycap.</summary>
    internal static WrapPanel HintRow() => ScreenCaptureStyles.Hints("Brush.Ink", ("", "Drag to select"), ("Esc", "cancel"));

    /// <summary>Shows the overlay and returns the chosen region, or null if the owner cancelled.</summary>
    public static Task<PixelRect?> SelectAsync()
    {
        var overlay = new RegionSelectOverlay();
        overlay.Show();
        overlay.Activate();
        SetForegroundWindow(new WindowInteropHelper(overlay).Handle);
        overlay.Focus();
        return overlay._result.Task;
    }

    private void CoverAllMonitors()
    {
        var source = (HwndSource)PresentationSource.FromVisual(this)!;
        // WPF would resize the window when it lands on a monitor with another scale; keep it on every pixel.
        source.AddHook((IntPtr _, int msg, IntPtr _, IntPtr _, ref bool handled) =>
        {
            if (msg == WmDpiChanged) { handled = true; Place(); }
            return IntPtr.Zero;
        });
        Place();
    }

    private void Place() => SetWindowPos(new WindowInteropHelper(this).Handle, new IntPtr(-1),
        _screen.X, _screen.Y, _screen.Width, _screen.Height, 0x0010 /* SWP_NOACTIVATE */);

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        GetPhysicalCursorPos(out var point);
        _start = point;
        _hint.Visibility = Visibility.Collapsed; // Out of the way once the owner is dragging.
        CaptureMouse();
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        if (_start is not { } start) return;
        GetPhysicalCursorPos(out var now);
        _selection = PixelRect.FromCorners(start.X, start.Y, now.X, now.Y);
        UpdateVisuals();
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; Finish(null); }
    }

    private void Finish(PixelRect? region)
    {
        if (_result.Task.IsCompleted) return;
        if (region is { Width: < MinSize } or { Height: < MinSize })
        {
            // A click without a drag: keep waiting for a real selection.
            if (IsActive) { _selection = null; _hint.Visibility = Visibility.Visible; UpdateVisuals(); return; }
            region = null;
        }
        _result.TrySetResult(region);
        ReleaseMouseCapture();
        Close();
    }

    /// <summary>Puts the key hints at the top centre of the monitor the cursor is on.</summary>
    private void PlaceHint()
    {
        GetPhysicalCursorPos(out var cursor);
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(MonitorFromPoint(cursor, 2 /* nearest */), ref info)) return;
        var topLeft = PointFromScreen(new Point(info.Left, info.Top));
        var bottomRight = PointFromScreen(new Point(info.Right, info.Bottom));
        _hint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(_hint, (topLeft.X + bottomRight.X - _hint.DesiredSize.Width) / 2);
        Canvas.SetTop(_hint, topLeft.Y + 24);
    }

    /// <summary>Scrims everything except the selection, converting physical pixels to this window's units.</summary>
    private void UpdateVisuals()
    {
        var all = new RectangleGeometry(new Rect(new Point(0, 0), new Size(ActualWidth, ActualHeight)));
        if (_selection is not { } s || PresentationSource.FromVisual(this) is null)
        {
            _dim.Data = all;
            _frame.Visibility = Visibility.Collapsed;
            return;
        }
        var hole = new Rect(PointFromScreen(new Point(s.X, s.Y)), PointFromScreen(new Point(s.X + s.Width, s.Y + s.Height)));
        _dim.Data = new CombinedGeometry(GeometryCombineMode.Exclude, all, new RectangleGeometry(hole));
        Canvas.SetLeft(_frame, hole.X);
        Canvas.SetTop(_frame, hole.Y);
        (_frame.Width, _frame.Height) = (hole.Width, hole.Height);
        _frame.Visibility = Visibility.Visible;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public int Size, Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom, Flags; }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    [DllImport("user32.dll")] private static extern bool GetPhysicalCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT point, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
