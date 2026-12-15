using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace TaskApp.App.Xaml.Tests;

/// <summary>
/// Every <c>{StaticResource}</c> and <c>{DynamicResource}</c> in the WPF app must name a resource that exists, or the
/// app throws when the element loads (a missing key in the window template crashes startup). Reads the XAML as XML,
/// so it runs on any OS.
/// </summary>
public class ResourceKeyTests
{
    private const string X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly Regex Reference = new(@"\{\s*(StaticResource|DynamicResource)\s+(?:ResourceKey\s*=\s*)?([^\s{},]+)\s*\}");

    private static string AppDir([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "TaskApp.App"));

    private static IEnumerable<string> XamlFiles() =>
        Directory.EnumerateFiles(AppDir(), "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

    /// <summary>The dictionaries App.xaml merges, in order (each is global once the app has loaded).</summary>
    private static List<string> MergedDictionaries()
    {
        var app = XDocument.Load(Path.Combine(AppDir(), "App.xaml"));
        return app.Descendants().Where(e => e.Name.LocalName == "ResourceDictionary" && e.Attribute("Source") is not null)
            .Select(e => Path.GetFullPath(Path.Combine(AppDir(), e.Attribute("Source")!.Value)))
            .ToList();
    }

    /// <summary>Keys ThemeManager publishes from code: Brush.*, Font.*, Line.* and the shadows.</summary>
    private static HashSet<string> CodeKeys()
    {
        var code = File.ReadAllText(Path.Combine(AppDir(), "Theme", "ThemeManager.cs"));
        var keys = new HashSet<string>();
        var brushes = Regex.Match(code, @"BrushKeys\s*=\s*\[([^\]]*)\]", RegexOptions.Singleline).Groups[1].Value;
        foreach (Match m in Regex.Matches(brushes, "\"(\\w+)\"")) keys.Add("Brush." + m.Groups[1].Value);
        foreach (Match m in Regex.Matches(code, @"\[""(\w+)""\]\s*=\s*\(")) { keys.Add("Font." + m.Groups[1].Value); keys.Add("Line." + m.Groups[1].Value); }
        foreach (Match m in Regex.Matches(code, @"resources\[""([\w.]+)""\]\s*=")) keys.Add(m.Groups[1].Value);
        return keys;
    }

    private static IEnumerable<string> KeysIn(XDocument doc) =>
        doc.Descendants().Select(e => e.Attribute(XName.Get("Key", X))?.Value).OfType<string>().Where(k => !k.StartsWith('{'));

    /// <summary>Walks in document order: a StaticResource must be defined before it is used (in an earlier merged
    /// dictionary, or earlier in the same file); a DynamicResource only has to exist somewhere.</summary>
    /// <summary>The resource references an element makes itself: markup extensions in its attributes
    /// (<c>{StaticResource X}</c>, <c>{ DynamicResource ResourceKey=X }</c>) and the element syntax
    /// <c>&lt;StaticResource ResourceKey="X"/&gt;</c>. Keys that are themselves markup ({x:Static ...}) are skipped.</summary>
    internal static IEnumerable<(string Kind, string Key, int Line)> References(XElement element)
    {
        if (element.Name.LocalName is "StaticResource" or "DynamicResource" && element.Attribute("ResourceKey") is { } keyAttribute
            && !keyAttribute.Value.StartsWith('{'))
            yield return (element.Name.LocalName, keyAttribute.Value, ((System.Xml.IXmlLineInfo)element).LineNumber);
        foreach (var attribute in element.Attributes())
            foreach (Match m in Reference.Matches(attribute.Value))
                yield return (m.Groups[1].Value, m.Groups[2].Value, ((System.Xml.IXmlLineInfo)attribute).LineNumber);
    }

    private static void Check(XElement element, string file, HashSet<string> before, HashSet<string> all, List<string> missing)
    {
        foreach (var (kind, key, line) in References(element))
        {
            var known = kind == "StaticResource" ? before.Contains(key) : all.Contains(key);
            if (!known) missing.Add($"{Path.GetRelativePath(AppDir(), file)}:{line} {kind} {key}");
        }
        foreach (var child in element.Elements()) Check(child, file, before, all, missing);
        if (element.Attribute(XName.Get("Key", X))?.Value is { } own) before.Add(own);
    }

    [Fact]
    public void Every_resource_reference_names_a_defined_key()
    {
        var merged = MergedDictionaries();
        var code = CodeKeys();
        var global = new HashSet<string>(code);
        foreach (var dictionary in merged) global.UnionWith(KeysIn(XDocument.Load(dictionary)));

        var missing = new List<string>();
        var files = XamlFiles().ToList();
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var doc = XDocument.Load(file, LoadOptions.SetLineInfo);
            var index = merged.IndexOf(Path.GetFullPath(file));
            // A merged dictionary sees the ones merged before it; everything else (windows, views) sees all of them.
            var before = new HashSet<string>(code);
            foreach (var earlier in index >= 0 ? merged.Take(index) : merged) before.UnionWith(KeysIn(XDocument.Load(earlier)));
            var all = new HashSet<string>(global);
            all.UnionWith(KeysIn(doc));
            Check(doc.Root!, file, before, all, missing);
        }

        Assert.True(missing.Count == 0, "Undefined resource keys:\n" + string.Join("\n", missing));
    }

    [Fact]
    public void Finds_references_in_every_syntax()
    {
        var xml = XElement.Parse("""
            <Grid xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" Tag="{ StaticResource Spaced }"
                  Margin="{StaticResource ResourceKey=Named}" Background="{DynamicResource Brush.Ink}"
                  Foreground="{DynamicResource ResourceKey = Brush.Spaced}"
                  Style="{x:Static SystemParameters.FocusVisualStyleKey}">
                <StaticResource ResourceKey="Element"/>
                <DynamicResource ResourceKey="{x:Static SystemColors.ControlBrushKey}"/>
            </Grid>
            """, LoadOptions.SetLineInfo);
        var found = xml.DescendantsAndSelf().SelectMany(References).Select(r => $"{r.Kind} {r.Key}").ToList();
        Assert.Equal(["StaticResource Spaced", "StaticResource Named", "DynamicResource Brush.Ink", "DynamicResource Brush.Spaced", "StaticResource Element"], found);
    }

    [Fact]
    public void The_check_sees_the_app_dictionaries_and_theme_keys()
    {
        Assert.Equal(["Tokens.xaml", "Typography.xaml", "Icons.xaml", "Controls.xaml"], MergedDictionaries().Select(Path.GetFileName));
        var code = CodeKeys();
        Assert.Contains("Brush.Stroke", code);
        Assert.Contains("Font.Caption", code);
        Assert.Contains("Shadow.Popup", code);
    }
}
