using TaskApp.Core.ScreenCapture;

namespace TaskApp.Core.Tests;

/// <summary>Fictional OCR samples. Names, addresses and companies are made up.</summary>
public class ScreenCaptureTests
{
    // As JoinLines gives it: two spaces between columns, a blank line where a new message starts.
    private const string TeamsChat = """
        Priya Nandakumar  10:42 AM
        Hey! Could you send the updated rollout
        checklist to the Fernhill team by Friday?
        (like) 2
        Reply

        You  10:44 AM
        Sure, will do

        Tomas Becker  10:46 AM
        Also please add the up-
        dated contact list
        Type a message
        """;

    private const string OutlookPane = """
        Budget sign-off for Q3 pilot
        Marta Oyelaran <marta.oyelaran@example.test>
        To: Me <me@example.test>
        Cc: Finance Team
        Wed 10/12/2026 9:15 AM
        Reply  Reply all  Forward
        Hi,
        Can you approve the pilot budget in the portal
        before Thursday noon?
        Thanks,
        Marta
        """;

    private const string JiraTicket = """
        KITE-482
        Export fails for large workspaces
        Assign to me
        Description
        When a workspace has more than 5,000 items the export
        times out after 30 seconds.
        Comment

        Lena Ortiz  Yesterday 4:05 PM
        Can you look at this before the release?
        """;

    private const string Garbage = """
        |l ~~ :: ;;
        © 3
        _ - _ ~ ||| ®
        """;

    [Fact]
    public void Teams_chat_finds_sender_drops_chrome_and_joins_wraps()
    {
        var draft = ScreenText.Clean(TeamsChat)!;

        Assert.Equal("Priya Nandakumar", draft.From);
        Assert.Null(draft.FromAddress);
        Assert.Equal(
            "Priya Nandakumar (10:42 AM): Hey! Could you send the updated rollout checklist to the Fernhill team by Friday?\n\n" +
            "Me (10:44 AM): Sure, will do\n\nTomas Becker (10:46 AM): Also please add the up-dated contact list",
            draft.Body);
    }

    [Fact]
    public void Outlook_pane_takes_from_line_and_address_and_drops_headers()
    {
        var draft = ScreenText.Clean(OutlookPane)!;

        Assert.Equal(("Marta Oyelaran", "marta.oyelaran@example.test"), (draft.From, draft.FromAddress));
        Assert.Equal(
            "Budget sign-off for Q3 pilot\nWed 10/12/2026 9:15 AM\nHi,\nCan you approve the pilot budget in the portal before Thursday noon?\n" +
            "Thanks,\nMarta",
            draft.Body);
    }

    [Fact]
    public void Jira_ticket_keeps_ticket_text_and_commenter()
    {
        var draft = ScreenText.Clean(JiraTicket)!;

        Assert.Equal("Lena Ortiz", draft.From);
        Assert.DoesNotContain("Assign to me", draft.Body);
        Assert.DoesNotContain("Comment", draft.Body);
        Assert.StartsWith("KITE-482\nExport fails for large workspaces\nDescription\n", draft.Body);
        Assert.Contains("the export times out after 30 seconds.", draft.Body);
        Assert.EndsWith("Lena Ortiz (Yesterday 4:05 PM): Can you look at this before the release?", draft.Body);
    }

    [Fact]
    public void The_confirm_box_starts_with_wrapped_lines_joined_but_chat_messages_and_bullets_apart()
    {
        Assert.Equal("Send the venue shortlist to the events team",
            ScreenText.ForEditing("Send the venue\n\nshortlist\nto the events team"));
        Assert.Equal("Agenda (draft):\n- budget\n• venue", ScreenText.ForEditing("Agenda (draft):\n- budget\n• venue"));

        var chat = ScreenText.ForEditing(ScreenText.Clean(TeamsChat)!.Body);

        Assert.Equal(ScreenText.Clean(TeamsChat)!.Body, chat); // each message keeps its paragraph
        Assert.StartsWith("Can you book the room", ScreenCaptureMessageFactory.Subject(
            ScreenText.ForEditing("Me (10:42 AM): Sure, will do\n\nTomas Becker (10:46 AM): Can you book the room")));
    }

