using System.Collections.ObjectModel;
using TaskApp.Core;

namespace TaskApp.Ui.Now;

/// <summary>One row of the wide list. The object stays while its task is listed, so a refresh keeps its selection and focus.</summary>
public sealed class ListRow(TaskRow row) : Observable
{
    private TaskRow _row = row;
    private string? _header;
    private bool _closed;
    private bool _first;

    public Guid Id { get; } = row.Id;
    public TaskRow Row
    {
        get => _row;
        internal set
        {
            if (!Set(ref _row, value)) return;
            Raise(nameof(Urgency));
            Raise(nameof(IsDone));
            Raise(nameof(IsDropped));
            Raise(nameof(ClosedLabel));
            Raise(nameof(ClosedKind));
            Raise(nameof(SpokenName));
        }
    }

    public TaskUrgency Urgency => _row.Urgency;

    /// <summary>Done / dropped (incl. "Not for me") state of the row's task, for the closed bar and pill; both false while open.</summary>
    public bool IsDone => _row.IsDone;
    public bool IsDropped => _row.IsDropped;
    public string? ClosedLabel => _row.ClosedLabel;
    public string ClosedKind => _row.ClosedKind;

    /// <summary>The section that starts at this row ("Waiting on"); null inside one.</summary>
    public string? Header
    {
        get => _header;
        internal set { if (Set(ref _header, value)) Raise(nameof(HasHeader)); }
    }

    public bool HasHeader => _header is not null;
    public bool IsClosed { get => _closed; internal set => Set(ref _closed, value); }

    /// <summary>The top row: where Tab stops while no row is selected.</summary>
    public bool IsFirst { get => _first; internal set => Set(ref _first, value); }

    /// <summary>What a screen reader hears for the row; it adds the position itself.</summary>
    public string SpokenName => string.Join(". ", new[] { Row.AskedAgainSpoken, Row.ClosedLabel, Row.CategorySpoken, Row.Summary, Row.Explanation, Row.ReplyLine }.Where(s => s is { Length: > 0 }));
}

/// <summary>Wide mode (docs/ui/WIDE-MODE.md): every section as one list with one selected row, whose task the window shows
/// beside it. The narrow list has no selection and ignores all of this.</summary>
public sealed partial class AllTasksViewModel
{
    /// <summary>How long the selection must rest before its task loads, so a held arrow key loads only the last one.</summary>
    public static readonly TimeSpan SelectPause = TimeSpan.FromMilliseconds(150);

    private ListRow? _selected;
    private Guid? _selectedId; // outlives its row while the owner is still on that task
    private bool _filling;
    private bool _kept; // the selected task left the list but stays on the right
    private (Guid?, Guid?, string, bool) _listed; // the contact, category, search and Asked-again filter the rows are for
    private CancellationTokenSource? _pause;

    /// <summary>Every row of the open tab in the order shown: on Tasks the open ones, then done and dropped; on Waiting on the asks you
    /// sent, then your own tasks marked "Waiting on someone".</summary>
    public ObservableCollection<ListRow> ListRows { get; } = [];

    /// <summary>The task to show beside the list changed; null for none.</summary>
    public event Action<Guid?>? ShowTask;

    /// <summary>Whether the owner is working on the task at the right: then it stays there when something else takes its row
    /// away, so what they type or press never lands on another task.</summary>
    public Func<bool>? OnTask { get; set; }

    /// <summary>The selected row. Setting it is the owner's move; the task follows after <see cref="SelectPause"/>. A list box
    /// clears its selection when it likes (Ctrl+click, a row leaving), which is ignored.</summary>
    public ListRow? Selected
    {
        get => _selected;
        set
        {
            if (_filling || value is null || ReferenceEquals(value, _selected)) return;
            Waiting.RestoredSeen();
            SetSelected(value);
            _ = ShowAfterPause();
        }
    }

    public Guid? SelectedId => _selectedId;

    /// <summary>Shows the selected task now if it is still waiting for the pause.</summary>
    public void ShowNow()
    {
        if (_pause is null) return;
        CancelPause();
        ShowTask?.Invoke(_selectedId);
    }

    /// <summary>Selects the task already shown beside the list, loading nothing. It may not be listed (just closed).</summary>
    public void SelectShown(Guid? id)
    {
        CancelPause();
        _selected = ListRows.FirstOrDefault(r => r.Id == id);
        (_selectedId, _kept) = (id, _selected is null);
        Raise(nameof(Selected));
    }

    /// <summary>Done on the task at the right: as the row's Done, with "Done · Undo" above the list. Null when it isn't an open
    /// row, and the page does it itself.</summary>
    public Task? DoneAsync(Guid id) => OpenRow(id) is { } row ? DoneCommand.ExecuteAsync(row) : null;

