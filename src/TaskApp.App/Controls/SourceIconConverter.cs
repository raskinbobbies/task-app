using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace TaskApp.App.Controls;

/// <summary>Source label ("Outlook", "Teams", ...) to the 12 px icon in the quiet source pill.</summary>
public sealed class SourceIconConverter : IValueConverter
{
    public static readonly SourceIconConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var key = (value as string) switch
        {
            "Teams" => "Icon.MessagesSquare",
            "Meeting" => "Icon.Calendar",
            "Note" => "Icon.List",
            "Voice" => "Icon.Mic",
            "Screen" => "Icon.Scan",
            "Copilot" => "Icon.Sparkles",
            _ => "Icon.Mail",
        };
        return Application.Current?.TryFindResource(key) as Geometry;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}