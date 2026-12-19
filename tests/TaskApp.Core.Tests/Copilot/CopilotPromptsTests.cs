using System.Globalization;
using System.Runtime.CompilerServices;
using TaskApp.Core;
using TaskApp.Core.Copilot;

namespace TaskApp.Core.Tests.Copilot;

public class CopilotPromptsTests
{
    private static string Doc([CallerFilePath] string here = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "..", "docs", "COPILOT.md"));

    /// <summary>The first <c>```text</c> block under <paramref name="heading"/>.</summary>
    private static string Block(string heading)
    {
        var doc = Doc();
        var start = doc.IndexOf("```text\n", doc.IndexOf(heading, StringComparison.Ordinal), StringComparison.Ordinal) + 8;
        return doc[start..doc.IndexOf("```", start, StringComparison.Ordinal)];
    }

    [Fact]
    public void Import_prompt_matches_the_doc() =>
        Assert.Equal(CopilotPrompts.ImportTemplate, Block("### The import prompt (exact text)").TrimEnd('\n'));

    [Fact]
    public void Import_prompt_writes_the_date_in_english()
    {
        var prompt = CopilotPrompts.Import(new DateOnly(2026, 12, 7));
        Assert.Contains("since Monday 7 December 2026 (2026-12-07), that date included", prompt);
        Assert.Contains("TASK | due | from | email | source | asked | what | link", prompt);
        Assert.Contains("email: the person's work email address if known, or -", prompt);
        Assert.DoesNotContain("{", prompt);
        Assert.DoesNotContain("email,", prompt.Split('\n').Single(l => l.StartsWith("source:", StringComparison.Ordinal)));
    }

    [Fact]
    public void Plan_my_day_prompt_matches_the_doc() =>
        Assert.Equal(CopilotPrompts.PlanMyDayTemplate, Block("### Plan my day (exact text)").TrimEnd('\n'));

    [Fact]
    public void Meeting_prep_prompt_matches_the_doc() =>
        Assert.Equal(CopilotPrompts.MeetingPrepTemplate, Block("### Meeting prep (exact text)").TrimEnd('\n'));

    [Fact]
    public void Task_status_prompt_matches_the_doc() =>
        Assert.Equal(CopilotPrompts.TaskStatusTemplate, Block("### Task status (exact text)").TrimEnd('\n'));

    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test+1", TimeSpan.FromHours(1), "test", "test");

    private static readonly DateTimeOffset At = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static TaskItem Task(string summary, string? requester = "Sam Rivers", DateTimeOffset? due = null, Effort effort = Effort.Medium) =>
        new()
        {
            Id = Guid.NewGuid(), Summary = summary, Requester = requester, SourceKind = SourceKind.Email,
            CreatedAt = At, AskedAt = At, LastTouchedAt = At, DueAt = due, Effort = effort,
        };

    /// <summary>Runs <paramref name="act"/> (CurrentCulture is per thread, and xUnit runs a test on one thread, so other tests
    /// are not affected) with the PC set to German, where "Dienstag" and "Dezember" would show up if a date used it.</summary>
    private static T UnderGerman<T>(Func<T> act)
    {
        var old = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo("de-DE");
            return act();
        }
        finally { (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = old; }
    }

    [Fact]
    public void Quote_swaps_double_quotes_for_single_flattens_lines_and_cuts()
    {
        Assert.Equal("\"Call 'Sam' back\"", CopilotPrompts.Quote("Call \"Sam\" back", 80));
        Assert.Equal("\"Call 'Sam' back\"", CopilotPrompts.Quote("Call \u201CSam\u201D back", 80));
        Assert.Equal("\"one two three\"", CopilotPrompts.Quote(" one\r\n two\t\tthree \n", 80));
        Assert.Equal("\"abcde\"", CopilotPrompts.Quote("abcdefgh", 5));
        Assert.Equal("\"abc\"", CopilotPrompts.Quote("abc de", 4)); // the cut leaves no trailing space
        Assert.Equal("\"\"", CopilotPrompts.Quote(null, 80));
    }

    [Fact]
    public void Quote_never_cuts_an_emoji_in_half()
    {
        var cut = CopilotPrompts.Quote("ab\U0001F600cd", 3); // the emoji is two UTF-16 units: 'a', 'b', then half of it
        Assert.Equal("\"ab\"", cut);
    }

    [Fact]
    public void Plan_my_day_lists_each_task_with_requester_due_day_and_size()
    {
        var due = new DateTimeOffset(2026, 12, 9, 23, 59, 59, TimeSpan.FromHours(1));
        var prompt = CopilotPrompts.PlanMyDay(new DateOnly(2026, 12, 8), [
            Task("Send Sam the staffing numbers", due: due, effort: Effort.Quick),
            Task("Book the room", "Priya Nair", effort: Effort.Large),
            Task("Tidy my notes", requester: null, effort: Effort.Unknown)], Zone)!;

        Assert.Equal("""
            Help me plan today, Tuesday 8 December 2026 (2026-12-08). Look at my calendar for today. These are my open tasks, most important first:
            1. "Send Sam the staffing numbers" (from "Sam Rivers"; due Wednesday 9 December 2026 (2026-12-09); about 5 minutes)
            2. "Book the room" (from "Priya Nair"; no due date; about 2 hours)
            3. "Tidy my notes" (no due date; size unknown)
            Fit them into today's free time around my meetings, the most important first. Leave 15 minutes before each meeting I organise. Don't create, move or decline any meeting. Answer as a short list: start time, then what to do.
            """.ReplaceLineEndings("\n"), prompt);
    }

    [Fact]
    public void Plan_my_day_names_the_due_day_in_the_owners_zone_not_the_offset_of_the_value()
    {
        var due = new DateTimeOffset(2026, 12, 9, 23, 30, 0, TimeSpan.Zero); // 00:30 on the 10th in UTC+1
        var prompt = CopilotPrompts.PlanMyDay(new DateOnly(2026, 12, 8), [Task("Pay the invoice", due: due)], Zone)!;
        Assert.Contains("due Thursday 10 December 2026 (2026-12-10)", prompt);
    }

    [Fact]
    public void Plan_my_day_takes_only_the_top_eight_in_order()
    {
        var tasks = Enumerable.Range(1, 12).Select(i => Task($"Task {i}")).ToList();
        var lines = CopilotPrompts.PlanMyDay(new DateOnly(2026, 12, 8), tasks, Zone)!
            .Split('\n').Where(l => char.IsDigit(l[0])).ToList();
        Assert.Equal(8, lines.Count);
        Assert.StartsWith("1. \"Task 1\"", lines[0]);
        Assert.StartsWith("8. \"Task 8\"", lines[7]);
    }

    [Fact]
    public void Plan_my_day_quotes_and_cuts_summary_and_requester()
    {
        var summary = "Reply to \"Alex\" about the Tuesday call and then do a long list of other things that goes on";
        var requester = new string('R', 130);
        var prompt = CopilotPrompts.PlanMyDay(new DateOnly(2026, 12, 8), [Task(summary, requester)], Zone)!;
        var line = prompt.Split('\n')[1];
        var cut = summary.Replace('"', '\'')[..CopilotPrompts.SummaryChars].TrimEnd();
        Assert.StartsWith($"1. \"{cut}\" (from \"R", line);
        Assert.Contains($"(from \"{new string('R', CopilotPrompts.NameChars)}\"; ", line);
        Assert.Equal(3, prompt.Split('\n').Length); // the template's three lines: the task is one line
    }

    [Fact]
    public void Plan_my_day_with_no_tasks_is_null()
    {
        Assert.Null(CopilotPrompts.PlanMyDay(new DateOnly(2026, 12, 8), [], Zone));
    }

    [Fact]
    public void Plan_my_day_writes_english_dates_whatever_the_culture()
    {
        var due = new DateTimeOffset(2026, 12, 9, 23, 59, 59, TimeSpan.FromHours(1));
        var prompt = UnderGerman(() => CopilotPrompts.PlanMyDay(new DateOnly(2026, 12, 8), [Task("Send it", due: due)], Zone)!);
        Assert.Contains("Tuesday 8 December 2026 (2026-12-08)", prompt);
        Assert.Contains("due Wednesday 9 December 2026 (2026-12-09)", prompt);
        Assert.DoesNotContain("Dienstag", prompt);
        Assert.DoesNotContain("Dezember", prompt);
    }

    [Fact]
    public void Plan_my_day_does_not_read_a_summary_as_a_field()
    {
        var prompt = CopilotPrompts.PlanMyDay(new DateOnly(2026, 12, 8), [Task("Fix {TODAY} in {TASK_LINES}")], Zone)!;
        Assert.Contains("\"Fix {TODAY} in {TASK_LINES}\"", prompt);
    }

    private static readonly DateTimeOffset Start = new(2026, 12, 8, 14, 5, 0, TimeSpan.FromHours(1));

    [Fact]
    public void Meeting_prep_names_the_meeting_time_and_organiser_and_lists_tasks_of_invited_people()
    {
        var prompt = CopilotPrompts.MeetingPrep("Budget review", Start, "Sam Rivers",
            [Task("Send Sam the numbers", "Sam Rivers"), Task("Book the room", "Priya Nair"), Task("Reply to sam", " sam  rivers ")],
            ["Sam Rivers"]);

        Assert.Equal("""
            Help me prepare for the meeting "Budget review" at Tuesday 8 December 2026 at 14:05, organised by "Sam Rivers". Use my email, Teams chats, files and earlier meetings with the same people. In at most 10 bullet points, tell me: what the meeting is for, what was decided or promised last time, what anyone is waiting on from me, and what I should read or bring, with links.
            My open tasks for people in this meeting:
            - "Send Sam the numbers" (from "Sam Rivers")
            - "Reply to sam" (from "sam rivers")
            """.ReplaceLineEndings("\n"), prompt);
    }

    [Fact]
    public void Meeting_prep_with_no_task_of_an_invited_person_ends_after_the_first_line()
    {
        var prompt = CopilotPrompts.MeetingPrep("Team sync", Start, "Sam Rivers", [Task("Book the room", "Priya Nair")], ["Sam Rivers"]);
        Assert.Single(prompt.Split('\n'));
        Assert.EndsWith("with links.", prompt);

        var nobody = CopilotPrompts.MeetingPrep("Team sync", Start, "Sam Rivers", [Task("Book the room", "Sam Rivers")], []);
        Assert.Equal(prompt, nobody);
    }

    [Fact]
    public void Meeting_prep_lists_at_most_five_tasks()
    {
        var tasks = Enumerable.Range(1, 9).Select(i => Task($"Task {i}", "Sam Rivers")).ToList();
        var lines = CopilotPrompts.MeetingPrep("Team sync", Start, "Sam Rivers", tasks, ["Sam Rivers"]).Split('\n').Where(l => l.StartsWith("- ")).ToList();
        Assert.Equal(5, lines.Count);
        Assert.StartsWith("- \"Task 5\"", lines[4]);
    }

    [Fact]
    public void Meeting_prep_quotes_and_cuts_subject_and_organiser()
    {
        var prompt = CopilotPrompts.MeetingPrep("The \"big\" review " + new string('x', 200), Start, "Sam \"S\" Rivers\n(Ops)", [], []);
        Assert.StartsWith("Help me prepare for the meeting \"The 'big' review " + new string('x', CopilotPrompts.SubjectChars - 17) + "\" at ", prompt);
        Assert.Contains("organised by \"Sam 'S' Rivers (Ops)\".", prompt);
    }

    [Fact]
    public void Meeting_prep_leaves_out_the_organiser_clause_when_it_is_not_known()
    {
        foreach (var none in new string?[] { null, "", "  " })
        {
            var prompt = CopilotPrompts.MeetingPrep("Team sync", Start, none, [], []);
            Assert.Contains("at Tuesday 8 December 2026 at 14:05. Use my email", prompt);
            Assert.DoesNotContain("organised by", prompt);
        }
    }

    [Fact]
    public void Meeting_prep_writes_the_time_in_english_whatever_the_culture()
    {
        var prompt = UnderGerman(() => CopilotPrompts.MeetingPrep("Team sync", Start, "Sam Rivers", [], []));
        Assert.Contains("at Tuesday 8 December 2026 at 14:05, organised", prompt);
        Assert.DoesNotContain("Dienstag", prompt);
    }

    [Fact]
    public void Meeting_prep_does_not_read_a_subject_as_a_field()
    {
        var prompt = CopilotPrompts.MeetingPrep("Plan {START} {TASK_BLOCK}", Start, "{ORGANISER}", [], []);
        Assert.Contains("\"Plan {START} {TASK_BLOCK}\"", prompt);
        Assert.Contains("organised by \"{ORGANISER}\".", prompt);
    }

    [Fact]
    public void Task_status_fills_the_ask_date_summary_and_requester()
    {
        var prompt = CopilotPrompts.TaskStatus("Send the Q1 numbers", "Sam Rivers", new DateTimeOffset(2026, 12, 8, 23, 30, 0, TimeSpan.Zero), Zone);
        Assert.StartsWith("Find everything about this task in my email, Teams chats and meetings since Wednesday 9 December 2026 (2026-12-09): " +
            "\"Send the Q1 numbers\", asked by \"Sam Rivers\".\nAnswer with exactly these four lines", prompt); // the local day in the zone (+1), not the UTC day
        Assert.DoesNotContain("{", prompt);
        Assert.EndsWith("Then add up to three lines that start with SOURCE | and give one plain web link each.", prompt);
    }

    [Fact]
    public void Task_status_quotes_mail_text_cuts_it_and_writes_the_date_in_english()
    {
        var prompt = UnderGerman(() => CopilotPrompts.TaskStatus("Call \"Sam\" about\nthe deck " + new string('x', 200), "Sam \"Big\" Rivers", At, Zone));
        Assert.Contains("since Tuesday 1 December 2026 (2026-12-01)", prompt);
        Assert.Contains("\"Call 'Sam' about the deck ", prompt);
        Assert.Contains("asked by \"Sam 'Big' Rivers\".", prompt);
        Assert.DoesNotContain(new string('x', 100), prompt); // the summary is cut at 80
    }

    [Fact]
    public void Task_status_without_a_requester_drops_the_asked_by_clause()
    {
        var prompt = CopilotPrompts.TaskStatus("Buy a printer", " ", At, Zone);
        Assert.Contains(": \"Buy a printer\".\nAnswer with exactly these four lines", prompt);
        Assert.DoesNotContain("asked by", prompt);
    }

    [Fact]
    public void Task_status_does_not_read_a_summary_as_a_field()
    {
        var prompt = CopilotPrompts.TaskStatus("{REQUESTER} {ASKED}", "{SUMMARY}", At, Zone);
        Assert.Contains("\"{REQUESTER} {ASKED}\", asked by \"{SUMMARY}\".", prompt);
    }

    [Fact]
    public void Draft_a_reply_prompt_matches_the_doc() =>
        Assert.Equal(CopilotPrompts.DraftReplyTemplate, Block("### Draft a reply (exact text)").TrimEnd('\n'));

    [Fact]
    public void Draft_a_reply_stance_sentences_match_the_doc_table()
    {
        var doc = Doc();
        foreach (var stance in Enum.GetValues<ReplyStance>())
            Assert.Contains($"| {stance} | `{CopilotPrompts.StanceSentence(stance)}` |", doc);
    }

    [Fact]
    public void Draft_a_reply_note_lines_match_the_doc()
    {
        var doc = Doc();
        Assert.Contains("with a note, `My own words (the only reasons, dates and times you may use): \"{NOTE}\"`; without one,\n`" + CopilotPrompts.NoNoteLine + "`", doc);
    }

    private static readonly DateTimeOffset Received = new(2026, 12, 8, 13, 5, 0, TimeSpan.Zero); // 14:05 in the test zone (+1)

    [Fact]
    public void Draft_a_reply_without_a_note_says_no_reasons_dates_or_times_were_given()
    {
        var prompt = CopilotPrompts.DraftReply("Sam Rivers", "Q1 numbers", Received, Zone, ReplyStance.Acknowledge, null);
        Assert.Equal("""
            Find the email from "Sam Rivers" with the subject "Q1 numbers", received Tuesday 8 December 2026 at 14:05, and draft my reply to it.
            Say I got it and will look at it. Agree to nothing and don't answer the ask yet.
            I gave no reasons, dates or times, so use none.
            Write 15 to 80 words, in the language of that email, ready to send. Use no reasons, dates, times, numbers or promises except those in my own words above. Answer nothing else the email asks. No links. Give only the reply text.
            """.ReplaceLineEndings("\n"), prompt);
        Assert.DoesNotContain("{", prompt);
    }

    [Theory]
    [InlineData(ReplyStance.Acknowledge, "Say I got it and will look at it.")]
    [InlineData(ReplyStance.Yes, "Agree to the main thing the email asks me to do, and to nothing else.")]
    [InlineData(ReplyStance.No, "Politely decline the main thing the email asks me to do.")]
    [InlineData(ReplyStance.Ask, "Ask one short question about the main thing the email asks, and agree to nothing.")]
    public void Draft_a_reply_puts_the_stance_sentence_on_its_own_line(ReplyStance stance, string sentence)
    {
        var lines = CopilotPrompts.DraftReply("Sam", "Hello", Received, Zone, stance, null).Split('\n');
        Assert.StartsWith(sentence, lines[1]);
        Assert.Equal(4, lines.Length);
        foreach (var other in Enum.GetValues<ReplyStance>().Where(s => s != stance))
            Assert.NotEqual(CopilotPrompts.StanceSentence(other), lines[1]);
    }

    [Fact]
    public void Draft_a_reply_with_a_note_quotes_it_as_the_only_source_of_reasons()
    {
        var prompt = CopilotPrompts.DraftReply("Sam", "Hello", Received, Zone, ReplyStance.No, "Away  on\nThursday, say \"sorry\"");
        Assert.Equal("My own words (the only reasons, dates and times you may use): \"Away on Thursday, say 'sorry'\"", prompt.Split('\n')[2]);
        Assert.DoesNotContain("I gave no reasons", prompt);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Draft_a_reply_treats_a_blank_note_as_no_note(string? note) =>
        Assert.Equal(CopilotPrompts.NoNoteLine, CopilotPrompts.DraftReply("Sam", "Hello", Received, Zone, ReplyStance.Ask, note).Split('\n')[2]);

    [Fact]
    public void Draft_a_reply_quotes_sender_and_subject_and_cuts_all_three_texts()
    {
        var prompt = CopilotPrompts.DraftReply("Sam \"Big\" " + new string('n', 200), "Re: \"Q1\"\nnumbers " + new string('s', 200),
            Received, Zone, ReplyStance.Yes, new string('w', 500));
        var lines = prompt.Split('\n');
        Assert.StartsWith("Find the email from \"Sam 'Big' nnn", lines[0]);
        Assert.Contains(" with the subject \"Re: 'Q1' numbers sss", lines[0]);
        Assert.DoesNotContain(new string('n', 101), prompt); // a name is cut at 100
        Assert.DoesNotContain(new string('s', 121), prompt); // a subject at 120
        Assert.Contains("\"" + new string('w', 300) + "\"", lines[2]); // a note at 300
        Assert.DoesNotContain(new string('w', 301), prompt);
    }

    [Fact]
    public void Draft_a_reply_does_not_read_mail_text_as_a_field()
    {
        var prompt = CopilotPrompts.DraftReply("{SUBJECT}", "{NOTE_LINE}", Received, Zone, ReplyStance.Ask, "{STANCE} {RECEIVED}");
        Assert.Contains("from \"{SUBJECT}\" with the subject \"{NOTE_LINE}\"", prompt);
        Assert.Contains("\"{STANCE} {RECEIVED}\"", prompt);
    }

    [Fact]
    public void Draft_a_reply_writes_the_time_in_english_in_the_owners_zone_whatever_the_culture()
    {
        var prompt = UnderGerman(() => CopilotPrompts.DraftReply("Sam", "Hello", Received, Zone, ReplyStance.Acknowledge, null));
        Assert.Contains("received Tuesday 8 December 2026 at 14:05,", prompt);
        Assert.DoesNotContain("Dienstag", prompt);
        Assert.DoesNotContain("Dezember", prompt);
    }

    private static DoneSummaryItem Done(string day, string summary, string? requester = null, string? category = null,
        Effort effort = Effort.Unknown, string? notes = null, IReadOnlyList<string>? updates = null) =>
        new(DateOnly.Parse(day, CultureInfo.InvariantCulture), summary, requester, category, effort, notes, updates);

    [Fact]
    public void DoneSummary_lists_the_tasks_oldest_first_with_the_period_and_the_ask()
    {
        var result = CopilotPrompts.DoneSummary(
        [
            Done("2026-12-10", "Sent the budget review", "Avery Lane", "Finance", Effort.Medium),
            Done("2026-11-25", "Fixed the onboarding checklist"),
        ], "Last month", new DateOnly(2026, 11, 19), new DateOnly(2026, 12, 19));

        Assert.Equal((2, 2, false), (result.IncludedCount, result.TotalCount, result.Truncated));
        var lines = result.Prompt.Split('\n');
        Assert.Equal("Summarize the work I completed in this period: Last month (2026-11-19 to 2026-12-19).", lines[0]);
        Assert.Equal("- 2026-11-25 | Fixed the onboarding checklist", lines[2]);
        Assert.Equal("- 2026-12-10 | Sent the budget review | for Avery Lane | Finance | medium effort", lines[3]);
        Assert.EndsWith(CopilotPrompts.DoneSummaryAsk, result.Prompt);
        Assert.Contains("without inventing any details", result.Prompt);
        Assert.Contains("performance review", result.Prompt);
    }

    [Fact]
    public void DoneSummary_for_all_time_says_up_to_today()
    {
        var result = CopilotPrompts.DoneSummary([Done("2025-01-02", "Old work")], "All time", null, new DateOnly(2026, 12, 19));
        Assert.StartsWith("Summarize the work I completed in this period: All time (up to 2026-12-19).", result.Prompt);
    }

    [Fact]
    public void DoneSummary_puts_notes_and_at_most_three_updates_under_a_task_flattened_and_cut()
    {
        var result = CopilotPrompts.DoneSummary(
        [
            Done("2026-12-01", "Ship the report", notes: "Line one\n\nline   two " + new string('x', 400),
                updates: ["2026-12-03: Comment: \"sent\"", "2026-12-02: Waiting", "2026-12-01: Started", "2026-11-30: Older"]),
        ], "Last month", new DateOnly(2026, 11, 19), new DateOnly(2026, 12, 19));

        var note = result.Prompt.Split('\n').Single(l => l.StartsWith("  - Note: ", StringComparison.Ordinal));
        Assert.StartsWith("  - Note: Line one line two x", note);
        Assert.Equal("  - Note: ".Length + CopilotPrompts.DoneSummaryNoteChars, note.Length);
        Assert.Contains("  - Update: 2026-12-03: Comment: 'sent'", result.Prompt);
        Assert.Contains("  - Update: 2026-12-01: Started", result.Prompt);
        Assert.DoesNotContain("Older", result.Prompt);
    }

    [Fact]
    public void DoneSummary_copies_no_email_address()
    {
        var result = CopilotPrompts.DoneSummary(
        [
            Done("2026-12-01", "Reply to jo.park@example.com about invoices", requester: "jo.park@example.com",
                notes: "cc avery@example.org", updates: ["Asked sam@example.net"]),
        ], "Last month", new DateOnly(2026, 11, 19), new DateOnly(2026, 12, 19));

        Assert.DoesNotContain("@", result.Prompt);
        Assert.DoesNotContain("for ", result.Prompt.Split('\n')[2]);
        Assert.Contains("Reply to [email] about invoices", result.Prompt);
    }

    [Fact]
    public void DoneSummary_keeps_the_full_stop_after_an_email_address()
    {
        var result = CopilotPrompts.DoneSummary([Done("2026-01-02", "Reply to alice@corp.example.com.")],
            "Last month", null, new DateOnly(2026, 12, 19));

        Assert.Contains("| Reply to [email].\n", result.Prompt);
    }

    [Fact]
    public void DoneSummary_stays_under_the_cap_when_only_the_last_task_does_not_fit()
    {
        var items = Enumerable.Range(1, 11).Select(i => Done($"2026-01-{i:00}", $"Task {i}"))
            .Append(Done("2026-02-01", new string('x', 150))).ToList();
        var to = new DateOnly(2026, 12, 19);
        var whole = CopilotPrompts.DoneSummary(items, "All time", null, to, maxChars: int.MaxValue).Prompt.Length;
        var none = CopilotPrompts.DoneSummary(items, "All time", null, to, maxChars: 0).Prompt.Length;

        Assert.Equal(11, CopilotPrompts.DoneSummary(items, "All time", null, to, maxChars: whole - 1).IncludedCount);
        for (var max = none; max <= whole; max++)
            Assert.True(CopilotPrompts.DoneSummary(items, "All time", null, to, max).Prompt.Length <= max, $"over at {max}");
    }

    [Fact]
    public void DoneSummary_stops_before_the_size_cap_and_says_how_many_were_left_out()
    {
        var items = Enumerable.Range(1, 50)
            .Select(i => Done(new DateOnly(2026, 10, 1).AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), $"Task number {i} " + new string('w', 60)))
            .ToList();

        var result = CopilotPrompts.DoneSummary(items, "Last quarter", new DateOnly(2026, 9, 20), new DateOnly(2026, 12, 19), maxChars: 2000);

        Assert.True(result.Truncated);
        Assert.Equal(50, result.TotalCount);
        Assert.InRange(result.IncludedCount, 1, 49);
        Assert.True(result.Prompt.Length <= 2000, $"{result.Prompt.Length} chars");
        Assert.Contains($"(+{50 - result.IncludedCount} more completed tasks omitted to fit prompt size — export as Markdown to include every task.)", result.Prompt);
        Assert.Contains("Task number 1 ", result.Prompt); // oldest first are the ones kept
        Assert.DoesNotContain("Task number 50 ", result.Prompt);
        Assert.EndsWith(CopilotPrompts.DoneSummaryAsk, result.Prompt);
    }
}