    /// <summary>What an open task's row holds; null when it isn't listed as open.</summary>
    public TaskRow? OpenRow(Guid id) => ListRows.FirstOrDefault(r => r.Id == id) is { IsClosed: false } row ? row.Row : null;

    private void SetSelected(ListRow? row)
    {
        CancelPause();
        (_selected, _selectedId, _kept) = (row, row?.Id, false);
        Raise(nameof(Selected));
    }

    private async Task ShowAfterPause()
    {
        var pause = _pause = new CancellationTokenSource();
        try { await Task.Delay(SelectPause, pause.Token); }
        catch (OperationCanceledException) { return; }
        if (ReferenceEquals(pause, _pause)) ShowNow();
    }

    private void CancelPause()
    {
        _pause?.Cancel();
        _pause = null;
    }

    /// <summary>Puts the sections just loaded into <see cref="ListRows"/> and settles which row is selected.</summary>
    internal void FillListRows((Guid?, string) listed) => FillListRows((listed.Item1, _categoryId, listed.Item2, _askedAgainOnly));

    internal void FillListRows((Guid?, Guid?, string, bool) listed)
    {
        var before = ListRows.ToList();
        var wasClosed = _selected is { IsClosed: true };
        var switched = _switched; // the tab changed: the page at the right is another tab's, whichever row is selected now
        _switched = false;
        (string? Header, bool Closed, IReadOnlyList<TaskRow> Rows)[] sections = _tab switch
        {
            AllTasksTab.Waiting => [(null, false, [.. WaitingRows, .. OwnWaitingRows])],
            _ => [(null, false, Rows), ("Done and dropped", true, HistoryRows)],
        };
        // Once each: a load that straddles a Done can read the task as open and then as closed. The next refresh sorts it out.
        var now = sections.SelectMany(s => s.Rows.Select(row => (row, s.Closed, s.Header))).DistinctBy(r => r.row.Id).ToList();
        _filling = true;
        try
        {
            var ids = now.Select(n => n.row.Id).ToHashSet();
            for (var i = ListRows.Count - 1; i >= 0; i--)
                if (!ids.Contains(ListRows[i].Id)) ListRows.RemoveAt(i);
            for (var i = 0; i < now.Count; i++)
            {
                var (row, closed, header) = now[i];
                var at = i;
                while (at < ListRows.Count && ListRows[at].Id != row.Id) at++;
                if (at == ListRows.Count) ListRows.Insert(i, new ListRow(row));
                else if (at != i) ListRows.Move(at, i);
                (ListRows[i].Row, ListRows[i].Header, ListRows[i].IsClosed) = (row, i > 0 && now[i - 1].Header == header ? null : header, closed);
                ListRows[i].IsFirst = i == 0;
            }
        }
        finally { _filling = false; }

        var sameList = listed == _listed;
        _listed = listed;
        var shown = _selectedId;
        var selected = ListRows.FirstOrDefault(r => r.Id == shown);
        var theirs = shown is not null && Waiting.Acted == shown; // the owner's own Done or Drop: on to the next row
        var restored = Waiting.Restored is { } back ? ListRows.FirstOrDefault(r => r.Id == back && !r.IsClosed) : null;
        if (restored is not null) Waiting.RestoredSeen();
        // Back in the list, but the page doesn't change under an owner who has gone on to another task.
        if (restored is not null && OnTask?.Invoke() != true) selected = restored;
        else if (selected is not null && theirs && selected.IsClosed && !wasClosed) selected = Next();
        else if (selected is null && shown is not null && !theirs && !switched && (_kept && sameList || OnTask?.Invoke() == true))
        {
            (_selected, _kept) = (null, true);
            Raise(nameof(Selected));
            return;
        }
        else selected ??= sameList && !switched ? Next() : ListRows.FirstOrDefault();

        if (selected?.Id == shown && !switched)
        {
            _kept = false;
            _selected = selected;
            Raise(nameof(Selected)); // the list box may have dropped it while rows moved
            return;
        }
        SetSelected(selected);
        ShowTask?.Invoke(_selectedId);

        // The open row after the one that left, else the one before it, else the first there is.
        ListRow? Next()
        {
            var was = before.FindIndex(r => r.Id == shown);
            bool Stays(ListRow r) => r.Id != shown && !r.IsClosed && ListRows.Contains(r);
            return before.Skip(was + 1).FirstOrDefault(Stays) ?? before.Take(Math.Max(was, 0)).LastOrDefault(Stays) ?? ListRows.FirstOrDefault();
        }
    }

    /// <summary>The rows are about to be another contact's or a fresh page's. The task at the right stays until they load.</summary>
    private void ClearListRows()
    {
        _filling = true;
        ListRows.Clear();
        _filling = false;
        _selected = null;
        Raise(nameof(Selected));
    }
}
