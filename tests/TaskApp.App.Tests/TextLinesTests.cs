using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.App.Controls;

namespace TaskApp.App.Tests;

/// <summary>The line limit on list rows: right after every change, and never what keeps a row in memory.</summary>
public class TextLinesTests
{
    [Fact]
    public void Rows_that_left_the_list_are_collected() => WpfHost.Run(() =>
    {
        var list = new ItemsControl { ItemTemplate = Template() };
        list.BeginInit();
        list.EndInit(); // gives it its default template, outside a window
        var old = new List<WeakReference>();
        for (var i = 0; i < 5; i++) Fill(list, old);
        list.ItemsSource = null;
        Layout(list);
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Pump();
        }
        Assert.Equal(50, old.Count);
        // WPF itself may hold the last element it worked on; the leak held every one.
        Assert.InRange(old.Count(r => r.IsAlive), 0, 2);
        GC.KeepAlive(list);
        return 0;
    });

    [Fact]
    public void The_limit_follows_size_line_height_font_and_count() => WpfHost.Run(() =>
    {
        var text = new TextBlock { FontSize = 10, FontFamily = new FontFamily("Segoe UI") };
        double Lines(int n) => Math.Ceiling(text.FontSize * text.FontFamily.LineSpacing * n);

        TextLines.SetMax(text, 2);
        Pump();
        Assert.Equal(Lines(2), text.MaxHeight);
        text.FontSize = 20;
        Assert.Equal(Lines(2), text.MaxHeight);
        text.FontFamily = new FontFamily("Cambria Math"); // very tall lines
        Assert.Equal(Lines(2), text.MaxHeight);
        text.LineHeight = 30;
        Assert.Equal(60, text.MaxHeight);
        TextLines.SetMax(text, 3);
        Assert.Equal(90, text.MaxHeight);
        TextLines.SetMax(text, 0);
        Assert.Equal(double.PositiveInfinity, text.MaxHeight);
        return 0;
    });

    [Fact]
    public void A_row_taken_out_and_put_back_still_follows_an_inherited_size() => WpfHost.Run(() =>
    {
        var text = new TextBlock { LineHeight = double.NaN };
        TextLines.SetMax(text, 2);
        var panel = new StackPanel();
        TextBlock.SetFontSize(panel, 12);
        panel.Children.Add(text);
        Pump();
        panel.Children.Clear();
        TextBlock.SetFontSize(panel, 24); // changed while the row was away
        panel.Children.Add(text);
        Assert.Equal(Math.Ceiling(24 * text.FontFamily.LineSpacing * 2), text.MaxHeight);
        TextBlock.SetFontSize(panel, 36);
        Assert.Equal(Math.Ceiling(36 * text.FontFamily.LineSpacing * 2), text.MaxHeight);
        return 0;
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Fill(ItemsControl list, List<WeakReference> rows)
    {
        list.ItemsSource = Enumerable.Range(0, 10).Select(i => $"Fictional task {i}").ToList();
        Layout(list);
        for (var i = 0; i < 10; i++)
        {
            var row = (ContentPresenter)list.ItemContainerGenerator.ContainerFromIndex(i);
            rows.Add(new WeakReference(VisualTreeHelper.GetChild(row, 0)));
        }
    }

    private static DataTemplate Template() => (DataTemplate)XamlReader.Parse("""
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                      xmlns:ui="clr-namespace:TaskApp.App.Controls;assembly=Task">
            <TextBlock Text="{Binding}" TextWrapping="Wrap" ui:TextLines.Max="2" ui:TextLines.ToolTipIfTrimmed="True"/>
        </DataTemplate>
        """);

    private static void Layout(UIElement element)
    {
        element.Measure(new Size(300, 1000));
        element.Arrange(new Rect(0, 0, 300, 1000));
        element.UpdateLayout();
        Pump();
    }

    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
}
