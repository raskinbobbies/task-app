using static TaskApp.UiTests.TaskSession;

namespace TaskApp.UiTests;

/// <summary>Laptop guide section 4 on the fakes: which fixture mail becomes a task (WINDOWS-TEST-PLAN, "Fake mail fixtures").</summary>
[Trait("Tier", "UI")]
public class SyncTests
{
    [UiFact]
    public void Asks_become_triage_items_and_FYI_does_not() => Run(session =>
    {
        session.WriteAsks("Review the onboarding checklist", "FYI: the lift is out on Friday", "Book a room for the retro");
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);

        session.WaitForText(task, "Sort 2 new things", TimeSpan.FromSeconds(60));
        Holds(() => session.Shows(task, "Sort 2 new things"), "the FYI mail became a task");
        session.Click(task, "Now.Sort");
        session.WaitForText(task, "1 of 2");
        Assert.DoesNotContain(session.Texts(task), t => t.Contains("lift is out"));
    });

    [UiFact]
    public void Old_mail_is_read_only_when_flagged() => Run(session =>
    {
        // The first read reaches back two days; flagged mail of any age is read, like Outlook's flag search.
        session.WriteMail($$"""
            [
              { "id": "old-1", "from": "Kit Ansel", "subject": "Renew the parking permit", "body": "Before it lapses.",
                "receivedAt": "{{session.Ago(TimeSpan.FromDays(3))}}" },
              { "id": "old-2", "from": "Kit Ansel", "subject": "Sign the supplier form", "body": "When you can.",
                "receivedAt": "{{session.Ago(TimeSpan.FromDays(3))}}", "flagged": true }
            ]
            """);
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);

        session.WaitForText(task, "Sort 1 new thing", TimeSpan.FromSeconds(60));
        Holds(() => session.Shows(task, "Sort 1 new thing"), "unflagged three-day-old mail became a task");
        session.Click(task, "Now.Sort");
        session.WaitForText(task, "Sign the supplier form");
    });
}
