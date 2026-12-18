using TaskApp.Core;
using TaskApp.Core.Copilot;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Copilot;

/// <summary>
/// "Ask Copilot about this" on Now and the task page: one click copies <see cref="CopilotPrompts.TaskHelp"/> for the
/// task. Task never contacts Copilot; the owner pastes the prompt.
/// </summary>
public static class TaskHelpPrompt
{
    public const string CopiedText = "Copied prompt for Copilot.";
    public const string CopyFailedText = "Couldn't copy to the clipboard.";

    /// <summary>
    /// The prompt for <paramref name="task"/>, read from <paramref name="service"/> (the owner's comments, the category, the
    /// requester's address from Contacts). <paramref name="mailSubject"/> is the task's mail subject when the caller
    /// has it. Runs off the UI thread.
    /// </summary>
    public static string Build(TaskService service, TaskItem task, string? mailSubject, TimeZoneInfo zone)
    {
        var notes = service.History(task.Id)
            .Where(e => e is { Kind: TaskEventKind.Comment, Cause: TaskEventCause.Owner } && !string.IsNullOrWhiteSpace(e.Text))
            .OrderBy(e => e.Seq).ThenBy(e => e.At)
            .Select(e => e.Text!.Trim())
            .ToList();
        var category = task.CategoryId is { } cid ? service.ListCategories().FirstOrDefault(c => c.Id == cid)?.Name : null;
        return CopilotPrompts.TaskHelp(new TaskHelpRequest(
            task.Summary,
            task.Requester,
            RequesterEmail(service, task),
            TaskText.SourceLabel(task.SourceKind),
            task.SourceKind is SourceKind.Email or SourceKind.Sent ? mailSubject : null,
            Day(task.AskedAt, zone),
            task.DueAt is { } due ? Day(due, zone) : null,
            category,
            notes));
    }

    /// <summary>Copies <paramref name="prompt"/> and says what happened: <see cref="CopiedText"/> or <see cref="CopyFailedText"/>.</summary>
    public static string Copy(ICopilotHost host, string prompt, string where)
    {
        try { return host.CopyToClipboard(prompt) ? CopiedText : CopyFailedText; }
        catch (Exception ex)
        {
            UiLog.Error(where, ex);
            return CopyFailedText;
        }
    }

    private static string? RequesterEmail(TaskService service, TaskItem task)
    {
        if (string.IsNullOrWhiteSpace(task.Requester)) return null;
        if (!string.IsNullOrWhiteSpace(task.RequesterAddress)) return task.RequesterAddress.Trim();
        if (task.ContactId is not { } contactId) return null;
        try
        {
            return service.ContactsWithKeys().FirstOrDefault(c => c.Contact.Id == contactId)?.Keys
                .FirstOrDefault(k => k.Kind == ContactKeyKind.Address)?.Value;
        }
        catch (Exception ex)
        {
            UiLog.Error("copilot task help contact", ex);
            return null;
        }
    }

    private static DateOnly Day(DateTimeOffset at, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);
}
