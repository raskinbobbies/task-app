using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TaskApp.Ui.Now;

namespace TaskApp.App.Now;

/// <summary>What the window needs of the list for its wide keys, and the list's place when the window crosses the breakpoint: the
/// rows are other controls, of another height, on the other side.</summary>
public partial class AllTasksView
{
    private (Guid? Row, double Part)? _place; // the top row in view and how much of it is scrolled away (null: the top), until put back
    private Guid? _reveal; // a row to have in view as well
    private Guid? _returnTo; // the row that had focus when the window got narrow, until something here has it
    private readonly Dictionary<AllTasksTab, double> _tabScroll = []; // each tab's scroll place, while the other one is open

    /// <summary>Enter on a row: to that row's task.</summary>
    public event Action? TaskRequested;

    /// <summary>E: the contact menu.</summary>
    public void OpenContacts() => OpenMenu((FrameworkElement)Filter, fromKeyboard: true);

    /// <summary>The row Tab and F6 go to: the selected one, or the first while the task at the right has none.</summary>
    private ListBoxItem? StopRow() =>
        SelectedRow() ?? (Side && Vm is { Selected: null } ? WideList.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem : null);

    public bool ListHasFocus => (Side ? WideList : (UIElement)ListScroll).IsKeyboardFocusWithin;

    /// <summary>The row that has focus, or whose button has it.</summary>
    public Guid? FocusedRow => ListHasFocus && Keyboard.FocusedElement is FrameworkElement focused ? IdOf(focused.DataContext) : null;

    /// <summary>The row to select when the narrow list gets wide: the one with focus. With focus on the list itself it is the
    /// first one in view, because focus goes to the selected row and would scroll to it. Null keeps the selection.</summary>
    public Guid? RowToSelect()
    {
        if (!ListHasFocus || FocusedRow is not null) return FocusedRow;
        bool InView(Guid id) => RowElement(id) is { } row && TopOf(row, ListScroll) is var top && top >= 0 && top + row.ActualHeight <= ListScroll.ViewportHeight;
        if (Vm is not { } vm || vm.SelectedId is { } selected && InView(selected)) return null;
        return vm.ListRows.FirstOrDefault(r => InView(r.Id))?.Id;
    }

    /// <summary>Call before the layout changes: the other one opens at the same row. A place not used yet (the task page
    /// covers the list) stays.</summary>
    public void KeepPlace()
    {
        if (_place is not null || Vm is not { } vm || Scroller is not { } scroll) return;
        _place = (null, 0);
        if (scroll.VerticalOffset > 0)
            foreach (var id in vm.ListRows.Select(r => r.Id))
            {
                if (RowElement(id) is not { ActualHeight: > 0 } row || TopOf(row, scroll) is var top && top + row.ActualHeight <= 0) continue;
                _place = (id, Math.Max(0, -top / row.ActualHeight));
                break;
            }
        LayoutUpdated += PutBack; // in the same pass, so the list is never drawn at another place
    }

    /// <summary>The window got narrow with the list on screen: this row comes into view, with focus on it if a row had it.</summary>
    public void ReturnTo(Guid? row, bool focus) => (_reveal, _returnTo) = (row, focus ? row : null);

    /// <summary>The list is opened fresh: at the top, whatever place it still had to go back to.</summary>
    public void ForgetPlace()
    {
        LayoutUpdated -= PutBack;
        LayoutUpdated -= PutTabBack;
        _tabScroll.Clear();
        (_place, _reveal, _returnTo) = (null, null, null);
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

    private void PutBack(object? sender, EventArgs e)
    {
        if (!IsVisible || _place is not { } place || Scroller is not { IsArrangeValid: true } scroll) return;
        LayoutUpdated -= PutBack;
        var to = place.Row is not { } id ? 0
            : RowElement(id) is { } row ? scroll.VerticalOffset + TopOf(row, scroll) + place.Part * row.ActualHeight : scroll.VerticalOffset;
        if (_reveal is { } wanted && RowElement(wanted) is { } shown)
        {
            var top = scroll.VerticalOffset + TopOf(shown, scroll);
            to = Math.Min(top, Math.Max(to, top + shown.ActualHeight - scroll.ViewportHeight));
        }
        (_place, _reveal) = (null, null);
        scroll.ScrollToVerticalOffset(to);
    }

    private ScrollViewer? Scroller =>
        !Side ? ListScroll : VisualTreeHelper.GetChildrenCount(WideList) > 0 ? VisualTreeHelper.GetChild(WideList, 0) as ScrollViewer : null;

    private static double TopOf(FrameworkElement row, ScrollViewer scroll) => row.TranslatePoint(default, scroll).Y;

    private static Guid? IdOf(object? row) => row switch { ListRow r => r.Id, TaskRow r => r.Id, _ => null };

    private FrameworkElement? RowElement(Guid id)
    {
        ItemsControl[] lists = Side ? [WideList] : Vm?.Tab switch
        {
            AllTasksTab.Waiting => [WaitingList, OwnWaitingList],
            AllTasksTab.AskedAgain => [AskedAgainList],
            _ => [RowList, HistoryList],
        };
        foreach (var list in lists)
            for (var i = 0; i < list.Items.Count; i++)
                if (IdOf(list.Items[i]) == id) return list.ItemContainerGenerator.ContainerFromIndex(i) as FrameworkElement;
        return null;
    }

    /// <summary>A narrow row can't have focus itself: its Details, which changes nothing. An ask you sent has none: its first button.</summary>
    private Button? ReturnButton()
    {
        if (Side || _returnTo is not { } id || RowElement(id) is not { } row) return null;
        var buttons = Buttons(row).Where(b => b.IsVisible).ToList();
        return buttons.Find(b => AutomationProperties.GetAutomationId(b).EndsWith("Details", StringComparison.Ordinal)) ?? buttons.FirstOrDefault();

        static IEnumerable<Button> Buttons(DependencyObject at) => Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(at))
            .Select(i => VisualTreeHelper.GetChild(at, i)).SelectMany(c => c is Button b ? [b] : Buttons(c));
    }
}