    [Theory]
    [InlineData(Garbage)]
    [InlineData("")]
    [InlineData("   \n  ")]
    public void Garbage_or_chrome_only_gives_null(string ocr) => Assert.Null(ScreenText.Clean(ocr));

    [Fact]
    public void Body_text_with_a_time_is_not_taken_for_a_sender()
    {
        var draft = ScreenText.Clean("Standup moved to 10:30\nplease update the invite")!;

        Assert.Equal(string.Empty, draft.From);
        Assert.Equal("Standup moved to 10:30 please update the invite", draft.Body);
    }

    [Theory]
    [InlineData("Could you send the report by\nFriday\nthanks", "Could you send the report by\nFriday thanks")]
    [InlineData("Please review the plan.\nDue Friday", "Please review the plan.\nDue Friday")]
    [InlineData("Budget update for the pilot\nDeadline 12/15", "Budget update for the pilot\nDeadline 12/15")]
    [InlineData("Invoice for the workshop\nTotal Cost 12.50", "Invoice for the workshop\nTotal Cost 12.50")]
    [InlineData("See the attached form\nPage 3", "See the attached form\nPage 3")]
    [InlineData("Due Friday\nplease", "Due Friday please")]
    public void Due_dates_and_numbers_stay_text_and_are_not_senders(string ocr, string body)
    {
        var draft = ScreenText.Clean(ocr)!;

        Assert.Equal(string.Empty, draft.From);
        Assert.Equal(body, draft.Body);
    }

    [Fact]
    public void Date_line_above_a_sender_is_kept()
    {
        var draft = ScreenText.Clean("12/09/2026\n\nNoor Halvorsen  9:30 AM\nCan you join the review?")!;

        Assert.Equal("Noor Halvorsen", draft.From);
        Assert.Equal("12/09/2026\n\nNoor Halvorsen (9:30 AM): Can you join the review?", draft.Body);
    }

    // Each case must keep its date, wherever it sits: first line, after a blank line, after a line that runs on,
    // and with JoinLines' column gap.
    [Theory]
    [InlineData("Due Friday 5:00 PM", "Friday 5:00 PM")]
    [InlineData("Deadline 12/15 17:00", "12/15 17:00")]
    [InlineData("Standup 10:30", "10:30")]
    [InlineData("Project Deadline 12/15", "12/15")]
    [InlineData("Team Lunch Friday", "Friday")]
    [InlineData("Due 12.10.2026", "12.10.2026")]
    [InlineData("Project Deadline  12/15 17:00", "12/15 17:00")]
    [InlineData("Due  Friday 5:00 PM", "Friday 5:00 PM")]
    public void Dates_survive_in_every_position(string line, string date)
    {
        string[] captures =
        [
            line + "\nplease confirm",
            "Thanks for the notes.\n\n" + line + "\nplease confirm",
            "Reminder for the team about the\n" + line + "\nplease confirm",
            line,
        ];
        foreach (var ocr in captures)
        {
            var draft = ScreenText.Clean(ocr);
            Assert.NotNull(draft);
            Assert.Equal(string.Empty, draft.From);
            Assert.Contains(date, draft.Body.Replace("  ", " "));
        }
    }

    // Round 4: strip only unambiguous chrome. Each must keep its date or text.
    [Theory]
    [InlineData("Meeting moved to\nMonday 3:00 PM\nplease update", "Meeting moved to\nMonday 3:00 PM please update", "")]
    [InlineData("Due 12.10.2026\nplease", "Due 12.10.2026 please", "")]
    [InlineData("Can we meet\nToday\nat noon", "Can we meet\nToday at noon", "")]
    [InlineData("Please reply\nby Friday", "Please reply by Friday", "")]
    [InlineData("Subject: Report due Friday\nHi team", "Report due Friday\nHi team", "")]
    [InlineData("New deadline:\nFriday 5:00 PM", "New deadline:\nFriday 5:00 PM", "")]
    [InlineData("Meeting moved to:\nMonday 3:00 PM\nplease update", "Meeting moved to:\nMonday 3:00 PM please update", "")]
    [InlineData("Let's meet.\nFriday 3:00 PM\nRoom 4", "Let's meet.\nFriday 3:00 PM\nRoom 4", "")]
    [InlineData("The review is now on\n\n12/15 17:00", "The review is now on\n\n12/15 17:00", "")]
    [InlineData("Today\nplease send the report", "Today please send the report", "")]
    [InlineData("Please look at this.\nReply today", "Please look at this.\nReply today", "")]
    [InlineData("Reply Today", "Reply Today", "")]
    [InlineData("Call at 3:00: bring the deck", "Call at 3:00: bring the deck", "")]
    [InlineData("10:30:00", "10:30:00", "")]
    [InlineData("10:42 AM\nReply\nLike", "10:42 AM", "")] // A bare clock with no header next to it stays.
    [InlineData("Subject: Budget review 12/15\nHi team", "Budget review 12/15\nHi team", "")]
    [InlineData("Send it.\n12/15\n\nAna Lima  10:42 AM\nok", "Send it.\n12/15\n\nAna Lima (10:42 AM): ok", "Ana Lima")]
    public void Only_unambiguous_chrome_is_stripped(string ocr, string body, string from)
    {
        var draft = ScreenText.Clean(ocr);

        Assert.NotNull(draft);
        Assert.Equal((from, body), (draft.From, draft.Body));
    }

