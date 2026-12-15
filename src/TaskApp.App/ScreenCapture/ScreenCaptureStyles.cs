using System.Windows;
using System.Windows.Controls;

namespace TaskApp.App.ScreenCapture;

/// <summary>Loads <c>ScreenCaptureStyles.xaml</c> and builds the small pieces both screen-capture windows share.
/// Elements take their looks by resource key, so swapping the dictionary restyles them.</summary>
internal static class ScreenCaptureStyles
{
    private static ResourceDictionary? _dictionary;

    public static void Apply(FrameworkElement element) =>
        element.Resources.MergedDictionaries.Add(_dictionary ??= new ResourceDictionary
        {
            Source = new Uri("/Task;component/ScreenCapture/ScreenCaptureStyles.xaml", UriKind.Relative),
        });

    /// <summary>Sets <paramref name="property"/> from the resource <paramref name="key"/>; returns the element.</summary>
    public static T Styled<T>(this T element, DependencyProperty property, string key) where T : FrameworkElement
    {
        element.SetResourceReference(property, key);
        return element;
    }

    /// <summary>The capture boxes' hint row: each key drawn as a small keycap, then what it does. The key text is Muted
    /// (Faint on the keycap's AccentSoft fill is under 4.5:1 in light); an empty key is plain text, no keycap.</summary>
    public static WrapPanel Hints(params (string Key, string Action)[] hints) => Row("Brush.Muted", "Brush.Faint", hints);

    /// <summary>The same row in one stronger ink, for the pill over the region-select scrim.</summary>
    public static WrapPanel Hints(string ink, params (string Key, string Action)[] hints) => Row(ink, ink, hints);

    private static WrapPanel Row(string keyInk, string actionInk, (string Key, string Action)[] hints)
    {
        // One line where it fits. At larger Windows text sizes the pairs wrap instead of clipping; a keycap stays
        // with its word, and a word too long for what is left wraps beside its keycap.
        var row = new WrapPanel();
        foreach (var (key, action) in hints)
        {
            var pair = new DockPanel
            {
                Margin = new Thickness(row.Children.Count == 0 ? 0 : 12, 1, 0, 1),
            };
            row.Children.Add(pair);
            if (key.Length > 0) pair.Children.Add(new Border
            {
                Padding = new Thickness(5, 1, 5, 1), Margin = new Thickness(0, 0, 5, 0),
                Child = new TextBlock { Text = key, FontWeight = FontWeights.SemiBold }
                    .Styled(TextBlock.ForegroundProperty, keyInk).Styled(TextBlock.FontSizeProperty, "Font.Caption"),
            }.Styled(Border.BackgroundProperty, "Brush.AccentSoft").Styled(Border.CornerRadiusProperty, "Sc.KeyRadius"));
            pair.Children.Add(new TextBlock { Text = action, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap }
                .Styled(TextBlock.ForegroundProperty, actionInk).Styled(TextBlock.FontSizeProperty, "Font.Caption"));
        }
        return row;
    }
}
