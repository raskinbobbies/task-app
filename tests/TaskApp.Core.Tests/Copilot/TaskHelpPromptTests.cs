using TaskApp.Core.Copilot;

namespace TaskApp.Core.Tests.Copilot;

public class TaskHelpPromptTests
{
    private static TaskHelpRequest Full => new(
        "Send Sam the Q1 numbers", "Sam Rivers", "sam.rivers@example.com", "Outlook", "Q1 numbers for the review",
        new DateOnly(2025, 12, 8), new DateOnly(2025, 12, 12), "Finance",
        ["Asked Robin for the regional split", "Robin says Thursday"]);

    [Fact]
    public void Every_detail_is_listed()
    {
        Assert.Equal("""
            Help me complete this task: "Send Sam the Q1 numbers"

            Task details:
            - Asked by: "Sam Rivers" <sam.rivers@example.com>
            - Source: Outlook (Subject: "Q1 numbers for the review")
            - Asked: 2025-12-08 | Due: 2025-12-12
            - Category: Finance
            - My notes:
              - Asked Robin for the regional split
              - Robin says Thursday

            """ + "\n" + CopilotPrompts.TaskHelpAsk, CopilotPrompts.TaskHelp(Full));
    }

    [Fact]
    public void Blank_details_leave_their_lines_out()
    {
        var bare = new TaskHelpRequest("Book the budget room", " ", "robin@example.com", null, "ignored without a source",
            new DateOnly(2025, 12, 8), null, "", ["  ", ""]);

        Assert.Equal("""
            Help me complete this task: "Book the budget room"

            Task details:
            - Asked: 2025-12-08

            """ + "\n" + CopilotPrompts.TaskHelpAsk, CopilotPrompts.TaskHelp(bare));
    }

    [Fact]
    public void A_source_without_a_subject_and_a_requester_without_an_address_read_cleanly()
    {
        var prompt = CopilotPrompts.TaskHelp(Full with { RequesterEmail = null, MailSubject = null, Source = "Teams" });

        Assert.Contains("\n- Asked by: \"Sam Rivers\"\n", prompt);
        Assert.Contains("\n- Source: Teams\n", prompt);
    }

    [Fact]
    public void Mail_text_is_flattened_and_its_quotes_cannot_break_out()
    {
        var prompt = CopilotPrompts.TaskHelp(Full with
        {
            Summary = "Send \"the\" numbers\nnow",
            Notes = ["line one\n\nline two"],
        });

        Assert.StartsWith("Help me complete this task: \"Send 'the' numbers now\"\n", prompt);
        Assert.Contains("\n  - line one line two\n", prompt);
    }

    [Fact]
    public void A_long_note_thread_is_bounded_oldest_first()
    {
        var notes = Enumerable.Range(1, 40).Select(i => $"Note {i:00} " + new string('x', 200)).ToList();

        var prompt = CopilotPrompts.TaskHelp(Full with { Notes = notes });

        var kept = prompt.Split('\n').Where(l => l.StartsWith("  - Note ", StringComparison.Ordinal)).ToList();
        Assert.Equal("  - Note 01 ", kept[0][..12]);
        Assert.True(kept.Sum(l => l.Length - 4) <= CopilotPrompts.TaskHelpNotesChars);
        Assert.True(kept.Count < notes.Count);
        Assert.Contains("\n  - (more notes left out)\n", prompt);
        Assert.EndsWith(CopilotPrompts.TaskHelpAsk, prompt);
    }

    [Fact]
    public void One_huge_note_is_cut()
    {
        var prompt = CopilotPrompts.TaskHelp(Full with { Notes = [new string('y', 5000)] });

        var note = prompt.Split('\n').Single(l => l.StartsWith("  - y", StringComparison.Ordinal));
        Assert.Equal(CopilotPrompts.TaskHelpNoteChars, note.Length - 4);
    }
}
