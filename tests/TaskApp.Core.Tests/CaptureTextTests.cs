using TaskApp.Core;
using TaskApp.Core.ScreenCapture;

namespace TaskApp.Core.Tests;

public class CaptureTextTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am);
    private readonly TaskService _svc;

    public CaptureTextTests() => _svc = new TaskService(_store, new CoreOptions(), _clock);
    public void Dispose() => _store.Dispose();

    private static SourceMessage Capture(string body, SourceKind kind = SourceKind.ManualCapture, string? conversation = null) =>
        Fx.Msg(from: "", conversation: conversation, subject: CaptureText.Summary(body), kind: kind) with { Body = body };

    [Theory]
    [InlineData("Hi Alex,")]
    [InlineData("Hello,")]
    [InlineData("Hey team")]
    [InlineData("Good morning")]
    [InlineData("good afternoon all!")]
    [InlineData("Dear Ms Okafor-Lind,")]
    [InlineData("  Hi  ")]
    [InlineData("Hi Alex 👋")]
    [InlineData("Hey, Alex")]
    [InlineData("Morning!")]
    [InlineData("Hallo Alex,")]
    [InlineData("Hola Ana!")]
    [InlineData("Bonjour Luc,")]
    [InlineData("Hi there")]
    [InlineData("Hi Alex, 👋")]
    [InlineData("Morning")]
    [InlineData("Morning Alex,")]
    [InlineData("Thanks!")]
    [InlineData("Thank you,")]
    [InlineData("FYI")]
    public void A_line_that_only_greets_is_a_greeting(string line) => Assert.True(CaptureText.IsGreeting(line));

    [Theory]
    [InlineData("Hi Alex, can you send the numbers?")]
    [InlineData("Hi Sam call me")]
    [InlineData("Morning standup notes")]
    [InlineData("Highlight the risks in the deck")]
    [InlineData("Hello world demo needs a fix before Friday")]
    [InlineData("Send the deck")]
    [InlineData("Hey call Sam today.")]
    [InlineData("Hi send report.")]
    [InlineData("Hey call Sam")]
    [InlineData("Morning Standup")]
    [InlineData("Evening: call the landlord")]
    [InlineData("FYI the server is down")]
    [InlineData("Thanks for the deck, one fix needed")]
    public void A_line_with_an_ask_is_not_a_greeting(string line) => Assert.False(CaptureText.IsGreeting(line));

    [Fact]
    public void Summary_is_the_first_line_that_says_something()
    {
        Assert.Equal("Can you send the Q3 numbers by Friday?",
            CaptureText.Summary("Hi Alex,\r\n\r\nCan you send the Q3 numbers by Friday?\r\nThanks"));
        Assert.Equal("Book the room", CaptureText.Summary("\n\n  Book the room  \nfor Thursday"));
        Assert.Equal("Hi Alex,", CaptureText.Summary("Hi Alex,\n\nHello")); // only greetings: keep the first line
        Assert.Equal("Hey call Sam today.", CaptureText.Summary("Hey call Sam today.\nHe is waiting on numbers"));
        Assert.Equal("Can you send X", CaptureText.Summary("Hi Alex, can you send X"));
        Assert.Equal("Send the deck", CaptureText.Summary("- Send the deck\n- Book the room"));
        Assert.Equal("call Sam", CaptureText.Summary("- [ ] call Sam"));
        Assert.Equal("call Sam", CaptureText.Summary("* [x] call Sam"));
        // Numbers are never bullets: a day number stays.
        Assert.Equal("15. Dec send report", CaptureText.Summary("15. Dec send report"));
        Assert.Equal("1. Send the deck", CaptureText.Summary("1. Send the deck"));
        Assert.Equal("Send the deck", CaptureText.Summary("Thanks!\nSend the deck"));
        Assert.Equal("The numbers are attached", CaptureText.Summary("FYI\nThe numbers are attached"));
        Assert.Equal("Evening: call the landlord", CaptureText.Summary("Evening: call the landlord"));
        Assert.Equal("Morning Standup", CaptureText.Summary("Morning Standup\nnotes below"));
        Assert.Equal("Can you send X", CaptureText.Summary("Morning Alex, can you send X"));
        // Only a greeting in the whole capture: the line stays as written.
        Assert.Equal("Hey, Alex", CaptureText.Summary("Hey, Alex"));
        Assert.Equal("Hi Alex, 👋", CaptureText.Summary("Hi Alex, 👋"));
        Assert.Equal("Q3 numbers", CaptureText.Summary("RE: FW: Q3 numbers"));
        Assert.Equal("Book the room", CaptureText.Summary("• Hi all\n• Book the room"));
        Assert.Equal(string.Empty, CaptureText.Summary("  \n "));
        var cut = CaptureText.Summary("Hey team\n" + new string('x', 200));
        Assert.Equal(CaptureText.SummaryLength, cut.Length);
        Assert.EndsWith("…", cut);
        // 78 letters then an emoji across the cut: the pair is dropped whole.
        var emoji = CaptureText.Summary(new string('x', 78) + "😀😀");
        Assert.Equal(new string('x', 78) + "…", emoji);
    }

    [Fact]
    public void A_pasted_mail_or_chat_is_titled_by_its_ask_not_its_headers()
    {
        Assert.Equal("Can you send the Q3 numbers by Friday?", CaptureText.PastedSummary(
            "From: Sam Rivers <sam@example.test>\nSent: Wednesday 10 December 2025 09:12\nTo: Alex Moreau\nSubject: Q3 numbers\n\nHi Alex,\n\nCan you send the Q3 numbers by Friday?"));
        Assert.Equal("Can you send the deck?", CaptureText.PastedSummary("Ana Lima  10:42 AM\nCan you send the deck?"));
        Assert.Equal("Can you send the deck?", CaptureText.PastedSummary("Ana Lima\t10:42 AM\nCan you send the deck?"));
        Assert.Equal("Q3 numbers", CaptureText.PastedSummary("FW: Q3 numbers"));
        Assert.Equal("Q3 numbers", CaptureText.PastedSummary("From: Sam Rivers <sam@example.test>\nSubject: RE: Q3 numbers\n\nHi Alex,"));
        Assert.Equal("Can you send X", CaptureText.PastedSummary("Hi Alex, can you send X\nthanks"));
        Assert.Equal("Book the room", CaptureText.PastedSummary("Book the room"));
    }

    [Fact]
    public void Notes_are_the_whole_text_unless_it_is_only_the_summary()
    {
        Assert.Null(CaptureText.Notes(" Book the room ", "Book the room"));
        Assert.Equal("Book the room\nfor Thursday", CaptureText.Notes("Book the room\r\nfor Thursday ", "Book the room"));
        Assert.Null(CaptureText.Notes("- [ ] call Sam", CaptureText.Summary("- [ ] call Sam"))); // one bulleted line
        Assert.Null(CaptureText.Notes("• Book the room", "Book the room"));
        var longLine = new string('x', 200);
        Assert.Equal(longLine, CaptureText.Notes(longLine, CaptureText.Summary(longLine)));
        // Capped like an Outlook body, with a marker, and never through a surrogate pair.
        var big = new string('x', CaptureText.NotesLength - CaptureText.CutMarker.Length - 1) + "😀" + new string('y', 50);
        var capped = CaptureText.Notes(big, "x")!;
        Assert.True(capped.Length <= CaptureText.NotesLength);
        Assert.EndsWith("x" + CaptureText.CutMarker, capped);
    }

    [Fact]
    public void A_capture_keeps_its_whole_text_as_the_note()
    {
        var m = Capture("Hi Alex,\n\nCan you send the Q3 numbers by Friday?");
        var task = _svc.Ingest(m, new ExtractedAsk(m.SourceId, true, m.Subject, "Me", null, Effort.Unknown, 1)).Task!;

        Assert.Equal("Can you send the Q3 numbers by Friday?", task.Summary);
        Assert.Equal("Hi Alex,\n\nCan you send the Q3 numbers by Friday?", task.Notes);
        Assert.Equal(task.Notes, _store.Get(task.Id)!.Notes);
    }

    [Fact]
    public void A_copilot_item_is_stored_as_a_capture_with_its_kind_and_note()
    {
        var m = Capture("Send the Q3 numbers\n\nSam asked in Teams on Tuesday", SourceKind.Copilot);
        var task = _svc.Ingest(m, new ExtractedAsk(m.SourceId, true, "Send the Q3 numbers", "Sam Rivers", null, Effort.Unknown, 1)).Task!;

        var back = _store.Get(task.Id)!;
        Assert.Equal(SourceKind.Copilot, back.SourceKind);
        Assert.Equal("Send the Q3 numbers\n\nSam asked in Teams on Tuesday", back.Notes);
        Assert.Equal(task.Id, _store.FindBySourceId(m.SourceId)!.Id);
    }

    [Fact]
    public void A_one_line_capture_and_a_mail_get_no_note()
    {
        var one = Capture("Book the room");
        Assert.Null(_svc.Ingest(one, Fx.Ask(one, summary: "Book the room")).Task!.Notes);
        var mail = Fx.Msg();
        Assert.Null(_svc.Ingest(mail, Fx.Ask(mail)).Task!.Notes);
    }

    [Fact]
    public void Two_actions_from_one_meeting_are_two_tasks()
    {
        var first = Capture("Book the follow-up\n\nFrom meeting: Budget review", SourceKind.Meeting, "meeting-1");
        var second = Capture("Send Priya the minutes\n\nFrom meeting: Budget review", SourceKind.Meeting, "meeting-1");
        _svc.Ingest(first, Fx.Ask(first, summary: first.Subject));
        var third = Capture("Chase the invoice\n\nFrom meeting: Budget review", SourceKind.Meeting, "meeting-1");
        var added = _svc.Ingest(second, Fx.Ask(second, summary: second.Subject));
        _svc.NotMine(added.Task!.Id); // "not mine" on one action doesn't swallow the next from that meeting

        Assert.Equal(IngestOutcome.Created, added.Outcome);
        Assert.Equal(IngestOutcome.Created, _svc.Ingest(third, Fx.Ask(third, summary: third.Subject)).Outcome);
        Assert.Equal(["Book the follow-up", "Chase the invoice"], _svc.TriageQueue().Select(t => t.Summary).Order());
        Assert.Equal("Send Priya the minutes\n\nFrom meeting: Budget review", added.Task.Notes);
        Assert.True(_svc.HasMeetingTask("meeting-1"));
    }

    [Fact]
    public void A_screen_capture_skips_the_greeting_and_keeps_sender_and_text()
    {
        var draft = new ScreenTextDraft("Sam Rivers", null, "Hi Alex,\n\nCan you send the Q3 numbers by Friday?");
        var m = ScreenCaptureMessageFactory.Create(draft, draft.Body, Fx.Wed10am)!;
        Assert.Equal("Can you send the Q3 numbers by Friday?", m.Subject);
        Assert.Equal("Can you send the Q3 numbers by Friday?",
            ScreenCaptureMessageFactory.Subject("Sam Rivers (10:42 AM): Hi Alex,\nCan you send the Q3 numbers by Friday?"));
        Assert.Equal("Hi Alex,", ScreenCaptureMessageFactory.Subject("Hi Alex,"));

        var task = _svc.Ingest(m, ScreenCaptureTaskSink.ToAsk(m)).Task!;
        Assert.Equal("Sam Rivers", task.Requester);
        Assert.Equal(draft.Body, task.Notes);

        // One line: the note is the context line only, not the title again.
        var one = ScreenCaptureMessageFactory.Create(new ScreenTextDraft("", null, "Send the numbers"), "Send the numbers",
            Fx.Wed10am, new ScreenSource("Teams", "Project sync"))!;
        Assert.Equal("[Screen: Teams · Project sync]", _svc.Ingest(one, ScreenCaptureTaskSink.ToAsk(one)).Task!.Notes);
        var bare = ScreenCaptureMessageFactory.Create(new ScreenTextDraft("", null, "Send the numbers"), "Send the numbers", Fx.Wed10am)!;
        Assert.Null(_svc.Ingest(bare, ScreenCaptureTaskSink.ToAsk(bare)).Task!.Notes);
    }

    [Theory]
    [InlineData(8, 15)]   // before the morning hour: NextMorning() is still today
    [InlineData(23, 30)]
    public void Snooze_till_tomorrow_is_always_the_next_calendar_day(int hour, int minute)
    {
        _clock.Set(new DateTimeOffset(2025, 12, 10, hour, minute, 0, TimeSpan.Zero));
        var t = _store.Get(Fx.Task(state: TaskState.New).Id) ?? Fx.Task(state: TaskState.New);
        _store.Save(t);

        var snoozed = _svc.SnoozeUntilTomorrowMorning(t.Id);

        Assert.Equal(new DateTimeOffset(2025, 12, 11, 9, 0, 0, TimeSpan.Zero), snoozed.SnoozedUntil);
        Assert.Equal(TaskState.Snoozed, snoozed.State);
    }

    [Fact]
    public void End_of_day_after_midnight_still_carries_over_to_this_morning()
    {
        _clock.Set(new DateTimeOffset(2025, 12, 11, 0, 30, 0, TimeSpan.Zero));
        _store.Save(Fx.Task());
        _svc.CarryOverToTomorrow();
        Assert.Equal(new DateTimeOffset(2025, 12, 11, 9, 0, 0, TimeSpan.Zero), _svc.NextMorning());
        Assert.Single(_svc.CarriedOverToMorning());
    }

    [Fact]
    public void Undoing_a_carry_over_leaves_tasks_that_changed_since()
    {
        var kept = Fx.Task("Still carried");
        var done = Fx.Task("Done since");
        var moved = Fx.Task("Snoozed elsewhere");
        foreach (var t in new[] { kept, done, moved }) _store.Save(t);
        _clock.Set(Fx.Wed10am.AddHours(8));
        var before = _svc.CarryOverToTomorrow();
        _svc.Done(done.Id);
        _svc.Snooze(moved.Id, Fx.Wed10am.AddDays(3));

        Assert.Equal(1, _svc.UndoCarryOver(before));

        Assert.Equal(TaskState.Active, _svc.Get(kept.Id)!.State);
        Assert.Equal(TaskState.Done, _svc.Get(done.Id)!.State);
        Assert.Equal(TaskState.Snoozed, _svc.Get(moved.Id)!.State);
        Assert.Equal(Fx.Wed10am.AddDays(3), _svc.Get(moved.Id)!.SnoozedUntil);

        // Next morning the carried task has woken: a stale snapshot restores nothing.
        _svc.CarryOverToTomorrow();
        _clock.Set(Fx.Wed10am.AddDays(1));
        _svc.Done(_svc.Now().Top!.Item.Id);
        Assert.Equal(0, _svc.UndoCarryOver(before));
        Assert.Equal(TaskState.Done, _svc.Get(kept.Id)!.State);
    }
}
