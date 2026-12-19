using TaskApp.Core;

namespace TaskApp.Ui;

/// <summary>Keeps the model's summary of a task's original mail as its gist (<see cref="TaskItem.MailGist"/>).</summary>
public static class MailGists
{
    /// <summary>Fire and forget: a failed write is logged and changes nothing on screen.</summary>
    public static void Keep(CoreGateway core, Guid taskId, string summary, string what) =>
        _ = core.RunAsync(s => s.SetMailGist(taskId, summary)).ContinueWith(
            t =>
            {
                var ex = t.Exception!.GetBaseException(); // type and HRESULT only: a message could quote task data
                UiLog.Info($"{what} keep mail gist: failed ({ex.GetType().Name} 0x{ex.HResult:X8})");
            },
            TaskContinuationOptions.OnlyOnFaulted);
}
