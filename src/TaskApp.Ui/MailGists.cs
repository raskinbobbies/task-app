using TaskApp.Core;

namespace TaskApp.Ui;

/// <summary>Keeps the model's summary of a task's original mail as its gist (<see cref="TaskItem.MailGist"/>).</summary>
public static class MailGists
{
    /// <summary>Fire and forget: a failed write is logged and changes nothing on screen.</summary>
    public static void Keep(CoreGateway core, Guid taskId, string summary, string what) =>
        _ = core.RunAsync(s => s.SetMailGist(taskId, summary)).ContinueWith(
            t => UiLog.Error($"{what} keep mail gist", t.Exception!.GetBaseException()),
            TaskContinuationOptions.OnlyOnFaulted);
}
