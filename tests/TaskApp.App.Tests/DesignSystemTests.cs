using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows.Media;

namespace TaskApp.App.Tests;

/// <summary>Windows-only checks on the icon assets. Resource keys are checked on any OS by
/// tests/TaskApp.App.Xaml.Tests.</summary>
public class DesignSystemTests
{
    private static string AppDir([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "TaskApp.App"));

    [Fact]
    public void Every_icon_geometry_parses_and_stays_on_the_24_grid()
    {
        var xaml = File.ReadAllText(Path.Combine(AppDir(), "Assets", "Icons", "Icons.xaml"));
        var icons = Regex.Matches(xaml, "x:Key=\"(Icon\\.\\w+)\" Figures=\"([^\"]+)\"");

        Assert.NotEmpty(icons);
        foreach (Match icon in icons)
        {
            var geometry = new PathGeometry(PathFigureCollection.Parse(icon.Groups[2].Value));
            var bounds = geometry.Bounds;
            Assert.True(bounds.Left >= 0 && bounds.Top >= 0 && bounds.Right <= 24 && bounds.Bottom <= 24,
                $"{icon.Groups[1].Value} is outside the 24 grid: {bounds}");
        }
    }

    [Theory]
    [InlineData("Task.ico", new[] { 16, 20, 24, 32, 48, 256 })]
    [InlineData("Tray-Light.ico", new[] { 16, 20, 24, 32, 48 })]
    [InlineData("Tray-Dark.ico", new[] { 16, 20, 24, 32, 48 })]
    public void Icon_files_carry_every_size(string file, int[] sizes)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppDir(), "Assets", "Icons", file));
        var count = BitConverter.ToUInt16(bytes, 4);
        var found = Enumerable.Range(0, count).Select(i => bytes[6 + 16 * i] is 0 ? 256 : bytes[6 + 16 * i]).ToArray();
        Assert.Equal(sizes, found);
    }
}
