using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using TaskApp.Core;
using TaskApp.Ui.Rituals;

namespace TaskApp.App.Rituals;

/// <summary>Morning triage. Logic lives in <see cref="TriageViewModel"/>; this maps keys and keeps focus sensible.</summary>
public partial class TriageView : UserControl
{
    public TriageView()
    {
        InitializeComponent();
        ShowPreview(wide: false);
        SizeChanged += (_, _) => UpdateCheckedLayout();
        // A disabled ScrollViewer still consumes wheel events over its rows.
        CheckedScroll.PreviewMouseWheel += (_, e) =>
        {
            if (CheckedPanel.Parent != EmptyCheckedHost) return;
            e.Handled = true;
            EmptyScroll.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
                { RoutedEvent = Mouse.MouseWheelEvent });
        };
        Pair.SizeChanged += (_, _) => SizeCardColumn();
        PreviewKeyDown += OnKey;
        CheckedPanel.IsKeyboardFocusWithinChanged += (_, e) =>
        {
            if (e.NewValue is false)
                Shell.DeferredFocus.RepairIfLost(this, () => CheckedUndo.IsVisible ? CheckedUndo
                    : CheckedToggleButton.IsVisible ? CheckedToggleButton : MainAction);
        };
        // A taller window: the scrolling part is no tab stop any more, and Windows drops focus to the window, where the
        // letter keys don't reach. Looked at after that has happened.
        CardScroll.FocusableChanged += (_, e) =>
        {
            if (e.NewValue is false) Dispatcher.BeginInvoke(() => Shell.DeferredFocus.RepairIfLost(this, () => MainAction), DispatcherPriority.Background);
        };
        // Its focus ring goes below the link: scroll that far too.
        OpenButton.GotKeyboardFocus += (_, _) => Dispatcher.BeginInvoke(
            () => OpenButton.BringIntoView(new Rect(0, 0, OpenButton.ActualWidth, OpenButton.ActualHeight + 6)), DispatcherPriority.Loaded);
        OpenLatestButton.GotKeyboardFocus += (_, _) => Dispatcher.BeginInvoke(
            () => OpenLatestButton.BringIntoView(new Rect(0, 0, OpenLatestButton.ActualWidth, OpenLatestButton.ActualHeight + 6)), DispatcherPriority.Loaded);
        // Disabling a focused Refresh button (running, or reading paused) drops focus to the window; repair it to the card after WPF clears it.
        RefreshButton.IsEnabledChanged += (_, e) =>
        {
            if (e.NewValue is false) Dispatcher.BeginInvoke(() => Shell.DeferredFocus.RepairIfLost(this, () => MainAction), DispatcherPriority.Background);
        };
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is TriageViewModel old) old.PropertyChanged -= OnVmChanged;
            if (e.NewValue is TriageViewModel vm) vm.PropertyChanged += OnVmChanged;
            UpdateCheckedLayout();
        };
    }

    private TriageViewModel? Vm => DataContext as TriageViewModel;

    private void UpdateCheckedLayout()
    {
        var empty = Vm is { ShowCenteredEmpty: true };
        var host = empty ? EmptyCheckedHost : BottomCheckedHost;
        if (CheckedPanel.Parent != host)
        {
            ((Border)CheckedPanel.Parent).Child = null;
            host.Child = CheckedPanel;
        }

        var compact = empty && Vm is { HasCheckedEmails: true } or { CanUndoChecked: true } or { HasCheckedNotice: true };
        EmptyContent.VerticalAlignment = EmptyState.VerticalAlignment = compact ? VerticalAlignment.Top : VerticalAlignment.Center;
        EmptyState.Margin = compact ? new Thickness(0, 12, 0, 20) : default;
        CheckedScroll.MaxHeight = empty ? double.PositiveInfinity : Math.Max(72, ActualHeight * 0.42 - 64);
        CheckedScroll.VerticalScrollBarVisibility = empty ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
    }

    private async void ReadAllChecked(object sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await vm.MarkCheckedReadAsync(vm.NoTaskEmails.Concat(vm.FilteredEmails));
    }

    private async void ReadNoTask(object sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await vm.MarkCheckedReadAsync(vm.NoTaskEmails);
    }

    private async void ReadFiltered(object sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await vm.MarkCheckedReadAsync(vm.FilteredEmails);
    }

    private async void ReadCheckedGroup(object sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && sender is Button { Tag: IReadOnlyList<TriageViewModel.CheckedRow> rows })
            await vm.MarkCheckedReadAsync(rows);
    }

    private async void ReadChecked(object sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && sender is Button { DataContext: TriageViewModel.CheckedRow row }) await vm.MarkCheckedReadAsync([row]);
    }

    private async void OpenChecked(object sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && sender is Button { DataContext: TriageViewModel.CheckedRow row }) await vm.OpenCheckedAsync(row);
    }

    private async void PromoteChecked(object sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && sender is Button { DataContext: TriageViewModel.CheckedRow row }) await vm.PromoteCheckedAsync(row);
    }

    private async void UndoChecked(object sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await vm.UndoCheckedReadAsync();
    }

    private void OnCheckOutlookNow(object sender, RoutedEventArgs e)
    {
        if (CheckOutlookButton.Command is null && Vm is { } vm && vm.RefreshCommand.CanExecute(null))
            vm.RefreshCommand.Execute(null);
    }

    /// <summary>The card's width in the wide layout (capped at 58 % of the pair so the mail sheet always keeps room).</summary>
    private const double WideCard = 460;

    private void SizeCardColumn()
    {
        if (!_wide) return;
        var card = Pair.ActualWidth > 0 ? Math.Min(WideCard, Math.Round(Pair.ActualWidth * 0.58)) : WideCard;
        if (Math.Abs(CardColumn.Width.Value - card) > 1) CardColumn.Width = new GridLength(card);
    }

    /// <summary>Narrow, the card shows 6 lines and 400 characters of what Outlook gave; wide, all of it (15 and 1,200).</summary>
    private void ShowPreview(bool wide) => PreviewBox.SetBinding(TextBox.TextProperty, new Binding(nameof(TriageViewModel.PreviewText))
    {
        Mode = BindingMode.OneWay,
        Converter = wide ? null : NarrowText.Instance,
    });

    private sealed class NarrowText : IValueConverter
    {
        public static readonly NarrowText Instance = new();
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is string text ? string.Join('\n', MailPreviewText.Narrow(text.Split('\n'))) : string.Empty;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }

    private Guid? _scrolledFor;
    private IInputElement? _lastAction;
    private bool _wide;

    /// <summary>The wide layout (docs/ui/WIDE-MODE.md): the mail beside the card, both as tall as what they hold. The same
    /// elements either way, so focus stays on its button and nothing is read from Outlook again.</summary>
    public bool Wide
    {
        get => _wide;
        set
        {
            if (_wide == value) return;
            _wide = value;
            // Focus inside it stays: WPF looks only afterwards, when it is back in the tree.
            MailBlock.DataContext = DataContext; // held over the move: emptied bindings would announce a line again
            (value ? (Panel)CardBody : MailHost).Children.Remove(MailBlock);
            (value ? (Panel)MailHost : CardBody).Children.Add(MailBlock);
            MailBlock.ClearValue(DataContextProperty);
            SubjectLine.Style = (Style)Resources[value ? "Subject.Wide" : "Subject.Narrow"];
            MailBlock.VerticalAlignment = value ? VerticalAlignment.Stretch : VerticalAlignment.Top;
            PreviewBox.Height = value ? double.NaN : 116; // no room to keep beside the card; a long mail scrolls in what there is
            ShowPreview(value);

            CardColumn.Width = value ? new GridLength(Pair.ActualWidth > 0 ? Math.Min(WideCard, Math.Round(Pair.ActualWidth * 0.58)) : WideCard) : new GridLength(1, GridUnitType.Star);
            GapColumn.Width = new GridLength(value ? 40 : 0);
            MailColumn.Width = value ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            MailArea.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            CardSide.VerticalAlignment = value ? VerticalAlignment.Top : VerticalAlignment.Stretch; // Undo follows the card

            // Wide, Tab takes the card, then Undo, then the mail; below the breakpoint the order is the tree's.
            var order = 0;
            foreach (var part in new FrameworkElement[] { BackButton, Cards, Footer, MailArea })
            {
                order++;
                if (value)
                {
                    KeyboardNavigation.SetTabIndex(part, order);
                    if (part != BackButton) KeyboardNavigation.SetTabNavigation(part, KeyboardNavigationMode.Local);
                }
                else
                {
                    part.ClearValue(KeyboardNavigation.TabIndexProperty);
                    part.ClearValue(KeyboardNavigation.TabNavigationProperty);
                }
            }
        }
    }

    public void FocusMainAction()
    {
        if (MainAction is { } target) Shell.DeferredFocus.InActiveWindow(this, target);
    }

    // Empty or finished: Go to Now; Paused: Keep going; Current: Keep; otherwise Back if shown.
    public IInputElement? MainAction => Vm is not { } vm ? null
        : vm.ShowCenteredEmpty ? GoToNowButton
        : vm.ShowCenteredPaused ? KeepGoingButton
        : vm.HasCurrent ? KeepButton
        : vm.CanGoBack ? (BackButton.IsVisible ? BackButton : null)
        : KeepButton;

    // No focus move after "Open in Outlook": focus stays on the link, so a held or double Enter on coming back can only
    // open the mail again. Moving it to Keep (the default) would let that Enter keep the item.

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TriageViewModel.ShowCenteredEmpty) or nameof(TriageViewModel.HasCheckedEmails)
            or nameof(TriageViewModel.CanUndoChecked) or nameof(TriageViewModel.HasCheckedNotice) or nameof(TriageViewModel.CheckedExpanded))
            UpdateCheckedLayout();

        // In a short window the line under "Open in Outlook" can be below what shows.
        if (e.PropertyName == nameof(TriageViewModel.OpenMessage) && Vm is { HasOpenMessage: true })
            Dispatcher.BeginInvoke(() => OpenLine.BringIntoView(), DispatcherPriority.Loaded);
        if (e.PropertyName is not (nameof(TriageViewModel.HasCurrent) or nameof(TriageViewModel.IsFinished) or nameof(TriageViewModel.IsPaused)
            or nameof(TriageViewModel.ShowEmptyState) or nameof(TriageViewModel.ShowCenteredEmpty) or nameof(TriageViewModel.ShowCenteredPaused))) return;
        if (Vm?.Current?.Id == _scrolledFor && MainAction == _lastAction) return;
        _lastAction = MainAction;
        if (Vm?.Current?.Id != _scrolledFor) CardScroll.ScrollToTop(); // the next card starts at its title; a refresh stays put
        _scrolledFor = Vm?.Current?.Id;
        if (!CheckedPanel.IsKeyboardFocusWithin) FocusMainAction();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.IsRepeat) return;
        if (Vm is not { } vm) return;
        if (CheckedPanel.IsKeyboardFocusWithin)
        {
            if ((e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) ||
                (e.Key == Key.U && Keyboard.Modifiers == ModifierKeys.None))
            {
                if (vm.CanUndoChecked) vm.UndoCheckedReadCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (Keyboard.Modifiers == ModifierKeys.None && e.Key is Key.K or Key.S or Key.D or Key.N or Key.O or Key.G)
            {
                e.Handled = true;
                return;
            }
        }
        if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) { vm.UndoCommand.Execute(null); e.Handled = true; return; }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.F5)
        {
            if (RefreshButton.Command is { } check && check.CanExecute(null)) check.Execute(null);
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case Key.K: vm.KeepCommand.Execute(null); break;
            case Key.S: vm.SnoozeCommand.Execute(null); break;
            case Key.N: vm.DismissCommand.Execute(null); break;
            case Key.D: vm.DoneCommand.Execute(null); break;
            case Key.G: vm.KeepGoingCommand.Execute(null); break;
            case Key.U: vm.UndoCommand.Execute(null); break;
            case Key.O when vm.OpenInOutlookCommand.CanExecute(null): vm.OpenInOutlookCommand.Execute(null); break;
            case Key.Escape: vm.CloseCommand.Execute(null); break;
            case Key.B when vm.CanGoBack: vm.CloseCommand.Execute(null); break; // the top-left Back, as a key (paused, done, empty)
            default: return;
        }
        e.Handled = true;
    }
}
