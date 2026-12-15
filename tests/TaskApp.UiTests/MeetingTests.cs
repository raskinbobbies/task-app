using System.Diagnostics;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using static TaskApp.UiTests.TaskSession;

namespace TaskApp.UiTests;

/// <summary>Laptop guide section 10: the "Any actions from ...?" prompt after a meeting, typed and by voice. Meetings come
/// from calendar.json (<c>--fake-mail</c>); the voice is a WAV file (<c>--fake-voice</c>) and, with the fake model, the
/// text beside it. The prompt shows 2 minutes after a meeting ends, checked every 30 s, so a test waits up to a minute.
/// The shortcut is Ctrl+Alt+F6, written to settings.json; it brings the prompt forward, as the quick-capture key does.</summary>
[Trait("Tier", "UI")]
public class MeetingTests
{
    internal static readonly TimeSpan PromptWait = TimeSpan.FromSeconds(75);

    internal static Process Start(TaskSession session)
    {
        session.WriteHotkeys();
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);
        return task;
    }

    /// <summary>The prompt, brought forward with the shortcut so keys reach it (it never takes the focus by itself).</summary>
    internal static AutomationElement ActivatePrompt(TaskSession session, Process task)
    {
        var prompt = WaitFor(() => session.Window(task, "MeetingPromptWindow"), "the meeting prompt", PromptWait);
        PressHotkey(task, QuickHotkey);
        WaitUntil(() => Native.IsForeground(prompt.Properties.NativeWindowHandle.Value), "the prompt to take the focus");
        return prompt;
    }

    [UiFact]
    public void The_prompt_follows_a_meeting_and_Enter_saves_the_typed_action_as_a_task() => Run(session =>
    {
        session.WriteCalendar(Meeting("m-1", "Vendor sync"));
        var task = Start(session);

        ActivatePrompt(session, task);
        Assert.Equal("Any actions from Vendor sync?", session.WaitForElement(task, "MeetingPrompt.Heading").Name);
        Assert.False(session.WaitForElement(task, "MeetingPrompt.Add").IsEnabled, "Add task is on with nothing typed");
        session.TypeInto(task, "MeetingPromptWindow", "Send the vendor the signed forms");
        Keyboard.Type(VirtualKeyShort.ENTER);

        WaitUntil(() => session.Window(task, "MeetingPromptWindow") is null, "the prompt to close after Enter");
        session.OpenTriage(task, 1);
        session.WaitForText(task, "Send the vendor the signed forms");
        session.KeepAllInTriage(task, 1);
        WaitUntil(() => session.CardSummary(task) == "Send the vendor the signed forms", "the task on the Now card");
        session.Quit(task);
    });

    [UiFact]
    public void Nothing_closes_the_prompt_and_the_meeting_is_not_asked_about_again_after_a_restart() => Run(session =>
    {
        session.WriteCalendar(Meeting("m-1", "Vendor sync"));
        var task = Start(session);
        WaitFor(() => session.Window(task, "MeetingPromptWindow"), "the meeting prompt", PromptWait);

        session.Click(task, "MeetingPrompt.Nothing");
        WaitUntil(() => session.Window(task, "MeetingPromptWindow") is null, "Nothing to close the prompt");
        session.Quit(task);

        var again = Start(session);
        Thread.Sleep(TimeSpan.FromSeconds(35)); // the meeting check runs every 30 s
        Assert.Null(session.Window(again, "MeetingPromptWindow"));
        session.Quit(again);
    });

    [UiFact]
    public void Tentative_declined_short_and_no_attendee_meetings_get_no_prompt_but_a_real_one_does() => Run(session =>
    {
        // The real meeting ended first: if any of the others were asked about, the prompt would carry their subject
        // (the prompt is for the one that ended last).
        session.WriteCalendar(
            Meeting("m-ok", "Budget review", endedMinutesAgo: 9),
            Meeting("m-tent", "Maybe lunch", endedMinutesAgo: 8, attendance: "Tentative"),
            Meeting("m-decl", "Declined call", endedMinutesAgo: 7, attendance: "Declined"),
            Meeting("m-short", "Quick ping", endedMinutesAgo: 6, minutes: 5),
            Meeting("m-solo", "Focus block", endedMinutesAgo: 5, hasAttendees: false));
        var task = Start(session);

        WaitFor(() => session.Window(task, "MeetingPromptWindow"), "the meeting prompt", PromptWait);
        Assert.Equal("Any actions from Budget review?", session.WaitForElement(task, "MeetingPrompt.Heading").Name);
        session.Quit(task);
    });

    [UiFact]
    public void Holding_Space_with_the_fake_voice_writes_what_it_heard_and_a_file_with_no_transcript_says_it_did_not_catch_it() => Run(session =>
    {
        session.FakeVoiceWav = session.WriteVoice("Book the venue for March");
        session.WriteCalendar(Meeting("m-1", "Offsite planning"));
        var task = Start(session);
        ActivatePrompt(session, task);

        // The fake model counts as the speech model: no download offered.
        Assert.StartsWith("Hold the mic", session.WaitForElement(task, "MeetingPrompt.MicHint").Name);
        Speak(session, task);
        WaitUntil(() => session.WaitForElement(task, "MeetingPrompt.Text").AsTextBox().Text == "Book the venue for March",
            "the transcript in the box");

        // The same recording with no transcript: the fake model hears nothing.
        File.Delete(session.FakeVoiceWav + ".txt");
        session.WaitForElement(task, "MeetingPrompt.Text").AsTextBox().Text = "";
        Speak(session, task);
        WaitUntil(() => session.Find(task, "MeetingPrompt.Error")?.Name.StartsWith("Didn't catch that") == true, "the 'didn't catch that' line");
        session.Quit(task);
    });

    /// <summary>Holds Space in the empty box (as the owner would) until it says it is listening, then lets go.</summary>
    internal static void Speak(TaskSession session, Process task, TimeSpan? writing = null)
    {
        session.RequireForeground(task, "MeetingPromptWindow");
        Keyboard.Press(VirtualKeyShort.SPACE);
        try { WaitUntil(() => session.Find(task, "MeetingPrompt.MicHint")?.Name.StartsWith("Listening") == true, "the prompt to listen"); }
        finally { Keyboard.Release(VirtualKeyShort.SPACE); }
        WaitUntil(() => session.Find(task, "MeetingPrompt.MicHint")?.Name.StartsWith("Hold the mic") == true, "the prompt to finish writing", writing);
    }
}
