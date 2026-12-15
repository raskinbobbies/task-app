namespace TaskApp.Ui.Now;

/// <summary>The three tabs of All tasks (docs/ui/WIDE-MODE.md): the tasks you owe, "Waiting on" with both of its kinds, and "Asked again" (chased tasks).</summary>
public enum AllTasksTab { Tasks, Waiting, AskedAgain }

/// <summary>"Tasks", "Waiting on (N)" and "Asked again (N)". All tabs are always loaded (counts show on the tabs you are not on), the search and the
/// contact filter narrow all three, and each tab remembers its own selected row. The view keeps each tab's scroll place.</summary>
public sealed partial class AllTasksViewModel
{
    private AllTasksTab _tab;
    private readonly Dictionary<AllTasksTab, Guid?> _tabSelected = [];
    private bool _switched; // the next fill is for another tab: show its row at the right even when it is the one shown

    /// <summary>The tab is about to change; the argument is the one being left. The view notes its scroll place here.</summary>
    public event Action<AllTasksTab>? TabChanging;

    public AllTasksTab Tab => _tab;

    /// <summary>The page heading for the active section ("All tasks", "Waiting on", or "Asked again").</summary>
    public string SectionTitle => _tab switch
    {
        AllTasksTab.Waiting => "Waiting on",
        AllTasksTab.AskedAgain => "Asked again",
        _ => "All tasks",
    };

    /// <summary>The tab strip's selected index (the two-way binding of its TabControl).</summary>
    public int TabIndex
    {
        get => (int)_tab;
        set => SetTab((AllTasksTab)Math.Clamp(value, 0, 2));
    }

    public bool ShowTasksTab => _tab == AllTasksTab.Tasks;
    public bool ShowWaitingTab => _tab == AllTasksTab.Waiting;
    public bool ShowAskedAgainTab => _tab == AllTasksTab.AskedAgain;

    /// <summary>What is on the Waiting on tab now (the search and the filter applied): asks you sent and your own tasks marked waiting.</summary>
    public int WaitingCount => WaitingRows.Count + OwnWaitingRows.Count;

    /// <summary>Anything is waiting: the tab shows its count.</summary>
    public bool ShowWaiting => WaitingCount > 0;

    /// <summary>"Waiting on (3)"; just "Waiting on" at 0 (the tab stays).</summary>
    public string WaitingTabLabel => WaitingCount > 0 ? $"Waiting on ({WaitingCount})" : "Waiting on";

    /// <summary>What a screen reader hears for the tab ("Waiting on, 3 tasks").</summary>
    public string WaitingTabName => WaitingCount == 0 ? "Waiting on" : $"Waiting on, {WaitingCount} {(WaitingCount == 1 ? "task" : "tasks")}";

    /// <summary>What is on the Asked again tab now (the search and the filter applied): open tasks chased since your last action.</summary>
    public int AskedAgainCount => AskedAgainRows.Count;

    /// <summary>"Asked again (2)"; just "Asked again" at 0 (the tab stays).</summary>
    public string AskedAgainTabLabel => AskedAgainCount > 0 ? $"Asked again ({AskedAgainCount})" : "Asked again";

    /// <summary>What a screen reader hears for the tab ("Asked again, 2 tasks").</summary>
    public string AskedAgainTabName => AskedAgainCount == 0 ? "Asked again" : $"Asked again, {AskedAgainCount} {(AskedAgainCount == 1 ? "task" : "tasks")}";

    /// <summary>Ctrl+Tab (forward) and Ctrl+Shift+Tab (reverse): cycles all three tabs.</summary>
    public void SwitchTab(bool reverse = false) =>
        SetTab((AllTasksTab)(((int)_tab + (reverse ? 2 : 1)) % 3));

    /// <summary>Shows a tab. The row selected there last time (or its first) is selected and its task shown at the right; what the
    /// owner typed into a task's update box stays on that task.</summary>
    public void SetTab(AllTasksTab tab)
    {
        if (tab == _tab) return;
        TabChanging?.Invoke(_tab);
        CancelPause();
        _tabSelected[_tab] = _selectedId;
        _tab = tab;
        (_selectedId, _selected, _kept, _switched) = (_tabSelected.GetValueOrDefault(tab), null, false, true);
        if (_loaded) FillListRows(_listed);
        else _switched = false;
        Raise(string.Empty);
    }

    /// <summary>Opens All tasks on the Waiting on tab with <paramref name="row"/> selected there, for what jumps to a waiting row.
    /// Call it after <see cref="OpenAsync"/> or a filter has loaded. A row that isn't waiting opens the tab on its first row.</summary>
    public void JumpToWaiting(Guid? row = null) => JumpTo(AllTasksTab.Waiting, row);

    /// <summary>Opens All tasks on the Asked again tab with <paramref name="row"/> selected there, for what jumps to a chased task.
    /// Call it after <see cref="OpenAsync"/> or a filter has loaded. A row that isn't chased opens the tab on its first row.</summary>
    public void JumpToAskedAgain(Guid? row = null) => JumpTo(AllTasksTab.AskedAgain, row);

    private void JumpTo(AllTasksTab tab, Guid? row)
    {
        if (row is { } id) _tabSelected[tab] = id;
        if (_tab == tab)
        {
            // Already there: select it, loading its task at once.
            if (row is { } now && ListRows.FirstOrDefault(r => r.Id == now) is { } listed)
            {
                SetSelected(listed);
                ShowTask?.Invoke(_selectedId);
            }
            return;
        }
        SetTab(tab);
    }

    /// <summary>Opens the list fresh on Tasks.</summary>
    private void ResetTabs()
    {
        (_tab, _switched) = (AllTasksTab.Tasks, false);
        _tabSelected.Clear();
    }
}
