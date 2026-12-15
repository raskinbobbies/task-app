using System.Windows;
using System.Windows.Controls;
using TaskApp.App.Settings;

namespace TaskApp.App.Tests;

/// <summary>
/// The Settings page takes the wheel from an inner box that can't scroll that way (the subfolder list, a path), but
/// never from a box that still can, and never from an open drop-down's list, which is a popup outside the page.
/// </summary>
public class SettingsWheelTests
{
    [Fact]
    public void The_page_takes_the_wheel_only_from_a_box_inside_it_that_cannot_scroll() => WpfHost.Run(() =>
    {
        var shortList = new TextBlock { Text = "Folder" };
        var shortBox = new ScrollViewer { Height = 60, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = shortList };
        var tallText = new TextBlock { Height = 400 };
        var tallBox = new ScrollViewer { Height = 60, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = tallText };
        var plain = new TextBlock { Text = "Help" };
        var page = new ScrollViewer { Content = new StackPanel { Children = { plain, shortBox, tallBox, new Border { Height = 2000 } } } };
        // A drop-down's list: a ScrollViewer whose tree never reaches the page.
        var popupItem = new TextBlock { Text = "7 days" };
        var popupList = new ScrollViewer { Content = popupItem };
        var window = new Window
        {
            Width = 300, Height = 300, Left = -32000, Top = -32000, ShowActivated = false, ShowInTaskbar = false,
            WindowStyle = WindowStyle.None, Content = page,
        };
        try
        {
            window.Show();
            popupList.Measure(new Size(100, 100));
            popupList.Arrange(new Rect(0, 0, 100, 100));
            window.UpdateLayout();

            Assert.True(SettingsWindow.PassesWheelToPage(shortList, page, -120));
            Assert.True(SettingsWindow.PassesWheelToPage(shortList, page, 120));
            Assert.False(SettingsWindow.PassesWheelToPage(tallText, page, -120)); // it can still scroll down
            Assert.True(SettingsWindow.PassesWheelToPage(tallText, page, 120));   // at its top already
            Assert.False(SettingsWindow.PassesWheelToPage(plain, page, -120));    // the page scrolls by itself
            Assert.False(SettingsWindow.PassesWheelToPage(popupItem, page, -120)); // review #227: not the page behind a drop-down
            Assert.False(SettingsWindow.PassesWheelToPage(null, page, -120));
        }
        finally { window.Close(); }
        return 0;
    });
}
