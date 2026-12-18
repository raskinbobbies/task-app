using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace TaskApp.App.Xaml.Tests;

/// <summary>A task's title is shown whole: wrapped, never cut with an ellipsis or capped at N lines. A text check for any OS.</summary>
public class FullTitleXamlTests
{
    private static string AppDir([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "TaskApp.App"));

    private static string Element(string file, string marker)
    {
        var text = File.ReadAllText(Path.Combine(AppDir(), file));
        var i = text.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(i >= 0, $"{marker} not found in {file}");
        var start = text.LastIndexOf("<TextBlock", i, StringComparison.Ordinal);
        return text[start..(text.IndexOf("/>", i, StringComparison.Ordinal) + 2)];
    }

    [Theory]
    [InlineData("Now/TaskDetailView.xaml", "Detail.Summary")]
    [InlineData("Now/NowView.xaml", "Now.Summary")]
    [InlineData("Now/AllTasksView.xaml", "Text=\"{Binding Summary}\" TextWrapping=\"Wrap\"")]
    [InlineData("Now/AllTasksView.xaml", "Text=\"{Binding Row.Summary}\"")]
    [InlineData("Plan/PlanView.xaml", "Text=\"{Binding Summary}\"")]
    public void A_task_title_has_no_ellipsis_or_line_cap(string file, string marker)
    {
        var tb = Element(file, marker);
        Assert.DoesNotContain("TextTrimming", tb);
        Assert.DoesNotContain("TextLines.Max", tb);
    }

    [Fact]
    public void Now_next_rows_wrap_their_titles()
    {
        var text = File.ReadAllText(Path.Combine(AppDir(), "Now/NowView.xaml"));
        Assert.Matches(new Regex(@"<TextBlock Text=""\{Binding Summary\}"" TextWrapping=""Wrap""/>"), text);
    }

    [Fact]
    public void The_source_pills_bind_the_source_label()
    {
        foreach (var (file, id) in new[] { ("Now/TaskDetailView.xaml", "Detail.SourcePill"), ("Now/NowView.xaml", "Now.SourcePill") })
        {
            var text = File.ReadAllText(Path.Combine(AppDir(), file));
            Assert.Contains($"AutomationProperties.AutomationId=\"{id}\"", text);
            Assert.Contains("Text=\"{Binding SourceLabel}\"", text);
        }
    }
}