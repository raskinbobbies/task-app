namespace TaskApp.Ui.Now;

/// <summary>The two tabs of All tasks (docs/ui/WIDE-MODE.md): the tasks you owe, and "Waiting on" with both of its kinds.</summary>
public enum AllTasksTab { Tasks, Waiting }

/// <summary>"Tasks" and "Waiting on (N)". Both tabs are always loaded (counts show on the tab you are not on), the search and the
/// contact filter narrow both, and each tab remembers its own selected row. The view keeps each tab's scroll place.</summary>
public sealed partial class AllTasksViewModel
{
    private AllTasksTab _tab;
    private readonly Dictionary<AllTasksTab, Guid?> _tabSelected = [];
    private bool _switched; // the next fill is for another tab: show its row at the right even when it is the one shown

    /// <summary>The tab is about to change; the argument is the one being left. The view notes its scroll place here.</summary>
    public event Action<AllTasksTab>? TabChanging;

    public AllTasksTab Tab => _tab;

    /// <summary>The page heading for the active section ("All tasks" or "Waiting on").</summary>
    public string SectionTitle => _tab == AllTasksTab.Waiting ? "Waiting on" : "All tasks";

    /// <summary>The tab strip's selected index (the two-way binding of its TabControl).</summary>
    public int TabIndex
    {
        get => (int)_tab;
        set => SetTab((AllTasksTab)Math.Clamp(value, 0, 1));
    }

    public bool ShowTasksTab => _tab == AllTasksTab.Tasks;
    public bool ShowWaitingTab => _tab == AllTasksTab.Waiting;

    /// <summary>What is on the Waiting on tab now (the search and the filter applied): asks you sent and your own tasks marked waiting.</summary>
    public int WaitingCount => WaitingRows.Count + OwnWaitingRows.Count;

    /// <summary>Anything is waiting: the tab shows its count.</summary>
    public bool ShowWaiting => WaitingCount > 0;

    /// <summary>"Waiting on (3)"; just "Waiting on" at 0 (the tab stays).</summary>
    public string WaitingTabLabel => WaitingCount > 0 ? $"Waiting on ({WaitingCount})" : "Waiting on";

    /// <summary>What a screen reader hears for the tab ("Waiting on, 3 tasks").</summary>
    public string WaitingTabName => WaitingCount == 0 ? "Waiting on" : $"Waiting on, {WaitingCount} {(WaitingCount == 1 ? "task" : "tasks")}";

    /// <summary>Open tasks chased since your last action (the search and the contact filter applied).</summary>
    public int AskedAgainCount => AskedAgainRows.Count;

    /// <summary>Show the "Asked again (N)" filter chip on All tasks when there are chased tasks or while the filter is active.</summary>
    public bool ShowAskedAgainFilter => ShowTasksTab && (AskedAgainCount > 0 || _askedAgainOnly);

    /// <summary>"Asked again (2)"; just "Asked again" at 0.</summary>
    public string AskedAgainFilterLabel => AskedAgainCount > 0 ? $"Asked again ({AskedAgainCount})" : "Asked again";

    /// <summary>What a screen reader hears for the filter chip ("Asked again, 2 tasks").</summary>
    public string AskedAgainFilterName => AskedAgainCount == 0 ? "Asked again" : $"Asked again, {AskedAgainCount} {(AskedAgainCount == 1 ? "task" : "tasks")}";

    /// <summary>Ctrl+Tab (and Ctrl+Shift+Tab): switches between Tasks and Waiting on.</summary>
    public void SwitchTab(bool reverse = false) =>
        SetTab(_tab == AllTasksTab.Tasks ? AllTasksTab.Waiting : AllTasksTab.Tasks);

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
    public void JumpToWaiting(Guid? row = null)
    {
        if (row is { } id) _tabSelected[AllTasksTab.Waiting] = id;
        if (_tab == AllTasksTab.Waiting)
        {
            // Already there: select it, loading its task at once.
            if (row is { } now && ListRows.FirstOrDefault(r => r.Id == now) is { } listed)
            {
                SetSelected(listed);
                ShowTask?.Invoke(_selectedId);
            }
            return;
        }
        SetTab(AllTasksTab.Waiting);
    }

    /// <summary>Opens the list fresh on Tasks.</summary>
    private void ResetTabs()
    {
        (_tab, _switched) = (AllTasksTab.Tasks, false);
        _tabSelected.Clear();
    }
}
