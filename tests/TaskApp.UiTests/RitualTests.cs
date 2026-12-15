using System.Diagnostics;
using FlaUI.Core.AutomationElements;
using static TaskApp.UiTests.TaskSession;

namespace TaskApp.UiTests;

/// <summary>Laptop guide sections 6-7: morning triage and end of day, on the fake clock (TASK_NOW is local time).</summary>
[Trait("Tier", "UI")]
public class RitualTests
{
    /// <summary>Starts Task, waits for the mail to reach triage, hides the window and opens Task again: the first
    /// open of the day with something waiting (when the window first opened, nothing was).</summary>
    private static Process ReopenWithTriage(TaskSession session, params string[] subjects)
    {
        session.WriteAsks(subjects);
        var task = session.Launch();
        var window = session.WaitForActiveMainWindow(task);
        session.WaitForText(task, $"Sort {subjects.Length} new thing", TimeSpan.FromSeconds(60));
        // Relaunch straight after posting the close: the close and the handover queue on the UI thread in that order,
        // so the once-a-minute ritual check has a much smaller hidden-window gap in which to claim triage as a tray
        // balloon.
        Native.Close(window.Properties.NativeWindowHandle.Value);
        Assert.True(session.Launch().WaitForExit(15_000), "the second launch did not hand over and exit");
        session.WaitForActiveMainWindow(task);
        return task;
    }

    [UiFact]
    public void Morning_triage_opens_first_and_sorts_with_Keep_Snooze_Not_for_me_and_Undo() => Run(session =>
    {
        session.Now = "2026-12-09T09:00:00";
        var task = ReopenWithTriage(session, "Plan the team offsite", "Order new badges", "Reply to the auditor");

        session.WaitForText(task, "Triage");
        session.WaitForText(task, "1 of 3");
        session.Click(task, "Triage.Keep");
        session.WaitForText(task, "2 of 3");
        session.Click(task, "Triage.Undo");
        session.WaitForText(task, "1 of 3");
        session.Click(task, "Triage.Keep");
        session.WaitForText(task, "2 of 3");
        session.Click(task, "Triage.Snooze");
        session.WaitForText(task, "3 of 3");
        session.Click(task, "Triage.NotForMe");
        session.WaitForText(task, "All sorted.");

        session.Click(task, "Triage.Back");
        WaitUntil(() => session.CardSummary(task) is not null, "the kept task on Now");
        Assert.False(session.Shows(task, "Then"), "a snoozed or not-for-me task is on Now");
    });

    [UiFact]
    public void Triage_is_not_offered_before_six() => Run(session =>
    {
        session.Now = "2026-12-09T05:30:00";
        var task = ReopenWithTriage(session, "Plan the team offsite");

        session.WaitForText(task, "Sort 1 new thing");
        Holds(() => !session.Shows(task, "Triage"), "triage was offered at 05:30");
    });

    [UiFact]
    public void End_of_day_sums_up_and_carries_over_with_Undo() => Run(session =>
    {
        session.Now = "2026-12-09T17:40:00";
        var task = session.LaunchWithTasks("Send the minutes", "File the travel claim");
        session.Click(task, "Now.Done");
        session.WaitForText(task, "Done ·");

        session.Click(task, "Header.Menu");
        session.WaitForElement(task, "HeaderMenu.EndOfDay").AsMenuItem().Invoke();
        session.WaitForText(task, "1 done today. 1 still open.");
        session.WaitForText(task, "Carry over 1 to tomorrow");
        session.Click(task, "EndOfDay.Carry");
        session.WaitForText(task, "1 done today. 1 carries over to tomorrow at 9.");
        session.Click(task, "EndOfDay.Undo");
        session.WaitForText(task, "1 done today. 1 still open.");
        session.Click(task, "EndOfDay.Back");
        session.WaitForElement(task, "Now.Done");

        // 17:40 is inside the 17:30 window, so the minute timer claims today's end-of-day balloon.
        var state = Path.Combine(session.DataDir, "state.json");
        WaitUntil(() => File.ReadAllText(state).Contains("\"EndOfDayShownOn\":\"2026-12-09\""),
            "the end-of-day claim in state.json", TimeSpan.FromSeconds(90));
    });
}
