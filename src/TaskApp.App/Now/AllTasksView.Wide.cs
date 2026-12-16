using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TaskApp.Ui.Now;

namespace TaskApp.App.Now;

/// <summary>What the window needs of the list for its wide keys and per-tab scroll position.</summary>
public partial class AllTasksView
{
    private readonly Dictionary<AllTasksTab, double> _tabScroll = []; // each tab's scroll place, while the other one is open

    /// <summary>Enter on a row: to that row's task.</summary>
    public event Action? TaskRequested;

    /// <summary>E: the contact menu.</summary>
    public void OpenContacts() => OpenMenu((FrameworkElement)Filter, fromKeyboard: true);

    /// <summary>The row Tab and F6 go to: the selected one, or the first while the task at the right has none.</summary>
    private ListBoxItem? StopRow() =>
        SelectedRow() ?? (Side && Vm is { Selected: null } ? WideList.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem : null);

    public bool ListHasFocus => (Side ? WideList : (UIElement)ListScroll).IsKeyboardFocusWithin;

    /// <summary>The list is opened fresh: at the top, whatever place it still had to go back to.</summary>
    public void ForgetPlace()
    {
        LayoutUpdated -= PutTabBack;
        _tabScroll.Clear();
    }

    /// <summary>The tab is about to change: its place is kept, and the other tab's comes back with the next layout.</summary>
    private void OnTabChanging(AllTasksTab leaving)
    {
        if (Scroller is { } scroll) _tabScroll[leaving] = scroll.VerticalOffset;
        LayoutUpdated -= PutTabBack;
        LayoutUpdated += PutTabBack;
    }

    private void PutTabBack(object? sender, EventArgs e)
    {
        if (!IsVisible || Vm is not { } vm || Scroller is not { IsArrangeValid: true } scroll) return;
        LayoutUpdated -= PutTabBack;
        scroll.ScrollToVerticalOffset(_tabScroll.GetValueOrDefault(vm.Tab));
    }

    private ScrollViewer? Scroller =>
        !Side ? ListScroll : VisualTreeHelper.GetChildrenCount(WideList) > 0 ? VisualTreeHelper.GetChild(WideList, 0) as ScrollViewer : null;
}
