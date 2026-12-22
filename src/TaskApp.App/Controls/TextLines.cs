using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace TaskApp.App.Controls;

/// <summary>
/// Caps a wrapping TextBlock at N lines: <c>ui:TextLines.Max="3"</c> with <c>TextTrimming="CharacterEllipsis"</c>
/// ends the last line in "…". Follows the line height, which changes with Windows text size.
/// </summary>
public static class TextLines
{
    public static readonly DependencyProperty MaxProperty = DependencyProperty.RegisterAttached(
        "Max", typeof(int), typeof(TextLines), new PropertyMetadata(0, OnCountChanged));

    public static readonly DependencyProperty ReserveProperty = DependencyProperty.RegisterAttached(
        "Reserve", typeof(int), typeof(TextLines), new PropertyMetadata(0, OnCountChanged));

    public static int GetReserve(DependencyObject element) => (int)element.GetValue(ReserveProperty);

    public static void SetReserve(DependencyObject element, int value) => element.SetValue(ReserveProperty, value);

    public static int GetMax(DependencyObject element) => (int)element.GetValue(MaxProperty);

    public static void SetMax(DependencyObject element, int value) => element.SetValue(MaxProperty, value);

    /// <summary>Shows the full text as a tooltip, but only when the text is actually trimmed.</summary>
    public static readonly DependencyProperty ToolTipIfTrimmedProperty = DependencyProperty.RegisterAttached(
        "ToolTipIfTrimmed", typeof(bool), typeof(TextLines), new PropertyMetadata(false, OnToolTipIfTrimmedChanged));

    public static bool GetToolTipIfTrimmed(DependencyObject element) => (bool)element.GetValue(ToolTipIfTrimmedProperty);

    public static void SetToolTipIfTrimmed(DependencyObject element, bool value) => element.SetValue(ToolTipIfTrimmedProperty, value);

    private static void OnToolTipIfTrimmedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock text) return;
        text.ToolTipOpening -= OnToolTipOpening;
        if (e.NewValue is not true) return;
        text.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(TextBlock.Text)) { Source = text });
        text.ToolTipOpening += OnToolTipOpening;
    }

    private static void OnToolTipOpening(object sender, ToolTipEventArgs e)
    {
        if (sender is TextBlock text && !IsTrimmed(text)) e.Handled = true; // fits: no tooltip
    }

    /// <summary>Lays the text out without trimming at the block's width and compares it with the space it has.</summary>
    internal static bool IsTrimmed(TextBlock text)
    {
        var formatted = new FormattedText(text.Text, CultureInfo.CurrentCulture, text.FlowDirection,
            new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch), text.FontSize, Brushes.Black,
            VisualTreeHelper.GetDpi(text).PixelsPerDip);
        if (text.TextWrapping == TextWrapping.NoWrap) return formatted.Width > text.ActualWidth + 0.5;
        formatted.MaxTextWidth = Math.Max(1, text.ActualWidth);
        if (!double.IsNaN(text.LineHeight)) formatted.LineHeight = text.LineHeight;
        return formatted.Height > text.ActualHeight + 0.5;
    }

    /// <summary>
    /// Height bounds, worked out again whenever one of these changes. A binding and not DependencyPropertyDescriptor's
    /// AddValueChanged: that one keeps every text it was ever given in memory, so each rebuilt list leaked its rows.
    /// </summary>
    private static readonly MultiBinding Limit = HeightBinding(MaxProperty);
    private static readonly MultiBinding Minimum = HeightBinding(ReserveProperty);

    private static MultiBinding HeightBinding(DependencyProperty count) => new()
    {
        Converter = new HeightConverter(count == ReserveProperty),
        Bindings = { Own(count), Own(TextBlock.LineHeightProperty), Own(TextBlock.FontSizeProperty), Own(TextBlock.FontFamilyProperty) },
    };

    private static Binding Own(DependencyProperty property) =>
        new() { Path = new PropertyPath(property), RelativeSource = RelativeSource.Self, Mode = BindingMode.OneWay };

    private static void OnCountChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock text) return;
        var reserve = e.Property == ReserveProperty;
        var property = reserve ? FrameworkElement.MinHeightProperty : FrameworkElement.MaxHeightProperty;
        var binding = reserve ? Minimum : Limit;
        if (BindingOperations.GetMultiBinding(text, property) != binding) text.SetBinding(property, binding);
    }

    private sealed class HeightConverter(bool reserve) : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values is not [int lines, double lineHeight, double fontSize, FontFamily font]) return DependencyProperty.UnsetValue;
            var line = double.IsNaN(lineHeight) ? fontSize * font.LineSpacing : lineHeight;
            return lines > 0 ? Math.Ceiling(line * lines) : reserve ? 0 : double.PositiveInfinity;
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
