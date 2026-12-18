using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using TaskApp.Ui.Contacts;

namespace TaskApp.App.Contacts;

/// <summary>The Contacts sidebar page. Logic lives in <see cref="ContactsPageViewModel"/>.</summary>
public partial class ContactsView : UserControl
{
    internal const double MinZoom = 0.4;
    internal const double MaxZoom = 1.5;
    internal const double ZoomStep = 0.1;

    private ContactsPageViewModel? _bound;
    private ContextMenu? _menu;
    private bool _wasAdding;
    private bool _panning;
    private Point _panStart;
    private double _panStartH;
    private double _panStartV;
    private double _zoom = 1.0;

    public ContactsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible && _menu is { IsOpen: true }) _menu.IsOpen = false;
            if (!IsVisible && _panning) EndPan();
        };
        PreviewKeyDown += OnKey;
        PreviewTextInput += (_, e) =>
        {
            if (e.Text != "/" || Keyboard.FocusedElement is TextBoxBase) return;
            FocusSearch();
            e.Handled = true;
        };
    }

    private ContactsPageViewModel? Vm => DataContext as ContactsPageViewModel;

    public IInputElement MainAction => SearchBox;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_bound is not null) _bound.PropertyChanged -= OnVmPropertyChanged;
        _bound = Vm;
        _wasAdding = _bound?.IsAdding == true;
        if (_bound is not null) _bound.PropertyChanged += OnVmPropertyChanged;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Vm is not { } vm || e.PropertyName is not (nameof(ContactsPageViewModel.IsAdding) or "") || vm.IsAdding == _wasAdding) return;
        _wasAdding = vm.IsAdding;
        if (vm.IsAdding)
            Shell.DeferredFocus.InActiveWindow(this, () => { if (NewNameBox.IsVisible) { Keyboard.Focus(NewNameBox); NewNameBox.SelectAll(); } }, DispatcherPriority.Loaded);
        else
            Shell.DeferredFocus.RepairIfLost(this, () => AddContactButton);
    }

    private void FocusSearch()
    {
        Keyboard.Focus(SearchBox);
        SearchBox.SelectAll();
    }

    private void OnSearchClear(object sender, RoutedEventArgs e) => FocusSearch();

    private void OnSortClick(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        OpenMenu(SortButton, vm.SetSortModeCommand, vm.SortMode, "Contacts.Sort",
            (ContactSortMode.Priority, "Priority"), (ContactSortMode.MostTasks, "Most tasks"), (ContactSortMode.Name, "Name"));
    }

    private void OnGroupClick(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        (ContactGroupMode, string)[] trees = [(ContactGroupMode.TeamOrOrg, "Team / Org"), (ContactGroupMode.Topic, "Topic")];
        // The map is always grouped, and shows "no grouping" as Team / Org.
        OpenMenu(GroupButton, vm.SetGroupModeCommand,
            vm.IsMap && vm.GroupMode == ContactGroupMode.None ? ContactGroupMode.TeamOrOrg : vm.GroupMode, "Contacts.Group",
            vm.IsMap ? trees : [(ContactGroupMode.None, "None"), .. trees]);
    }

    private void OnInspectorMemoKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        Vm?.SaveInspectorMemoCommand.Execute(null);
        e.Handled = true;
    }

    private void OnMapMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (MapScroll.ScrollableWidth <= 0 && MapScroll.ScrollableHeight <= 0) return;
        if (!CanPanFrom(e.OriginalSource as DependencyObject, MapScroll)) return;
        if (!MapScroll.CaptureMouse()) return;
        _panning = true;
        _panStart = e.GetPosition(MapScroll);
        _panStartH = MapScroll.HorizontalOffset;
        _panStartV = MapScroll.VerticalOffset;
        MapScroll.Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    private void OnMapMouseMove(object sender, MouseEventArgs e)
    {
        if (!_panning) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndPan();
            return;
        }
        var pos = e.GetPosition(MapScroll);
        var (h, v) = PanOffset(_panStartH, _panStartV, pos.X - _panStart.X, pos.Y - _panStart.Y,
            MapScroll.ScrollableWidth, MapScroll.ScrollableHeight);
        MapScroll.ScrollToHorizontalOffset(h);
        MapScroll.ScrollToVerticalOffset(v);
    }

    private void OnMapMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_panning) return;
        EndPan();
        e.Handled = true;
    }

    private void OnMapLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_panning) EndPan();
    }

    private void OnMapPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (e.Delta != 0)
                SetZoom(StepZoom(_zoom, e.Delta > 0 ? 1 : -1), e.GetPosition(MapScroll));
            e.Handled = true;
            return;
        }
        if (!ShouldScrollHorizontally(Keyboard.Modifiers, MapScroll.ScrollableWidth, MapScroll.ScrollableHeight)) return;
        MapScroll.ScrollToHorizontalOffset(WheelHorizontalOffset(MapScroll.HorizontalOffset, e.Delta, MapScroll.ScrollableWidth));
        e.Handled = true;
    }

    private void OnZoomOutClick(object sender, RoutedEventArgs e) => SetZoom(StepZoom(_zoom, -1), ViewportCenter());

    private void OnZoomResetClick(object sender, RoutedEventArgs e) => SetZoom(1.0, ViewportCenter());

    private void OnZoomInClick(object sender, RoutedEventArgs e) => SetZoom(StepZoom(_zoom, 1), ViewportCenter());

    private void OnZoomFitClick(object sender, RoutedEventArgs e)
    {
        const double margins = 16; // MapCanvasHost's Margin, both sides
        var map = Vm?.Map ?? ContactsMap.Empty;
        var viewportW = MapScroll.ViewportWidth > 0 ? MapScroll.ViewportWidth : MapScroll.ActualWidth;
        var viewportH = MapScroll.ViewportHeight > 0 ? MapScroll.ViewportHeight : MapScroll.ActualHeight;
        SetZoom(FitScale(map.Width + margins, map.Height + margins, viewportW, viewportH));
        MapScroll.ScrollToHorizontalOffset(0);
        MapScroll.ScrollToVerticalOffset(0);
    }

    private Point ViewportCenter() =>
        new((MapScroll.ViewportWidth > 0 ? MapScroll.ViewportWidth : MapScroll.ActualWidth) / 2,
            (MapScroll.ViewportHeight > 0 ? MapScroll.ViewportHeight : MapScroll.ActualHeight) / 2);

    /// <summary>Zooms; with <paramref name="anchor"/> (a point in MapScroll), the map point under it stays put.</summary>
    private void SetZoom(double zoom, Point? anchor = null)
    {
        Point? mapPoint = anchor is { } a && MapCanvasHost.IsVisible ? MapScroll.TranslatePoint(a, MapCanvasHost) : null;
        _zoom = ClampZoom(zoom);
        MapScale.ScaleX = _zoom;
        MapScale.ScaleY = _zoom;
        ZoomResetButton.Content = $"{Math.Round(_zoom * 100):0}%";
        ZoomOutButton.IsEnabled = _zoom > MinZoom + 0.001;
        ZoomInButton.IsEnabled = _zoom < MaxZoom - 0.001;
        if (anchor is not { } at || mapPoint is not { } p) return;
        MapScroll.UpdateLayout(); // the new extent, so the offsets below aren't clamped to the old one
        var now = MapCanvasHost.TranslatePoint(p, MapScroll);
        var (h, v) = AnchoredOffset(MapScroll.HorizontalOffset, MapScroll.VerticalOffset, now - at,
            MapScroll.ScrollableWidth, MapScroll.ScrollableHeight);
        MapScroll.ScrollToHorizontalOffset(h);
        MapScroll.ScrollToVerticalOffset(v);
    }

    /// <summary>Scrolls by how far the anchored map point drifted from under the anchor, within the scrollable range.</summary>
    internal static (double Horizontal, double Vertical) AnchoredOffset(
        double offsetH, double offsetV, Vector drift, double scrollableWidth, double scrollableHeight) =>
        (ClampOffset(offsetH + drift.X, scrollableWidth), ClampOffset(offsetV + drift.Y, scrollableHeight));

    private void EndPan()
    {
        _panning = false;
        MapScroll.ClearValue(CursorProperty);
        if (MapScroll.IsMouseCaptured) MapScroll.ReleaseMouseCapture();
    }

    internal static bool CanPanFrom(DependencyObject? source, DependencyObject boundary)
    {
        for (var cur = source; cur is not null && !ReferenceEquals(cur, boundary); cur = ParentOf(cur))
        {
            if (cur is ScrollBar) return false;
            if (cur is ButtonBase button) return button.DataContext is MapNode { IsSelectable: false };
        }
        return true;
    }

    private static DependencyObject? ParentOf(DependencyObject d) =>
        d is Visual or Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);

    internal static double ClampOffset(double target, double scrollable) =>
        scrollable <= 0 ? 0 : Math.Clamp(target, 0, scrollable);

    internal static (double Horizontal, double Vertical) PanOffset(
        double startH, double startV, double dx, double dy, double scrollableWidth, double scrollableHeight) =>
        (ClampOffset(startH - dx, scrollableWidth), ClampOffset(startV - dy, scrollableHeight));

    internal static bool ShouldScrollHorizontally(ModifierKeys modifiers, double scrollableWidth, double scrollableHeight) =>
        scrollableWidth > 0 && (modifiers.HasFlag(ModifierKeys.Shift) || scrollableHeight <= 0);

    internal static double WheelHorizontalOffset(double currentOffset, int delta, double scrollableWidth) =>
        ClampOffset(currentOffset - delta, scrollableWidth);

    internal static double ClampZoom(double zoom) =>
        Math.Clamp(Math.Round(zoom, 2), MinZoom, MaxZoom);

    internal static double StepZoom(double current, int steps) =>
        ClampZoom(current + steps * ZoomStep);

    /// <summary>The zoom that shows the whole map (both width and height), within the zoom bounds.</summary>
    internal static double FitScale(double contentWidth, double contentHeight, double viewportWidth, double viewportHeight) =>
        contentWidth <= 0 || contentHeight <= 0 || viewportWidth <= 0 || viewportHeight <= 0
            ? 1.0
            : Math.Clamp(Math.Floor(Math.Min(viewportWidth / contentWidth, viewportHeight / contentHeight) * 100) / 100, MinZoom, MaxZoom);

    private void OpenMenu<T>(Button target, ICommand command, T current, string idPrefix, params (T Mode, string Label)[] options)
        where T : struct, Enum
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom };
        foreach (var (mode, label) in options)
        {
            var item = new MenuItem
            {
                Header = label,
                IsCheckable = true,
                IsChecked = EqualityComparer<T>.Default.Equals(current, mode),
            };
            AutomationProperties.SetAutomationId(item, $"{idPrefix}.{mode}");
            item.Click += (_, _) => command.Execute(mode);
            menu.Items.Add(item);
        }
        if (_menu is { IsOpen: true } prev) prev.IsOpen = false;
        if (InputManager.Current.MostRecentInputDevice is KeyboardDevice)
            menu.Opened += (_, _) =>
                (menu.Items.OfType<MenuItem>().FirstOrDefault(i => i.IsChecked) ?? menu.Items.OfType<MenuItem>().FirstOrDefault())?.Focus();
        menu.Closed += (_, _) => { if (ReferenceEquals(_menu, menu)) _menu = null; };
        Shell.HeldKeys.IgnoreRepeats(menu);
        _menu = menu;
        menu.IsOpen = true;
    }

    private void OnPriorityClick(object sender, RoutedEventArgs e) =>
        Vm?.SetPriorityCommand.Execute(((FrameworkElement)sender).DataContext);

    private void OnNewPriorityClick(object sender, RoutedEventArgs e) =>
        Vm?.SelectNewPriorityCommand.Execute(((FrameworkElement)sender).DataContext);

    private void OnAddInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        if (Vm?.SaveNewContactCommand.CanExecute(null) == true)
            Vm.SaveNewContactCommand.Execute(null);
        e.Handled = true;
    }

    private void OnMemoInputVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBox tb || !tb.IsVisible) return;
        Shell.DeferredFocus.InActiveWindow(this, () =>
        {
            if (!tb.IsVisible || tb.DataContext is not ContactPageRow row || Vm?.ConsumePendingMemoFocus(row.Id) != true) return;
            Keyboard.Focus(tb);
            tb.CaretIndex = tb.Text.Length;
        }, DispatcherPriority.Loaded);
    }

    private void OnMemoInputKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || sender is not TextBox tb) return;
        if (e.Key == Key.Enter)
        {
            Vm?.SaveMemoCommand.Execute(tb.DataContext);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Vm?.CancelEditMemoCommand.Execute(tb.DataContext);
            e.Handled = true;
        }
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            FocusSearch();
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None || e.Key != Key.Escape) return;
        if (_menu?.IsOpen == true)
            _menu.IsOpen = false;
        else if (vm.IsEditingAnyMemo)
            vm.CancelEditMemoCommand.Execute(null);
        else if (vm.IsAdding)
            vm.CancelAddCommand.Execute(null);
        else if (Keyboard.FocusedElement == SearchBox && SearchBox.Text.Length > 0)
            vm.SearchText = string.Empty;
        else if (vm.IsMap && vm.HasSelection)
            vm.ClearSelection();
        else
            vm.CloseCommand.Execute(null);
        e.Handled = true;
    }
}
