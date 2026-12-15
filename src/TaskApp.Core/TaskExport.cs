using System.Globalization;
using System.Text;

namespace TaskApp.Core;

/// <summary>One line of a task's updates in the Markdown export: <paramref name="When"/> and <paramref name="Text"/> as the detail page shows them.</summary>
public sealed record ExportUpdate(string When, string Text, bool IsComment);

/// <summary>
/// Writes tasks as CSV or Markdown text. Pure: the caller picks the tasks and the contact names, and writes the file.
/// Task text comes from mail, so every text cell is treated as untrusted (see <see cref="Guard"/>).
/// </summary>
public static class TaskExport
{
    /// <summary>Line ends for both formats.</summary>
    public const string NewLine = "\r\n";

    /// <summary>
    /// The CSV header, in column order. "Direction" is there only when the export holds a waiting task (F7), so an
    /// export without one keeps the columns it always had.
    /// </summary>
    public static IReadOnlyList<string> ColumnsFor(bool waiting) => waiting ? WithDirection : Columns;

    /// <summary>The CSV header with no waiting task, in column order.</summary>
    public static readonly IReadOnlyList<string> Columns =
        ["Summary", "State", "Status", "Requester", "Due", "Effort", "Source", "Asked", "Closed", "Notes"];

    private static readonly IReadOnlyList<string> WithDirection =
        ["Summary", "State", "Status", "Direction", "Requester", "Due", "Effort", "Source", "Asked", "Closed", "Notes"];

    /// <summary>Open first (New, Active, Snoozed), then Done and Dropped; within a state, oldest ask first.</summary>
    public static IReadOnlyList<TaskItem> Ordered(IEnumerable<TaskItem> tasks) =>
        tasks.OrderBy(t => (int)t.State).ThenBy(t => t.AskedAt).ThenBy(t => t.Id).ToList();

    /// <summary>
    /// The contact's name as the page shows it. Otherwise the typed requester, unless it is an address: an address is
    /// only ever exported as a contact's shown name.
    /// </summary>
    public static string? RequesterName(TaskItem task, IReadOnlyDictionary<Guid, string> contactNames)
    {
        if (task.ContactId is { } id && contactNames.TryGetValue(id, out var shown)) return shown;
        return task.Requester is { Length: > 0 } typed && !typed.Contains('@') ? typed : null;
    }

