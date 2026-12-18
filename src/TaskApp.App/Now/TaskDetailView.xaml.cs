using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using TaskApp.Ui.Copilot;
using TaskApp.Ui.Now;

namespace TaskApp.App.Now;

/// <summary>One task's page. Logic lives in <see cref="TaskDetailViewModel"/>; this holds keys and focus.</summary>
public partial class TaskDetailView : UserControl
{
    public TaskDetailView()
    {
        InitializeComponent();
        PreviewKeyDown += OnKey;
        PreviewMouseDown += OnMouseDownBeside; // this one tunnels; PreviewMouseLeftButtonDown only reaches each element by itself
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is TaskDetailViewModel old) old.PropertyChanged -= OnVmChanged;
            if (e.NewValue is TaskDetailViewModel vm) vm.PropertyChanged += OnVmChanged;
            UpdateBackButton();
        };
        GotKeyboardFocus += (_, e) => _focused = e.NewFocus as UIElement;
    }

    private UIElement? _focused;
    private bool _side;
    private ContextMenu? _categoryMenu;
    private ContextMenu? _moreMenu;
    private ContextMenu? _doneMenu;

    /// <summary>Wide All tasks: the page fills the sheet beside the list. The list has Back, and the text is centred at 680.</summary>
    public bool Side
    {
        get => _side;
        set
        {
            if (_side == value) return;
            _side = value;
            UpdateBackButton();
            if (value) BackButton.Margin = new Thickness(24, 16, 0, 0);
            else BackButton.ClearValue(MarginProperty);
            PageScroll.Margin = value ? default : new Thickness(0, 0, -12, 0);
            Page.Margin = value ? new Thickness(32, 28, 32, 20) : new Thickness(0, 0, 12, 0);
            DeletedLine.Margin = value ? new Thickness(32, 8, 32, 12) : new Thickness(0, 8, 0, 0);
            Page.MaxWidth = DeletedLine.MaxWidth = value ? TaskApp.Ui.WideLayout.TaskPage : double.PositiveInfinity;
            if (Vm is { } vm) vm.Beside = value;
            AutomationProperties.SetName(this, value ? "Task" : string.Empty);
        }
    }

    /// <summary>Esc with nothing left to empty or close, beside the list.</summary>
    public event Action? ListRequested;

    /// <summary>Whether a focus that got lost was this page's: beside the list it may have been the list's.</summary>
    public Func<bool> TakesFocus { get; set; } = () => true;

    /// <summary>The second click of a double-click: after Done the next task stands here, and it isn't that one's.</summary>
    private void OnDoneMouseDown(object sender, MouseButtonEventArgs e) => e.Handled = e.ClickCount > 1;

    /// <summary>Beside the list: whether the task shown is the one selected. Until it is, a click on a button would land on another task's.</summary>
    public Func<bool> TakesClicks { get; set; } = () => true;

    /// <summary>As <see cref="OnDoneMouseDown"/>, for every button beside the list: after "Not yet" others move up under the pointer.</summary>
    private void OnMouseDownBeside(object sender, MouseButtonEventArgs e)
    {
        if (!Side || e.ChangedButton != MouseButton.Left || e.ClickCount == 1 && TakesClicks()) return;
        var at = e.OriginalSource as DependencyObject;
        while (at is System.Windows.Media.Visual and not ButtonBase) at = System.Windows.Media.VisualTreeHelper.GetParent(at);
        e.Handled = at is ButtonBase and not RepeatButton; // a scroll bar's arrows may be pressed fast
    }

    /// <summary>Still waiting, Show my reply, Not yet: focus goes on to the update box.</summary>
    private void OnRowActionClick(object sender, RoutedEventArgs e) => Shell.DeferredFocus.InActiveWindow(this, CommentBox);

    /// <summary>Open sent email / Latest in thread: keep focus on the clicked button once its async command finishes instead of jumping to the update box.</summary>
    private void OnMailButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        void Back(object? s, DependencyPropertyChangedEventArgs args)
        {
            if (args.NewValue is not true) return;
            button.IsEnabledChanged -= Back;
            if (Keyboard.FocusedElement is not TextBoxBase) Shell.DeferredFocus.InActiveWindow(this, button);
        }
        button.IsEnabledChanged += Back;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            if (button.IsEnabled) button.IsEnabledChanged -= Back;
        });
    }

    private void OnAskChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is AskCopilotViewModel old) old.PropertyChanged -= OnAskPropertyChanged;
        if (e.NewValue is AskCopilotViewModel ask) ask.PropertyChanged += OnAskPropertyChanged;
    }

    /// <summary>Discard, or Esc closing the panel, hides what had focus, and Esc and Ctrl+Enter work only from inside the page:
    /// focus goes to "Ask Copilot about this". A button only disabled while it ran (Paste) gets it back.</summary>
    private void OnAskPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not ("" or nameof(AskCopilotViewModel.IsOpen))) return;
        Shell.DeferredFocus.RepairIfLost(this, () =>
        {
            // Only its own: a page refresh raises this too, and Done's or a comment delete's lost focus goes to their Undo.
            if (!ReferenceEquals(_focused, AskButton) && !(_focused is { } last && AskPanel.IsAncestorOf(last))) return null;
            if (Vm is not { HasAsk: true, Ask: { } ask } || !ask.PasteCommand.CanExecute(null)) return null; // busy: raised again at the end
            return Shell.DeferredFocus.CanReturnTo(_focused, this) ? _focused : AskButton;
        });
    }

    private void UpdateBackButton() =>
        BackButton.Visibility = !Side || Vm is { CanGoBack: true } ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>A refresh replaces parts of the page (and can remove the page's task): keep keyboard focus on the page,
    /// or Esc and Ctrl+Enter stop working until the next click. Only inside the active window, never stealing focus.</summary>
    private void OnVmChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TaskDetailViewModel.EditingCommentSeq) && Vm is { IsEditingComment: true }) FocusEditBox();
        if (e.PropertyName != string.Empty) return;
        UpdateBackButton();
        Dispatcher.BeginInvoke(() =>
        {
            if (Vm is not { } vm || !IsVisible || !TakesFocus() || Window.GetWindow(this)?.IsActive != true) return;
            // Focus still on something shown (here or elsewhere): leave it. The window itself counts as lost.
            if (Keyboard.FocusedElement is UIElement { IsVisible: true } and not Window) return;
            // After Done the button is gone: focus goes to Undo, as in All tasks (where it goes to the list). After a delete
            // it goes to that delete's Undo, and after that Undo to the box (never on to Done's Undo).
            IInputElement target = !vm.HasTask ? BackButton
                : vm.HasDeletedComment && _focused is FrameworkElement f && AutomationProperties.GetAutomationId(f) == "Detail.DeleteComment" ? RestoreButton
                : ReferenceEquals(_focused, RestoreButton) ? CommentBox
                : vm.HasUndo ? UndoButton
                : CommentBox;
            Keyboard.Focus(target);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private TaskDetailViewModel? Vm => DataContext as TaskDetailViewModel;

    /// <summary>Focus goes to the comment box: adding an update is what this page is mostly for.</summary>
    public void FocusMainAction()
    {
        if (MainAction is { } target) Shell.DeferredFocus.InActiveWindow(this, target);
    }

    public IInputElement? MainAction => Vm is not { } vm ? null : vm.CanRetry ? RetryButton : vm.HasTask ? CommentBox : BackButton;

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            // In the Copilot proposal's box Ctrl+Enter adds that update; anywhere else it adds the page's own.
            // In a comment's inline edit box it saves that edit.
            if (vm.IsEditingComment && IsEditBox(e.OriginalSource))
            {
                vm.SaveEditCommentCommand.Execute(null);
                Shell.DeferredFocus.InActiveWindow(this, CommentBox);
            }
            else if (e.OriginalSource is DependencyObject source && AskProposal.IsAncestorOf(source) || ReferenceEquals(e.OriginalSource, AskProposal))
                vm.Ask?.AddCommand.Execute(null);
            else vm.AddCommentCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            // The first Esc closes an open menu, a comment's edit box, the fold picker, or Done for now strip, then empties a
            // draft, then closes Copilot, then goes back.
            if (_doneMenu?.IsOpen == true) _doneMenu.IsOpen = false;
            else if (_moreMenu?.IsOpen == true) _moreMenu.IsOpen = false;
            else if (_categoryMenu?.IsOpen == true) _categoryMenu.IsOpen = false;
            else if (vm.IsEditingComment)
            {
                vm.CancelEditCommentCommand.Execute(null);
                Shell.DeferredFocus.InActiveWindow(this, CommentBox);
            }
            else if (vm.IsAddingCategory) { vm.IsAddingCategory = false; Shell.DeferredFocus.InActiveWindow(this, CategoryButton); }
            else if (vm.FoldPickerOpen) vm.CancelFoldPickerCommand.Execute(null);
            else if (vm.DoneForNow.IsOpen) vm.DoneForNow.Close();
            else if (vm.HasComment) vm.CommentText = string.Empty;
            else if (vm.Ask is { IsOpen: true } ask) ask.IsOpen = false;
            else if (vm.CanGoBack) vm.CloseCommand.Execute(null);
            else if (Side) ListRequested?.Invoke(); // not Close, which ends "Comment deleted · Undo"
            else vm.CloseCommand.Execute(null);
            e.Handled = true;
        }
    }

    private static bool IsEditBox(object? source) =>
        source is FrameworkElement f && AutomationProperties.GetAutomationId(f) == "Detail.Comment.EditBox";

    /// <summary>A comment row just went into edit mode: once layout has made its row, the box takes focus, caret at the end.</summary>
    private void FocusEditBox() => Shell.DeferredFocus.InActiveWindow(this, () =>
    {
        if (Vm is not { IsEditingComment: true } || FindEditBox(this) is not { } box) return;
        box.CaretIndex = box.Text.Length;
        Keyboard.Focus(box);
    }, System.Windows.Threading.DispatcherPriority.Background);

    private static TextBox? FindEditBox(DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is TextBox { IsVisible: true } box && IsEditBox(box)) return box;
            if (FindEditBox(child) is { } found) return found;
        }
        return null;
    }

    /// <summary>Save or Cancel: the row goes back to display, so focus goes on to the update box.</summary>
    private void OnEditDoneClick(object sender, RoutedEventArgs e) => Shell.DeferredFocus.InActiveWindow(this, CommentBox);

    private void OnDoneForNowVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true) Shell.DeferredFocus.RepairIfLost(this, () => MainAction);
        else Shell.DeferredFocus.InActiveWindow(this, DoneForNowStrip.FocusNote);
    }

    private void OnFoldPickerVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true) Shell.DeferredFocus.RepairIfLost(this, () => MainAction);
        else Shell.DeferredFocus.InActiveWindow(this, FoldSearchBox);
    }

    private void OnNewCategoryVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true) Shell.DeferredFocus.RepairIfLost(this, () => CategoryButton);
        else Shell.DeferredFocus.InActiveWindow(this, NewCategoryBox);
    }

    private void OnNewCategoryKey(object sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (vm.AddCategoryCommand.CanExecute(null)) vm.AddCategoryCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            vm.IsAddingCategory = false;
            Shell.DeferredFocus.InActiveWindow(this, CategoryButton);
            e.Handled = true;
        }
    }

    private void OnDoneMoreClick(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (_doneMenu is { IsOpen: true } prev) prev.IsOpen = false;
        if (_moreMenu is { IsOpen: true } more) more.IsOpen = false;
        if (_categoryMenu is { IsOpen: true } cat) cat.IsOpen = false;
        var anchor = (FrameworkElement)sender;
        var target = System.Windows.Media.VisualTreeHelper.GetParent(anchor) as FrameworkElement ?? anchor;
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom };
        var pause = new MenuItem { Header = "Pause & pick up later…", Command = vm.DoneForNow.ToggleCommand };
        AutomationProperties.SetAutomationId(pause, "Detail.DoneForNow");
        menu.Items.Add(pause);
        if (vm.CanSnooze && vm.SnoozeChoices.FirstOrDefault(c => c.Label == "Tomorrow") is { } tomorrow)
        {
            var tomorrowItem = new MenuItem { Header = "Tomorrow", Command = vm.SnoozeCommand, CommandParameter = tomorrow };
            AutomationProperties.SetAutomationId(tomorrowItem, "Detail.Tomorrow");
            menu.Items.Add(tomorrowItem);
        }
        if (InputManager.Current.MostRecentInputDevice is KeyboardDevice)
            menu.Opened += (_, _) => menu.Items.OfType<MenuItem>().FirstOrDefault()?.Focus();
        menu.Closed += (_, _) => { if (ReferenceEquals(_doneMenu, menu)) _doneMenu = null; };
        Shell.HeldKeys.IgnoreRepeats(menu);
        _doneMenu = menu;
        menu.IsOpen = true;
    }

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (_moreMenu is { IsOpen: true } prev) prev.IsOpen = false;
        if (_doneMenu is { IsOpen: true } done) done.IsOpen = false;
        if (_categoryMenu is { IsOpen: true } cat) cat.IsOpen = false;
        var menu = new ContextMenu { PlacementTarget = MoreButton, Placement = PlacementMode.Bottom };
        if (vm.CanFold)
        {
            var fold = new MenuItem { Header = "Fold into…", Command = vm.OpenFoldPickerCommand, ToolTip = "Fold this task into another open task" };
            AutomationProperties.SetAutomationId(fold, "Detail.FoldInto");
            menu.Items.Add(fold);
        }
        if (vm.CanSnooze)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            var heading = new Separator { Tag = "Snooze", Style = (Style)FindResource("Menu.Heading") };
            AutomationProperties.SetName(heading, "Snooze");
            menu.Items.Add(heading);
            foreach (var choice in vm.SnoozeChoices)
            {
                var item = new MenuItem { Header = choice.Label, Command = vm.SnoozeCommand, CommandParameter = choice };
                AutomationProperties.SetAutomationId(item, "Detail.Snooze." + choice.Label.Replace(" ", ""));
                menu.Items.Add(item);
            }
        }
        if (menu.Items.Count == 0) return;
        if (InputManager.Current.MostRecentInputDevice is KeyboardDevice)
            menu.Opened += (_, _) => menu.Items.OfType<MenuItem>().FirstOrDefault()?.Focus();
        menu.Closed += (_, _) => { if (ReferenceEquals(_moreMenu, menu)) _moreMenu = null; };
        Shell.HeldKeys.IgnoreRepeats(menu);
        _moreMenu = menu;
        menu.IsOpen = true;
    }

    private void OnCategoryClick(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (_categoryMenu is { IsOpen: true } prev) prev.IsOpen = false;
        if (_moreMenu is { IsOpen: true } more) more.IsOpen = false;
        if (_doneMenu is { IsOpen: true } done) done.IsOpen = false;
        var menu = new ContextMenu { PlacementTarget = CategoryButton, Placement = PlacementMode.Bottom, MaxHeight = 320 };
        foreach (var choice in vm.CategoryChoices)
        {
            var item = new MenuItem
            {
                Header = new TextBlock { Text = choice.Label, MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis },
                IsCheckable = true,
                IsChecked = choice.IsCurrent,
                Command = vm.SetCategoryCommand,
                CommandParameter = choice,
            };
            AutomationProperties.SetAutomationId(item, "Detail." + choice.AutomationId);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var addItem = new MenuItem { Header = "+ New category…" };
        AutomationProperties.SetAutomationId(addItem, "Detail.Category.New");
        addItem.Click += (_, _) =>
        {
            vm.IsAddingCategory = true;
            Shell.DeferredFocus.InActiveWindow(this, NewCategoryBox);
        };
        menu.Items.Add(addItem);
        var manage = new MenuItem { Header = "Manage categories…", Command = vm.ManageCategoriesCommand };
        AutomationProperties.SetAutomationId(manage, "Detail.Category.Manage");
        menu.Items.Add(manage);
        if (InputManager.Current.MostRecentInputDevice is KeyboardDevice)
            menu.Opened += (_, _) =>
                (menu.Items.OfType<MenuItem>().FirstOrDefault(i => i.IsChecked) ?? menu.Items.OfType<MenuItem>().FirstOrDefault())?.Focus();
        menu.Closed += (_, _) => { if (ReferenceEquals(_categoryMenu, menu)) _categoryMenu = null; };
        Shell.HeldKeys.IgnoreRepeats(menu);
        _categoryMenu = menu;
        menu.IsOpen = true;
    }

    /// <summary>Back to writing: Add was pressed (either of its two looks), so the next update starts in the box.</summary>
    private void OnAddClick(object sender, RoutedEventArgs e) => Shell.DeferredFocus.InActiveWindow(this, CommentBox);
}
