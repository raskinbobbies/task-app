using System.Globalization;
using System.Text.RegularExpressions;
using TaskApp.Core;

namespace TaskApp.Ui.Now;

/// <summary>One line of the detail page's timeline: a comment, a system line, or the "History starts" marker.</summary>
/// <param name="When">Empty for a line with no known time (an undated backfilled follow-up, the marker).</param>
/// <param name="MailId">The mail behind the line, for "Open in Outlook"; null when there is none or it can't be opened.</param>
/// <param name="IsFirst">True on the top line of a built timeline so the vertical rail does not extend above the first dot.</param>
/// <param name="IsLast">True on the bottom line of a built timeline so the vertical rail does not extend below the last dot.</param>
/// <param name="IsHighlight">True for comments and "You replied" so the timeline dot uses the accent brush.</param>
public sealed record TimelineLine(
    long Seq, string Text, string When, bool IsComment = false, bool IsMarker = false, string? MailId = null, bool ReadOnly = false,
    bool IsFirst = false, bool IsLast = false, bool IsHighlight = false)
{
    public bool HasWhen => When.Length > 0;

    /// <summary>A second, quieter line under a system line: the model's gist of the mail a task was created from.</summary>
    public string? Detail { get; init; }
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);

    /// <summary>The "Created from mail" line of the task itself (its <see cref="Detail"/> is the mail gist).</summary>
    public bool IsCreatedFromMail { get; init; }
    public bool HasMail => MailId is not null;

    /// <summary>A system line with its time: "Follow-up from Sam · Tue 10:02" (also what a screen reader reads).</summary>
    public string Display => HasWhen ? $"{Text} · {When}" : Text;

    /// <summary>The "Open in Outlook" button's name: which line's mail it opens.</summary>
    public string OpenName => $"Open the mail for “{Text}” in Outlook";

    /// <summary>When the line happened, for putting thread mails between the task's own lines; null when unknown.</summary>
    public DateTimeOffset? At { get; init; }

    /// <summary>A mail of the task's Outlook thread, read live from Outlook (never stored).</summary>
    public bool IsEmail { get; init; }

    /// <summary>A thread mail's Outlook EntryID and store, for "Open this email in Outlook".</summary>
    public string? EntryId { get; init; }
    public string? StoreId { get; init; }

    /// <summary>Who sent a thread mail: their name, or "You (Sent)".</summary>
    public string EmailSender { get; init; } = string.Empty;
    public string EmailSubject { get; init; } = string.Empty;

    /// <summary>A system line (not a comment, marker or thread mail).</summary>
    public bool IsSystem => !IsComment && !IsMarker && !IsEmail;

    /// <summary>The thread mail's open button name.</summary>
    public string OpenEmailName => $"Open the mail from {EmailSender}, “{EmailSubject}”, in Outlook";

    /// <summary>Only comments on the task itself are deleted; system lines and earlier-task lines are read-only history.</summary>
    public bool CanDelete => IsComment && !ReadOnly;

    /// <summary>A comment the owner wrote here (not one Task took from a sent mail).</summary>
    public bool IsOwn { get; init; }

    /// <summary>Only the owner's own comments on the task itself are edited; mail-sourced comments and system lines stay.</summary>
    public bool CanEdit => CanDelete && IsOwn;

    /// <summary>This comment's row shows the inline edit box (one row at a time, set by the detail page).</summary>
    public bool IsEditing { get; init; }

    /// <summary>The comment line in display mode (not being edited).</summary>
    public bool IsCommentDisplay => IsComment && !IsEditing;

    /// <summary>The row's Edit button: an editable comment not already in edit mode.</summary>
    public bool ShowEdit => CanEdit && !IsEditing;

    /// <summary>The edit button's name: the comment on one line.</summary>
    public string EditName => $"Edit the comment “{OneLine()}”";

    /// <summary>The delete button's name: the comment on one line (a multi-line comment would read as several).</summary>
    public string DeleteName => $"Delete the comment “{OneLine()}”";

    private string OneLine()
    {
        var one = Regex.Replace(Text, @"\s+", " ").Trim();
        return one.Length <= 40 ? one : one[..39].TrimEnd() + "…";
    }
}