    // Round 5: the adversarial captures. Each keeps its text exactly.
    [Theory]
    [InlineData("Can we talk\nat 5", "Can we talk at 5", "")]
    [InlineData("review is\non 15\nplease prep", "review is on 15 please prep", "")]
    [InlineData("send it\n5 30\nthanks", "send it\n5 30 thanks", "")]
    [InlineData("the deadline moved to Dec\n5", "the deadline moved to Dec\n5", "")]
    [InlineData("Hi,\nSend the signed form to Ana Lima <ana@x.example> at 3:00 PM\nThanks",
        "Hi,\nSend the signed form to Ana Lima <ana@x.example> at 3:00 PM\nThanks", "")]
    [InlineData("Can we do\n4:30 PM\nAna Lima <ana@x.example>", "Can we do\n4:30 PM", "Ana Lima")]
    [InlineData("Ana Lima  10:42 AM\n5:00 PM", "Ana Lima (10:42 AM): 5:00 PM", "Ana Lima")]
    [InlineData("Team Lunch  12:30\nbring cash", "Team Lunch (12:30): bring cash", "Team Lunch")]
    [InlineData("Design Review  14:00\nNoor to present", "Design Review (14:00): Noor to present", "Design Review")]
    [InlineData("Status:due:Friday 5pm", "Status:due:Friday 5pm", "")]
    [InlineData("Can you join? (no) worries if not", "Can you join? (no) worries if not", "")]
    [InlineData("Please finish it by end-\nof-day Thursday", "Please finish it by end-of-day Thursday", "")]
    [InlineData("Ana Lima  10:46 AM  Edited\nCan you check?", "Ana Lima (10:46 AM): Can you check?", "Ana Lima")]
    [InlineData("Send.", "Send.", "")]
    [InlineData("Ana Lima  10:42 AM\n10:42 AM\nCan you check?", "Ana Lima (10:42 AM): Can you check?", "Ana Lima")]
    public void Adversarial_captures_keep_their_text(string ocr, string body, string from)
    {
        var draft = ScreenText.Clean(ocr);

        Assert.NotNull(draft);
        Assert.Equal((from, body), (draft.From, draft.Body));
    }

    [Fact]
    public void Exact_chrome_lines_are_stripped()
    {
        var draft = ScreenText.Clean("Can you check the totals?\nSend\n(like) 2\n👍 2\nSee more…\nReply  Reply all  Forward")!;

        Assert.Equal("Can you check the totals?", draft.Body);
    }

    [Theory]
    [InlineData("Team Lunch  Friday 12:30\nbring cash", "Friday 12:30")] // From may be wrong; the date must stay.
    [InlineData("Sprint Review  3:00 PM", "3:00 PM")] // Header-only: the label keeps the time.
    [InlineData("Email Ana <ana@x.example> Friday 12/15", "Friday 12/15")] // A dated From line stays.
    public void Header_like_lines_never_lose_text(string ocr, string text)
    {
        var draft = ScreenText.Clean(ocr);

        Assert.NotNull(draft);
        Assert.Contains(text, draft.Body);
    }

    [Fact]
    public void Bare_clock_next_to_a_sender_is_chrome()
    {
        var draft = ScreenText.Clean("Ana Lima  10:42 AM\n10:42 AM\nCan you check the totals?")!;

        Assert.Equal(("Ana Lima", "Ana Lima (10:42 AM): Can you check the totals?"), (draft.From, draft.Body));
    }

