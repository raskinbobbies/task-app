using System.Windows;

namespace TaskApp.App.Tests;

/// <summary>A minimised window is still IsVisible, but nobody sees it: Now's waiting tasks (F7) must not be shown to it.</summary>
public class MainWindowSeenTests
{
    [Theory]
    [InlineData(true, WindowState.Normal, true)]
    [InlineData(true, WindowState.Maximized, true)]
    [InlineData(true, WindowState.Minimized, false)]
    [InlineData(false, WindowState.Normal, false)]
    [InlineData(false, WindowState.Minimized, false)]
    public void A_window_is_seen_only_while_shown_and_not_minimised(bool visible, WindowState state, bool seen) =>
        Assert.Equal(seen, MainWindow.IsSeen(visible, state));
}
