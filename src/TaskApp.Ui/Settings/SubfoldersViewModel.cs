using System.Collections.ObjectModel;

namespace TaskApp.Ui.Settings;

/// <summary>
/// What the mail source knows about the Inbox's subfolders, for Settings. <paramref name="Folders"/> is the last
/// listing (null until Task has read mail with Outlook open in this run); <paramref name="Note"/> is the source's
/// status note about folders cut short, failed, let go or never read (null when all is well). <paramref name="Complete"/>:
/// the listing has every folder (not cut at a limit, no folder it couldn't describe), so a folder missing from it is gone.
/// </summary>
public sealed record SubfolderView(IReadOnlyList<SkippedFolder>? Folders, string? Note, bool Complete = true);

/// <summary>One row of the skip list: a folder with a switch that is on while the folder is skipped.</summary>
public sealed class FolderChoice(SubfoldersViewModel owner, SkippedFolder folder, bool skipped, bool notFound) : Observable
{
    public string Id { get; } = folder.Id;

    /// <summary>"Projects/Alpha".</summary>
    public string Path { get; } = folder.Path;

    /// <summary>A listing exists and doesn't have this skipped folder (deleted, or the profile was rebuilt).</summary>
    public bool NotFound { get; } = notFound;

    /// <summary>The name of a skipped folder above this one: this one is skipped with it. Null when there is none.</summary>
    public string? SkippedWith { get => _skippedWith; internal set { if (Set(ref _skippedWith, value)) { Raise(nameof(Display)); Raise(nameof(IsEnabled)); } } }
    private string? _skippedWith;

    /// <summary>The switch is on, so say what on means: the folder isn't read.</summary>
    public string Display => Path + (NotFound ? " (not found)" : SkippedWith is { } p ? $" (skipped with {p})" : _isSkipped ? " (not read)" : "");

    /// <summary>A folder under a skipped one can't be switched on (it already isn't read); one already on can still be switched off.</summary>
    public bool IsEnabled => SkippedWith is null || _isSkipped;

    /// <summary>What a screen reader says for the switch.</summary>
    public string SpokenName => $"Don't read {Path}" + (NotFound ? ", not found" : "");

    private bool _isSkipped = skipped;
    public bool IsSkipped
    {
        get => _isSkipped;
        set
        {
            if (!Set(ref _isSkipped, value)) return;
            Raise(nameof(Display));
            Raise(nameof(IsEnabled));
            owner.SetSkipped(this, value);
        }
    }
}

/// <summary>
/// "Inbox subfolders" on Mail &amp; data: the skip list as a checklist of the folders Outlook listed plus the ones
/// already skipped (saved with their names, so the list shows with Outlook closed). A skipped folder the listing
/// doesn't have shows as "not found" (the lister resolves each skipped id itself, so one moved under another skipped folder is listed); when a listed folder has its path, the skip moves to that folder's id.
/// </summary>
public sealed class SubfoldersViewModel : Observable
{
    public const string SwitchLabel = "Also read subfolders of my Inbox";
    public const string SwitchHelp = "Mail your rules file into folders under the Inbox is read too. Skipped folders, and folders you turn back on, are read from the last 2 days on.";
    public const string ListLabel = "Don't read these folders";
    public const string ListHelp = "A switch that is on means the folder isn't read, and nor are the folders under it. Takes effect within 5 minutes.";
    public const string NoListedText = "Folders appear here after Task reads your mail with Outlook open.";
    public const string OnlySkippedText = "Only the folders you skip are shown until Task reads your mail with Outlook open.";
    public const string NoFoldersText = "There are no folders under your Inbox.";

    private readonly SettingsViewModel _owner;
    private readonly Func<SubfolderView?>? _source;
    private SubfolderView? _view;

    internal SubfoldersViewModel(SettingsViewModel owner, Func<SubfolderView?>? source)
    {
        _owner = owner;
        _source = source;
        ReadSource();
        Rebuild();
    }

    public ObservableCollection<FolderChoice> Folders { get; } = [];

    /// <summary>The source's status note, quietly, while subfolders are on.</summary>
    public string? Note => _owner.ReadSubfolders ? _view?.Note : null;

    /// <summary>Under the list: why it may be short, or empty.</summary>
    public string? Hint => _view?.Folders is null
        ? (Folders.Count == 0 ? NoListedText : OnlySkippedText)
        : Folders.Count == 0 ? NoFoldersText : null;

    /// <summary>Reads what the source knows now and rebuilds the list (the settings window calls it when the tab opens).</summary>
    public void Refresh()
    {
        ReadSource();
        MoveToListedIds();
        Rebuild();
    }

    private void ReadSource()
    {
        try { _view = _source?.Invoke(); }
        catch (Exception e) when (e is not OperationCanceledException) { _view = null; } // a source that fails shows what is saved
    }

    /// <summary>A skipped folder the complete listing lacks, whose path a listed folder has, is that folder (see <see cref="SkipRepoint"/>).</summary>
    private void MoveToListedIds()
    {
        if (_view is not { Folders: { } listed, Complete: true }) return;
        if (SkipRepoint.Apply(_owner.Current.SkippedFolders, listed, true) is { } moved) _owner.ReplaceSkipped(moved);
    }

    /// <summary>Rebuilds the rows from the saved skip list and the last listing.</summary>
    internal void Rebuild()
    {
        var skipped = _owner.Current.SkippedFolders;
        var ids = skipped.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var rows = new Dictionary<string, (SkippedFolder Folder, bool NotFound)>(StringComparer.Ordinal);
        var listedIds = _view is { Complete: true } ? _view.Folders?.Select(f => f.Id).ToHashSet(StringComparer.Ordinal) : null; // an incomplete listing says nothing is gone
        foreach (var f in skipped) rows[f.Id] = (f, listedIds is not null && !listedIds.Contains(f.Id));
        if (_view?.Folders is { } listed) foreach (var f in listed) rows[f.Id] = (f, false); // the listing's name is the current one
        Folders.Clear();
        foreach (var (f, notFound) in rows.Values.OrderBy(r => r.Folder.Path, StringComparer.Ordinal)) Folders.Add(new FolderChoice(this, f, ids.Contains(f.Id), notFound));
        MarkSkippedWith();
        Raise(nameof(Note));
        Raise(nameof(Hint));
    }

    /// <summary>Annotates each row that is under a skipped folder.</summary>
    private void MarkSkippedWith()
    {
        var on = Folders.Where(f => f.IsSkipped).Select(f => f.Path).OrderBy(p => p.Length).ToList();
        foreach (var f in Folders)
            f.SkippedWith = on.FirstOrDefault(p => f.Path.StartsWith(p + "/", StringComparison.Ordinal));
    }

    internal void SetSkipped(FolderChoice row, bool skip)
    {
        _owner.SetFolderSkipped(new SkippedFolder(row.Id, row.Path), skip);
        if (row.NotFound && !skip) Folders.Remove(row); // nothing to show for a folder that isn't there and isn't skipped
        MarkSkippedWith();
        Raise(nameof(Hint));
    }

    internal void RaiseNote() => Raise(nameof(Note));
}
