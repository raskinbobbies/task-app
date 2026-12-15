using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using static TaskApp.UiTests.TaskSession;

namespace TaskApp.UiTests;

/// <summary>Laptop guide section 9: the screen capture shortcut, picking an area by dragging, and the text Windows OCR
/// reads from it. The area is Task's own Now card, so the text is known. The mouse is used for the drag.</summary>
[Trait("Tier", "UI")]
public class ScreenCaptureTests
{
    private const string Morning = "2026-12-09T09:00:00";

    [UiFact]
    public void Esc_cancels_the_selection_and_the_shortcut_works_again() => Run(session =>
    {
        session.Now = Morning;
        session.WriteHotkeys();
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);

        session.OpenWithHotkey(task, ScreenHotkey, "ScreenCaptureOverlay");
        Keyboard.Type(VirtualKeyShort.ESCAPE);
        WaitUntil(() => session.Window(task, "ScreenCaptureOverlay") is null, "Esc to close the overlay");
        Holds(() => session.Window(task, "ScreenCaptureConfirmWindow") is null, "a cancelled selection opened the confirm box");

        session.OpenWithHotkey(task, ScreenHotkey, "ScreenCaptureOverlay"); // not stuck "busy"
        Keyboard.Type(VirtualKeyShort.ESCAPE);
        session.Quit(task);
    });

    [UiFact]
    public void Dragging_over_text_reads_it_into_a_box_that_adds_the_task() => Run(session =>
    {
        session.Now = Morning;
        session.WriteHotkeys();
        var task = session.LaunchWithTasks("Send the venue shortlist");
        var area = session.WaitForElement(task, "Now.Summary").BoundingRectangle; // the card's title: known text

        session.OpenWithHotkey(task, ScreenHotkey, "ScreenCaptureOverlay");
        Mouse.MoveTo(new System.Drawing.Point(area.Left - 12, area.Top - 8));
        Mouse.Down(MouseButton.Left);
        Mouse.MoveTo(new System.Drawing.Point(area.Left + area.Width / 2, area.Top + area.Height / 2));
        Mouse.MoveTo(new System.Drawing.Point(area.Right + 12, area.Bottom + 8));
        Mouse.Up(MouseButton.Left);
        session.WaitForWindow(task, "ScreenCaptureConfirmWindow");
        WaitUntil(() => session.WaitForElement(task, "ScreenCapture.Text").AsTextBox().Text.Contains("venue shortlist", StringComparison.OrdinalIgnoreCase),
            "the text Windows read from the area");

        // The owner fixes the text, then adds it.
        var box = session.WaitForElement(task, "ScreenCapture.Text").AsTextBox();
        box.Focus();
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
        Keyboard.Type("Order the name badges");
        WaitUntil(() => box.Text == "Order the name badges", "the corrected text");
        session.Click(task, "ScreenCapture.Add");
        WaitUntil(() => session.Window(task, "ScreenCaptureConfirmWindow") is null, "Add task to close the box");
        session.ClickNamed(task, "Open triage, 1 to triage"); // a card is showing, so no "Sort" button
        session.WaitForText(task, "Order the name badges");
        session.KeepAllInTriage(task, 1);
        session.Quit(task);
    });
}