    [Theory]
    [InlineData("Noor Halvorsen  12/09/2026\nCan you join?")] // no clock time
    [InlineData("Noor Halvorsen 9:30 AM\nCan you join?")] // no column gap
    [InlineData("Noor  9:30 AM\nCan you join?")] // one name word
    [InlineData("Can you join the review?\nNoor Halvorsen  9:30 AM")] // not after a blank line
    public void Sender_line_needs_boundary_two_words_clock_and_gap(string ocr)
    {
        var draft = ScreenText.Clean(ocr)!;

        Assert.Equal(string.Empty, draft.From);
        Assert.Contains("Noor", draft.Body);
    }

    [Fact]
    public void Text_with_letters_is_never_dropped()
    {
        Assert.NotNull(ScreenText.Clean("Due 12.10.2026\nplease"));
        Assert.NotNull(ScreenText.Clean("Q3 12/15 4500 EUR ok"));
    }

    [Fact]
    public void Multi_line_me_message_keeps_its_date_and_is_skipped_for_the_subject()
    {
        var draft = ScreenText.Clean(
            "You  10:44 AM\nSure, will do\nI'll send it Friday 3:00 PM\n\nLena Ortiz  10:50 AM\nCan you check the totals?")!;

        Assert.Equal("Lena Ortiz", draft.From);
        Assert.Equal("Me (10:44 AM): Sure, will do\nI'll send it Friday 3:00 PM\n\nLena Ortiz (10:50 AM): Can you check the totals?", draft.Body);
        Assert.Equal("Can you check the totals?", ScreenCaptureMessageFactory.Subject(draft.Body));
    }

    [Fact]
    public void Join_lines_orders_rows_and_marks_paragraph_gaps()
    {
        OcrLine[] lines =
        [
            new("10:42 AM", 300, 10, 14), // same row as the name, further right
            new("Priya Nandakumar", 20, 11, 14),
            new("second line", 20, 48, 14),
            new("Could you send it", 20, 30, 14),
            new("New paragraph", 20, 100, 14),
        ];

        Assert.Equal("Priya Nandakumar  10:42 AM\nCould you send it\nsecond line\n\nNew paragraph",
            ScreenText.JoinLines(lines));
    }

    [Fact]
    public void Message_is_a_screen_capture_with_sender_and_subject()
    {
        var draft = ScreenText.Clean(TeamsChat)!;
        var m = ScreenCaptureMessageFactory.Create(draft, draft.Body, Fx.Wed10am)!;

        Assert.Equal(SourceKind.ScreenCapture, m.Kind);
        Assert.StartsWith("screen-", m.SourceId);
        Assert.Equal(("Priya Nandakumar", Fx.Wed10am), (m.From, m.ReceivedAt));
        Assert.Equal("Could you send the updated rollout checklist to the Fernhill team by Friday?", m.Subject); // the leading "Hey!" is dropped
        Assert.Null(ScreenCaptureMessageFactory.Create(draft, "  ", Fx.Wed10am));
    }

    [Fact]
    public void Subject_skips_sender_label_and_is_cut_to_80()
    {
        Assert.Equal("Can you check this?", ScreenCaptureMessageFactory.Subject("Lena Ortiz: Can you check this?"));
        Assert.Equal("Can you check this?",
            ScreenCaptureMessageFactory.Subject("Me (10:44 AM): Sure\nlater\n\nLena Ortiz (10:50 AM): Can you check this?"));
        Assert.Equal("Can you check this?", ScreenCaptureMessageFactory.Subject("Me: Sure thing\n\nLena Ortiz: Can you check this?"));
        Assert.Equal("Can you check this?",
            ScreenCaptureMessageFactory.Subject("Me: Sure thing\nI will look at it later\n\nLena Ortiz: Can you check this?"));
        Assert.Equal("Only my note", ScreenCaptureMessageFactory.Subject("Me: Only my note"));
        var subject = ScreenCaptureMessageFactory.Subject(new string('a', 120));
        Assert.Equal(80, subject.Length);
        Assert.EndsWith("…", subject);
    }