    /// <summary>An ISO local date (yyyy-MM-dd) in <paramref name="zone"/>, or null.</summary>
    public static string? Date(DateTimeOffset? at, TimeZoneInfo zone) =>
        at is { } value ? TimeZoneInfo.ConvertTime(value, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;

    /// <summary>An ISO local date and time (yyyy-MM-dd HH:mm) in <paramref name="zone"/>.</summary>
    public static string Stamp(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>The owner's status as a word: "In progress", "Waiting on someone", or empty for none.</summary>
    public static string StatusName(TaskProgress progress) => progress switch
    {
        TaskProgress.InProgress => "In progress",
        TaskProgress.Waiting => "Waiting on someone",
        _ => "",
    };

    /// <summary>
    /// Who owes whom, as a word (F7): "Owed" (the owner owes it; Requester is who asked) or "Waiting" (the owner waits
    /// on someone; Requester is the person owing).
    /// </summary>
    public static string DirectionName(TaskDirection direction) => direction == TaskDirection.Waiting ? "Waiting" : "Owed";

    /// <summary>The tasks include one waiting on someone, so the export has a Direction column.</summary>
    private static bool HasWaiting(IReadOnlyList<TaskItem> tasks) => tasks.Any(t => t.Direction == TaskDirection.Waiting);

    /// <summary>A row's cells, with the direction after the third when <paramref name="waiting"/>.</summary>
    private static IEnumerable<string?> WithDirectionCell(string?[] cells, TaskItem task, int at, bool waiting) =>
        waiting ? cells.Take(at).Append(DirectionName(task.Direction)).Concat(cells.Skip(at)) : cells;

    /// <summary>Effort as a word: Quick, Medium, Large or Unknown.</summary>
    public static string EffortName(Effort effort) => effort.ToString();

    /// <summary>
    /// A text cell that spreadsheets would read as a formula gets a leading apostrophe: a field starting with
    /// <c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>, a tab or a carriage return.
    /// </summary>
    public static string Guard(string value)
    {
        if (value.Length == 0) return value;
        if (value[0] is '\t' or '\r') return "'" + value;
        // Some importers trim leading blanks, so look at the first character after them as well.
        var first = value.TrimStart(' ', '\t', '\r', '\n');
        return first.Length > 0 && first[0] is '=' or '+' or '-' or '@' ? "'" + value : value;
    }

    /// <summary>One CSV field: guarded, then quoted when it holds a comma, a quote or a line end (quotes doubled).</summary>
    public static string CsvField(string? value)
    {
        var text = Guard(value ?? "");
        return text.IndexOfAny([',', '"', '\r', '\n']) < 0 ? text : "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>
    /// CSV with a header row and one row per task, CRLF line ends. The caller writes it as UTF-8 with a byte order
    /// mark so Excel reads the text correctly.
    /// </summary>
    public static string ToCsv(IEnumerable<TaskItem> tasks, IReadOnlyDictionary<Guid, string> contactNames, TimeZoneInfo zone)
    {
        var ordered = Ordered(tasks);
        var waiting = HasWaiting(ordered);
        var text = new StringBuilder();
        text.Append(string.Join(",", ColumnsFor(waiting))).Append(NewLine);
        foreach (var t in ordered)
        {
            string?[] cells =
            [
                t.Summary, t.State.ToString(), StatusName(t.Progress), RequesterName(t, contactNames), Date(t.DueAt, zone),
                EffortName(t.Effort), t.SourceKind.ToString(), Date(t.AskedAt, zone), Date(t.ClosedAt, zone), t.Notes,
            ];
            text.Append(string.Join(",", WithDirectionCell(cells, t, 3, waiting).Select(CsvField))).Append(NewLine);
        }
        return text.ToString();
    }

    /// <summary>
    /// Markdown: a title, then one table per state that has tasks. Pipes and line breaks in a cell are escaped, so
    /// mail text can't break a table. Each table has a Status column. With <paramref name="updates"/> (the status
    /// changes and comments of each task, newest first), a task that has some gets a list under its table.
    /// </summary>
    public static string ToMarkdown(IEnumerable<TaskItem> tasks, IReadOnlyDictionary<Guid, string> contactNames,
        TimeZoneInfo zone, DateTimeOffset exportedAt, IReadOnlyDictionary<Guid, IReadOnlyList<ExportUpdate>>? updates = null)
    {
        var ordered = Ordered(tasks);
        var waiting = HasWaiting(ordered);
        var text = new StringBuilder();
        text.Append("# Tasks").Append(NewLine).Append(NewLine);
        text.Append("Exported ").Append(Date(exportedAt, zone)).Append('.').Append(NewLine);
        if (ordered.Count == 0)
        {
            text.Append(NewLine).Append("No tasks.").Append(NewLine);
            return text.ToString();
        }

        foreach (var group in ordered.GroupBy(t => t.State))
        {
            text.Append(NewLine).Append("## ").Append(group.Key).Append(" (").Append(group.Count()).Append(')')
                .Append(NewLine).Append(NewLine);
            text.Append(waiting ? "| Summary | Status | Direction | Requester | Due | Effort | Source | Asked | Closed | Notes |"
                : "| Summary | Status | Requester | Due | Effort | Source | Asked | Closed | Notes |").Append(NewLine);
            text.Append(waiting ? "|---|---|---|---|---|---|---|---|---|---|" : "|---|---|---|---|---|---|---|---|---|").Append(NewLine);
            foreach (var t in group)
            {
                string?[] cells =
                [
                    t.Summary, StatusName(t.Progress), RequesterName(t, contactNames), Date(t.DueAt, zone),
                    EffortName(t.Effort),
                    t.SourceKind.ToString(), Date(t.AskedAt, zone), Date(t.ClosedAt, zone), t.Notes,
                ];
                text.Append("| ").Append(string.Join(" | ", WithDirectionCell(cells, t, 2, waiting).Select(MarkdownCell))).Append(" |").Append(NewLine);
            }
            foreach (var t in group)
            {
                if (updates is null || !updates.TryGetValue(t.Id, out var list) || list.Count == 0) continue;
                text.Append(NewLine).Append("**Updates: ").Append(MarkdownCell(t.Summary)).Append("**").Append(NewLine).Append(NewLine);
                foreach (var u in list)
                {
                    text.Append("- ").Append(MarkdownCell(u.When)).Append(u.IsComment ? " (comment): " : ": ")
                        .Append(MarkdownCell(u.Text)).Append(NewLine);
                }
            }
        }
        return text.ToString();
    }

    /// <summary>
    /// A table cell. Mail text is untrusted: every Markdown-active character is backslash-escaped, so an image, a
    /// link or raw HTML in a summary shows as plain text (a viewer doesn't fetch it or render it). Line breaks become
    /// spaces, and null is empty.
    /// </summary>
    public static string MarkdownCell(string? value)
    {
        var text = (value ?? "").Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
        var cell = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '\\' or '&' or '|' or '`' or '*' or '_' or '[' or ']' or '<' or '>' or '!' or '#' or '(' or ')' or '~')
                cell.Append('\\');
            cell.Append(c);
        }
        return cell.ToString();
    }
}
