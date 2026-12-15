using TaskApp.Core;

namespace TaskApp.Ui.Tests;

/// <summary>Seeds a task as the owner saving it would (cause owner, at the real now), for tests about other things.</summary>
internal static class StoreSeed
{
    public static void Save(this TaskStore store, TaskItem task) =>
        store.Save(task, TaskEventCause.Owner, DateTimeOffset.UtcNow);
}
