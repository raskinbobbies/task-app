using TaskApp.Core;
using TaskApp.Ui.Contacts;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Export;

/// <summary>Which tasks to export: the open ones (New, Active, Snoozed), or every task.</summary>
public enum ExportScope { Open, Everything }

public enum ExportFormat { Csv, Markdown }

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

    private readonly CoreGateway _core;
    private readonly IExportFiles _files;
    private readonly TimeProvider _clock;
    private readonly TimeZoneInfo _zone;
    private ExportScope _scope = ExportScope.Open;
    private ExportFormat _format = ExportFormat.Csv;
    private string? _error;
    private bool _busy;
    private bool _includeUpdates = true;

    public ExportViewModel(CoreGateway core, IExportFiles files, TimeProvider? clock = null, TimeZoneInfo? zone = null)
    {
        _core = core;
        _files = files;
        _clock = clock ?? TimeProvider.System;
        _zone = zone ?? TimeZoneInfo.Local;
    }

    /// <summary>Raised after a file was written. The window closes on it.</summary>
    public event Action<string>? Saved;

    public ExportScope Scope
    {
        get => _scope;
        set { if (Set(ref _scope, value)) Raise(nameof(SuggestedName)); }
    }

    public ExportFormat Format
    {
        get => _format;
        set { if (Set(ref _format, value)) { Raise(nameof(SuggestedName)); Raise(nameof(UpdatesApply)); } }
    }

    /// <summary>The "Include updates" box: status changes and comments under each task in Markdown. On by default, not remembered.</summary>
    public bool IncludeUpdates { get => _includeUpdates; set => Set(ref _includeUpdates, value); }

    /// <summary>True when the box does something: only Markdown carries updates (the CSV has a Status column and no comments).</summary>
    public bool UpdatesApply => Format == ExportFormat.Markdown;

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
    public bool Busy { get => _busy; private set => Set(ref _busy, value); }

    /// <summary>tasks-yyyy-MM-dd.csv or .md, for today.</summary>
    public string SuggestedName =>
        $"tasks-{TaskExport.Date(_clock.GetLocalNow(), _zone)}.{(Format == ExportFormat.Csv ? "csv" : "md")}";

    /// <summary>The tasks for a scope: the open ones, or all of them.</summary>
    public static IReadOnlyList<TaskItem> Select(IEnumerable<TaskItem> all, ExportScope scope) =>
        scope == ExportScope.Open ? all.Where(t => t.IsOpen).ToList() : all.ToList();

    /// <summary>
    /// Reads the tasks, asks for a file and writes it. A cancelled dialog does nothing and returns false. A failed
    /// write leaves <see cref="Error"/> set and returns false. Never throws.
    /// </summary>
    public async Task<bool> ExportAsync()
    {
        if (Busy) return false;
        Busy = true;
        Error = null;
        try
        {
            var scope = Scope;
            var format = Format;
            var withUpdates = IncludeUpdates && format == ExportFormat.Markdown;
            var now = _clock.GetUtcNow();
            var (tasks, names, updates) = await _core.RunAsync(s =>
            {
                var picked = Select(s.AllTasks(), scope);
                return (picked, ContactNames.For(s.ContactsWithKeys()),
                    withUpdates ? UpdatesFor(picked, s.History, _clock, _zone) : null);
            });
            var text = format == ExportFormat.Csv
                ? TaskExport.ToCsv(tasks, names, _zone)
                : TaskExport.ToMarkdown(tasks, names, _zone, now, updates);

            string? path;
            try
            {
                path = _files.PickPath(SuggestedName, format);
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
}
