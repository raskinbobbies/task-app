using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace TaskApp.App.Xaml.Tests;

/// <summary>
/// A method group given to the Dispatcher binds as a plain <c>Delegate</c>, invoked with no arguments: a method with a
/// parameter, optional ones included, compiles and then throws TargetParameterCountException on every call. Reads the
/// source as text, so it runs on any OS.
/// <para>Limit: <c>Invoke</c> is only checked on a receiver named like a dispatcher (<c>…Dispatcher</c>, <c>ui</c>), as
/// every event is raised with <c>Invoke</c> too.</para>
/// </summary>
public class DispatcherCallTests
{
    private static readonly Regex MethodGroup = new(
        @"(?:\bBeginInvoke|\bInvokeAsync|(?:\b\w*[Dd]ispatcher|\b_?ui)\??\.Invoke)\s*\(\s*(?:(?:[\w.]*\.)?DispatcherPriority\.\w+\s*,\s*)?" +
        @"(?:[\w?]+\.)*(\w+)\s*[,)]");

    private static string SourceDir([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src"));

    /// <summary>All of src: a method group handed over in the app can be declared in another project.</summary>
    private static List<string> Sources() =>
        Directory.EnumerateFiles(SourceDir(), "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(SourceDir(), f).Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"))
            .Select(File.ReadAllText).ToList();

    /// <summary>Names passed as method groups that are declared with parameters. A name that is no method here (an
    /// <c>Action</c> variable) passes.</summary>
    private static List<string> Offenders(IReadOnlyList<string> sources)
    {
        var passed = sources.SelectMany(s => MethodGroup.Matches(s)).Select(m => m.Groups[1].Value).Distinct();
        return passed.Where(name =>
        {
            var declaration = new Regex(
                @"^[ \t]*(?:\[[^\]\n]*\][ \t]*)*" +
                @"(?:(?:public|private|protected|internal|static|async|override|virtual|partial|new|sealed|unsafe|extern|readonly)\s+)*" +
                @"(?!(?:return|await|new|else|throw)\b)[\w.]+(?:<[^()\n=;]*>)?[\[\]?]*\s+" +
                $@"{name}\s*\(\s*[^)\s]", RegexOptions.Multiline);
            return sources.Any(declaration.IsMatch);
        }).ToList();
    }

    [Fact]
    public void No_method_with_parameters_is_passed_to_the_dispatcher() => Assert.Empty(Offenders(Sources()));

    [Theory]
    [InlineData("Dispatcher.BeginInvoke(ShowMain)")]
    [InlineData("_menu.Dispatcher.BeginInvoke(this.ShowMain, DispatcherPriority.Input)")]
    [InlineData("ui.BeginInvoke(DispatcherPriority.Background, ShowMain)")]
    [InlineData("Dispatcher.Invoke(ShowMain)")]
    [InlineData("ui.Invoke(ShowMain)")]
    [InlineData("_dispatcher?.Invoke(ShowMain)")]
    public void The_check_catches_an_optional_parameter(string call) =>
        Assert.Equal(["ShowMain"], Offenders([$"    private void ShowMain(bool afterWaiting = false)\n    {{\n        {call};\n"]));

    [Theory]
    [InlineData("public partial void")]
    [InlineData("new unsafe void")]
    [InlineData("[Conditional(\"DEBUG\")] internal void")]
    [InlineData("public Task<Dictionary<string, int>?>")]
    public void The_check_reads_the_declaration(string start) =>
        Assert.Equal(["ShowMain"], Offenders(["Dispatcher.BeginInvoke(ShowMain);", $"    {start} ShowMain(bool x = false)\n"]));
}
