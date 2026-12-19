using TaskApp.Core;
using TaskApp.Core.Copilot;
using TaskApp.Ui.Contacts;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Export;

/// <summary>Which tasks to export: the open ones (New, Active, Snoozed), the done ones in a period, or every task.</summary>
public enum ExportScope { Open, Done, Everything }

/// <summary>How far back <see cref="ExportScope.Done"/> reaches: 30, 90 or 365 days up to today, or all time.</summary>
public enum ExportPeriod { LastMonth, LastQuarter, LastYear, AllTime }

/// <summary>A file (CSV, Markdown), or a Copilot summary prompt copied to the clipboard (done tasks only).</summary>
public enum ExportFormat { Csv, Markdown, CopilotPrompt }

/// <summary>Where the file goes. The App layer shows the Save dialog and writes the bytes (encoding included).</summary>
public interface IExportFiles
{
    /// <summary>The path the owner picked, or null if they cancelled.</summary>
    string? PickPath(string suggestedName, ExportFormat format);

    /// <summary>Writes the text to the path. Throws when the file can't be written.</summary>
    void Write(string path, string text, ExportFormat format);
}

/// <summary>The export choice window: picks the tasks, makes the text, asks for a place and writes the file.</summary>
public sealed class ExportViewModel : Observable
{
    /// <summary>The line shown when a file can't be written. Plain, and the same for every cause.</summary>
    public const string SaveFailed = "Couldn't save that file. It may be open in another program, or Task may not be allowed to write there.";

    /// <summary>The line shown when the Save dialog can't be opened.</summary>
    public const string DialogFailed = "Couldn't open the Save dialog. Try again.";

    /// <summary>The line shown when the tasks can't be read.</summary>
    public const string ReadFailed = "Couldn't read your tasks. Try again.";

    /// <summary>The line shown when the prompt can't be put on the clipboard.</summary>
    public const string CopyFailed = "Couldn't copy to the clipboard. Try again.";

    /// <summary>The notice when the period has no done tasks: nothing is copied.</summary>
    public const string NoDoneTasks = "No completed tasks in this period.";

    private readonly CoreGateway _core;
    private readonly IExportFiles _files;
    private readonly TimeProvider _clock;
    private readonly TimeZoneInfo _zone;
    private ExportScope _scope = ExportScope.Open;
    private ExportFormat _format = ExportFormat.Csv;
    private ExportPeriod _period = ExportPeriod.LastMonth;
    private readonly Func<string, bool>? _copyToClipboard;
    private string? _error;
    private string? _notice;
    private bool _busy;
    private bool _includeUpdates = true;

    public ExportViewModel(CoreGateway core, IExportFiles files, TimeProvider? clock = null, TimeZoneInfo? zone = null,
        Func<string, bool>? copyToClipboard = null)
    {
        _core = core;
        _copyToClipboard = copyToClipboard;
        _files = files;
        _clock = clock ?? TimeProvider.System;
        _zone = zone ?? TimeZoneInfo.Local;
    }

    /// <summary>Raised after a file was written. The window closes on it.</summary>
    public event Action<string>? Saved;

    /// <summary>
    /// Which tasks. The Copilot prompt summarizes done work only, so choosing Open or Everything while it is the format
    /// turns the format to Markdown, the file closest to it.
    /// </summary>
    public ExportScope Scope
    {
        get => _scope;
        set
        {
            if (!Set(ref _scope, value)) return;
            Notice = null;
            Error = null;
            Raise(nameof(SuggestedName));
            Raise(nameof(PeriodApplies));
            if (value != ExportScope.Done && Format == ExportFormat.CopilotPrompt) Format = ExportFormat.Markdown;
        }
    }

    /// <summary>How far back Done reaches. Last month by default, not remembered.</summary>
    public ExportPeriod Period
    {
        get => _period;
        set
        {
            if (!Set(ref _period, value)) return;
            Notice = null;
            Error = null;
            Raise(nameof(SuggestedName));
        }
    }

