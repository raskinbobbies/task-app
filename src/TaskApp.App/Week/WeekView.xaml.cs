using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.Ui.Week;

namespace TaskApp.App.Week;

/// <summary>"This week". Logic lives in <see cref="WeekViewModel"/>; this maps keys, keeps focus on the main button and
/// tells a screen reader which week loaded, or that it failed.</summary>
public partial class WeekView : UserControl
{
    private string? _lastSpoken;
    private DateOnly? _doneDay; // whose "and N more" had focus when the columns went away
    private (FrameworkElement Part, double Into)? _place; // what is at the top of the page, and how far into it

    public WeekView()
    {
        InitializeComponent();
        PreviewKeyDown += OnKey;
        // Moving on forgets the day. A window that only loses focus has no new element, and keeps it.
        HistoryButton.LostKeyboardFocus += (_, e) => { if (e.NewFocus is not null) _doneDay = null; };
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is WeekViewModel old) old.PropertyChanged -= OnVmChanged;
            if (e.NewValue is WeekViewModel vm) vm.PropertyChanged += OnVmChanged;
        };
    }

    private WeekViewModel? Vm => DataContext as WeekViewModel;

    public static readonly DependencyProperty WideProperty = DependencyProperty.Register(nameof(Wide), typeof(bool), typeof(WeekView),
        new PropertyMetadata(false, (d, e) => ((WeekView)d).Lay((bool)e.NewValue)));

    /// <summary>The wide layout (docs/ui/WIDE-MODE.md): a column per day, Slipped beside Who you owe most, Earlier and Later
    /// beside the title.</summary>
    public bool Wide
    {
        get => (bool)GetValue(WideProperty);
        set => SetValue(WideProperty, value);
    }

    private void Lay(bool wide)
    {
        // The done tasks are other elements in each layout: focus on their button goes to the nearest one there is.
        var focused = Keyboard.FocusedElement as UIElement;
        var onDone = focused is not null && (focused == HistoryButton || DayColumns.IsAncestorOf(focused));
        if (!wide && focused is FrameworkElement { DataContext: DoneDay day } && DayColumns.IsAncestorOf(focused)) _doneDay = day.Date;
        var place = _place; // from before the reflow

        DoneList.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;
        DayColumns.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        (GapColumn.Width, OwedColumn.Width) = wide ? (new GridLength(40), new GridLength(1, GridUnitType.Star)) : (new GridLength(0), new GridLength(0));
        Grid.SetRow(OwedSide, wide ? 0 : 1);
        Grid.SetColumn(OwedSide, wide ? 2 : 0);
        TitleColumn.Width = wide ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        RangeText.Margin = new Thickness(wide ? 12 : 0, 0, 0, 0);
        Grid.SetRow(Steps, wide ? 1 : 3);
        Steps.HorizontalAlignment = wide ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        Steps.VerticalAlignment = wide ? VerticalAlignment.Center : VerticalAlignment.Stretch;
        Steps.Margin = wide ? new Thickness(0, 0, 0, 12) : new Thickness(0, 12, 0, 0);
        // Room inside the scrolled part for the focus ring of a button that reaches 8 past its text.
        Scroll.Margin = new Thickness(wide ? -12 : 0, 0, wide ? -12 : 0, 0);
        Page.Margin = new Thickness(wide ? 12 : 0, 0, wide ? 12 : 0, 0);

        if (!IsVisible) return;
        UpdateLayout(); // the columns are built on their first showing
        Restore(place);
        if (focused is null || !IsAncestorOf(focused)) return;
        if (onDone) Keyboard.Focus(wide ? (IInputElement?)Buttons(DayColumns).OrderByDescending(b => (b.DataContext as DoneDay)?.Date == _doneDay)
            .FirstOrDefault() ?? Scroll : HistoryButton.IsVisible ? HistoryButton : Scroll);
        else if (Scroll.IsAncestorOf(focused)) (focused as FrameworkElement)?.BringIntoView();
    }

    /// <summary>Crossing reflows the page, so a scroll offset means another place afterwards. The place is remembered as
    /// done, slipped or owed. It is noted as the page scrolls, because <see cref="Wide"/> changes only after the window has
    /// reflowed the old layout at the new width.</summary>
    private void OnScrolled(object sender, ScrollChangedEventArgs e)
    {
        _place = null;
        if (Scroll.VerticalOffset <= 0) return;
        var top = double.NegativeInfinity;
        foreach (var part in new FrameworkElement[] { DoneSide, SlippedSide, OwedSide })
        {
            if (!part.IsVisible) continue;
            var y = part.TranslatePoint(default, Scroll).Y;
            // Skips a part below the top or beside one already taken, and one with no height to be into.
            if (y > 0.5 || y <= top + 0.5 || part.DesiredSize.Height <= 0) continue;
            top = y;
            _place = (part, Math.Clamp(-y / part.DesiredSize.Height, 0, 1));
        }
    }

    private void Restore((FrameworkElement Part, double Into)? place)
    {
        if (place is not ({ IsVisible: true } part, var into)) return;
        Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset + part.TranslatePoint(default, Scroll).Y + into * part.DesiredSize.Height);
        UpdateLayout();
    }

    private static IEnumerable<Button> Buttons(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button { IsVisible: true } button) yield return button;
            foreach (var inner in Buttons(child)) yield return inner;
        }
    }

    public void FocusMainAction() => Shell.DeferredFocus.InActiveWindow(this, MainAction);

    public IInputElement MainAction => BackButton.Visibility == Visibility.Visible ? BackButton : Scroll;

    /// <summary>Earlier or Later hides at the first or last week: if it had focus, the week's text takes it, so Left, Right and
    /// Esc still work and Up and Down scroll. Back stays the default button, so a new Enter leaves the page from here too;
    /// the repeats of an Enter still held from Earlier or Later don't (<see cref="Shell.HeldKeys"/>).</summary>
    private void OnStepVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false) Shell.DeferredFocus.RepairIfLost(this, () => Scroll);
    }

    /// <summary>LiveSetting alone never announces, so a week that loaded or failed is raised from here.</summary>
    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        var said = Vm?.Spoken;
        if (said is null) { _lastSpoken = null; return; } // loading: the next result is news, even if it reads the same
        if (said == _lastSpoken || !IsVisible) return;
        _lastSpoken = said;
        Dispatcher.BeginInvoke(() => UIElementAutomationPeer.CreatePeerForElement(Scroll)?.RaiseNotificationEvent(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, said, "Week"),
            DispatcherPriority.Background);
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Vm is not { } vm || Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Escape) vm.CloseCommand.Execute(null);
        else if (e.Key == Key.Left) vm.EarlierCommand.Execute(null);
        else if (e.Key == Key.Right) vm.LaterCommand.Execute(null);
        else return;
        e.Handled = true;
    }
}
