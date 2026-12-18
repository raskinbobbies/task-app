using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using TaskApp.App.Meetings;
using TaskApp.App.ScreenCapture;
using TaskApp.App.Theme;
using TaskApp.Core;
using TaskApp.Core.ScreenCapture;
using TaskApp.Ui;
using TaskApp.Ui.Meetings;

namespace TaskApp.App.Tests;

/// <summary>Quick capture, the meeting prompt and the screen-capture confirm are one box in three places (UI audit F28,
/// F29, F33). Nothing here is shown.</summary>
public class CaptureBoxTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Keycap_hints_reach_4_5_to_1(bool dark) => Run(() =>
    {
        var theme = new ResourceDictionary();
        theme.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Task;component/Theme/Tokens.xaml", UriKind.Relative) });
        var forced = ThemeManager.ForceDark;
        try
        {
            ThemeManager.ForceDark = dark;
            ThemeManager.Apply(theme);
        }
        finally { ThemeManager.ForceDark = forced; }

        var rows = Boxes().Select(b => b.Hints).Append(RegionSelectOverlay.HintRow()).ToList();
        foreach (var row in rows)
        {
            // A detached copy of the lookup: the row's DynamicResources resolve against this theme.
            row.Resources.MergedDictionaries.Add(theme);
            foreach (var pair in row.Children.Cast<DockPanel>())
            foreach (var part in pair.Children.Cast<FrameworkElement>())
            {
                var (text, fill) = part is Border keycap
                    ? ((TextBlock)keycap.Child, keycap.Background)
                    : ((TextBlock)part, (Brush)theme["Brush.Card"]); // the box, and the overlay's pill
                var ratio = Contrast(((SolidColorBrush)text.Foreground).Color, ((SolidColorBrush)fill).Color);
                Assert.True(ratio >= 4.5, $"\"{text.Text}\" is {ratio:0.00}:1 ({(dark ? "dark" : "light")})");
            }
        }
    });

    [Fact]
    public void The_three_boxes_share_card_input_and_hint_row() => Run(() =>
    {
        var boxes = Boxes();
        var input = (Style)Application.Current.FindResource("TextBox.Capture");
        var first = boxes[0];
        foreach (var box in boxes)
        {
            Assert.Same(input, box.Input.Style);
            Assert.Equal((new Thickness(0), new Thickness(0), true, TextWrapping.Wrap),
                (box.Input.Padding, box.Input.BorderThickness, box.Input.AcceptsReturn, box.Input.TextWrapping));
            Assert.Same(first.Card.Style, box.Card.Style);
            Assert.Equal((first.Card.Padding, first.Card.CornerRadius, first.Card.BorderThickness),
                (box.Card.Padding, box.Card.CornerRadius, box.Card.BorderThickness));

            // The hint row is (or sits in) the action row's right side.
            var placed = box.Hints.Parent is Border host ? (FrameworkElement)host : box.Hints;
            Assert.IsType<DockPanel>(placed.Parent);
            Assert.Equal((Dock.Right, VerticalAlignment.Center), (DockPanel.GetDock(placed), placed.VerticalAlignment));
            // Quick capture's row leaves Shift+Enter out (it still adds a line); the other two boxes show it.
            string[] keys = box.Window is QuickCaptureWindow ? ["Enter", "Esc"] : ["Enter", "Shift+Enter", "Esc"];
            Assert.Equal(keys, box.Hints.Children.Cast<DockPanel>()
                .Select(p => ((TextBlock)((Border)p.Children[0]).Child).Text));
        }
    });

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    [InlineData(2)]
    public void The_hint_rows_fit_every_box(double scale) => Run(() =>
    {
        using var size = new TextSize(WpfHost.AppResources(), scale);
        foreach (var box in Boxes())
        {
            var content = (FrameworkElement)box.Window.Content;
            content.Measure(new Size(box.Window.Width, double.PositiveInfinity));
            content.Arrange(new Rect(content.DesiredSize));
            content.UpdateLayout();

            foreach (var pair in box.Hints.Children.Cast<DockPanel>())
            foreach (var part in pair.Children.Cast<FrameworkElement>().Append(pair))
                Assert.True(LayoutInformation.GetLayoutClip(part) is not { Bounds: var clip }
                    || clip.Width >= part.RenderSize.Width - 1 && clip.Height >= part.RenderSize.Height - 1,
                    $"{box.Window.Title} at {scale}: a hint is cut ({part.RenderSize})");
            // At 100 % the hints are one line.
            if (scale == 1) Assert.Equal(box.Hints.Children[0].RenderSize.Height + 2, box.Hints.ActualHeight, 1.0);
        }
    });

    [Fact]
    public void The_screen_capture_confirm_has_no_close_button_and_joins_the_captured_lines() => Run(() =>
    {
        var confirm = Confirm("Send the fictional\n\nvenue shortlist\n\nto the events team");

        Assert.Equal(["Add task", "Discard"], All<Button>(confirm).Select(b => (string)b.Content));
        Assert.Equal("Send the fictional venue shortlist to the events team", All<TextBox>(confirm).Single().Text);
    });

    [Fact]
    public void Drag_is_plain_text_on_the_region_overlay() => Run(() =>
    {
        var drag = (DockPanel)RegionSelectOverlay.HintRow().Children[0];

        Assert.Equal("Drag to select", Assert.IsType<TextBlock>(Assert.Single(drag.Children)).Text);
    });

    private sealed record Box(Window Window, Border Card, TextBox Input, WrapPanel Hints);

    private static ScreenCaptureConfirmWindow Confirm(string body) =>
        new(new ScreenTextDraft(string.Empty, null, body), null, new NoSink());

    private static List<Box> Boxes()
    {
        var meeting = new MeetingPromptViewModel(new NoSink(), new NoVoice(), TimeProvider.System);
        Window[] windows = [new QuickCaptureWindow(new NoSink(), () => { }), new MeetingPromptWindow(meeting), Confirm("x")];
        var card = (Style)Application.Current.FindResource("Popup.Surface");
        return windows.Select(w => new Box(w,
            All<Border>(w).Single(b => b.Style == card),
            All<TextBox>(w).Single(),
            All<WrapPanel>(w).Single(p => p.Children.OfType<DockPanel>().Any(s => s.Children.OfType<Border>().Any())))).ToList();
    }

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T found) yield return found;
            foreach (var inner in All<T>(child)) yield return inner;
        }
    }

    private static double Contrast(Color a, Color b)
    {
        static double Linear(byte v) => v / 255.0 <= 0.03928 ? v / 255.0 / 12.92 : Math.Pow((v / 255.0 + 0.055) / 1.055, 2.4);
        static double Light(Color c) => 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
        var (x, y) = (Light(a), Light(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static void Run(Action test) => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        test();
        return 0;
    });

    private sealed class NoSink : ICaptureSink, IScreenCaptureSink
    {
        public Task SaveAsync(SourceMessage message, CaptureOrigin origin, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SaveAsync(SourceMessage message, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class NoVoice : IVoiceInput
    {
        public string ModelSizeText => "488 MB";
        public TimeSpan MaxRecording => TimeSpan.FromMinutes(1);
        public Task<bool> IsModelInstalledAsync(CancellationToken cancellationToken) => Task.FromResult(false);
        public Task InstallModelAsync(IProgress<double> progress, CancellationToken cancellationToken) => Task.CompletedTask;
        public void Begin() { }
        public Task<string> EndAsync(CancellationToken cancellationToken) => Task.FromResult("");
        public void Cancel() { }
    }
}
