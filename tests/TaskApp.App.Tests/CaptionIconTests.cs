using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TaskApp.App.Controls;

namespace TaskApp.App.Tests;

/// <summary>
/// The title-bar minimise and close glyphs (<c>Button.Caption</c>, <c>Styles/Controls.xaml</c>) and their
/// diagnostic log line (<see cref="CaptionDiagnostics"/>).
/// </summary>
public class CaptionIconTests
{
    /// <summary>Data and Foreground are TemplateBindings: set while the template is built, with no dispatcher pass
    /// (a deferred <c>RelativeSource TemplatedParent</c> binding is still unattached at this point).</summary>
    [Fact]
    public void Caption_glyph_takes_data_and_foreground_from_the_button_at_once() => WpfHost.Run(() =>
    {
        var (_, buttons) = BuildBar();
        foreach (var button in buttons)
        {
            button.ApplyTemplate();
            var glyph = (Icon)button.Template.FindName("Glyph", button);
            Assert.Same(ButtonIcon.GetData(button), glyph.Data);
            Assert.Same(button.Foreground, glyph.Foreground);
        }
        return 0;
    });

    /// <summary>A real <c>Window.Panel</c> window (HwndSource, WindowChrome), shown off screen, then a real
    /// WM_DPICHANGED to 144 DPI (150 %): both glyphs resolve their icon resources and draw, and the diagnostic line
    /// is written on first show and after the scale change.</summary>
    [Fact]
    public void Caption_glyphs_draw_in_a_real_window_after_a_dpi_change() => WpfHost.Run(() =>
    {
        var res = WpfHost.AppResources();
        var lines = new List<string>();
        var log = CaptionDiagnostics.Log;
        CaptionDiagnostics.Log = lines.Add;
        var window = new Window
        {
            Style = (Style)res["Window.Panel"], Title = "Task", Width = 440, Height = 300, Left = -32000, Top = -32000,
            // In the taskbar like the main window: without it the template collapses the minimise button.
            ShowActivated = false, ShowInTaskbar = true,
        };
        try
        {
            window.Show();
            PumpUntil(() => lines.Any(l => l.Contains("(first show)")));
            var from = VisualTreeHelper.GetDpi(window).PixelsPerInchX;
            var to = from == 144 ? 96 : 144;
            SendDpiChanged(window, to);
            Pump();
            Assert.Equal(to, VisualTreeHelper.GetDpi(window).PixelsPerInchX);
            if (to != 144)
            {
                SendDpiChanged(window, 144);
                Pump();
            }

            foreach (var (name, command, key) in new[] { ("minimise", SystemCommands.MinimizeWindowCommand, "Icon.Minimise"), ("close", SystemCommands.CloseWindowCommand, "Icon.Close") })
            {
                var button = CaptionDiagnostics.CaptionButton(window, command)!;
                var glyph = (Icon)button.Template.FindName("Glyph", button);
                Assert.Same(window.TryFindResource(key), glyph.Data);
                Assert.True(glyph.IsVisible);
                Assert.True(CaptionDiagnostics.Ink(glyph) >= 15, $"{name} drew {CaptionDiagnostics.Ink(glyph)} pixels at 144 DPI: {CaptionDiagnostics.Report(window)}");
            }
            PumpUntil(() => lines.Any(l => l.Contains("->144)")));
            var all = string.Join(" | ", lines);
            Assert.True(lines.Any(l => l.Contains("(first show)")), all);
            Assert.True(lines.Any(l => l.Contains("->144)") && l.Contains("dpi=144") && !l.Contains("data=null")), all);
        }
        finally
        {
            window.Close();
            CaptionDiagnostics.Log = log;
        }
        return 0;
    });

    /// <summary>Runs the dispatcher until <paramref name="done"/> (the first-show and DPI lines are queued and take a few
    /// frames when the machine is busy), at most 5 s.</summary>
    private static void PumpUntil(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!done() && DateTime.UtcNow < until)
        {
            Pump();
            Thread.Sleep(20);
        }
    }

    private static void Pump()
    {
        for (var i = 0; i < 5; i++)
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    private static void SendDpiChanged(Window window, int dpi)
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        var scale = dpi / 96.0;
        var rect = new[] { -32000, -32000, -32000 + (int)(440 * scale), -32000 + (int)(300 * scale) };
        var ptr = System.Runtime.InteropServices.Marshal.AllocHGlobal(16);
        try
        {
            System.Runtime.InteropServices.Marshal.Copy(rect, 0, ptr, 4);
            SendMessage(hwnd, 0x02E0 /* WM_DPICHANGED */, (IntPtr)(dpi | (dpi << 16)), ptr);
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(ptr); }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    private static (Border Root, Button[] Buttons) BuildBar()
    {
        var res = WpfHost.AppResources();
        var minimise = new Button { Style = (Style)res["Button.Caption"] };
        ButtonIcon.SetData(minimise, (Geometry)res["Icon.Minimise"]);
        var close = new Button { Style = (Style)res["Button.Caption.Close"] };
        ButtonIcon.SetData(close, (Geometry)res["Icon.Close"]);
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Children = { minimise, close } };
        var root = new Border { Background = Brushes.White, UseLayoutRounding = true, Child = bar };
        return (root, new[] { minimise, close });
    }
}
