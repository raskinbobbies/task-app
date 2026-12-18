using System.Globalization;
using System.Text.RegularExpressions;
using TaskApp.Core;

namespace TaskApp.Ui.Now;

/// <summary>One choice in the status control (and the Now menu's "Set status"); <paramref name="IsCurrent"/> is ticked.</summary>
public sealed record StatusChoice(TaskProgress Progress, string Label, bool IsCurrent)
{
    public string AutomationId => "Status." + Progress;

    /// <summary>Compact label for the segmented status control ("No status", "In progress", "Waiting").</summary>
    public string ShortLabel => Progress switch
    {
        TaskProgress.InProgress => "In progress",
        TaskProgress.Waiting => "Waiting",
        _ => "No status",
    };

    /// <summary>Drives <c>Segment.Item</c>'s active state trigger ("Active" when current, null otherwise).</summary>
    public string? ActiveTag => IsCurrent ? "Active" : null;
}

/// <summary>Words for a task's status and the ranker's explanation, shared by Now, All tasks and the detail page.</summary>
public static partial class TaskText
{
    /// <summary>"No status", "In progress", "Waiting on someone".</summary>
    public static string StatusLabel(TaskProgress progress) => progress switch
    {
        TaskProgress.InProgress => "In progress",
        TaskProgress.Waiting => "Waiting on someone",
        _ => "No status",
    };

    /// <summary>Where a task came from, in the owner's words: "Outlook", "Teams", "Meeting", "Note", "Voice", "Screen", "Copilot".</summary>
    public static string SourceLabel(SourceKind kind) => kind switch
    {
        SourceKind.Email or SourceKind.Sent => "Outlook",
        SourceKind.TeamsDigest => "Teams",
        SourceKind.Meeting => "Meeting",
        SourceKind.ManualCapture => "Note",
        SourceKind.Voice => "Voice",
        SourceKind.ScreenCapture => "Screen",
        SourceKind.Copilot => "Copilot",
        _ => "Note",
    };

    /// <summary>Puts the source label first in a muted meta line, unless the line already starts with or names it.</summary>
    public static string WithSource(string? sourceLabel, string meta)
    {
        if (string.IsNullOrEmpty(sourceLabel)) return meta;
        if (meta.Length == 0) return sourceLabel;
        var parts = meta.Split(" · ", StringSplitOptions.RemoveEmptyEntries);
        return parts.Contains(sourceLabel, StringComparer.OrdinalIgnoreCase) ? meta : $"{sourceLabel} · {meta}";
    }

    /// <summary>The three choices, with the task's current one ticked.</summary>
    public static IReadOnlyList<StatusChoice> StatusChoices(TaskProgress current) =>
        [.. Enum.GetValues<TaskProgress>().Select(p => new StatusChoice(p, StatusLabel(p), p == current))];

