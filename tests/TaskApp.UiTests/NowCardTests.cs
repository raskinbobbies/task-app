using FlaUI.Core.WindowsAPI;
using static TaskApp.UiTests.TaskSession;

namespace TaskApp.UiTests;

/// <summary>Laptop guide section 5: the Now card's actions, Undo, keys and wording, on the fake clock.</summary>
[Trait("Tier", "UI")]
public class NowCardTests
{
    private const string Morning = "2026-12-09T09:00:00"; // local time, a Wednesday
    private const string First = "Draft the release notes";
    private const string Second = "Check the test rota";

    private static void WaitForNewTop(TaskSession session, System.Diagnostics.Process task, string old, string why) =>
        WaitUntil(() => session.CardSummary(task) is { } now && now != old, why);

    [UiFact]
    public void Done_offers_Undo_and_Undo_brings_the_task_back() => Run(session =>
    {
        session.Now = Morning;
        var task = session.LaunchWithTasks(First, Second);
        var top = session.CardSummary(task)!;
        Assert.Contains(top, new[] { First, Second });
        foreach (var name in new[] { "Start", "Done", "More actions", "Then", "All tasks" })
            Assert.Contains(name, session.Texts(task));

        session.Click(task, "Now.Done");
        WaitForNewTop(session, task, top, "the next task on the card");
        session.WaitForText(task, "Done ·");
        Assert.Equal("Undo Done", session.WaitForElement(task, "Now.Undo").Name);

        session.Click(task, "Now.Undo");
        WaitUntil(() => session.CardSummary(task) == top, "Undo to bring the task back");
    });

    [UiFact]
    public void Snooze_till_tomorrow_morning_says_when_the_next_task_is_up() => Run(session =>
    {
        session.Now = Morning;
        var task = session.LaunchWithTasks(First);

        session.Click(task, "Now.DoneMore");
        session.Click(task, "Now.Tomorrow");
        session.WaitForText(task, "Next up tomorrow at 09:00.");
        session.WaitForText(task, "Snoozed ·");

        session.Click(task, "Now.Undo");
        WaitUntil(() => session.CardSummary(task) == First, "Undo to bring the snoozed task back");
    });

    [UiFact]
    public void Not_for_me_then_Done_leaves_All_clear_with_the_count() => Run(session =>
    {
        session.Now = Morning;
        var task = session.LaunchWithTasks(First, Second);
        var top = session.CardSummary(task)!;

        session.ChooseFromMore(task, "Not for me");
        WaitForNewTop(session, task, top, "the next task after Not for me");
        session.WaitForText(task, "Not for me ·");

        session.Click(task, "Now.Done");
        session.WaitForText(task, "All clear.");
        session.WaitForText(task, "1 done today.");
    });

    [UiFact]
    public void Keys_D_U_and_N_act_on_the_card() => Run(session =>
    {
        session.Now = Morning;
        var task = session.LaunchWithTasks(First, Second);
        var top = session.CardSummary(task)!;

        session.Press(task, VirtualKeyShort.KEY_D);
        WaitForNewTop(session, task, top, "D to finish the top task");
        session.Press(task, VirtualKeyShort.KEY_U);
        WaitUntil(() => session.CardSummary(task) == top, "U to undo it");
        session.Press(task, VirtualKeyShort.KEY_N);
        WaitForNewTop(session, task, top, "N to mark it not for me");
        session.WaitForText(task, "Not for me ·");
    });
}