    /// <summary>A file format, or the Copilot prompt. Choosing the prompt picks Done tasks: it summarizes done work.</summary>
    public ExportFormat Format
    {
        get => _format;
        set
        {
            if (!Set(ref _format, value)) return;
            Notice = null;
            Error = null;
            Raise(nameof(SuggestedName));
            Raise(nameof(SecondaryActionText));
            Raise(nameof(UpdatesApply));
            Raise(nameof(IsCopilotFormat));
            Raise(nameof(PrimaryActionText));
            if (value == ExportFormat.CopilotPrompt) Scope = ExportScope.Done;
        }
    }

    /// <summary>True when the period choice does something: only Done tasks are picked by period.</summary>
    public bool PeriodApplies => Scope == ExportScope.Done;

    /// <summary>True when the action copies a prompt instead of writing a file.</summary>
    public bool IsCopilotFormat => Format == ExportFormat.CopilotPrompt;

    /// <summary>The main button: Copy prompt, or Export… (it opens the Save dialog).</summary>
    public string PrimaryActionText => IsCopilotFormat ? "Copy prompt" : "Export…";

    /// <summary>A calm line after a copy (how many tasks went in), or when there was nothing to copy; null otherwise.</summary>
    public string? Notice
    {
        get => _notice;
        private set { if (Set(ref _notice, value)) Raise(nameof(SecondaryActionText)); }
    }

    /// <summary>The other button: Close once a copy has left a notice, Cancel otherwise.</summary>
    public string SecondaryActionText => Notice is not null && IsCopilotFormat ? "Close" : "Cancel";

    /// <summary>"Summarize for Copilot" (Week's Done card): done tasks of the last month, as a Copilot prompt.</summary>
    public void ApplyCopilotDonePreset()
    {
        Format = ExportFormat.CopilotPrompt;
        Scope = ExportScope.Done;
        Period = ExportPeriod.LastMonth;
        Error = null;
        Notice = null;
    }

    /// <summary>The "Include updates" box: status changes and comments under each task in Markdown and the Copilot prompt. On by default, not remembered.</summary>
    public bool IncludeUpdates
    {
        get => _includeUpdates;
        set
        {
            if (!Set(ref _includeUpdates, value)) return;
            Notice = null;
            Error = null;
        }
    }

    /// <summary>True when the box does something: Markdown and the Copilot prompt carry updates (the CSV has a Status column and no comments).</summary>
    public bool UpdatesApply => Format is ExportFormat.Markdown or ExportFormat.CopilotPrompt;

    /// <summary>
    /// Each task's status changes and comments, newest first, worded as the detail page's timeline words them, stamped with an absolute local time. Deleted
    /// comments are gone from the store. Other history lines (mail, due dates, state) are not updates.
    /// </summary>
    public static IReadOnlyDictionary<Guid, IReadOnlyList<ExportUpdate>> UpdatesFor(
        IEnumerable<TaskItem> tasks, Func<Guid, IReadOnlyList<TaskEvent>> history, TimeProvider clock, TimeZoneInfo zone)
    {
        var result = new Dictionary<Guid, IReadOnlyList<ExportUpdate>>();
        foreach (var task in tasks)
        {
            var events = history(task.Id).Where(e => e.Kind is TaskEventKind.Comment or TaskEventKind.Progress).ToList();
            if (events.Count == 0) continue;
            // The line wording is the timeline's; the stamp is absolute (relative words go stale in a saved file).
            var bySeq = events.ToDictionary(e => e.Seq);
            result[task.Id] = [.. TaskTimeline.Build(task, events, clock, canOpenMail: false)
                .Where(l => !l.IsMarker && bySeq.ContainsKey(l.Seq))
                .Select(l =>
                {
                    var e = bySeq[l.Seq];
                    var at = e.Cause == TaskEventCause.Mail ? e.SourceAt ?? e.At : e.At;
                    return new ExportUpdate(TaskExport.Stamp(at, zone), l.Text, l.IsComment);
                })];
        }
        return result;
    }