    /// <summary>
    /// The ranker's explanation as card text. Its "waiting 3 days" (days since the ask) read next to the status
    /// "waiting on someone" as the same thing, so the age says "asked 3 days ago" and the status is capitalised
    /// ("asked 3 days ago · Waiting on someone"). A status the ranker didn't name is added at the end.
    /// </summary>
    public static string Card(string explanation, TaskProgress progress, string? since = null)
    {
        var parts = explanation.Split(" · ", StringSplitOptions.RemoveEmptyEntries).Select(p =>
            Age().Match(p) is { Success: true } m ? $"asked {m.Groups[1].Value} {(m.Groups[1].Value == "1" ? "day" : "days")} ago"
            : p == "waiting on someone" ? StatusLabel(TaskProgress.Waiting)
            : p).ToList();
        // The ranker names Waiting itself; a task it didn't rank (snoozed, found by search) and In progress get it here.
        var label = StatusLabel(progress);
        if (progress != TaskProgress.None && !parts.Contains(label)) parts.Add(label);
        // "Waiting on someone · since Tue": when the status was set, straight after it.
        if (progress != TaskProgress.None && since is { Length: > 0 }) parts[parts.IndexOf(label)] = $"{label} · since {since}";
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// Unified card header metadata in strict order: &lt;Due&gt; · &lt;Person&gt; · asked &lt;age&gt; (omitting missing parts).
    /// </summary>
    public static string HeaderMeta(string explanation, TaskProgress progress, string? since = null, bool shortToday = false)
    {
        var parts = explanation.Split(" · ", StringSplitOptions.RemoveEmptyEntries).Select(p =>
            Age().Match(p) is { Success: true } m ? $"asked {m.Groups[1].Value}d ago"
            : shortToday && p == "asked today" ? "today"
            : p.StartsWith("from ", StringComparison.Ordinal) ? p[5..]
            : p == "waiting on someone" ? StatusLabel(TaskProgress.Waiting)
            : p).ToList();
        var label = StatusLabel(progress);
        if (progress != TaskProgress.None && !parts.Contains(label)) parts.Add(label);
        if (progress != TaskProgress.None && since is { Length: > 0 }) parts[parts.IndexOf(label)] = $"{label} · since {since}";
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// Compact list-row metadata for All tasks: &lt;Due&gt; · &lt;Person&gt; when a due date is present,
    /// or &lt;Person&gt; · asked &lt;age&gt; when there is no due date, matching Today's plan.
    /// </summary>
    public static string ListMeta(string explanation, TaskProgress progress)
    {
        var raw = explanation.Split(" · ", StringSplitOptions.RemoveEmptyEntries);
        var hasDue = raw.Any(IsDuePart);
        var parts = new List<string>(raw.Length);
        foreach (var p in raw)
        {
            if (hasDue && (Age().IsMatch(p) || p == "asked today")) continue;
            parts.Add(
                Age().Match(p) is { Success: true } m ? $"asked {m.Groups[1].Value}d ago"
                : p.StartsWith("from ", StringComparison.Ordinal) ? p[5..]
                : p == "waiting on someone" ? StatusLabel(TaskProgress.Waiting)
                : p);
        }
        var label = StatusLabel(progress);
        if (progress != TaskProgress.None && !parts.Contains(label)) parts.Add(label);
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// Unified task-detail header metadata in strict order:
    /// owed: &lt;Due&gt; · &lt;Person&gt; · asked &lt;age&gt;;
    /// waiting: Waiting on &lt;Person&gt; · asked &lt;age&gt; (or &lt;Due&gt; · waiting on &lt;Person&gt; · asked &lt;age&gt; when a due date exists).
    /// </summary>
    public static string DetailMeta(TaskItem task, string? requester, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var tz = clock.LocalTimeZone;
        var due = task.IsOpen && task.DueAt is { } d ? DueText(now, d, tz) : null;
        var askedDays = Math.Max(0, (TimeZoneInfo.ConvertTime(now, tz).Date - TimeZoneInfo.ConvertTime(task.AskedAt, tz).Date).Days);
        var age = askedDays == 0 ? "asked today" : $"asked {askedDays}d ago";
        var who = CleanPerson(requester ?? task.Requester);

        if (task.Direction == TaskDirection.Waiting)
        {
            var waitingPart = who is null
                ? (due is null ? "Waiting on someone" : "waiting on someone")
                : (due is null ? $"Waiting on {who}" : $"waiting on {who}");
            return string.Join(" · ", new[] { due, waitingPart, age }.Where(p => p is { Length: > 0 }));
        }

        return string.Join(" · ", new[] { due, who, age }.Where(p => p is { Length: > 0 }));
    }

    private static bool IsDuePart(string part) =>
        part.StartsWith("Due ", StringComparison.Ordinal) || part.StartsWith("Overdue ", StringComparison.Ordinal);

    private static string DueText(DateTimeOffset now, DateTimeOffset due, TimeZoneInfo tz)
    {
        var days = (TimeZoneInfo.ConvertTime(due, tz).Date - TimeZoneInfo.ConvertTime(now, tz).Date).Days;
        return days switch
        {
            < 0 => $"Overdue {(-days == 1 ? "1 day" : $"{-days} days")}",
            0 => "Due today",
            1 => "Due tomorrow",
            _ => $"Due in {days} days",
        };
    }

    private static string? CleanPerson(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("To: ", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[4..].Trim();
        return trimmed.Length > 0 ? trimmed : null;
    }

    [GeneratedRegex(@"^waiting (\d+) days?$")]
    private static partial Regex Age();

    /// <summary>"Fri 11 Dec", with the year when it isn't this one. Local time of the app clock.</summary>
    public static string Day(DateTimeOffset at, TimeProvider clock)
    {
        var (local, now) = (TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone), clock.GetLocalNow());
        return local.ToString(local.Year == now.Year ? "ddd d MMM" : "ddd d MMM yyyy", CultureInfo.InvariantCulture);
    }

    /// <summary>"3 Dec", with the year when it isn't this one. Local time of the app clock.</summary>
    public static string ShortDate(DateTimeOffset at, TimeProvider clock)
    {
        var (local, now) = (TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone), clock.GetLocalNow());
        return local.ToString(local.Year == now.Year ? "d MMM" : "d MMM yyyy", CultureInfo.InvariantCulture);
    }

    /// <summary>"today", "yesterday", "Tue" within the last week, else "11 Dec": the day a status was set.</summary>
    public static string Since(DateTimeOffset at, TimeProvider clock)
    {
        var local = TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone);
        var days = clock.GetLocalNow().Date.Subtract(local.Date).Days;
        return days switch
        {
            0 => "today",
            1 => "yesterday",
            < 0 => local.ToString(local.Year == clock.GetLocalNow().Year ? "d MMM" : "d MMM yyyy", CultureInfo.InvariantCulture), // ahead of the clock
            < 7 => local.ToString("ddd", CultureInfo.InvariantCulture),
            _ => local.ToString(local.Year == clock.GetLocalNow().Year ? "d MMM" : "d MMM yyyy", CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// A time relative to the app clock (so <c>TASK_NOW</c> works): "Just now", "12 min ago", "Today 10:02",
    /// "Yesterday 10:02", "Tue 10:02" within the last week, else "Fri 4 Dec 10:02".
    /// </summary>
    public static string When(DateTimeOffset at, TimeProvider clock)
    {
        var ago = clock.GetUtcNow() - at;
        // Only a gap of about a minute either way is "just now"; further ahead (a clock set wrong, a mail dated
        // tomorrow) it falls through to the date rather than claiming it happened a moment ago.
        if (ago.Duration() < TimeSpan.FromMinutes(1)) return "Just now";
        if (ago > TimeSpan.Zero && ago < TimeSpan.FromHours(1)) return $"{(int)ago.TotalMinutes} min ago";
        var local = TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone);
        var days = clock.GetLocalNow().Date.Subtract(local.Date).Days;
        var time = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        return days switch
        {
            < 0 => $"{Day(at, clock)} {time}",
            0 => $"Today {time}",
            1 => $"Yesterday {time}",
            < 7 => $"{local.ToString("ddd", CultureInfo.InvariantCulture)} {time}",
            _ => $"{Day(at, clock)} {time}",
        };
    }

    /// <summary>The requester name as <see cref="Ranker"/> shows it: the contact's display name (when not shared), else <see cref="TaskItem.Requester"/>.</summary>
    public static string? RequesterOf(TaskItem task, IReadOnlyDictionary<Guid, Contact> contacts) =>
        task.ContactId is { } id && contacts.TryGetValue(id, out var c) && !c.Shared ? c.DisplayName : task.Requester;

    /// <summary>Same as <see cref="RequesterOf(TaskItem, IReadOnlyDictionary{Guid, Contact})"/> when only <see cref="TaskService"/> is at hand (call on Core's thread).</summary>
    public static string? RequesterOf(TaskService service, TaskItem task) =>
        task.ContactId is { } id && service.ContactsWithKeys().FirstOrDefault(c => c.Contact.Id == id)?.Contact is { Shared: false } c
            ? c.DisplayName : task.Requester;

    /// <summary>"today", "1 day ago", "3 days ago": days since a chaser arrived, matching <see cref="Ranker"/>'s nudge text.</summary>
    public static string AskedAgainWhen(DateTimeOffset chasedAt, TimeProvider clock)
    {
        var days = Math.Max(0, clock.GetLocalNow().Date.Subtract(TimeZoneInfo.ConvertTime(chasedAt, clock.LocalTimeZone).Date).Days);
        return days == 0 ? "today" : days == 1 ? "1 day ago" : $"{days} days ago";
    }

    /// <summary>"today", "yesterday", "2 days ago" (within 14 days), else "on Fri 4 Nov": when a task was closed.</summary>
    public static string ClosedWhen(DateTimeOffset at, TimeProvider clock)
    {
        var days = clock.GetLocalNow().Date.Subtract(TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone).Date).Days;
        return days switch
        {
            0 => "today",
            1 => "yesterday",
            >= 2 and <= 14 => $"{days} days ago",
            _ => $"on {Day(at, clock)}",
        };
    }

    /// <summary>"Asked again by Sam, today" (or "Asked again, today" with no requester): what a screen reader hears for the badge.</summary>
    public static string AskedAgainSpoken(TaskItem task, string? from, TimeProvider clock)
    {
        if (task.AskedAgainAt is not { } at) return string.Empty;
        var when = AskedAgainWhen(at, clock);
        return string.IsNullOrWhiteSpace(from) ? $"Asked again, {when}" : $"Asked again by {from.Trim()}, {when}";
    }

    /// <summary>"Asked again · today" or "Asked again · 2d ago" (never repeating requester name).</summary>
    public static string AskedAgainPill(TaskItem task, TimeProvider clock)
    {
        if (task.AskedAgainAt is not { } at) return "Asked again";
        var days = Math.Max(0, clock.GetLocalNow().Date.Subtract(TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone).Date).Days);
        var when = days == 0 ? "today" : $"{days}d ago";
        return task.FlaggedSinceTouched ? $"Asked again · {when} · Flagged again" : $"Asked again · {when}";
    }

    /// <summary>"Sam · today" (or "today" with no requester): quiet detail beside the Now card's "Asked again" badge.</summary>
    public static string AskedAgainDetail(TaskItem task, string? from, TimeProvider clock)
    {
        if (task.AskedAgainAt is not { } at) return string.Empty;
        var when = AskedAgainWhen(at, clock);
        return string.IsNullOrWhiteSpace(from) ? when : $"{from.Trim()} · {when}";
    }
}
