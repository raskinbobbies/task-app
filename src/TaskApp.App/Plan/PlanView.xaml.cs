using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using TaskApp.Ui.Plan;

namespace TaskApp.App.Plan;

/// <summary>Plan my day. Logic lives in <see cref="PlanViewModel"/>; this maps Esc (an open prep box
/// first, then the page), keeps focus on Back and tells
/// a screen reader what loaded, or that it failed.</summary>
public partial class PlanView : UserControl
{
    private string? _lastSpoken;

    public PlanView()
    {
        InitializeComponent();
        // A taller window: the day is no tab stop any more, and Windows drops focus to the window. Looked at after that.
        DayScroll.FocusableChanged += (_, e) =>
        {
            if (e.NewValue is false) Dispatcher.BeginInvoke(() => Shell.DeferredFocus.RepairIfLost(this, () => MainAction), DispatcherPriority.Background);
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || Keyboard.Modifiers != ModifierKeys.None || DataContext is not PlanViewModel vm) return;
            if (!vm.ClosePrep()) vm.CloseCommand.Execute(null); // an open prep box first, then the page
            e.Handled = true;
        };
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is PlanViewModel old) old.PropertyChanged -= OnVmChanged;
            if (e.NewValue is PlanViewModel vm) vm.PropertyChanged += OnVmChanged;
        };
    }

    private bool _wide;

    /// <summary>The wide layout (docs/ui/WIDE-MODE.md): the day on the left and the prompt on the right, each in the height
    /// there is, so the day scrolls by itself and Copy stays in view. The same elements either way.</summary>
    public bool Wide
    {
        get => _wide;
        set
        {
            if (_wide == value) return;
            _wide = value;
            Scroll.VerticalScrollBarVisibility = value ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            (DayColumn.Width, GapColumn.Width, CopilotColumn.Width) = value
                ? (new GridLength(1.15, GridUnitType.Star), new GridLength(56), new GridLength(1, GridUnitType.Star))
                : (new GridLength(1, GridUnitType.Star), new GridLength(0), new GridLength(0));
            SidesRow.Height = value ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            Grid.SetRow(CopilotSide, value ? 0 : 1);
            Grid.SetColumn(CopilotSide, value ? 2 : 0);
            CopilotSide.Margin = new Thickness(0, value ? 20 : 24, 0, 0); // wide, level with the day's first row
            PromptBox.MaxHeight = value ? double.PositiveInfinity : 150;
            // The sides are named only while there are two.
            AutomationProperties.SetName(DaySide, value ? "Your day" : "");
            AutomationProperties.SetName(CopilotSide, value ? "For Copilot" : "");
            AutomationProperties.SetName(DayScroll, value ? "The day's list" : "");
            // What had focus may now be below the fold of its side.
            if (Keyboard.FocusedElement is FrameworkElement focused && IsAncestorOf(focused))
                Dispatcher.BeginInvoke(focused.BringIntoView, DispatcherPriority.Loaded);
        }
    }

    public void FocusMainAction() => Shell.DeferredFocus.InActiveWindow(this, MainAction);

    public IInputElement MainAction => BackButton.Visibility == Visibility.Visible ? BackButton : PlanHeading;

    /// <summary>A prep box that closed with focus in it (Esc) gives it to its row's icon, which opens it again.</summary>
    private void OnPrepVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) return;
        Shell.DeferredFocus.RepairIfLost(this, () =>
        {
            var toggle = ((sender as FrameworkElement)?.Parent as Panel)?.Children.OfType<Button>().FirstOrDefault();
            return Shell.DeferredFocus.CanReturnTo(toggle, this) ? toggle : MainAction; // Back: the plan was made again and the row is gone
        });
    }

    /// <summary>LiveSetting alone never announces, so a plan that loaded or failed is raised from here.</summary>
    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PlanViewModel.Spoken)) return;
        var said = (DataContext as PlanViewModel)?.Spoken;
        if (said is null) { _lastSpoken = null; return; } // loading: the next result is news, even if it reads the same
        if (said == _lastSpoken || !IsVisible) return;
        _lastSpoken = said;
        Dispatcher.BeginInvoke(() => UIElementAutomationPeer.CreatePeerForElement(Scroll)?.RaiseNotificationEvent(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, said, "Plan"),
            DispatcherPriority.Background);
    }
}
