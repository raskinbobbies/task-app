using TaskApp.Core;

namespace TaskApp.Ui;

/// <summary>
/// "Open in Outlook" for a task, shared by Triage, Now and All tasks: which mail a task came from, the call with its
/// limit, and the quiet line when it fails. Task never shows or stores the body; Outlook shows the mail.
/// </summary>
public static class TaskMail
{
    /// <summary>The queue key of the newest mail an Email task came from: its last source id (later mails are appended,
    /// and the oldest is the one most likely filed away), without the "#n" a later ask of the same message carries.
    /// Null for everything else (captures, Teams digests, meetings).</summary>
    public static string? IdOf(TaskItem? task) =>
        task is { SourceKind: SourceKind.Email, SourceIds: { Count: > 0 } ids } && ids[^1].Split('#')[0] is { Length: > 0 } id ? id : null;

    /// <summary>All bare Outlook EntryIDs for an email-backed task (deduplicated, with any "#n" suffix stripped).
    /// Empty for non-email tasks or tasks without source ids.</summary>
    public static IReadOnlyList<string> IdsOf(TaskItem? task)
    {
        if (task is not { SourceKind: SourceKind.Email, SourceIds: { Count: > 0 } ids }) return [];
        var result = new List<string>(ids.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in ids)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var bare = raw.Split('#')[0].Trim();
            if (bare.Length > 0 && seen.Add(bare)) result.Add(bare);
        }
        return result;
    }

    /// <summary>Fire-and-forget best-effort marks an email-backed task's Outlook mail(s) as Read when opt-in is enabled.
    /// Never blocks the UI action or throws.</summary>
    public static void MarkReadBestEffort(IMailReadMarker? marker, Func<bool>? isEnabled, TaskItem? task, string what)
    {
        if (marker is null || isEnabled is null || !isEnabled()) return;
        var ids = IdsOf(task);
        if (ids.Count == 0) return;
        _ = MarkReadCoreAsync(marker, ids, what);
    }

    private static async Task MarkReadCoreAsync(IMailReadMarker marker, IReadOnlyList<string> ids, string what)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await marker.MarkReadAsync(ids, limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { UiLog.Error($"{what} mark read in outlook", ex); }
    }

    /// <summary>The sent mail a waiting task came from (the ask the owner wrote, which "Chase" shows): the Outlook entry id
    /// without the "#to-…" a person's ask carries. Null for any task that isn't one.</summary>
    public static string? SentIdOf(TaskItem? task) =>
        task is { Direction: TaskDirection.Waiting, SourceKind: SourceKind.Sent, SourceIds: { Count: > 0 } ids } && ids[^1].Split('#')[0] is { Length: > 0 } id ? id : null;

    /// <summary>The mail a task's live preview reads: the newest mail an owed Email task came from, or the sent ask a waiting
    /// task came from. Null when the task has neither.</summary>
    public static string? PreviewIdOf(TaskItem? task) => IdOf(task) ?? SentIdOf(task);

    /// <summary>The mail whose Outlook conversation the detail timeline shows: the newest source mail of an Email task, or the
    /// sent mail of a Sent task. Null for any other task.</summary>
    public static string? ThreadIdOf(TaskItem? task) =>
        IdOf(task) ?? (task is { SourceKind: SourceKind.Sent, SourceIds: { Count: > 0 } ids } && ids[^1].Split('#')[0] is { Length: > 0 } id ? id : null);

    /// <summary>Opens one thread mail in the store it was read from. Never throws.</summary>
    public static async Task<MailOpenResult> OpenAsync(IMailOpener opener, string mailId, string? storeId, string what)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { return await opener.OpenAsync(mailId, storeId, limit.Token); }
        catch (Exception ex)
        {
            UiLog.Error($"{what} open in outlook", ex);
            return MailOpenResult.Unavailable;
        }
    }

    /// <summary>Asks the opener (it has its own, shorter limit) and returns what happened. Never throws.</summary>
    public static async Task<MailOpenResult> OpenAsync(IMailOpener opener, string mailId, string what)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { return await opener.OpenAsync(mailId, limit.Token); }
        catch (Exception ex)
        {
            UiLog.Error($"{what} open in outlook", ex);
            return MailOpenResult.Unavailable;
        }
    }

    /// <summary>Asks the opener to show the newest email in the same Outlook conversation and returns what happened. Never throws.</summary>
    public static async Task<MailOpenResult> OpenLatestInThreadAsync(IMailOpener opener, string mailId, string what)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { return await opener.OpenLatestInThreadAsync(mailId, limit.Token); }
        catch (Exception ex)
        {
            UiLog.Error($"{what} open latest in thread", ex);
            return MailOpenResult.Unavailable;
        }
    }

    /// <summary>The quiet line for a miss; null when the mail opened.</summary>
    public static string? Message(MailOpenResult result) => result switch
    {
        MailOpenResult.Opened => null,
        MailOpenResult.NotFound => "Couldn't find that mail in Outlook. It may have been moved or deleted.",
        MailOpenResult.NotRunning => "Outlook isn't running.",
        _ => "Couldn't open that mail in Outlook.",
    };
}