    [Fact]
    public async Task Task_sink_creates_a_task_from_the_subject_and_sender()
    {
        using var store = TaskStore.InMemory();
        var service = new TaskService(store, new CoreOptions(), new FakeClock(Fx.Wed10am));
        var draft = ScreenText.Clean(OutlookPane)!;
        var m = ScreenCaptureMessageFactory.Create(draft, draft.Body, Fx.Wed10am)!;

        await new ScreenCaptureTaskSink(service).SaveAsync(m, CancellationToken.None);

        var task = Assert.Single(service.TriageQueue().Concat(service.RankActive().Select(r => r.Item)).DistinctBy(t => t.Id));
        Assert.Equal(("Budget sign-off for Q3 pilot", "Marta Oyelaran"), (task.Summary, task.Requester));
        Assert.Equal(SourceKind.ScreenCapture, task.SourceKind);
    }

    // Round 6 blanket rule: a line with a digit is never removed and its digits and words are never changed (apart
    // from a sender line, which becomes its label, and a bare clock repeating that sender's time).
    [Theory]
    [InlineData("Ana Lima  10:42 AM\nlet's say\n@ 5", "@ 5")]
    [InlineData("@5", "@5")]
    [InlineData("~ 3", "~ 3")]
    [InlineData("> 5", "> 5")]
    [InlineData(": 5", ": 5")]
    [InlineData("- 5", "- 5")]
    [InlineData("* 5", "* 5")]
    [InlineData("$ 50", "$ 50")]
    [InlineData("I can do  # 3", "I can do # 3")]
    [InlineData("Q4 plan  - 15", "Q4 plan - 15")]
    [InlineData("Mtg  → 5", "Mtg → 5")]
    [InlineData("shift start\n@ 9\nshift end\n@ 17", "@ 9")]
    [InlineData("shift start\n@ 9\nshift end\n@ 17", "@ 17")]
    [InlineData("From: 3 to 5 I'm in meetings\nok", "From: 3 to 5 I'm in meetings")]
    [InlineData("From: 2pm onwards I'm free", "From: 2pm onwards I'm free")]
    [InlineData("From: Ana Lima, meet 5pm\nok", "From: Ana Lima, meet 5pm")]
    [InlineData("Hi Sam\nTo: 5pm works for me\nthanks", "To: 5pm works for me")]
    [InlineData("Hi Sam\nCc: me on the 4pm note\nthanks", "Cc: me on the 4pm note")]
    [InlineData("free 9am-\nnoon", "9am-noon")]
    [InlineData("out Tues-\nthurs", "Tues-thurs")]
    [InlineData("send report :tomorrow: please", "send report :tomorrow: please")]
    [InlineData("standup at\n:nine: 30", ":nine: 30")]
    public void Lines_with_a_digit_keep_their_numbers_and_words(string ocr, string kept)
    {
        var draft = ScreenText.Clean(ocr);
        Assert.NotNull(draft);
        Assert.Contains(kept, draft!.Body);
    }

    [Fact]
    public void Number_after_ascii_punctuation_under_a_sender_stays()
    {
        var draft = ScreenText.Clean("Ana Lima  10:42 AM\nlet's say\n@ 5")!;
        Assert.Equal("Ana Lima (10:42 AM): let's say\n@ 5", draft.Body);
    }

    [Theory]
    [InlineData("Can you check the deck?\n👍 3", "Can you check the deck?")]
    [InlineData("Can you check the deck?\n👍 3  ❤️ 1", "Can you check the deck?")]
    [InlineData("Can you check the deck? :thumbsup:", "Can you check the deck?")]
    public void Emoji_reactions_and_known_codes_are_still_stripped(string ocr, string body) =>
        Assert.Equal(body, ScreenText.Clean(ocr)!.Body);

    [Theory]
    [InlineData("From: 3 to 5 I'm in meetings\nok")]
    [InlineData("From: 2pm onwards I'm free")]
    [InlineData("From: Ana Lima, meet 5pm\nok")]
    public void From_line_with_a_digit_is_not_a_sender(string ocr) => Assert.Equal("", ScreenText.Clean(ocr)!.From);

    [Fact]
    public void Name_shaped_recipient_lines_are_still_headers()
    {
        var draft = ScreenText.Clean("From: Ana Lima <ana.lima@example.com>\nTo: Sam Park; Noor Halvorsen\nCc: lee@example.com\nPlease send the deck")!;
        Assert.Equal(("Ana Lima", "ana.lima@example.com", "Please send the deck"), (draft.From, draft.FromAddress, draft.Body));
    }

