using static TaskApp.UiTests.TaskSession;

namespace TaskApp.UiTests;

/// <summary>
/// Laptop guide sections 4 and 11: every status line the fakes can reach. A fake source has no guard, so of the
/// Outlook lines only the read error shows; the guard, "isn't running", "busy" and New Outlook lines need real Outlook
/// (tier 4, on hold). The fake model never downloads, so the model lines are unit-tested only.
/// </summary>
[Trait("Tier", "UI")]
public class StatusLineTests
{
    private static readonly TimeSpan SyncTime = TimeSpan.FromSeconds(60);

    [UiFact]
    public void A_mail_file_that_cant_be_read_shows_the_read_error_until_it_is_fixed() => Run(session =>
    {
        session.WriteMail("[ { this isn't json");
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);
        session.WaitForText(task, "Couldn't read Outlook just now. Task will try again.", SyncTime);

        // Mail is read at start and then every 5 minutes, so the fixed file is read at the next start.
        session.WriteAsks("Send the venue shortlist");
        session.Quit(task);
        task = session.Launch();
        session.WaitForActiveMainWindow(task);
        session.WaitForText(task, "Sort 1 new thing", SyncTime);
        Holds(() => !session.Shows(task, "Couldn't read Outlook"), "the read error stayed after a good read");
    });

    [UiFact]
    public void Unreadable_mail_is_skipped_listed_and_read_again_on_Try_again() => Run(session =>
    {
        session.WriteAsks("UNREADABLE Quarterly scan");
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);
        session.WaitForText(task, "Task skipped 1 message it couldn't read.", SyncTime);

        session.ClickNamed(task, "Show it");
        session.WaitForText(task, "Robin Vale, UNREADABLE Quarterly scan");
        session.ClickNamed(task, "Hide");
        session.WaitForNoText(task, "Robin Vale, UNREADABLE");

        // The same message, now readable: Try again reads it from the source again.
        session.WriteAsks("Quarterly scan");
        session.ClickNamed(task, "Try again");
        session.WaitForText(task, "Sort 1 new thing", SyncTime);
        session.WaitForNoText(task, "Task skipped");
    });

    [UiFact]
    public void Skipped_mail_gone_from_the_source_can_only_be_cleared() => Run(session =>
    {
        session.Now = "2026-12-09T05:00:00"; // before 06:00: nothing switches the window to triage
        session.WriteAsks("UNREADABLE Expense export");
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);
        session.WaitForText(task, "Task skipped 1 message it couldn't read.", SyncTime);

        // Gone: a later read returns newer mail but not this one (or misses it on several 5-minute polls).
        session.WriteMail($$"""
            [ { "id": "mail-newer", "from": "Robin Vale", "subject": "Send the venue shortlist", "body": "Thanks.",
                "receivedAt": "{{session.Ago(TimeSpan.FromMinutes(1))}}" } ]
            """);
        session.ClickNamed(task, "Try again");
        session.WaitForText(task, "It can't be read again: too old, or no longer in the Inbox.", SyncTime);
        session.ClickNamed(task, "Clear");
        session.WaitForElement(task, "Now.Sort"); // still on Now, where the status lines are
        session.WaitForNoText(task, "Task skipped");
        session.WaitForNoText(task, "It can't be read again");
        Holds(() => !session.Shows(task, "Clear"), "the Clear button is still on the screen");
    });

    [UiFact]
    public void A_busy_model_shows_the_waiting_line() => Run(session =>
    {
        session.WriteAsks("BUSY Board pack");
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);

        session.WaitForText(task, "Task couldn't read mail just now. 1 message will be tried again later.", SyncTime);
    });

    [UiFact]
    public void A_queue_file_that_cant_open_turns_sync_off_for_the_session() => Run(session =>
    {
        Directory.CreateDirectory(Path.Combine(session.DataDir, "pipeline.db")); // SQLite can't open a folder
        session.WriteAsks("Send the venue shortlist");
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);

        session.WaitForText(task, "Mail isn't syncing this session. Restart Task to try again.", SyncTime);
        Holds(() => !session.Shows(task, "Sort 1 new thing"), "mail was read with sync off");
    });

    [UiFact]
    public void A_task_list_that_cant_open_says_nothing_will_be_saved() => Run(session =>
    {
        Directory.CreateDirectory(Path.Combine(session.DataDir, "task.db"));
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);

        session.WaitForText(task, "Nothing will be saved this session.");
        // Sync stays off without saying so twice: the store line covers it.
        Holds(() => !session.Shows(task, "Mail isn't syncing"), "the sync-off line showed with the store line");
    });
}
