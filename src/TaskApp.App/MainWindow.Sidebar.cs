using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using TaskApp.Ui.Now;

namespace TaskApp.App;

/// <summary>Wide-mode left navigation rail (docs/ui/WIDE-MODE.md, 2026-12-15): screen switching, active state and live counts.</summary>
public partial class MainWindow
{
    /// <summary>Updates the quick-capture shortcut shown in Now's narrow footer/menu and on the sidebar's Add task button.</summary>
    public void SetCaptureHint(string hotkey)
    {
        NowView.SetCaptureHint(hotkey);
        NavAddTask.ToolTip = string.IsNullOrWhiteSpace(hotkey) ? null : hotkey;
    }

    private void InitSidebar()
    {
        _now.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(NowViewModel.TriageCount) or nameof(NowViewModel.WaitingCount) or "" or null)
                UpdateSidebarCounts();
        };
        _triage.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(TaskApp.Ui.Rituals.TriageViewModel.RemainingCount) or "" or null)
                UpdateTriageSwitcherCount(_triage.RemainingCount);
        };
        _allTasks.PropertyChanged += (_, _) => UpdateSidebarActive();
        UpdateSidebarCounts();
        UpdateSidebarActive();
    }

    private void UpdateSidebarCounts()
    {
        UpdateNowBadge(_now.TriageCount);
        SetBadge(NavWaiting, NavWaitingBadge, NavWaitingCount, "Waiting on", _now.WaitingCount);
        SetTriageBadge(_now.TriageCount);
        UpdateTriageSwitcherCount(_now.TriageCount);
    }

    private void UpdateNowBadge(int triageCount)
    {
        NavNowBadge.Visibility = triageCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        NavNowCount.Text = triageCount > 0 ? triageCount.ToString(CultureInfo.InvariantCulture) : string.Empty;
        var label = triageCount > 0 ? $"Now, {triageCount} to triage" : "Now";
        AutomationProperties.SetName(NavNow, label);
        NavNow.ToolTip = triageCount > 0 ? label : null;
    }

    private void UpdateTriageSwitcherCount(int count)
    {
        TriageView.SetEmailCount(count);
        CopilotView.SetEmailCount(count);
    }

    private static void SetBadge(Button button, Border badge, TextBlock text, string label, int count)
    {
        badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        text.Text = count > 0 ? count.ToString(CultureInfo.InvariantCulture) : string.Empty;
        AutomationProperties.SetName(button, count > 0
            ? $"{label}, {count} {(count == 1 ? "item" : "items")}"
            : label);
    }

    private void UpdateSidebarActive()
    {
        var active = Screen switch
        {
            Screen.Now or Screen.Triage or Screen.Plan or Screen.EndOfDay => NavNow,
            Screen.Copilot => NavCopilot,
            Screen.AllTasks => AllTasksNavButton(),
            Screen.Detail => _detailFrom switch
            {
                Screen.AllTasks => AllTasksNavButton(),
                Screen.Week => NavWeek,
                _ => NavNow,
            },
            Screen.Week => NavWeek,
            Screen.Contacts => NavContacts,
            _ => null,
        };
        foreach (var item in new[] { NavNow, NavAllTasks, NavWaiting, NavContacts, NavWeek, NavCopilot })
            item.Tag = ReferenceEquals(item, active) ? "Active" : null;
    }

    private Button AllTasksNavButton() => _allTasks.Tab switch
    {
        AllTasksTab.Waiting => NavWaiting,
        _ => NavAllTasks,
    };

    private async Task OpenAllTasksTabAsync(AllTasksTab tab)
    {
        if (Screen == Screen.AllTasks)
        {
            if (tab == AllTasksTab.Waiting) _allTasks.JumpToWaiting();
            else _allTasks.SetTab(AllTasksTab.Tasks);
            UpdateSidebarActive();
            return;
        }
        var nav = _navigations;
        await _allTasks.OpenAsync();
        if (nav != _navigations) return;
        if (tab == AllTasksTab.Waiting) _allTasks.JumpToWaiting();
        await SwitchTo(Screen.AllTasks, preloaded: true);
    }

    private void OnNavNow(object sender, RoutedEventArgs e)
    {
        if (Screen != Screen.Now) _ = SwitchTo(Screen.Now);
    }

    private void OnNavAllTasks(object sender, RoutedEventArgs e) => _ = OpenAllTasksTabAsync(AllTasksTab.Tasks);

    private void OnNavWaiting(object sender, RoutedEventArgs e) => _ = OpenAllTasksTabAsync(AllTasksTab.Waiting);

    private void OnNavContacts(object sender, RoutedEventArgs e)
    {
        if (Screen != Screen.Contacts) _ = SwitchTo(Screen.Contacts);
    }

    private void OnNavWeek(object sender, RoutedEventArgs e)
    {
        if (Screen != Screen.Week) _ = SwitchTo(Screen.Week);
    }

    private void OnNavAddTask(object sender, RoutedEventArgs e) => AddTaskRequested?.Invoke();

    private void OnNavCopilot(object sender, RoutedEventArgs e)
    {
        if (Screen == Screen.Copilot) return;
        if (CopilotRequested is { } requested) requested();
        else _ = SwitchTo(Screen.Copilot);
    }

    private void OnNavSettings(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();
}
