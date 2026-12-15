using System.ComponentModel;
using TaskApp.App.Copilot;
using TaskApp.Ui.Settings;

namespace TaskApp.App.Tests;

/// <summary>Nothing is opened and app.log isn't touched: the test stands in for both.</summary>
public class AppCopilotHostTests
{
    [Fact]
    public void A_link_that_wont_open_is_logged_by_type_and_code_only()
    {
        const string link = "https://teams.microsoft.com/l/message/19:secret-thread/1";
        var logged = new List<string>();
        var host = new AppCopilotHost(() => new AppSettings(), () => new AppSettings(), _ => { },
            start: info => throw new Win32Exception(1155, $"Couldn't start '{info.FileName}'"),
            log: (context, ex) => logged.Add($"{context}: {ex}"));

        Assert.False(host.OpenInBrowser(new Uri(link)));

        var line = Assert.Single(logged);
        Assert.Contains("Win32Exception 1155", line);
        Assert.DoesNotContain("secret-thread", line);
    }
}
