using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace TaskApp.App.Xaml.Tests;

/// <summary>
/// A Binding to a static property, <c>Path=(SystemParameters.HighContrast)</c>, has no source of its own, so it can't
/// also name a RelativeSource, ElementName or Source: WPF throws "Binding.RelativeSource cannot be set while using
/// Binding.StaticSource" when the style is first used (the tray menu's first MenuItem, at start-up). A cheap text check
/// for any OS; the WPF load itself is checked by TaskApp.App.Tests (ResourceLoadTests).
/// </summary>
public class StaticBindingTests
{
    private static string AppDir([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "TaskApp.App"));

    [Fact]
    public void A_static_property_binding_has_no_second_source()
    {
        var binding = new Regex(@"\{Binding\s[^{}]*\(\s*SystemParameters\.[^{}]*\}|\{Binding\s[^{}]*\{[^{}]*\}[^{}]*\}", RegexOptions.Compiled);
        var bad = new List<string>();
        foreach (var file in Directory.EnumerateFiles(AppDir(), "*.xaml", SearchOption.AllDirectories)
                     .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
                foreach (Match m in binding.Matches(lines[i]))
                    if (Regex.IsMatch(m.Value, @"\(\s*SystemParameters\.") && Regex.IsMatch(m.Value, @"RelativeSource|ElementName|Source\s*="))
                        bad.Add($"{Path.GetRelativePath(AppDir(), file)}:{i + 1}: {m.Value}");
        }
        Assert.True(bad.Count == 0, "Static-property bindings with a second source:\n" + string.Join("\n", bad));
    }
}
