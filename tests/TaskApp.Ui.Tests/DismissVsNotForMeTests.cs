using TaskApp.Core;
using TaskApp.Ui.Now;
using TaskApp.Ui.Rituals;

namespace TaskApp.Ui.Tests;

public sealed class DismissVsNotForMeTests : IDisposable
{
    private readonly Harness _h = new();
    private int _mail;

    private IngestResult IngestMail(string summary, string conversationId)
    {
        var id = $"m-{++_mail}";
        var mail = new SourceMessage(id, SourceKind.Email, "Sam Rivers", "sam.rivers@example.test", ["me@example.test"], [],
            summary, "Could you handle this?", _h.Clock.GetUtcNow(), conversationId);
        return _h.Service.Ingest(mail, new ExtractedAsk(id, true, summary, "Sam Rivers", null, Effort.Medium, 0.9));
    }

    [Fact]
    public async Task Triage_dismiss_drops_without_muting_conversation_and_supports_undo()
    {
        var task = IngestMail("Send Q4 numbers", "conv-triage-dismiss").Task!;
        var vm = new TriageViewModel(_h.Core, _h.Clock);
        await vm.StartAsync();

        await vm.DismissCommand.ExecuteAsync();

        var dropped = _h.Service.Get(task.Id)!;
        Assert.Equal((TaskState.Dropped, false), (dropped.State, dropped.NotMine));
        Assert.True(vm.CanUndo);

        _h.Clock.Advance(TimeSpan.FromMinutes(10));
        var followUp = IngestMail("Follow-up ask on same thread", "conv-triage-dismiss");
        Assert.Equal(IngestOutcome.Created, followUp.Outcome);

        await vm.UndoCommand.ExecuteAsync();
        var restored = _h.Service.Get(task.Id)!;
        Assert.Equal((TaskState.New, false, (DateTimeOffset?)null), (restored.State, restored.NotMine, restored.ClosedAt));
        Assert.Equal("Send Q4 numbers", vm.Summary);
    }

    [Fact]
    public async Task Triage_not_for_me_sets_not_mine_allows_newer_thread_asks_and_supports_undo()
    {
        var task = IngestMail("Update vendor sheet", "conv-triage-notmine").Task!;
        var vm = new TriageViewModel(_h.Core, _h.Clock);
        await vm.StartAsync();

        await vm.NotForMeCommand.ExecuteAsync();

        var dropped = _h.Service.Get(task.Id)!;
        Assert.Equal((TaskState.Dropped, true), (dropped.State, dropped.NotMine));

        _h.Clock.Advance(TimeSpan.FromMinutes(10));
        var newer = IngestMail("Another ask on same thread", "conv-triage-notmine");
        Assert.Equal(IngestOutcome.Created, newer.Outcome);

        await vm.UndoCommand.ExecuteAsync();
        var restored = _h.Service.Get(task.Id)!;
        Assert.Equal((TaskState.New, false), (restored.State, restored.NotMine));
        Assert.Equal("Update vendor sheet", vm.Summary);
    }

    [Fact]
    public async Task Now_dismiss_and_not_for_me_differ_only_in_not_mine_flag_and_both_undo()
    {
        var first = _h.Service.Keep(IngestMail("Review slide deck", "conv-now-dismiss").Task!.Id);
        var vm = new NowViewModel(_h.Core, _h.Clock);
        await vm.RefreshAsync();

        await vm.DismissCommand.ExecuteAsync();
        Assert.Equal((TaskState.Dropped, false, "Dismissed"), (_h.Service.Get(first.Id)!.State, _h.Service.Get(first.Id)!.NotMine, vm.UndoLabel));

        _h.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(IngestOutcome.Created, IngestMail("New ask on watched thread", "conv-now-dismiss").Outcome);

        await vm.UndoCommand.ExecuteAsync();
        Assert.Equal((TaskState.Active, false, first.Id), (_h.Service.Get(first.Id)!.State, _h.Service.Get(first.Id)!.NotMine, vm.TopId));

        await vm.NotMineCommand.ExecuteAsync();
        Assert.Equal((TaskState.Dropped, true, "Not for me"), (_h.Service.Get(first.Id)!.State, _h.Service.Get(first.Id)!.NotMine, vm.UndoLabel));

        _h.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(IngestOutcome.Updated, IngestMail("Follow-up on thread with open task", "conv-now-dismiss").Outcome);

        await vm.UndoCommand.ExecuteAsync();
        Assert.Equal((TaskState.Active, false, first.Id), (_h.Service.Get(first.Id)!.State, _h.Service.Get(first.Id)!.NotMine, vm.TopId));
    }

    [Fact]
    public async Task Detail_dismiss_and_not_for_me_differ_only_in_not_mine_flag_and_both_undo()
    {
        var task = _h.Service.Keep(IngestMail("Check invoice coding", "conv-detail-dismiss").Task!.Id);
        var vm = new TaskDetailViewModel(_h.Core, _h.Clock);
        await vm.OpenAsync(task.Id);
        Assert.True(vm.CanDismiss);
        Assert.True(vm.CanNotForMe);

        await vm.DismissCommand.ExecuteAsync();
        Assert.Equal((TaskState.Dropped, false, "Dismissed · ", false, false),
            (_h.Service.Get(task.Id)!.State, _h.Service.Get(task.Id)!.NotMine, vm.UndoText, vm.CanDismiss, vm.CanNotForMe));

        _h.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(IngestOutcome.Created, IngestMail("New ask on same thread", "conv-detail-dismiss").Outcome);

        await vm.UndoCommand.ExecuteAsync();
        Assert.Equal((TaskState.Active, false, true), (_h.Service.Get(task.Id)!.State, _h.Service.Get(task.Id)!.NotMine, vm.CanDismiss));

        await vm.NotForMeCommand.ExecuteAsync();
        Assert.Equal((TaskState.Dropped, true, "Not for me · "), (_h.Service.Get(task.Id)!.State, _h.Service.Get(task.Id)!.NotMine, vm.UndoText));

        _h.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(IngestOutcome.Updated, IngestMail("Follow-up on thread with open task", "conv-detail-dismiss").Outcome);

        await vm.UndoCommand.ExecuteAsync();
        Assert.Equal((TaskState.Active, false, true), (_h.Service.Get(task.Id)!.State, _h.Service.Get(task.Id)!.NotMine, vm.CanNotForMe));
    }

    [Fact]
    public async Task Detail_hides_dismiss_and_not_for_me_for_waiting_tasks()
    {
        var waiting = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Waiting on Sam for sign-off", Requester = "Sam Rivers",
            SourceKind = SourceKind.Sent, SourceIds = ["sent-1"], Direction = TaskDirection.Waiting,
            State = TaskState.Active, CreatedAt = Harness.Wed10am, AskedAt = Harness.Wed10am, LastTouchedAt = Harness.Wed10am,
        };
        _h.Store.Save(waiting);
        var vm = new TaskDetailViewModel(_h.Core, _h.Clock);
        await vm.OpenAsync(waiting.Id);

        Assert.False(vm.CanDismiss);
        Assert.False(vm.CanNotForMe);
    }

    public void Dispose() => _h.Dispose();
}
