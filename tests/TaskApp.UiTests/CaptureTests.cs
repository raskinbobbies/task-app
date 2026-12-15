using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using static TaskApp.UiTests.TaskSession;

namespace TaskApp.UiTests;

/// <summary>Laptop guide sections 8 and 12 (shortcuts): the quick capture and clipboard capture boxes, opened by their
/// global shortcuts, and a shortcut another app already holds. The shortcuts are Ctrl+Alt+F6/F7/F8 (the defaults may be
/// taken by other apps on the PC), written to settings.json before launch. The clipboard is saved and restored.</summary>
[Trait("Tier", "UI")]
public class CaptureTests
{
    private const string Morning = "2026-12-09T09:00:00";

    private static System.Diagnostics.Process Start(TaskSession session)
    {
        session.Now = Morning;
        session.WriteHotkeys();
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);
        return task;
    }

    private static string Text(TaskSession session, System.Diagnostics.Process task, string id) =>
        session.WaitForElement(task, id).AsTextBox().Text;

    [UiFact]
    public void The_shortcut_opens_quick_capture_and_Enter_adds_the_task() => Run(session =>
    {
        var task = Start(session);
        Assert.Null(session.Window(task, "QuickCaptureWindow"));

        session.OpenWithHotkey(task, QuickHotkey, "QuickCaptureWindow");
        Assert.Equal("What needs doing?", session.WaitForElement(task, "QuickCapture.Heading").Name);
        Assert.False(session.WaitForElement(task, "QuickCapture.Add").IsEnabled, "Add task is on with nothing typed");
        session.TypeInto(task, "QuickCaptureWindow", "Call the venue about parking");
        WaitUntil(() => session.Find(task, "QuickCapture.Add")!.IsEnabled, "Add task to turn on");
        Keyboard.Type(VirtualKeyShort.ENTER);

        WaitUntil(() => session.Window(task, "QuickCaptureWindow") is null, "the box to close after Enter");
        // Captured tasks wait in triage, like mail: sort it and it is on the card.
        session.OpenTriage(task, 1);
        session.WaitForText(task, "Call the venue about parking");
        session.KeepAllInTriage(task, 1);
        WaitUntil(() => session.CardSummary(task) == "Call the venue about parking", "the typed task on the Now card");
        session.Quit(task);
    });

    [UiFact]
    public void Esc_keeps_the_draft_and_Discard_throws_it_away() => Run(session =>
    {
        var task = Start(session);
        session.OpenWithHotkey(task, QuickHotkey, "QuickCaptureWindow");
        session.TypeInto(task, "QuickCaptureWindow", "Half a thought");
        Keyboard.Type(VirtualKeyShort.ESCAPE);
        WaitUntil(() => session.Window(task, "QuickCaptureWindow") is null, "Esc to hide the box");

        session.OpenWithHotkey(task, QuickHotkey, "QuickCaptureWindow");
        Assert.Equal("Half a thought", Text(session, task, "QuickCapture.Text"));
        session.Click(task, "QuickCapture.Discard");
        WaitUntil(() => session.Window(task, "QuickCaptureWindow") is null, "Discard to hide the box");

        session.OpenWithHotkey(task, QuickHotkey, "QuickCaptureWindow");
        Assert.Equal("", Text(session, task, "QuickCapture.Text"));
        Holds(() => !session.Shows(task, "to triage") && session.CardSummary(task) is null, "something was added along the way");
        session.Quit(task);
    });

    [UiFact]
    public void The_clipboard_shortcut_fills_the_box_from_the_clipboard_and_remembers_where_it_came_from() => Run(session =>
    {
        const string pasted = "Robin Vale: can you send the budget numbers by Friday?";
        using var saved = new Clipboard();
        var task = Start(session);
        Clipboard.SetText(pasted);

        session.OpenWithHotkey(task, ClipboardHotkey, "QuickCaptureWindow");
        Assert.Equal("Capture from clipboard", session.WaitForElement(task, "QuickCapture.Heading").Name);
        Assert.Equal(pasted, Text(session, task, "QuickCapture.Text"));
        // From: Teams is the default; pick the source the text really came from.
        Assert.True(session.FindNamed(task, "Teams")!.AsRadioButton().IsChecked);
        session.FindNamed(task, "Email")!.AsRadioButton().IsChecked = true;
        Assert.True(session.FindNamed(task, "Email")!.AsRadioButton().IsChecked);

        session.Click(task, "QuickCapture.Add");
        WaitUntil(() => session.Window(task, "QuickCaptureWindow") is null, "Add task to close the box");
        session.OpenTriage(task, 1);
        session.WaitForText(task, "send the budget numbers by Friday");
        session.Quit(task);
    });

    [UiFact]
    public void The_clipboard_shortcut_with_nothing_to_paste_opens_an_empty_box() => Run(session =>
    {
        using var saved = new Clipboard();
        var task = Start(session);
        Clipboard.Empty();

        session.OpenWithHotkey(task, ClipboardHotkey, "QuickCaptureWindow");
        Assert.Equal("Capture from clipboard", session.WaitForElement(task, "QuickCapture.Heading").Name);
        Assert.Equal("", Text(session, task, "QuickCapture.Text"));
        Assert.False(session.WaitForElement(task, "QuickCapture.Add").IsEnabled);
        session.Quit(task);
    });

    [UiFact]
    public void A_shortcut_another_app_holds_is_refused_and_the_others_still_work() => Run(session =>
    {
        session.Now = Morning;
        session.WriteHotkeys();
        // As another app would: Ctrl+Alt (2 | 1) + F7 (0x76) is Task's clipboard shortcut.
        using (Native.HoldHotkey(0x0003, 0x76))
        {
            var task = session.Launch();
            session.WaitForActiveMainWindow(task);
            session.OpenWithHotkey(task, QuickHotkey, "QuickCaptureWindow"); // Task is up, and its other shortcut works
            WaitUntil(() => File.Exists(session.LogPath) && File.ReadAllText(session.LogPath)
                .Contains("hotkey: ClipboardCapture Ctrl+Alt+F7 not registered: Ctrl+Alt+F7 is already in use by another app."),
                "the log to say the clipboard shortcut is taken");
            Keyboard.Type(VirtualKeyShort.ESCAPE);
            WaitUntil(() => session.Window(task, "QuickCaptureWindow") is null, "Esc to hide the box");
            TaskSession.PressHotkey(ClipboardHotkey); // the other app has it: nothing opens
            Holds(() => session.Window(task, "QuickCaptureWindow") is null, "the refused shortcut opened the box");
            session.Quit(task);
        }
    });
}
