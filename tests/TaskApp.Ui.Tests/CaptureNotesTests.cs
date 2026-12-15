using TaskApp.Core;
using TaskApp.Ui.Meetings;
using TaskApp.Ui.Now;
using TaskApp.Ui.Rituals;

namespace TaskApp.Ui.Tests;

public class CaptureNotesTests : IDisposable
{
    private readonly Harness _h = new();
    public void Dispose() => _h.Dispose();

    private async Task<TaskItem> Save(SourceMessage message, CaptureOrigin origin)
    {
        await new TaskCaptureSink(_h.Core).SaveAsync(message, origin, CancellationToken.None);
        return _h.Service.TriageQueue().Single(t => t.SourceIds.Contains(message.SourceId));
    }

    [Fact]
    public async Task A_pasted_message_becomes_its_ask_not_its_greeting()
    {
        const string text = "Hi Alex,\n\nCan you send the Q3 numbers by Friday?";
        var task = await Save(CaptureMessageFactory.Create(text, CaptureOrigin.Other, Harness.Wed10am)!, CaptureOrigin.Other);

        Assert.Equal("Can you send the Q3 numbers by Friday?", task.Summary);
        Assert.Equal(text, task.Notes);
        Assert.Equal("Me", task.Requester); // no sender in the text
        Assert.Null(task.DueAt);
    }

    [Fact]
    public async Task A_pasted_mail_with_a_from_line_uses_the_sender_and_typed_text_stays_mine()
    {
        const string text = "From: Sam Rivers <sam@example.test>\nSubject: Q3 numbers\n\nHi Alex,\n\nCan you send the Q3 numbers by Friday?";
        var pasted = await Save(CaptureMessageFactory.Create(text, CaptureOrigin.Email, Harness.Wed10am)!, CaptureOrigin.Email);
        Assert.Equal("Sam Rivers", pasted.Requester);
        Assert.Equal("Can you send the Q3 numbers by Friday?", pasted.Summary);
        Assert.Equal(text, pasted.Notes);

        const string chat = "Ana Lima\t10:42 AM\nCan you send the deck?";
        var fromChat = await Save(CaptureMessageFactory.Create(chat, CaptureOrigin.Teams, Harness.Wed10am)!, CaptureOrigin.Teams);
        Assert.Equal("Can you send the deck?", fromChat.Summary);
        Assert.Equal("Ana Lima", fromChat.Requester);
        Assert.Equal(chat, fromChat.Notes);

        var typed = await Save(CaptureMessageFactory.Create(text, CaptureOrigin.Typed, Harness.Wed10am)!, CaptureOrigin.Typed);
        Assert.Equal("Me", typed.Requester);
    }

    [Fact]
    public void A_pasted_sender_is_never_the_owner_or_a_title()
    {
        static SourceMessage Pasted(string text) => CaptureMessageFactory.Create(text, CaptureOrigin.Other, Harness.Wed10am)!;
        var own = Pasted("From: Alex Moreau <alex@example.test>\nSubject: Numbers\n\nSending these on.");
        Assert.Equal("Me", TaskCaptureSink.ToAsk(own, ["Alex Moreau", "Alex"]).Requester);
        Assert.Equal("Alex Moreau", TaskCaptureSink.ToAsk(own).Requester);
        var lastFirst = Pasted("From: Moreau, Alex <alex@example.test>\nSubject: Numbers\n\nSending these on.");
        Assert.Equal("Me", TaskCaptureSink.ToAsk(lastFirst, ["Alex Moreau"]).Requester);
        Assert.Equal("Me", TaskCaptureSink.ToAsk(own, ["Moreau, Alex"]).Requester);
        Assert.Equal("Me", TaskCaptureSink.ToAsk(Pasted("Budget Review  10:30 AM\nBring the forecast")).Requester);
    }

    [Fact]
    public async Task Two_things_added_at_one_meeting_prompt_are_two_tasks()
    {
        var meeting = new MeetingEnded("meeting-9", "Budget review", Harness.Wed10am);
        var a = await Save(MeetingCaptureFactory.Create("Book the follow-up", meeting, Harness.Wed10am)!, CaptureOrigin.Typed);
        var b = await Save(MeetingCaptureFactory.Create("Send Priya the minutes", meeting, Harness.Wed10am)!, CaptureOrigin.Typed);

        Assert.NotEqual(a.Id, b.Id);
        Assert.Equal("Send Priya the minutes", b.Summary);
        Assert.Equal("Send Priya the minutes\n\nFrom meeting: Budget review", b.Notes);
        Assert.Equal(2, _h.Service.TriageQueue().Count);
    }

    [Fact]
    public async Task A_meeting_capture_keeps_the_meeting_in_its_note()
    {
        var meeting = new MeetingEnded("meeting-7", "Budget review", Harness.Wed10am);
        var task = await Save(MeetingCaptureFactory.Create("Hi all\nBook the follow-up", meeting, Harness.Wed10am)!, CaptureOrigin.Typed);

        Assert.Equal("Book the follow-up", task.Summary);
        Assert.Equal("Hi all\nBook the follow-up\n\nFrom meeting: Budget review", task.Notes);
        Assert.Equal("Me", task.Requester);
    }

