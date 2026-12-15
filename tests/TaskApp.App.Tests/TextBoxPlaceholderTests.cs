using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using TaskApp.App.Controls;

namespace TaskApp.App.Tests;

/// <summary>
/// The placeholder of the shared TextBox template (<see cref="Placeholder"/>, <c>Styles/Controls.xaml</c>) starts
/// exactly where the caret does: same left edge, same line top and line height, in a real window at 100, 125 and
/// 150 % scale, for each kind of box the app has (owner report 2026-12-14: the caret sat inside the first letter).
/// </summary>
public class TextBoxPlaceholderTests
{
    /// <summary>A device pixel at 150 % is 0.67 px; layout rounding may move either edge by up to one.</summary>
    private const double Tolerance = 0.7;

    public static TheoryData<string, int> Cases()
    {
        var data = new TheoryData<string, int>();
        foreach (var kind in new[] { "plain", "settings", "update", "borderless", "search" })
            foreach (var dpi in new[] { 96, 120, 144 })
                data.Add(kind, dpi);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Placeholder_starts_on_the_caret(string kind, int dpi) => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var box = Box(kind);
        Placeholder.SetText(box, "Add an update, like “Sam says Friday”");
        var window = new Window
        {
            Width = 440, Height = 300, Left = -32000, Top = -32000, ShowActivated = false, ShowInTaskbar = false,
            WindowStyle = WindowStyle.None, Content = new StackPanel { Margin = new Thickness(13.3), Children = { box } },
        };
        try
        {
            window.Show();
            Pump();
            if ((int)VisualTreeHelper.GetDpi(window).PixelsPerInchX != dpi)
            {
                SendDpiChanged(window, dpi);
                Pump();
            }
            Assert.Equal(dpi, (int)VisualTreeHelper.GetDpi(window).PixelsPerInchX);

            var hint = (TextBlock)box.Template.FindName("Placeholder", box);
            Assert.Equal(Visibility.Visible, hint.Visibility);
            Assert.Equal(box.FontSize, hint.FontSize);
            Assert.Equal(box.FontFamily, hint.FontFamily);

            var caret = box.GetRectFromCharacterIndex(0);
            var start = hint.TranslatePoint(new Point(hint.Padding.Left, hint.Padding.Top), box);
            var line = hint.ActualHeight - hint.Padding.Top - hint.Padding.Bottom;
            var said = $"{kind} at {dpi} dpi: caret {caret}, placeholder at {start} with line {line}";
            Assert.True(Math.Abs(caret.Left - start.X) <= Tolerance, said);
            Assert.True(Math.Abs(caret.Top - start.Y) <= Tolerance, said);
            Assert.True(Math.Abs(caret.Bottom - (start.Y + line)) <= Tolerance, said);

            // A click low in a tall box lands in the text area (places the caret, takes the wheel), not on the chrome.
            if (box.ActualHeight >= 60)
            {
                var host = (ScrollViewer)box.Template.FindName("PART_ContentHost", box);
                var low = new Point(box.ActualWidth / 2, box.ActualHeight - box.BorderThickness.Bottom - 3);
                var hit = box.InputHitTest(low) as DependencyObject;
                Assert.True(hit is not null && (hit == host || host.IsAncestorOf(hit)), $"{kind} at {dpi} dpi: {low} hits {hit}");
            }

            box.Text = "A";
            Pump();
            Assert.Equal(Visibility.Collapsed, hint.Visibility);
        }
        finally { window.Close(); }
        return 0;
    });

    [Fact]
    public void Placeholder_is_the_help_text_unless_the_box_has_its_own() => WpfHost.Run(() =>
    {
        var plain = new TextBox();
        Placeholder.SetText(plain, "e.g. Lex");
        Assert.Equal("e.g. Lex", AutomationProperties.GetHelpText(plain));
        Placeholder.SetText(plain, "e.g. Sam");
        Assert.Equal("e.g. Sam", AutomationProperties.GetHelpText(plain));

        var own = new TextBox();
        AutomationProperties.SetHelpText(own, "Type the task. Enter adds.");
        Placeholder.SetText(own, "Type the task…");
        Assert.Equal("Type the task. Enter adds.", AutomationProperties.GetHelpText(own));
        return 0;
    });

    /// <summary>The boxes as the app sets them up: the bare style, Settings (36 high, centred), the task page's
    /// Update box (multi-line, top), quick capture and the meeting prompt (no edge, no padding), search (room for
    /// the clear button).</summary>
    private static TextBox Box(string kind) => kind switch
    {
        "plain" => new TextBox(),
        "settings" => new TextBox { MinHeight = 36, VerticalContentAlignment = VerticalAlignment.Center },
        "update" => new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 72, MaxHeight = 160,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top,
        },
        "borderless" => new TextBox
        {
            MinHeight = 80, MaxHeight = 260, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        },
        "search" => new TextBox { Padding = new Thickness(10, 8, 40, 8) },
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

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
}
