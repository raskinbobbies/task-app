using System.Windows;
using TaskApp.App.Theme;

namespace TaskApp.App.Tests;

/// <summary>The app's type sizes as at a Windows text size. The theme puts the <c>Font.*</c> and <c>Line.*</c> keys there
/// (the test application has none until it is applied); disposing puts back what was there.</summary>
internal sealed class TextSize : IDisposable
{
    private readonly ResourceDictionary _resources;
    private readonly Dictionary<string, object?> _before;

    public TextSize(ResourceDictionary resources, double scale)
    {
        _resources = resources;
        _before = resources.Keys.OfType<string>().Where(Sized).ToDictionary(k => k, k => (object?)resources[k]);
        ThemeManager.Apply(resources);
        var factor = scale / (double)resources["TextScale"]; // this PC's own setting is already in them
        foreach (var key in resources.Keys.OfType<string>().Where(Sized).ToList())
            resources[key] = (double)resources[key] * factor;
        Assert.Equal(16 * scale, (double)resources["Line.Caption"], 0.5);
    }

    private static bool Sized(string key) => key == "TextScale" || key.StartsWith("Font.") || key.StartsWith("Line.");

    public void Dispose()
    {
        foreach (var key in _resources.Keys.OfType<string>().Where(Sized).ToList())
            if (_before.TryGetValue(key, out var value)) _resources[key] = value;
            else _resources.Remove(key);
    }
}
