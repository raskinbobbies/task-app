using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace TaskApp.App.Xaml.Tests;

/// <summary>The Done and Dropped colours: defined for Light and Dark, readable (4.5:1) on Card and their soft fill, apart from the
/// urgency colours, and published as Brush.* for every theme including high contrast. Reads the XAML and ThemeManager source as text,
/// so it runs on any OS.</summary>
public class ClosedStateThemeTests
{
    private const string X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static string ThemeDir([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "TaskApp.App", "Theme"));

    private static Dictionary<string, string> Colors() =>
        XDocument.Load(Path.Combine(ThemeDir(), "Tokens.xaml")).Descendants()
            .Where(e => e.Name.LocalName == "Color" && e.Attribute(XName.Get("Key", X)) is not null)
            .ToDictionary(e => e.Attribute(XName.Get("Key", X))!.Value, e => e.Value.Trim());

    private static double Luminance(string hex)
    {
        double Channel(int at)
        {
            var c = int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);
    }

    private static double Contrast(string a, string b)
    {
        var (hi, lo) = (Math.Max(Luminance(a), Luminance(b)), Math.Min(Luminance(a), Luminance(b)));
        return (hi + 0.05) / (lo + 0.05);
    }

    [Theory]
    [InlineData("Light.Done", "#107C41")]
    [InlineData("Light.DoneSoft", "#EAF6EE")]
    [InlineData("Light.Dropped", "#8F4A54")]
    [InlineData("Light.DroppedSoft", "#F7ECEE")]
    [InlineData("Dark.Done", "#6EE7A8")]
    [InlineData("Dark.DoneSoft", "#1A3326")]
    [InlineData("Dark.Dropped", "#E0A3AC")]
    [InlineData("Dark.DroppedSoft", "#332225")]
    public void Tokens_define_the_closed_state_colors(string key, string value) =>
        Assert.Equal(value, Colors()[key], ignoreCase: true);

    [Theory]
    [InlineData("Light", "Done")]
    [InlineData("Light", "Dropped")]
    [InlineData("Dark", "Done")]
    [InlineData("Dark", "Dropped")]
    public void Closed_state_text_is_readable_on_the_card_and_on_its_soft_fill(string theme, string state)
    {
        var colors = Colors();
        var ink = colors[$"{theme}.{state}"];
        Assert.True(Contrast(ink, colors[$"{theme}.Card"]) >= 4.5, $"{theme}.{state} on Card");
        Assert.True(Contrast(ink, colors[$"{theme}.{state}Soft"]) >= 4.5, $"{theme}.{state} on {state}Soft");
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void Done_and_Dropped_differ_from_each_other_and_from_the_urgency_and_nudge_colors(string theme)
    {
        var colors = Colors();
        var closed = new[] { colors[$"{theme}.Done"], colors[$"{theme}.Dropped"] };
        var busy = new[] { colors[$"{theme}.UrgencyHigh"], colors[$"{theme}.UrgencyMedium"], colors[$"{theme}.Nudge"] };
        Assert.NotEqual(closed[0], closed[1], StringComparer.OrdinalIgnoreCase);
        foreach (var c in closed) Assert.DoesNotContain(c, busy, StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Done")]
    [InlineData("DoneSoft")]
    [InlineData("Dropped")]
    [InlineData("DroppedSoft")]
    public void Brush_is_published_for_light_dark_and_high_contrast(string key)
    {
        var colors = Colors();
        Assert.Contains($"Light.{key}", colors.Keys);
        Assert.Contains($"Dark.{key}", colors.Keys);

        // Every BrushKeys entry is built from the active Light./Dark. color, or from HighContrastBrush when high contrast is on.
        var code = File.ReadAllText(Path.Combine(ThemeDir(), "ThemeManager.cs"));
        var brushes = Regex.Match(code, @"BrushKeys\s*=\s*\[([^\]]*)\]", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains($"\"{key}\"", brushes);
        Assert.Contains("highContrast ? HighContrastBrush(key)", code);
    }

    [Theory]
    [InlineData("DoneSoft")]
    [InlineData("DroppedSoft")]
    public void High_contrast_soft_fills_are_the_window_color_and_the_inks_are_window_text(string soft)
    {
        var code = File.ReadAllText(Path.Combine(ThemeDir(), "ThemeManager.cs"));
        var windowFill = Regex.Match(code, @"""Bg"" or [^=]*=>\s*SystemColors\.WindowColor").Value;
        Assert.Contains($"\"{soft}\"", windowFill);
        foreach (var key in new[] { "Done", "Dropped" })
        {
            // Not listed in the special cases, so the fallback arm (WindowText) applies.
            Assert.DoesNotContain($"\"{key}\" or", code);
            Assert.DoesNotContain($"or \"{key}\"", code);
        }
    }

    [Fact]
    public void Closed_bar_and_pill_styles_use_the_closed_state_brushes()
    {
        var tokens = File.ReadAllText(Path.Combine(ThemeDir(), "Tokens.xaml"));
        foreach (var key in new[] { "Brush.Done", "Brush.DoneSoft", "Brush.Dropped", "Brush.DroppedSoft" })
            Assert.Contains($"{{DynamicResource {key}}}", tokens);
        foreach (var style in new[] { "ClosedBar", "Pill.Closed", "Text.ClosedPill" })
            Assert.Contains($"x:Key=\"{style}\"", tokens);
    }
}
