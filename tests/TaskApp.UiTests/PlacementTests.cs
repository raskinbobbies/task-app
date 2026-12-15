using System.Diagnostics;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using static TaskApp.UiTests.TaskSession;

namespace TaskApp.UiTests;

/// <summary>Laptop guide section 12 (DPI, multi-monitor): every window opens inside the work area (screen minus taskbar)
/// of its monitor, and a main window that was left off the screen comes back. The scale is the one the PC runs at
/// (Settings > System > Display); the test names it in each failure, and the gallery page shows it. Running the tier at
/// 100, 150 and 200 % means changing that setting by hand: the app has no switch for it, and the owner's desktop is not
/// changed by a test.</summary>
[Trait("Tier", "UI")]
public class PlacementTests
{
    private const int Slack = 2; // pixels: rounding between the app's DIP maths and the monitor's pixels

    private static void AssertInsideWorkArea(AutomationElement window, string what)
    {
        var hwnd = window.Properties.NativeWindowHandle.Value;
        var box = Native.VisibleBox(hwnd);
        var work = Native.WorkAreaOf(hwnd);
        Assert.True(box.Inside(work, Slack), $"{what} is {box} but the work area is {work} (scale {Native.ScalePercent(hwnd)} %)");
    }

    [UiFact]
    public void The_main_window_settings_quick_capture_and_meeting_prompt_open_inside_the_work_area() => Run(session =>
    {
        session.WriteHotkeys();
        var task = session.Launch();
        AssertInsideWorkArea(session.WaitForActiveMainWindow(task), "the main window");

        AssertInsideWorkArea(session.OpenWithHotkey(task, QuickHotkey, "QuickCaptureWindow"), "the quick capture box");
        Keyboard.Type(VirtualKeyShort.ESCAPE);
        WaitUntil(() => session.Window(task, "QuickCaptureWindow") is null, "Esc to hide the box");

        session.OpenTrayMenu(task, "Tray.Settings").AsMenuItem().Invoke();
        AssertInsideWorkArea(session.WaitForWindow(task, "SettingsWindow"), "Settings");

        // Written now, not before launch: the prompt appears on the next 30 s check and would take the quick-capture key.
        session.WriteCalendar(Meeting("m-1", "Vendor sync"));
        // The prompt sits in the bottom-right corner of the work area, by the tray.
        var prompt = WaitFor(() => session.Window(task, "MeetingPromptWindow"), "the meeting prompt", TimeSpan.FromSeconds(75));
        var hwnd = prompt.Properties.NativeWindowHandle.Value;
        var (box, work) = (Native.WindowBox(hwnd), Native.WorkAreaOf(hwnd));
        Assert.True(box.Inside(work, Slack), $"the prompt is {box} but the work area is {work} (scale {Native.ScalePercent(hwnd)} %)");
        Assert.True(work.Right - box.Right <= Slack && work.Bottom - box.Bottom <= Slack,
            $"the prompt is not in the bottom-right corner: {box}, work area {work}");
        session.Quit(task);
    });

    [UiFact]
    public void A_main_window_left_off_the_screen_is_brought_back_when_Task_is_opened_again() => Run(session =>
    {
        var task = session.Launch();
        var window = session.WaitForActiveMainWindow(task);
        var hwnd = window.Properties.NativeWindowHandle.Value;

        // Hidden in the tray (as the close button does), then moved where no monitor is: the laptop was undocked.
        Native.Close(hwnd);
        WaitUntil(() => session.Window(task, "MainWindow") is null, "the window to hide");
        Native.MoveTo(hwnd, -20_000, -20_000);

        Assert.True(session.Launch().WaitForExit(15_000), "the second launch did not hand over and exit");
        AssertInsideWorkArea(session.WaitForActiveMainWindow(task), "the main window after coming back");
        session.Quit(task);
    });
}
