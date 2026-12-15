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
            if (e.PropertyName is nameof(NowViewModel.TriageCount) or nameof(NowViewModel.WaitingCount)
                or nameof(NowViewModel.AskedAgainCount) or nameof(NowViewModel.CopilotWaiting) or "" or null)
                UpdateSidebarCounts();
        };
        _allTasks.PropertyChanged += (_, _) => UpdateSidebarActive();
        UpdateSidebarCounts();
        UpdateSidebarActive();
    }

    private void UpdateSidebarCounts()
    {
        SetBadge(NavTriage, NavTriageBadge, NavTriageCount, "Triage", _now.TriageCount);
        SetBadge(NavWaiting, NavWaitingBadge, NavWaitingCount, "Waiting on", _now.WaitingCount);
        SetBadge(NavAskedAgain, NavAskedAgainBadge, NavAskedAgainCount, "Asked again", _now.AskedAgainCount);
        SetBadge(NavCopilot, NavCopilotBadge, NavCopilotCount, "From Copilot", _now.CopilotWaiting);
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
            Screen.Now => NavNow,
            Screen.Triage => NavTriage,
            Screen.AllTasks => AllTasksNavButton(),
            Screen.Detail => _detailFrom == Screen.AllTasks ? AllTasksNavButton() : NavNow,
            Screen.Plan => NavPlan,
            Screen.Week => NavWeek,
            Screen.EndOfDay => NavEndOfDay,
            Screen.Copilot => NavCopilot,
            _ => null,
        };
        foreach (var item in new[] { NavNow, NavTriage, NavAllTasks, NavWaiting, NavAskedAgain, NavPlan, NavWeek, NavEndOfDay, NavCopilot })
            item.Tag = ReferenceEquals(item, active) ? "Active" : null;
    }

    private Button AllTasksNavButton() => _allTasks.Tab switch
    {
        AllTasksTab.Waiting => NavWaiting,
        AllTasksTab.AskedAgain => NavAskedAgain,
        _ => NavAllTasks,
    };

    private async Task OpenAllTasksTabAsync(AllTasksTab tab)
    {
        if (Screen == Screen.AllTasks)
        {
            if (tab == AllTasksTab.Waiting) _allTasks.JumpToWaiting();
            else if (tab == AllTasksTab.AskedAgain) _allTasks.JumpToAskedAgain();
            else _allTasks.SetTab(AllTasksTab.Tasks);
            UpdateSidebarActive();
            return;
        }
        var nav = _navigations;
        await _allTasks.OpenAsync();
        if (nav != _navigations) return;
        if (tab == AllTasksTab.Waiting) _allTasks.JumpToWaiting();
        else if (tab == AllTasksTab.AskedAgain) _allTasks.JumpToAskedAgain();
        await SwitchTo(Screen.AllTasks, preloaded: true);
    }

    private void OnNavNow(object sender, RoutedEventArgs e)
    {
        if (Screen != Screen.Now) _ = SwitchTo(Screen.Now);
    }

    private void OnNavTriage(object sender, RoutedEventArgs e)
    {
        if (Screen != Screen.Triage) _ = SwitchTo(Screen.Triage);
    }

    private void OnNavAllTasks(object sender, RoutedEventArgs e) => _ = OpenAllTasksTabAsync(AllTasksTab.Tasks);

    private void OnNavWaiting(object sender, RoutedEventArgs e) => _ = OpenAllTasksTabAsync(AllTasksTab.Waiting);

    private void OnNavAskedAgain(object sender, RoutedEventArgs e) => _ = OpenAllTasksTabAsync(AllTasksTab.AskedAgain);

    private void OnNavPlan(object sender, RoutedEventArgs e)
    {
        if (Screen != Screen.Plan) _ = SwitchTo(Screen.Plan);
    }

    private void OnNavWeek(object sender, RoutedEventArgs e)
    {
        if (Screen != Screen.Week) _ = SwitchTo(Screen.Week);
    }

    private void OnNavEndOfDay(object sender, RoutedEventArgs e)
    {
        if (Screen != Screen.EndOfDay) _ = SwitchTo(Screen.EndOfDay);
    }

    private void OnNavCopilot(object sender, RoutedEventArgs e)
    {
        if (Screen != Screen.Copilot) _ = SwitchTo(Screen.Copilot);
    }

    private void OnNavAddTask(object sender, RoutedEventArgs e) => AddTaskRequested?.Invoke();

    private void OnNavSettings(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();
}
