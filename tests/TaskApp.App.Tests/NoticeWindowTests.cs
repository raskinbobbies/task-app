using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using TaskApp.App.Shell;

namespace TaskApp.App.Tests;

/// <summary>The start-up notice (<see cref="NoticeWindow"/>) and its fallback. Shown off screen; <c>App.OnStartup</c>
/// never runs (see <see cref="WpfHost"/>).</summary>
public class NoticeWindowTests
{
    private static NoticeWindow OffScreen()
    {
        WpfHost.AppResources();
        return new NoticeWindow("Task couldn't start", "Details are in the log.")
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000,
            ShowActivated = false, ShowInTaskbar = false,
        };
    }

    [Fact]
    public void One_button_is_the_keyboard_default_and_Esc() => WpfHost.Run(() =>
    {
        var window = OffScreen();
        var ok = (Button)window.FindName("OkButton");
        Assert.True(ok.IsDefault);
        Assert.True(ok.IsCancel);
        Assert.Equal("OK", AutomationProperties.GetName(ok));
        Assert.Equal("Details are in the log.", AutomationProperties.GetHelpText(ok));
        Assert.Equal("Task couldn't start", window.Title);
        Assert.Equal("Details are in the log.", ((TextBlock)window.FindName("Message")).Text);
        window.Close();
        return 0;
    });

    [Fact]
    public void A_notice_that_was_drawn_needs_no_fallback() => WpfHost.Run(() =>
    {
        var fellBack = false;
        NoticeWindow.ShowOrFallBack(
            () =>
            {
                var window = OffScreen();
                window.ContentRendered += (_, _) => window.Close();
                return window;
            },
            () => fellBack = true, ex => Assert.Fail(ex.ToString()));
        Assert.False(fellBack);
        return 0;
    });

    [Fact]
    public void An_error_after_the_notice_was_drawn_does_not_show_it_again() => WpfHost.Run(() =>
    {
        var fellBack = false;
        Exception? seen = null;
        NoticeWindow.ShowOrFallBack(
            () =>
            {
                var window = OffScreen();
                window.ContentRendered += (_, _) => throw new InvalidOperationException("after drawing");
                return window;
            },
            () => fellBack = true, ex => seen = ex);
        Assert.Equal("after drawing", seen?.Message);
        Assert.False(fellBack);
        return 0;
    });

    [Fact]
    public void A_notice_that_cannot_be_made_falls_back() => WpfHost.Run(() =>
    {
        var fellBack = false;
        Exception? seen = null;
        NoticeWindow.ShowOrFallBack(() => throw new InvalidOperationException("no theme"),
            () => fellBack = true, ex => seen = ex);
        Assert.True(fellBack);
        Assert.Equal("no theme", seen?.Message);
        return 0;
    });

    [Fact]
    public void A_notice_closed_before_it_was_drawn_falls_back() => WpfHost.Run(() =>
    {
        var fellBack = false;
        NoticeWindow.ShowOrFallBack(
            () =>
            {
                var window = OffScreen();
                window.Loaded += (_, _) => window.Close();
                return window;
            },
            () => fellBack = true, _ => { });
        Assert.True(fellBack);
        return 0;
    });
}
