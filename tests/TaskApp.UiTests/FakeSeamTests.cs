using FlaUI.Core.AutomationElements;
using static TaskApp.UiTests.TaskSession;

namespace TaskApp.UiTests;

/// <summary>The test seams themselves: fixture mail reaches the task list through the fake model, without Outlook.</summary>
[Trait("Tier", "UI")]
public class FakeSeamTests
{
    private const string Summary = "Send the Q3 budget summary to Sam";

    // Fictional sender and addresses. Flagged, so the owner filter keeps it whoever it is addressed to.
    private static string FlaggedMail(TaskSession session) => $$"""
        [
          { "id": "fixture-1", "from": "Sam Porter", "fromAddress": "sam.porter@example.com",
            "to": ["alex@example.com"], "subject": "{{Summary}}", "body": "Could you send it over today?",
            "receivedAt": "{{session.Ago(TimeSpan.FromMinutes(10))}}", "flagged": true }
        ]
        """;

    [UiFact]
    public void Flagged_fixture_mail_becomes_a_task_with_no_outlook_or_model_lines() => Run(session =>
    {
        session.WriteMail(FlaggedMail(session));
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);

        // A new ask goes to triage first; the task shows on the Now card or, after "Sort them", in triage.
        WaitUntil(() =>
        {
            if (session.Texts(task).Any(t => t.Contains(Summary))) return true;
            session.Find(task, "Now.Sort")?.AsButton().Invoke();
            return false;
        }, "the fixture mail's task", TimeSpan.FromSeconds(60));

        // Synced from the fixture: no Outlook status line, and the model is ready (no download line).
        var texts = session.Texts(task);
        Assert.DoesNotContain(texts, t => t.Contains("Outlook"));
        Assert.DoesNotContain(texts, t => t.Contains("the model", StringComparison.OrdinalIgnoreCase));
    });

    [UiFact]
    public void Test_switches_and_TASK_NOW_reach_the_app() => Run(session =>
    {
        session.Now = "2026-12-09T09:00:00Z";
        var task = session.Launch();
        WaitForStartup(task);

        WaitUntil(() => File.Exists(session.LogPath) && Log(session).Contains("clock starts at 2026-12-09T09:00"),
            "the clock line in app.log");
        var log = Log(session);
        Assert.Contains("test switches: fake mail from " + session.MailDir, log);
        Assert.Contains("test switches: fake model", log);
    });

    /// <summary>app.log while Task may still be writing it.</summary>
    private static string Log(TaskSession session)
    {
        using var stream = new FileStream(session.LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(stream).ReadToEnd();
    }
}
