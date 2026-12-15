using System.Diagnostics;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.WindowsAPI;
using static TaskApp.UiTests.TaskSession;

namespace TaskApp.UiTests;

/// <summary>
/// Waiting on others (F7, Sent Items S9a): the Now card for a task the owner asked someone for, its keys, and the Settings
/// switch. The switch and the waiting screens are released (on by default), so none of it needs a test variable.
/// Chase opens the sent mail through the fake-mail folder's <c>opened.txt</c>, as "Show my reply" does.
/// </summary>
[Trait("Tier", "UI")]
public class WaitingTests
{
    private const string Morning = "2026-12-09T09:00:00"; // local time, a Wednesday
    private const string Ask = "Send me the vendor quote";

    /// <summary>Task starts on a Wednesday a week back, reads the ask from Sent Items, and is started again on <see cref="Morning"/>:
    /// the chase (three working days after the ask) has been due since Monday. With <paramref name="replied"/> Sam has answered
    /// by then: an answered chase takes no Now slot, so the task is only in All tasks (the caller opens it).</summary>
    private static Process LaunchWaiting(TaskSession session, bool replied = false)
    {
        session.ShowWaiting = true;
        session.WriteWaitingSettings();
        session.Now = "2026-12-02T09:00:00";
        session.WriteSent(Ask);
        var first = session.Launch();
        session.WaitForActiveMainWindow(first);
        OpenAllTasks(session, first);
        ShowWaitingTab(session, first);
        session.WaitForElement(first, "AllTasks.Waiting.List"); // the ask has become a task
        session.WaitForText(first, Ask);
        session.Quit(first);

        session.Now = Morning;
        if (replied) session.WriteReplyFromSam();
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);
        if (replied) return task;
        WaitUntil(() => session.CardSummary(task) == Ask, "the waiting task on the Now card");
        return task;
    }

    /// <summary>A lone waiting task has no "Then" row, so the header menu (shown with the switch) is the way into All tasks.</summary>
    private static void OpenAllTasks(TaskSession session, Process task) =>
        WaitFor(() =>
        {
            if (session.Find(task, "AllTasks.Tabs") is not null) return "open";
            if (session.Find(task, "HeaderMenu.AllTasks") is null) session.Click(task, "Header.Menu");
            WaitFor(() => session.Find(task, "HeaderMenu.AllTasks"), "the header menu", TimeSpan.FromSeconds(3)).AsMenuItem().Invoke();
            return "opened";
        }, "All tasks to open from the header menu");

    /// <summary>All tasks lists the waiting rows on their own tab, "Waiting on (N)".</summary>
    private static void ShowWaitingTab(TaskSession session, Process task) =>
        session.WaitForElement(task, "AllTasks.Tab.Waiting").AsTabItem().Select();

    [UiFact]
    public void A_waiting_card_has_Chase_Still_waiting_Done_and_Drop_and_no_Start() => Run(session =>
    {
        var task = LaunchWaiting(session);

        session.WaitForText(task, "Waiting on Sam Porter");
        foreach (var id in new[] { "Now.Chase", "Now.StillWaiting", "Now.WaitingDone", "Now.Drop" })
            session.WaitForElement(task, id);
        Assert.Contains(session.Texts(task), t => t.StartsWith("No reply from Sam Porter", StringComparison.Ordinal));
        foreach (var id in new[] { "Now.Start", "Now.More" })
            Assert.Null(session.Find(task, id));
    });

    [UiFact]
    public void Chase_opens_the_sent_mail() => Run(session =>
    {
        var task = LaunchWaiting(session);
        var opened = Path.Combine(session.MailDir, "opened.txt");

        session.Click(task, "Now.Chase");
        WaitUntil(() => File.Exists(opened) && File.ReadAllLines(opened).Contains("sent-1"), "Chase to open the sent mail");

        // The keys still work after a click: focus stays in the card while Chase is with Outlook.
        File.Delete(opened);
        session.Press(task, VirtualKeyShort.KEY_C);
        WaitUntil(() => File.Exists(opened) && File.ReadAllLines(opened).Contains("sent-1"), "the C key to open the sent mail");
    });

    [UiFact]
    public void Keys_W_N_D_and_U_act_on_a_waiting_card() => Run(session =>
    {
        var task = LaunchWaiting(session);

        // Still waiting moves the chase two working days on: the card is no longer due, so it leaves Now (Undo brings it back).
        session.Press(task, VirtualKeyShort.KEY_W);
        session.WaitForText(task, "Still waiting ·");
        WaitUntil(() => session.CardSummary(task) != Ask, "Still waiting to take the task off the card");
        session.Press(task, VirtualKeyShort.KEY_U);
        WaitUntil(() => session.CardSummary(task) == Ask, "U to bring the waiting task back");

        session.Press(task, VirtualKeyShort.KEY_N);
        session.WaitForText(task, "Dropped ·");
        WaitUntil(() => session.CardSummary(task) != Ask, "N to drop the task");
        session.Press(task, VirtualKeyShort.KEY_U);
        WaitUntil(() => session.CardSummary(task) == Ask, "U to bring the dropped task back");

        session.Press(task, VirtualKeyShort.KEY_D);
        session.WaitForText(task, "Done ·");
        WaitUntil(() => session.CardSummary(task) != Ask, "D to finish the task");
    });

    [UiFact]
    public void F_does_nothing_on_a_waiting_card() => Run(session =>
    {
        var task = LaunchWaiting(session);

        session.Press(task, VirtualKeyShort.KEY_F);
        Holds(() => session.CardSummary(task) == Ask && session.Find(task, "Now.StopTimer") is null, "F not to start a timer");
    });

    [UiFact]
    public void All_tasks_lists_Waiting_on_with_Drop_and_Undo() => Run(session =>
    {
        var task = LaunchWaiting(session);

        OpenAllTasks(session, task);
        ShowWaitingTab(session, task);
        session.WaitForText(task, "Waiting on");
        session.WaitForElement(task, "AllTasks.Waiting.Chase");
        session.WaitForElement(task, "AllTasks.Waiting.StillWaiting");
        session.WaitForElement(task, "AllTasks.Waiting.Done");

        session.Click(task, "AllTasks.Waiting.Drop");
        session.WaitForText(task, "Dropped ·");
        WaitUntil(() => session.Find(task, "AllTasks.Waiting.Drop") is null, "the dropped row to leave the list");
        session.Click(task, "AllTasks.Undo");
        session.WaitForElement(task, "AllTasks.Waiting.Drop");
    });

    [UiFact]
    public void Not_yet_hides_the_reply_line_and_keeps_the_task_waiting() => Run(session =>
    {
        var task = LaunchWaiting(session, replied: true);

        OpenAllTasks(session, task);
        ShowWaitingTab(session, task);
        WaitUntil(() => session.Shows(task, "New reply on this thread"), "the reply line on the Waiting on row");
        session.Click(task, "AllTasks.Waiting.NotYet");
        session.WaitForNoText(task, "New reply on this thread");
        WaitUntil(() => session.Find(task, "AllTasks.Waiting.NotYet") is null, "Not yet to go with the line");
        session.WaitForElement(task, "AllTasks.Waiting.Chase"); // still waiting: the row stays
        Assert.True(session.Shows(task, Ask));
    });

    [UiFact]
    public void A_contact_page_lists_Waiting_on_them_with_the_same_buttons_and_Undo() => Run(session =>
    {
        var task = LaunchWaiting(session);
        var opened = Path.Combine(session.MailDir, "opened.txt");

        // The contacts page opens from the All tasks filter menu ("All contacts…").
        OpenAllTasks(session, task);
        session.Click(task, "AllTasks.Filter");
        session.WaitForElement(task, "AllTasks.Contacts").AsMenuItem().Invoke();
        session.WaitForWindow(task, "ContactsWindow");
        session.ClickNamed(task, "Sam Porter, sam.porter@example.test · nothing active · 1 waiting on them");

        session.WaitForElement(task, "Contacts.Waiting.List");
        foreach (var id in new[] { "Chase", "StillWaiting", "Done", "Drop" })
            session.WaitForElement(task, "Contacts.Waiting." + id);

        session.Click(task, "Contacts.Waiting.Chase");
        WaitUntil(() => File.Exists(opened) && File.ReadAllLines(opened).Contains("sent-1"), "Chase to open the sent mail");

        session.Click(task, "Contacts.Waiting.Drop");
        session.WaitForElement(task, "Contacts.Waiting.Undo");
        WaitUntil(() => session.Find(task, "Contacts.Waiting.Drop") is null, "the dropped row to leave the page");
        session.Click(task, "Contacts.Waiting.Undo");
        session.WaitForElement(task, "Contacts.Waiting.Drop");
    });

    // --- Settings ---

    private static void OpenMailAndData(TaskSession session, Process task)
    {
        WaitFor(() =>
        {
            if (session.Window(task, "SettingsWindow") is not null) return "open";
            if (session.Find(task, "HeaderMenu.Settings") is null) session.Click(task, "Header.Menu");
            WaitFor(() => session.Find(task, "HeaderMenu.Settings"), "the header menu", TimeSpan.FromSeconds(3)).AsMenuItem().Invoke();
            return "opened";
        }, "Settings to open from the header menu");
        session.WaitForWindow(task, "SettingsWindow");
        WaitUntil(() =>
        {
            var tab = session.WaitForElement(task, "Settings.Tab.MailData").AsTabItem();
            if (!tab.IsSelected) tab.Select();
            return tab.IsSelected;
        }, "the Mail and data tab to be selected");
    }

    [UiFact]
    public void The_Settings_switch_shows_in_a_normal_start() => Run(session =>
    {
        session.Now = Morning;
        session.WriteWaitingSettings(trackWaiting: true);
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);

        // Released: the header menu has "All tasks" (with no waiting card) and Settings has the switch, on.
        session.Click(task, "Header.Menu");
        WaitFor(() => session.Find(task, "HeaderMenu.Settings"), "the header menu", TimeSpan.FromSeconds(3));
        Assert.NotNull(session.Find(task, "HeaderMenu.AllTasks"));
        Assert.False(session.Shows(task, "Waiting on"));

        // The menu stays open: OpenMailAndData uses an open header menu as it is, so no key closes it first.
        OpenMailAndData(session, task);
        var toggle = session.WaitForElement(task, "Settings.TrackWaiting").AsToggleButton();
        Assert.Equal(ToggleState.On, toggle.ToggleState);
    });

    [UiFact]
    public void The_Settings_switch_turns_on_from_off_and_saves() => Run(session =>
    {
        session.Now = Morning;
        session.WriteWaitingSettings(trackWaiting: false); // the owner's off (the marker says it isn't the old default)
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);

        OpenMailAndData(session, task);
        var toggle = session.WaitForElement(task, "Settings.TrackWaiting").AsToggleButton();
        Assert.Equal("Track what I ask others", toggle.Name);
        Assert.Equal(ToggleState.Off, toggle.ToggleState);
        Assert.Contains("takes effect the next time Task starts", session.WaitForElement(task, "Settings.TrackWaiting.Note").Name);

        toggle.Toggle();
        WaitUntil(() => toggle.ToggleState == ToggleState.On, "the switch to turn on");
        var settings = Path.Combine(session.DataDir, "settings.json");
        WaitUntil(() =>
        {
            try { return System.Text.Json.JsonDocument.Parse(File.ReadAllText(settings)).RootElement.TryGetProperty("TrackWaiting", out var on) && on.GetBoolean(); }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { return false; } // the app is writing it just now
        }, "settings.json to hold TrackWaiting");
    });
}
