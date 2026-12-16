using TaskApp.Core;
using TaskApp.Ui.Meetings;
using TaskApp.Ui.Now;
using TaskApp.Ui.Plan;
using TaskApp.Ui.Week;

namespace TaskApp.Ui.Tests;

public class TaskUrgencyViewModelTests : IDisposable
{
    private readonly Harness _h = new(new CoreOptions { TrackWaiting = true });

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task AllTasksViewModel_populates_urgency_on_owed_waiting_and_history_rows()
    {
        var urgent = _h.Add("Overdue deck", due: Harness.Wed10am.AddDays(-1));
        var soon = _h.Add("Due tomorrow", due: Harness.Wed10am.AddDays(1));
        var fresh = _h.Add("Fresh ask", daysAgo: 1);
        var done = _h.Add("Completed overdue", due: Harness.Wed10am.AddDays(-2));
        _h.Service.Done(done.Id);

        var waitingOld = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Waiting a week", Requester = "Pat Lee", SourceKind = SourceKind.Sent,
            SourceIds = ["sent-old"], Direction = TaskDirection.Waiting, State = TaskState.Active,
            CreatedAt = Harness.Wed10am.AddDays(-8), AskedAt = Harness.Wed10am.AddDays(-8),
            LastTouchedAt = Harness.Wed10am.AddDays(-8), ChaseAt = Harness.Wed10am.AddDays(-1),
        };
        _h.Store.Save(waitingOld);

        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock, debounce: TimeSpan.Zero);
        await vm.OpenAsync();
        await vm.SetHistoryAsync(true);

        Assert.Equal(TaskUrgency.Urgent, vm.Rows.Single(r => r.Id == urgent.Id).Urgency);
        Assert.Equal(TaskUrgency.Soon, vm.Rows.Single(r => r.Id == soon.Id).Urgency);
        Assert.Equal(TaskUrgency.None, vm.Rows.Single(r => r.Id == fresh.Id).Urgency);
        Assert.Equal(TaskUrgency.Urgent, vm.ListRows.Single(r => r.Id == urgent.Id).Urgency);
        Assert.Equal(TaskUrgency.None, vm.HistoryRows.Single(r => r.Id == done.Id).Urgency);
        Assert.Equal(TaskUrgency.Urgent, vm.WaitingRows.Single(r => r.Id == waitingOld.Id).Urgency);
    }

    [Fact]
    public async Task NowViewModel_populates_urgency_on_hero_card_and_up_next_rows()
    {
        var empty = new NowViewModel(_h.Core, _h.Clock);
        await empty.RefreshAsync();
        Assert.Equal(TaskUrgency.None, empty.Urgency);

        var urgent = _h.Add("Due today", due: Harness.Wed10am);
        var soon = _h.Add("Aging ask", daysAgo: 4);
        var fresh = _h.Add("Just arrived", daysAgo: 0);

        var vm = new NowViewModel(_h.Core, _h.Clock);
        await vm.RefreshAsync();

        Assert.Equal(urgent.Id, vm.TopId);
        Assert.Equal(TaskUrgency.Urgent, vm.Urgency);
        Assert.Equal(TaskUrgency.Soon, vm.UpNext.Single(r => r.Id == soon.Id).Urgency);
        Assert.Equal(TaskUrgency.None, vm.UpNext.Single(r => r.Id == fresh.Id).Urgency);
        Assert.Equal(TaskUrgency.Soon, vm.Next.Single(r => r.Id == soon.Id).Urgency);
    }

    [Fact]
    public async Task PlanViewModel_populates_urgency_on_task_rows_and_never_on_meetings()
    {
        var urgent = _h.Add("Overdue report", due: Harness.Wed10am.AddDays(-1), effort: Effort.Large);
        var soon = _h.Add("Due in two days", due: Harness.Wed10am.AddDays(2), effort: Effort.Large);
        // Large enough list so at least one task lands in Won't fit today.
        var wontFitAged = _h.Add("Waiting four days", daysAgo: 4, effort: Effort.Large);
        var fresh = _h.Add("Fresh large task", daysAgo: 0, effort: Effort.Large);

        var meeting = new CalendarMeeting("m-1", "Team sync", Harness.Wed10am.AddHours(1), Harness.Wed10am.AddHours(6)) { HasAttendees = true };
        var vm = new PlanViewModel(_h.Core, _ => Task.FromResult<IReadOnlyList<CalendarMeeting>>([meeting]),
            () => new TimeOnly(17, 0), _h.Clock);
        await vm.LoadAsync();

        var meetingRow = Assert.Single(vm.Lines, l => l.IsMeeting);
        Assert.Equal(TaskUrgency.None, meetingRow.Urgency);

        var allTaskRows = vm.Lines.Where(l => l.IsTask).Concat(vm.WontFit).ToList();
        Assert.NotEmpty(vm.WontFit);
        Assert.Equal(TaskUrgency.Urgent, allTaskRows.Single(r => r.TaskId == urgent.Id).Urgency);
        Assert.Equal(TaskUrgency.Soon, allTaskRows.Single(r => r.TaskId == soon.Id).Urgency);
        Assert.Equal(TaskUrgency.Soon, allTaskRows.Single(r => r.TaskId == wontFitAged.Id).Urgency);
        Assert.Equal(TaskUrgency.None, allTaskRows.Single(r => r.TaskId == fresh.Id).Urgency);
    }

    [Fact]
    public async Task WeekViewModel_and_TaskDetailViewModel_expose_urgency()
    {
        var slipped = _h.Add("Missed deadline", due: Harness.Wed10am.AddDays(-1));
        var week = new WeekViewModel(_h.Core, _h.Clock, TimeSpan.Zero);
        await week.LoadAsync();

        Assert.Equal(TaskUrgency.Urgent, Assert.Single(week.Slipped, s => s.Id == slipped.Id).Urgency);

        var detail = new TaskDetailViewModel(_h.Core, _h.Clock);
        await detail.OpenAsync(slipped.Id);
        Assert.Equal(TaskUrgency.Urgent, detail.Urgency);

        _h.Service.Done(slipped.Id);
        await detail.RefreshAsync();
        Assert.Equal(TaskUrgency.None, detail.Urgency);
    }
}
