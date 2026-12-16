using System.Text.Json;
using System.Text.Json.Serialization;

namespace TaskApp.Ui;

/// <summary>
/// The main window's normal size and place, and whether it was maximised, as settings.json keeps it. The size is in app
/// units, so it is the same at every monitor scale; the top-left corner is in screen pixels, which name one monitor.
/// </summary>
[JsonConverter(typeof(WindowPlaceConverter))]
public sealed record WindowPlace(double Width, double Height, int Left, int Top, bool Maximized)
{
    /// <summary>Numbers a real window can have. Anything else (a hand edit, a damaged file) counts as nothing saved.</summary>
    public bool IsSane => Width is >= 100 and <= 20_000 && Height is >= 100 and <= 20_000
        && Left is > -100_000 and < 100_000 && Top is > -100_000 and < 100_000;

    /// <summary>Task's wide default size (MainWindow.xaml), which a saved size from the old narrow window grows to.</summary>
    public const double WideWidth = 1160, WideHeight = 720;

    /// <summary>A size saved before Task was always wide (narrower than <see cref="WideLayout.Breakpoint"/>, from the old
    /// 440 × 600 default) grown to the wide default; a wide one as it was. The fit to the monitor still applies after.</summary>
    public WindowPlace WidenedFromNarrow() => Width < WideLayout.Breakpoint
        ? this with { Width = Math.Max(Width, WideWidth), Height = Math.Max(Height, WideHeight) }
        : this;

    /// <summary>The window in pixels at <paramref name="dpi"/>, whole inside <paramref name="work"/>: moved, and shrunk if too big.</summary>
    public PixelRect On(PixelRect work, int dpi)
    {
        var (width, height) = ((int)Math.Round(Width * dpi / 96), (int)Math.Round(Height * dpi / 96));
        return WorkAreaFit.Place(new PixelRect(Left, Top, Left + width, Top + height), work);
    }
}

/// <summary>Reads a damaged value as null: the settings beside it must still load, and the window opens as on a first start.</summary>
public sealed class WindowPlaceConverter : JsonConverter<WindowPlace>
{
    public override WindowPlace? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var json = JsonDocument.ParseValue(ref reader);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        double? Number(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            && v.TryGetDouble(out var number) && Math.Abs(number) < 1_000_000 ? number : null;
        if (Number("Width") is not { } width || Number("Height") is not { } height
            || Number("Left") is not { } left || Number("Top") is not { } top) return null;
        var maximized = root.TryGetProperty("Maximized", out var m) && m.ValueKind == JsonValueKind.True;
        var place = new WindowPlace(width, height, (int)left, (int)top, maximized);
        return place.IsSane ? place : null;
    }

    public override void Write(Utf8JsonWriter writer, WindowPlace value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteNumber("Width", value.Width);
        writer.WriteNumber("Height", value.Height);
        writer.WriteNumber("Left", value.Left);
        writer.WriteNumber("Top", value.Top);
        writer.WriteBoolean("Maximized", value.Maximized);
        writer.WriteEndObject();
    }
}

/// <summary>
/// What to remember about the main window. Only the owner's own actions change it (a finished drag, maximise, restore), so
/// a size Task shrank to a small screen, or a place it moved to when a monitor went, never replaces the owner's.
/// </summary>
public sealed class WindowPlaceKeeper(WindowPlace place)
{
    public WindowPlace Place { get; private set; } = place;

    /// <summary>The owner let go of the window. True when there is something new to save.</summary>
    /// <param name="from">Its rectangle when the drag began.</param>
    /// <param name="to">Its rectangle now.</param>
    /// <param name="dpi">The scale it has now.</param>
    /// <param name="resized">An edge was dragged. A move keeps the size, whatever the monitor made of it.</param>
    public bool Dragged(PixelRect from, PixelRect to, int dpi, bool resized)
    {
        if (from == to) return false; // a click on the title bar
        double Dip(int pixels) => Math.Round(pixels * 96.0 / Math.Max(dpi, 1), 2);
        // Per side: pulling the width of a window shrunk to a short screen doesn't make that height the owner's.
        return Keep(Place with
        {
            Left = to.Left, Top = to.Top,
            Width = resized && to.Width != from.Width ? Dip(to.Width) : Place.Width,
            Height = resized && to.Height != from.Height ? Dip(to.Height) : Place.Height,
        });
    }

    /// <summary>The window is maximised or normal now. True when there is something new to save.</summary>
    /// <param name="maximised">Maximised, not normal.</param>
    /// <param name="work">The work area of the monitor it is on: maximised on another monitor, it opens there again.</param>
    /// <param name="dpi">That monitor's scale.</param>
    public bool Maximised(bool maximised, PixelRect work, int dpi)
    {
        if (maximised == Place.Maximized) return false;
        var next = Place with { Maximized = maximised };
        var middle = Place.Left + (int)(Place.Width * dpi / 96 / 2);
        if (maximised && !(middle >= work.Left && middle < work.Right && Place.Top >= work.Top && Place.Top < work.Bottom))
        {
            var there = Place.On(work, dpi);
            next = next with { Left = there.Left, Top = there.Top };
        }
        return Keep(next);
    }

    private bool Keep(WindowPlace next)
    {
        if (next == Place || !next.IsSane) return false;
        Place = next;
        return true;
    }
}
