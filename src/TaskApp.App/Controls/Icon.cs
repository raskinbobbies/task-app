using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace TaskApp.App.Controls;

/// <summary>
/// A Lucide icon (24-unit stroke geometry from <c>Assets/Icons/Icons.xaml</c>) drawn at 16 or 20 px with a
/// constant pixel stroke (1.75 px at 20, 1.5 px at 16), round caps and joins, in the inherited Foreground.
/// Scaling the geometry rather than the pen keeps the stroke weight the same at every size.
/// <see cref="IsFilled"/> fills the shape instead of stroking it (the app mark, <c>Mark.Glyph</c>).
/// </summary>
public sealed class Icon : FrameworkElement
{
    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(
        nameof(Data), typeof(Geometry), typeof(Icon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(Icon),
        new FrameworkPropertyMetadata(20.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(
        typeof(Icon), new FrameworkPropertyMetadata(Brushes.Black,
            FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsFilledProperty = DependencyProperty.Register(
        nameof(IsFilled), typeof(bool), typeof(Icon),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Fill the geometry with Foreground and draw no stroke (for solid shapes such as the mark).</summary>
    public bool IsFilled
    {
        get => (bool)GetValue(IsFilledProperty);
        set => SetValue(IsFilledProperty, value);
    }

    public Geometry? Data
    {
        get => (Geometry?)GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    /// <summary>16 or 20 (device-independent pixels).</summary>
    public double Size
    {
        get => (double)GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    static Icon()
    {
        // Decorative to assistive tech: the button or text next to it carries the name.
        FocusableProperty.OverrideMetadata(typeof(Icon), new FrameworkPropertyMetadata(false));
        SnapsToDevicePixelsProperty.OverrideMetadata(typeof(Icon), new FrameworkPropertyMetadata(true));
    }

    /// <summary>Stroke width in pixels for a size: 1.75 at 20 px and up, 1.5 below.</summary>
    public static double StrokeFor(double size) => size >= 20 ? 1.75 : 1.5;

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    protected override void OnRender(DrawingContext dc)
    {
        if (Data is null || Size <= 0) return;
        var scale = Size / 24.0;
        dc.PushTransform(new ScaleTransform(scale, scale));
        if (IsFilled)
        {
            dc.DrawGeometry(Foreground, null, Data);
            dc.Pop();
            return;
        }
        var pen = new Pen(Foreground, StrokeFor(Size) / scale)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            DashCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        if (pen.CanFreeze) pen.Freeze();
        dc.DrawGeometry(null, pen, Data);
        dc.Pop();
    }
}

/// <summary>
/// The icon a button shows before its text: <c>ui:ButtonIcon.Data="{StaticResource Icon.Play}"</c>. The button
/// templates in <c>Styles/Controls.xaml</c> draw it; leave it unset for text-only buttons.
/// </summary>
public static class ButtonIcon
{
    public static readonly DependencyProperty DataProperty = DependencyProperty.RegisterAttached(
        "Data", typeof(Geometry), typeof(ButtonIcon), new FrameworkPropertyMetadata(null));

    public static Geometry? GetData(DependencyObject element) => (Geometry?)element.GetValue(DataProperty);
    public static void SetData(DependencyObject element, Geometry? value) => element.SetValue(DataProperty, value);

    /// <summary>Icon size in a button: 16 (the default) or 20.</summary>
    public static readonly DependencyProperty SizeProperty = DependencyProperty.RegisterAttached(
        "Size", typeof(double), typeof(ButtonIcon), new FrameworkPropertyMetadata(16.0));

    public static double GetSize(DependencyObject element) => (double)element.GetValue(SizeProperty);
    public static void SetSize(DependencyObject element, double value) => element.SetValue(SizeProperty, value);

    /// <summary>The button's corner radius (a style setting: Radius.Control or Radius.Small).</summary>
    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.RegisterAttached(
        "CornerRadius", typeof(CornerRadius), typeof(ButtonIcon), new FrameworkPropertyMetadata(new CornerRadius(8)));

    public static CornerRadius GetCornerRadius(DependencyObject element) => (CornerRadius)element.GetValue(CornerRadiusProperty);
    public static void SetCornerRadius(DependencyObject element, CornerRadius value) => element.SetValue(CornerRadiusProperty, value);
}
