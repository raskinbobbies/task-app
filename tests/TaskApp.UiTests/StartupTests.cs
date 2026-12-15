using System.Diagnostics;
using static TaskApp.UiTests.TaskSession;

namespace TaskApp.UiTests;

[Trait("Tier", "UI")]
public class StartupTests
{
    [UiFact]
    public void First_launch_shows_and_activates_the_main_window() => Run(session =>
    {
        var task = session.Launch();

        session.WaitForActiveMainWindow(task);
        session.WaitForElement(task, "Now.AddTask");
        WaitUntil(() => File.Exists(Path.Combine(session.DataDir, "task.db")), "task.db in the test's data folder");
    });

    [UiFact]
    public void Background_launch_shows_no_window() => Run(session =>
    {
        var task = session.Launch("--background");

        WaitForStartup(task);
        Holds(() => !task.HasExited && Native.VisibleWindows(task.Id).Count == 0, "--background showed a window or exited");
    });

    [UiFact]
    public void Second_launch_brings_back_the_window_in_the_same_process() => Run(session =>
    {
        var task = StartAndCloseWindow(session);

        var second = session.Launch();

        AssertExits(second);
        session.WaitForActiveMainWindow(task);
        Assert.Equal(1, RunningTasks());
    });

    [UiFact]
    public void Second_background_launch_raises_nothing() => Run(session =>
    {
        var task = StartAndCloseWindow(session);

        var second = session.Launch("--background");

        AssertExits(second);
        Holds(() => Native.VisibleWindows(task.Id).Count == 0, "a second --background launch raised a window");
        Assert.Equal(1, RunningTasks());
    });

    /// <summary>Also: closing the main window only hides it.</summary>
    private static Process StartAndCloseWindow(TaskSession session)
    {
        var task = session.Launch();
        var window = session.WaitForActiveMainWindow(task);
        WaitForStartup(task);
        Native.Close(window.Properties.NativeWindowHandle.Value);
        WaitUntil(() => session.Window(task, "MainWindow") is null, "the main window to hide");
        Assert.False(task.HasExited, "closing the window ended Task");
        return task;
    }

    private static void AssertExits(Process process) =>
        Assert.True(process.WaitForExit(15_000), "the second launch did not exit");
}
