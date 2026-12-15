using FlaUI.Core.AutomationElements;
using static TaskApp.UiTests.TaskSession;

namespace TaskApp.UiTests;

[Trait("Tier", "UI")]
public class MenuAndQuitTests
{
    [UiFact]
    public void Header_menu_opens_inside_the_window() => Run(session =>
    {
        var task = session.Launch();
        var window = session.WaitForActiveMainWindow(task);

        session.WaitForElement(task, "Header.Menu").AsButton().Invoke();

        var bounds = window.BoundingRectangle;
        foreach (var id in new[] { "HeaderMenu.AddTask", "HeaderMenu.EndOfDay", "HeaderMenu.Settings" })
        {
            var item = session.WaitForElement(task, id).BoundingRectangle;
            Assert.True(bounds.Contains(item), $"{id} at {item} is outside the window {bounds}");
        }
    });

    [UiFact]
    public void Settings_opens_from_the_header_menu() => Run(session =>
    {
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);

        session.WaitForElement(task, "Header.Menu").AsButton().Invoke();
        session.WaitForElement(task, "HeaderMenu.Settings").AsMenuItem().Invoke();

        session.WaitForWindow(task, "SettingsWindow");
    });

    [UiFact]
    public void Tray_menu_has_its_items_and_opens_settings() => Run(session =>
    {
        var task = session.Launch("--background");

        var settings = session.OpenTrayMenu(task, "Tray.Settings");
        foreach (var id in new[] { "Tray.Open", "Tray.QuickCapture", "Tray.CaptureScreenRegion", "Tray.EndOfDay", "Tray.Quit" })
            session.WaitForElement(task, id);
        settings.AsMenuItem().Invoke();

        session.WaitForWindow(task, "SettingsWindow");
    });

    [UiFact]
    public void Quit_from_the_tray_menu_ends_the_process() => Run(session =>
    {
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);

        session.Quit(task);
    });

    [UiFact]
    public void Relaunch_after_quit_works() => Run(session =>
    {
        var first = session.Launch();
        session.WaitForActiveMainWindow(first);
        session.Quit(first);

        var second = session.Launch();

        session.WaitForActiveMainWindow(second);
        Assert.Equal(1, RunningTasks());
    });
}