/// <summary>Turns a task's events (newest first, as <c>TaskService.History</c> gives them) into timeline text.</summary>
public static class TaskTimeline
{
    public const string UndonePrefix = "Undone: ";
    public const string MarkerNoDate = "Earlier history was rebuilt from what Task kept";

    /// <summary>The folded header for an earlier task this one follows: "Earlier: done 3 Dec".</summary>
    public static string EarlierTitle(TaskItem earlier, TimeProvider clock) =>
        earlier.ClosedAt is { } closed
            ? $"Earlier: {(earlier.State == TaskState.Done ? "done" : earlier.NotMine ? "not for me" : "dropped")} {TaskText.ShortDate(closed, clock)}"
            : "Earlier";

    public const string SentByYou = "You (Sent)";

    /// <param name="threadEmails">The task's Outlook thread, read live: each mail not already a line of its own goes in by time.</param>
    public static IReadOnlyList<TimelineLine> Build(
        TaskItem task, IReadOnlyList<TaskEvent> newestFirst, TimeProvider clock, bool canOpenMail, bool readOnly = false,
        IReadOnlyList<ThreadEmail>? threadEmails = null)
    {
        var lines = new List<TimelineLine>(newestFirst.Count + 1 + (threadEmails?.Count ?? 0));
        var markerAt = newestFirst.ToList().FindIndex(e => e.Cause == TaskEventCause.Backfill);
        // The oldest time the task went back to triage or was reopened by a flag: a keep newer than that isn't the adding.
        var sentBack = newestFirst.ToList().FindLastIndex(e => e is { Kind: TaskEventKind.State, New: "new" } or { Kind: TaskEventKind.Reopened });
        for (var i = 0; i < newestFirst.Count; i++)
        {
            if (i == markerAt) lines.Add(Marker(newestFirst, clock));
            lines.Add(Line(task, newestFirst[i], clock, canOpenMail, wasSentBack: i < sentBack, readOnly));
        }
        if (threadEmails is { Count: > 0 }) lines = WithThread(lines, threadEmails, clock);
        if (lines.Count > 0)
        {
            lines[0] = lines[0] with { IsFirst = true };
            lines[^1] = lines[^1] with { IsLast = true };
        }
        return lines;
    }