    /// <summary>One plain line when the file couldn't be written; null otherwise.</summary>
    public string? Error { get => _error; private set => Set(ref _error, value); }

    /// <summary>True while the tasks are read and the file is written.</summary>
    public bool Busy
    {
        get => _busy;
        private set { if (Set(ref _busy, value)) Raise(nameof(NotBusy)); }
    }

    /// <summary>False while an export or copy is in flight: the choices are locked then.</summary>
    public bool NotBusy => !Busy;

    /// <summary>tasks-yyyy-MM-dd.csv or .md for today; Done adds the period, as tasks-done-month-yyyy-MM-dd.md.</summary>
    public string SuggestedName => FileName(Scope, Period, Format, _clock.GetUtcNow());

    private string FileName(ExportScope scope, ExportPeriod period, ExportFormat format, DateTimeOffset now) =>
        $"tasks-{(scope == ExportScope.Done ? "done-" + PeriodSlug(period) + "-" : "")}{TaskExport.Date(now, _zone)}" +
        $".{(format == ExportFormat.Csv ? "csv" : "md")}";

    private static string PeriodSlug(ExportPeriod period) => period switch
    {
        ExportPeriod.LastMonth => "month",
        ExportPeriod.LastQuarter => "quarter",
        ExportPeriod.LastYear => "year",
        _ => "all",
    };

    /// <summary>How many days back a period reaches from today (today included), or null for all time.</summary>
    public static int? DaysOf(ExportPeriod period) => period switch
    {
        ExportPeriod.LastMonth => 30,
        ExportPeriod.LastQuarter => 90,
        ExportPeriod.LastYear => 365,
        _ => null,
    };

    /// <summary>The first day of a period that ends on <paramref name="today"/>, or null for all time.</summary>
    private static DateOnly? FirstDay(ExportPeriod period, DateOnly today) =>
        DaysOf(period) is { } days ? today.AddDays(-(days - 1)) : null;

    /// <summary>The period as the prompt and the notice name it.</summary>
    public static string LabelOf(ExportPeriod period) => period switch
    {
        ExportPeriod.LastMonth => "Last month",
        ExportPeriod.LastQuarter => "Last quarter",
        ExportPeriod.LastYear => "Last year",
        _ => "All time",
    };

    /// <summary>The local day a done task was closed: when it closed, or (for an old row without it) when it was last touched.</summary>
    public static DateOnly DoneOn(TaskItem task, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(task.ClosedAt ?? task.LastTouchedAt, zone).DateTime);

    /// <summary>The tasks for a scope: the open ones, the done ones (all time), or all of them.</summary>
    public static IReadOnlyList<TaskItem> Select(IEnumerable<TaskItem> all, ExportScope scope) =>
        Select(all, scope, ExportPeriod.AllTime, DateTimeOffset.UtcNow, TimeZoneInfo.Utc);

    /// <summary>
    /// The tasks for a scope. Done keeps the done tasks closed (<see cref="DoneOn"/>) in the last <see cref="DaysOf"/>
    /// days, today included, in <paramref name="zone"/>; All time keeps every done task.
    /// </summary>
    public static IReadOnlyList<TaskItem> Select(IEnumerable<TaskItem> all, ExportScope scope, ExportPeriod period,
        DateTimeOffset now, TimeZoneInfo zone)
    {
        switch (scope)
        {
            case ExportScope.Open:
                return all.Where(t => t.IsOpen).ToList();
            case ExportScope.Done:
                var done = all.Where(t => t.State == TaskState.Done);
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
                if (FirstDay(period, today) is { } from)
                {
                    done = done.Where(t => DoneOn(t, zone) is var d && d >= from && d <= today);
                }
                return done.ToList();
            default:
                return all.ToList();
        }
    }