    // EOW, ASAP, noon and midday are deadline words like EOD: a line with one is never a sender header.
    [Theory]
    [InlineData("Send It ASAP  10:42", "Send It ASAP 10:42")]
    [InlineData("Budget Eow  16:00", "Budget Eow 16:00")]
    [InlineData("Lunch Noon  12:30", "Lunch Noon 12:30")]
    [InlineData("Review Midday  12:00", "Review Midday 12:00")]
    public void New_deadline_words_keep_the_line(string line, string body)
    {
        foreach (var ocr in new[] { line, "Thanks for the notes.\n\n" + line })
        {
            var draft = ScreenText.Clean(ocr)!;
            Assert.Equal("", draft.From);
            Assert.EndsWith(body, draft.Body);
        }
    }

    [Theory]
    [InlineData("Can we talk first-\nthing tomorrow?", "Can we talk first-thing tomorrow?")]
    [InlineData("Waiting on the sign-\noff from legal", "Waiting on the sign-off from legal")]
    [InlineData("Is this done in-\nhouse or outsourced", "Is this done in-house or outsourced")]
    [InlineData("Who is on-\ncall this week", "Who is on-call this week")]
    [InlineData("Please send the e-\nmail draft", "Please send the e-mail draft")]   // one letter
    [InlineData("Add it to the to-\ndo list", "Add it to the to-do list")]           // two letters
    [InlineData("Share the pre-\nread first", "Share the pre-read first")]           // three letters
    [InlineData("Book it first-\nthing at 9:00", "Book it first-thing at 9:00")]
    public void Hyphen_at_a_wrap_is_kept(string ocr, string body) => Assert.Equal(body, ScreenText.Clean(ocr)!.Body);

    [Theory]
    [InlineData("Can you send it tomor-\nrow morning", "Can you send it tomorrow morning")]
    [InlineData("Let's meet Wednes-\nday at the office", "Let's meet Wednesday at the office")]
    [InlineData("The report is due Decem-\nber 15", "The report is due December 15")]
    [InlineData("Free this after-\nnoon?", "Free this afternoon?")]
    [InlineData("It moved (Wednes-\nday) again", "It moved (Wednesday) again")]
    [InlineData("Not before the (dead-\nline, sorry", "Not before the (deadline, sorry")]
    public void Hyphen_that_split_a_day_month_or_time_word_is_dropped(string ocr, string body) =>
        Assert.Equal(body, ScreenText.Clean(ocr)!.Body);

    [Fact]
    public void Hyphenated_ordinary_word_keeps_its_hyphen_as_an_accepted_trade_off() =>
        Assert.Equal("Please sign the docu-ment today", ScreenText.Clean("Please sign the docu-\nment today")!.Body);

    // A deadline word inside an address or <…> isn't a deadline word: the header is still a header.
    [Theory]
    [InlineData("From: Ana Lima <asap@example.com>\nPlease send the deck", "Ana Lima", "asap@example.com")]
    [InlineData("From: noon.desk@example.com\nPlease send the deck", "noon.desk@example.com", "noon.desk@example.com")]
    [InlineData("Ana Lima <ana@noon.example.com>\nPlease send the deck", "Ana Lima", "ana@noon.example.com")]
    public void Deadline_word_inside_an_address_does_not_protect_a_header(string ocr, string from, string address)
    {
        var draft = ScreenText.Clean(ocr)!;
        Assert.Equal((from, address, "Please send the deck"), (draft.From, draft.FromAddress, draft.Body));
    }

    [Theory]
    [InlineData("Send It ASAP.  10:42")]
    [InlineData("Ana Lima <ana@example.com> by noon")]
    public void Deadline_word_next_to_an_address_or_full_stop_still_protects(string line) =>
        Assert.Equal((line.Replace("  ", " "), ""), (ScreenText.Clean(line)!.Body, ScreenText.Clean(line)!.From));

    [Fact]
    public void Subject_skips_a_label_with_no_message_text()
    {
        Assert.Equal("send the deck", ScreenCaptureMessageFactory.Subject("Ana Lima (10:42 AM):\n- send the deck"));
    }
}