    /// <summary>
    /// Puts the thread's mails among the lines (both newest first): a mail goes above the first dated line older than it,
    /// so an undated line keeps its place. A mail that already has a line with its own Open button is left out.
    /// </summary>
    private static List<TimelineLine> WithThread(List<TimelineLine> lines, IReadOnlyList<ThreadEmail> threadEmails, TimeProvider clock)
    {
        var shown = lines.Where(l => l.MailId is not null).Select(l => l.MailId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mails = threadEmails
            .Where(m => !string.IsNullOrWhiteSpace(m.EntryId) && !shown.Contains(m.EntryId))
            .DistinctBy(m => m.EntryId, StringComparer.OrdinalIgnoreCase)
            .Select(m => EmailLine(m, clock))
            .OrderByDescending(l => l.At ?? DateTimeOffset.MinValue)
            .ToList();
        if (mails.Count == 0) return lines;

        var merged = new List<TimelineLine>(lines.Count + mails.Count);
        var next = 0;
        foreach (var line in lines)
        {
            if (line.At is { } at)
                while (next < mails.Count && mails[next].At is { } mailAt && mailAt > at) merged.Add(mails[next++]);
            merged.Add(line);
        }
        while (next < mails.Count) merged.Add(mails[next++]);
        return merged;
    }

    private static TimelineLine EmailLine(ThreadEmail mail, TimeProvider clock)
    {
        var sender = mail.IsSent ? SentByYou : string.IsNullOrWhiteSpace(mail.Sender) ? "Unknown sender" : mail.Sender.Trim();
        var subject = string.IsNullOrWhiteSpace(mail.Subject) ? "(no subject)" : mail.Subject.Trim();
        DateTimeOffset? at = mail.ReceivedAt.Year > 1601 ? mail.ReceivedAt : null; // Outlook's "no date"
        return new TimelineLine(0, $"{sender}: {subject}", at is { } when ? TaskText.When(when, clock) : string.Empty, ReadOnly: true)
        {
            At = at, IsEmail = true, EntryId = mail.EntryId, StoreId = mail.StoreId, EmailSender = sender, EmailSubject = subject,
        };
    }

    /// <summary>"History starts Mon 8 Dec": the date of the oldest line written live, above the rebuilt ones.</summary>
    private static TimelineLine Marker(IReadOnlyList<TaskEvent> events, TimeProvider clock)
    {
        var live = events.Where(e => e.Cause != TaskEventCause.Backfill).Select(e => (DateTimeOffset?)e.At).Min();
        var text = live is { } at ? $"History starts {TaskText.Day(at, clock)}" : MarkerNoDate;
        return new TimelineLine(0, text, string.Empty, IsMarker: true);
    }

    private static TimelineLine Line(TaskItem task, TaskEvent e, TimeProvider clock, bool canOpenMail, bool wasSentBack, bool readOnly)
    {
        if (e.Kind == TaskEventKind.Comment)
        {
            var commentAt = e.Cause == TaskEventCause.Mail ? e.SourceAt ?? e.At : e.At;
            var commentMail = e.Cause == TaskEventCause.Mail && canOpenMail && task.SourceKind == SourceKind.Email
                ? e.SourceId?.Split('#')[0] : null;
            return new TimelineLine(e.Seq, e.Text ?? string.Empty, TaskText.When(commentAt, clock), IsComment: true,
                MailId: commentMail is { Length: > 0 } ? commentMail : null, ReadOnly: readOnly, IsHighlight: true)
            { IsOwn = e.Cause == TaskEventCause.Owner, At = commentAt };
        }

        var text = Text(task, e, clock, wasSentBack);
        if (e.Cause == TaskEventCause.Undo) text = UndonePrefix + char.ToLowerInvariant(text[0]) + text[1..];
        // A mail line is dated by when the mail came; a rebuilt follow-up with no time says nothing rather than guess.
        var undated = e.Cause == TaskEventCause.Backfill && e.Kind == TaskEventKind.SourceAdded && e.SourceAt is null;
        var byMail = e.Cause == TaskEventCause.Mail || e.Kind is TaskEventKind.Created or TaskEventKind.SourceAdded or TaskEventKind.Replied;
        var at = byMail ? e.SourceAt ?? e.At : e.At;
        var mail = canOpenMail && task.SourceKind == SourceKind.Email && e.Kind is TaskEventKind.Created or TaskEventKind.SourceAdded or TaskEventKind.Replied
            ? e.SourceId?.Split('#')[0] : null;
        var fromMail = e.Kind == TaskEventKind.Created && task.SourceKind == SourceKind.Email;
        return new TimelineLine(e.Seq, text, undated ? string.Empty : TaskText.When(at, clock),
            MailId: mail is { Length: > 0 } ? mail : null, ReadOnly: readOnly, IsHighlight: e.Kind == TaskEventKind.Replied)
        { At = undated ? null : at, IsCreatedFromMail = fromMail, Detail = fromMail ? GistOf(task.MailGist) : null };
    }

    private static string Text(TaskItem task, TaskEvent e, TimeProvider clock, bool wasSentBack) => e.Kind switch
    {
        TaskEventKind.Created => task.SourceKind == SourceKind.Email && !string.IsNullOrWhiteSpace(task.Requester)
            ? $"{Created(task.SourceKind)} · {task.Requester.Trim()}"
            : Created(task.SourceKind),
        TaskEventKind.SourceAdded => FollowUp(task.SourceKind),
        TaskEventKind.Reopened => e.Old is { Length: > 0 } was ? $"Reopened by a new flag (was {State(was).ToLowerInvariant()})" : "Reopened by a new flag",
        // Triage's Keep: the task was never inactive. A Copilot task goes from new to active as it is added, with no triage,
        // unless it was sent back there or reopened since.
        TaskEventKind.State when e is { Old: "new", New: "active", Cause: TaskEventCause.Owner } =>
            task.SourceKind == SourceKind.Copilot && !wasSentBack ? "Added to your tasks" : "Kept in triage",
        TaskEventKind.State => e.New == "active" && e.Cause == TaskEventCause.Sweep ? "Woke from snooze" : State(e.New),
        TaskEventKind.Snooze => e.Cause == TaskEventCause.Sweep
            ? $"Carried over to {Day(e.New, clock)}"
            : $"Snoozed until {Day(e.New, clock)}{Time(e.New, clock)}",
        TaskEventKind.Due => e switch
        {
            { New: null } => "Due date removed",
            { Old: null } => $"Due date set to {Day(e.New, clock)}",
            _ => $"Due date moved from {Day(e.Old, clock)} to {Day(e.New, clock)}",
        },
        TaskEventKind.Effort => e switch
        {
            { New: null or "unknown" } => e.Old is null or "unknown" ? "Effort cleared" : $"Effort cleared (was {Capital(e.Old)})",
            { Old: null or "unknown" } => $"Effort set to {Capital(e.New)}",
            _ => $"Effort changed from {Capital(e.Old)} to {Capital(e.New)}",
        },
        TaskEventKind.Summary => $"Summary changed to “{e.New}”",
        TaskEventKind.Requester => string.IsNullOrEmpty(e.Old) ? $"Requester set to {e.New}" : $"Requester changed from {e.Old} to {e.New}",
        TaskEventKind.Notes => "Note changed",
        TaskEventKind.Progress => e.New is "in_progress" or "waiting" ? $"Status: {Status(e.New)}"
            : e.Cause == TaskEventCause.Mail ? "Status cleared by a new mail" : "Status cleared",
        // Waiting on others (F7), in the words of its buttons and lines: Chase, Still waiting, "New reply on this thread".
        TaskEventKind.Direction => e.New == "waiting" ? "Now waiting for a reply" : "Now yours to do",
        TaskEventKind.Chase => e switch
        {
            { New: null } => "No chase planned",
            { Cause: TaskEventCause.Owner } => $"Still waiting: chase again on {Day(e.New, clock)}",
            _ => $"Chase again on {Day(e.New, clock)}",
        },
        TaskEventKind.Chases => e switch
        {
            { New: null or "0" } => "Chase count reset",
            { Cause: TaskEventCause.Undo } => $"Chase count back to {e.New}", // "Undone: chase count back to 1"
            { New: "1" } => "Chased once with no reply",
            _ => $"Chased {e.New} times with no reply",
        },
        TaskEventKind.Answered => e.New is null ? "Asked again; earlier reply set aside" : "New reply on this thread",
        TaskEventKind.Replied => "You replied",
        _ => e.Kind.ToString(),
    };

    // A created line names the task's own kind, never its cause: typed, voice, meeting and screen captures are
    // written with cause "mail" because they come through ingest.
    private static string Created(SourceKind kind) => kind switch
    {
        SourceKind.Email => "Created from mail",
        SourceKind.TeamsDigest => "Created from Teams",
        SourceKind.Meeting => "Created from a meeting",
        SourceKind.ManualCapture => "Created by typing it in",
        SourceKind.Voice => "Created from a voice note",
        SourceKind.ScreenCapture => "Created from a screen capture",
        SourceKind.Sent => "Created from a mail you sent",
        SourceKind.Copilot => "Created from Copilot",
        _ => "Created",
    };

    /// <summary>A gist as the timeline shows it: one line, never longer than the store keeps. Null when blank.</summary>
    public static string? GistOf(string? gist) => TaskStore.CleanMailGist(gist);

    private static string FollowUp(SourceKind kind) => kind switch
    {
        SourceKind.Email or SourceKind.Sent => "Follow-up mail",
        SourceKind.TeamsDigest => "Follow-up in Teams",
        _ => "Added to this task",
    };

    private static string State(string? state) => state switch
    {
        "new" => "Back to triage",
        "active" => "Back to active",
        "snoozed" => "Snoozed",
        "done" => "Done",
        "dropped" => "Dropped",
        "not_mine" => "Not for me",
        _ => "Changed",
    };

    private static string Status(string? name) => TaskText.StatusLabel(name switch
    {
        "in_progress" => TaskProgress.InProgress,
        "waiting" => TaskProgress.Waiting,
        _ => TaskProgress.None,
    });

    private static string Capital(string? s) => string.IsNullOrEmpty(s) ? string.Empty : char.ToUpperInvariant(s[0]) + s[1..];

    private static DateTimeOffset? Parse(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;

    private static string Day(string? s, TimeProvider clock) => Parse(s) is { } at ? TaskText.Day(at, clock) : "a later day";

    private static string Time(string? s, TimeProvider clock) =>
        Parse(s) is { } at ? " " + TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone).ToString("HH:mm", CultureInfo.InvariantCulture) : string.Empty;
}
