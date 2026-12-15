using System.Runtime.CompilerServices;

namespace TaskApp.UiTests;

/// <summary>tools\test-windows.ps1 tells a UI test skipped for want of a build (a failed run) from one skipped on
/// purpose by <see cref="UiFactAttribute.NoBuildMarker"/>. Not a UI test: it runs in every check.</summary>
public class TestScriptTests
{
    private static string Root([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    [Fact]
    public void The_test_script_matches_the_no_build_skip_marker()
    {
        var script = File.ReadAllText(Path.Combine(Root(), "tools", "test-windows.ps1"));
        Assert.Contains($"$noBuildMarker = '{UiFactAttribute.NoBuildMarker}'", script, StringComparison.Ordinal);
    }

    [Fact]
    public void A_skip_for_want_of_a_build_starts_with_the_marker()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(UiFactAttribute.ExeVariable))) return;
        Assert.StartsWith(UiFactAttribute.NoBuildMarker, new UiFactAttribute().Skip, StringComparison.Ordinal);
    }
}