    [Fact]
    public async Task The_now_card_offers_the_note_closed_and_closes_it_for_the_next_task()
    {
        var first = _h.Add("Send the Q3 numbers", due: Harness.Wed10am.AddHours(2));
        _h.Service.SetNotes(first.Id, "Hi Alex,\n\nCan you send the Q3 numbers by Friday?");
        var second = _h.Add("Review the checklist", due: Harness.Wed10am.AddDays(1));
        _h.Service.SetNotes(second.Id, "The onboarding one");
        _h.Add("No note here", due: Harness.Wed10am.AddDays(30));
        var vm = new NowViewModel(_h.Core, _h.Clock);
        await vm.RefreshAsync();

        Assert.True(vm.HasNote);
        Assert.False(vm.NoteShown);
        Assert.Equal("Show note", vm.NoteToggleText);
        Assert.Equal(NowKey.Note, vm.MapKey('o', windowActive: true, textHasFocus: false));

        vm.NoteShown = true;
        Assert.True(vm.NoteShown);
        Assert.Equal("Hide note", vm.NoteToggleText);
        Assert.Equal("Hi Alex,\n\nCan you send the Q3 numbers by Friday?", vm.Note);

        await vm.DoneCommand.ExecuteAsync();
        Assert.Equal("Review the checklist", vm.Summary);
        Assert.True(vm.HasNote);
        Assert.False(vm.NoteShown); // a new task starts closed

        await vm.DoneCommand.ExecuteAsync();
        Assert.Equal("No note here", vm.Summary);
        Assert.False(vm.HasNote);
        Assert.Equal(NowKey.None, vm.MapKey('o', windowActive: true, textHasFocus: false));
        vm.NoteShown = true; // nothing to show
        Assert.False(vm.NoteShown);
    }

    [Fact]
    public async Task The_note_closes_when_a_focus_starts_or_ends_and_is_capped()
    {
        var t = _h.Add("Send the Q3 numbers");
        _h.Service.SetNotes(t.Id, new string('x', CaptureText.NotesLength + 500));
        var vm = new NowViewModel(_h.Core, _h.Clock);
        await vm.RefreshAsync();
        Assert.Equal(CaptureText.NotesLength, vm.Note!.Length);
        Assert.EndsWith(CaptureText.CutMarker, vm.Note);

        vm.NoteShown = true;
        await vm.StartFocusCommand.ExecuteAsync();
        Assert.False(vm.HasNote);
        await vm.StopFocusCommand.ExecuteAsync();
        Assert.True(vm.HasNote);
        Assert.False(vm.NoteShown);
    }

    [Theory]
    [InlineData(22.25)] // Thursday 08:15, before the morning hour
    [InlineData(13.5)]  // Wednesday 23:30
    public async Task Triage_snooze_till_tomorrow_never_comes_back_the_same_day(double hoursOn)
    {
        _h.Clock.Advance(TimeSpan.FromHours(hoursOn));
        var item = _h.Add("Sort me", TaskState.New);
        var today = DateOnly.FromDateTime(_h.Clock.GetUtcNow().ToOffset(Harness.Wed10am.Offset).DateTime);
        var vm = new TriageViewModel(_h.Core);
        await vm.StartAsync();

        await vm.SnoozeCommand.ExecuteAsync();

        var until = _h.Service.Get(item.Id)!.SnoozedUntil!.Value.ToOffset(Harness.Wed10am.Offset);
        Assert.Equal(today.AddDays(1), DateOnly.FromDateTime(until.DateTime));
        Assert.Equal(9, until.Hour);
    }

    [Fact]
    public async Task End_of_day_undo_expires_after_the_window()
    {
        var a = _h.Add("Send the staffing numbers");
        var vm = new EndOfDayViewModel(_h.Core, _h.Clock);
        await vm.LoadAsync();
        await vm.CarryOverCommand.ExecuteAsync();
        Assert.True(vm.CanUndo);

        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        vm.ExpireUndo(); // the view's timer, still inside the window: nothing changes
        Assert.True(vm.CanUndo);
        Assert.Empty(raised);

        _h.Clock.Advance(EndOfDayViewModel.UndoWindow + TimeSpan.FromSeconds(1));
        vm.ExpireUndo();
        Assert.Contains(nameof(EndOfDayViewModel.CanUndo), raised); // the Undo link is told to go away
        Assert.False(vm.CanUndo);
        Assert.False(vm.UndoCommand.CanExecute(null));
        _h.Clock.Advance(-EndOfDayViewModel.UndoWindow); // the snapshot is gone, not just hidden
        Assert.False(vm.CanUndo);
        await vm.UndoCommand.ExecuteAsync();
        Assert.Equal(TaskState.Snoozed, _h.Service.Get(a.Id)!.State);
    }

    [Fact]
    public async Task End_of_day_undo_left_open_overnight_reopens_nothing()
    {
        _h.Clock.Advance(TimeSpan.FromHours(13.9)); // 23:54
        var a = _h.Add("Send the staffing numbers");
        var vm = new EndOfDayViewModel(_h.Core, _h.Clock);
        await vm.LoadAsync();
        await vm.CarryOverCommand.ExecuteAsync();

        _h.Clock.Advance(TimeSpan.FromMinutes(8)); // 00:02 the next day, inside the window
        Assert.False(vm.CanUndo);

        _h.Clock.Advance(TimeSpan.FromHours(9)); // the task woke and was finished
        _h.Service.Done(_h.Service.Now().Top!.Item.Id);
        await vm.UndoCommand.ExecuteAsync();
        Assert.Equal(TaskState.Done, _h.Service.Get(a.Id)!.State);
    }

    [Fact]
    public async Task End_of_day_undo_in_time_skips_a_task_finished_since()
    {
        var a = _h.Add("Send the staffing numbers");
        var b = _h.Add("Review the checklist");
        var vm = new EndOfDayViewModel(_h.Core, _h.Clock);
        await vm.LoadAsync();
        await vm.CarryOverCommand.ExecuteAsync();
        _h.Service.Done(b.Id);

        await vm.UndoCommand.ExecuteAsync();

        Assert.Equal(TaskState.Active, _h.Service.Get(a.Id)!.State);
        Assert.Equal(TaskState.Done, _h.Service.Get(b.Id)!.State);
        Assert.False(vm.CanUndo);
    }
}
