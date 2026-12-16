using TaskApp.Core;

namespace TaskApp.Ui.Now;

/// <summary>How a closed task is marked apart from open ones: green for Done, muted rose for Dropped (and "Not for me"),
/// shown as a left bar and a small pill. Open tasks have no mark and keep their urgency bar.</summary>
public readonly record struct ClosedMark(bool IsDone, bool IsDropped, string? Label)
{
    public static readonly ClosedMark None = new(false, false, null);

    public static ClosedMark Of(TaskItem task) => task.State switch
    {
        TaskState.Done => new(true, false, "Done"),
        TaskState.Dropped => new(false, true, task.NotMine ? "Not for me" : "Dropped"),
        _ => None,
    };
}