    /// <summary>
    /// Reads the tasks, asks for a file and writes it. A cancelled dialog does nothing and returns false. A failed
    /// write leaves <see cref="Error"/> set and returns false. Never throws.
    /// </summary>
    public async Task<bool> ExportAsync()
    {
        if (Busy) return false;
        Busy = true;
        Error = null;
        Notice = null;
        try
        {
            if (Format == ExportFormat.CopilotPrompt) return await CopyPromptAsync();
            var scope = Scope;
            var format = Format;
            var withUpdates = IncludeUpdates && format == ExportFormat.Markdown;
            var now = _clock.GetUtcNow();
            var period = Period;
            var (tasks, names, updates) = await _core.RunAsync(s =>
            {
                var picked = Select(s.AllTasks(), scope, period, now, _zone);
                return (picked, ContactNames.For(s.ContactsWithKeys()),
                    withUpdates ? UpdatesFor(picked, s.History, _clock, _zone) : null);
            });
            var text = format == ExportFormat.Csv
                ? TaskExport.ToCsv(tasks, names, _zone)
                : TaskExport.ToMarkdown(tasks, names, _zone, now, updates);

            string? path;
            try
            {
                path = _files.PickPath(FileName(scope, period, format, now), format);
            }
            catch (Exception)
            {
                Error = DialogFailed;
                return false;
            }
            if (path is null) return false;

            try
            {
                _files.Write(path, text, format);
            }
            catch (Exception)
            {
                Error = SaveFailed;
                return false;
            }
            Saved?.Invoke(path);
            return true;
        }
        catch (Exception)
        {
            // Reading the tasks or making the text failed: no file was touched.
            Error = ReadFailed;
            return false;
        }
        finally
        {
            Busy = false;
        }
    }

    // The Copilot prompt: done tasks of the period, put on the clipboard. The window stays open to show the notice.
    private async Task<bool> CopyPromptAsync()
    {
        var period = Period;
        var withUpdates = IncludeUpdates;
        var now = _clock.GetUtcNow();
        DoneSummaryResult? result;
        try
        {
            result = await _core.RunAsync(s =>
            {
                var picked = Select(s.AllTasks(), ExportScope.Done, period, now, _zone);
                if (picked.Count == 0) return null;
                var names = ContactNames.For(s.ContactsWithKeys());
                var categories = s.ListCategories().ToDictionary(c => c.Id, c => c.Name);
                var updates = withUpdates ? UpdatesFor(picked, s.History, _clock, _zone) : null;
                var items = picked.Select(t => new DoneSummaryItem(
                    DoneOn(t, _zone), t.Summary, TaskExport.RequesterName(t, names),
                    t.CategoryId is { } c && categories.TryGetValue(c, out var category) ? category : null,
                    t.Effort, t.Notes,
                    updates is not null && updates.TryGetValue(t.Id, out var u) ? [.. u.Select(x => $"{x.When[..10]}: {x.Text}")] : null)).ToList();
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _zone).DateTime);
                return CopilotPrompts.DoneSummary(items, LabelOf(period), FirstDay(period, today), today);
            });
        }
        catch (Exception)
        {
            Error = ReadFailed;
            return false;
        }

        if (result is null)
        {
            Notice = NoDoneTasks;
            return false;
        }

        bool copied;
        try
        {
            copied = _copyToClipboard?.Invoke(result.Prompt) ?? false;
        }
        catch (Exception)
        {
            copied = false;
        }
        if (!copied)
        {
            Error = CopyFailed;
            return false;
        }

        Notice = result.Truncated
            ? $"Copied prompt for {result.IncludedCount} of {result.TotalCount} done tasks (cut to fit) — paste it into Copilot, or export Markdown for all {result.TotalCount}."
            : $"Copied prompt for {result.TotalCount} done {(result.TotalCount == 1 ? "task" : "tasks")} — paste it into Copilot.";
        return true;
    }
}
