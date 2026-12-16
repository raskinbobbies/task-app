using TaskApp.Core;

namespace TaskApp.Core.Tests;

public class TaskUrgencyTests
{
    private static readonly DateTimeOffset Now = Fx.Wed10am;
    private static readonly DateOnly Today = new(2025, 12, 10);

    [Theory]
    [InlineData(-3, TaskUrgency.Urgent)]
    [InlineData(-1, TaskUrgency.Urgent)]
    [InlineData(0, TaskUrgency.Urgent)]
    [InlineData(1, TaskUrgency.Soon)]
    [InlineData(2, TaskUrgency.Soon)]
    [InlineData(3, TaskUrgency.None)]
    [InlineData(10, TaskUrgency.None)]
    public void Due_date_boundaries_classify_by_calendar_days_until_due(int daysFromToday, TaskUrgency expected)
    {
        var due = DueDate.EndOfDay(Today.AddDays(daysFromToday), TimeZoneInfo.Utc);
        var task = Fx.Task(asked: Now, due: due);

        Assert.Equal(expected, TaskUrgencyClassifier.Of(task, Now, Today));
        Assert.Equal(expected, TaskUrgencyClassifier.Of(task, new FakeClock(Now)));
    }

    [Theory]
    [InlineData(0, 0, TaskUrgency.None)]
    [InlineData(2, 23, TaskUrgency.None)]
    [InlineData(3, 0, TaskUrgency.Soon)]
    [InlineData(6, 23, TaskUrgency.Soon)]
    [InlineData(7, 0, TaskUrgency.Urgent)]
    [InlineData(14, 0, TaskUrgency.Urgent)]
    public void Elapsed_time_boundaries_apply_when_no_due_date_is_set(int days, int hours, TaskUrgency expected)
    {
        var asked = Now - TimeSpan.FromDays(days) - TimeSpan.FromHours(hours);
        var task = Fx.Task(asked: asked, due: null);

        Assert.Equal(expected, TaskUrgencyClassifier.Of(task, Now, Today));
        Assert.Equal(expected, TaskUrgencyClassifier.Of(task, new FakeClock(Now)));
    }

    [Fact]
    public void Future_asked_timestamp_guards_against_negative_elapsed_time()
    {
        var task = Fx.Task(asked: Now.AddHours(6), due: null);
        Assert.Equal(TaskUrgency.None, TaskUrgencyClassifier.Of(task, Now, Today));
    }

    [Fact]
    public void Due_date_takes_precedence_over_elapsed_age()
    {
        var asked10DaysAgo = Now.AddDays(-10);
        var dueIn5Days = Fx.Task(asked: asked10DaysAgo, due: DueDate.EndOfDay(Today.AddDays(5), TimeZoneInfo.Utc));
        var dueIn2Days = Fx.Task(asked: asked10DaysAgo, due: DueDate.EndOfDay(Today.AddDays(2), TimeZoneInfo.Utc));
        var freshDueToday = Fx.Task(asked: Now, due: DueDate.EndOfDay(Today, TimeZoneInfo.Utc));

        Assert.Equal(TaskUrgency.None, TaskUrgencyClassifier.Of(dueIn5Days, Now, Today));
        Assert.Equal(TaskUrgency.Soon, TaskUrgencyClassifier.Of(dueIn2Days, Now, Today));
        Assert.Equal(TaskUrgency.Urgent, TaskUrgencyClassifier.Of(freshDueToday, Now, Today));
    }

    [Theory]
    [InlineData(TaskState.Done)]
    [InlineData(TaskState.Dropped)]
    public void Closed_tasks_always_classify_as_none(TaskState state)
    {
        var overdue = Fx.Task(asked: Now.AddDays(-10), due: DueDate.EndOfDay(Today.AddDays(-2), TimeZoneInfo.Utc), state: state);
        var ancient = Fx.Task(asked: Now.AddDays(-30), due: null, state: state);

        Assert.Equal(TaskUrgency.None, TaskUrgencyClassifier.Of(overdue, Now, Today));
        Assert.Equal(TaskUrgency.None, TaskUrgencyClassifier.Of(ancient, Now, Today));
    }

    [Theory]
    [InlineData(TaskState.New)]
    [InlineData(TaskState.Active)]
    [InlineData(TaskState.Snoozed)]
    public void Open_task_states_classify_normally(TaskState state)
    {
        var task = Fx.Task(asked: Now.AddDays(-8), due: null, state: state);
        Assert.Equal(TaskUrgency.Urgent, TaskUrgencyClassifier.Of(task, Now, Today));
    }

    [Fact]
    public void Clock_overload_uses_local_date_for_due_dates()
    {
        // Local time is UTC+8: 01:00 on Thu 11 Dec (still Wed 10 Dec 17:00 UTC).
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test+8", TimeSpan.FromHours(8), "Test+8", "Test+8");
        var clock = new FakeClock(new DateTimeOffset(2025, 12, 11, 1, 0, 0, TimeSpan.FromHours(8)), zone);
        // Due Thu 11 Dec 23:59:59+08:00 -> daysUntilDue == 0 locally -> Urgent.
        var dueLocalToday = Fx.Task(asked: clock.GetLocalNow(), due: DueDate.EndOfDay(new DateOnly(2025, 12, 11), zone));
        // Due Mon 15 Dec -> +4 days locally -> None.
        var dueLater = Fx.Task(asked: clock.GetLocalNow().AddDays(-10), due: DueDate.EndOfDay(new DateOnly(2025, 12, 15), zone));

        Assert.Equal(TaskUrgency.Urgent, TaskUrgencyClassifier.Of(dueLocalToday, clock));
        Assert.Equal(TaskUrgency.None, TaskUrgencyClassifier.Of(dueLater, clock));
    }
}
