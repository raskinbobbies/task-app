using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace TaskApp.App.Xaml.Tests;

/// <summary>Buttons and switches show addresses, names and Outlook folder names: with access keys on, the first "_" of
/// "jane_doe@example.com" would vanish. No button in the app uses an access key.</summary>
public class AccessKeyTests
{
    private const string X = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    private static string Styles([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "TaskApp.App", "Styles", "Controls.xaml"));

    [Theory]
    [InlineData("ButtonBase")]
    [InlineData("ToggleButton")]
    public void Buttons_and_switches_show_underscores(string target)
    {
        var presenters = XDocument.Load(Styles()).Descendants(XName.Get("ControlTemplate", X))
            .Where(t => t.Attribute("TargetType")?.Value == target)
            .SelectMany(t => t.Descendants(XName.Get("ContentPresenter", X))).ToList();

        Assert.NotEmpty(presenters);
        Assert.All(presenters, p => Assert.Null(p.Attribute("RecognizesAccessKey")));
    }
}
