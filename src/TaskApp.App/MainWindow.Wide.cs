using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using TaskApp.Ui.Now;

namespace TaskApp.App;

/// <summary>The keys that go between wide All tasks' two sides (docs/ui/WIDE-MODE.md, Keyboard). Each side's own keys are in its view.</summary>
public partial class MainWindow
{
    private static readonly TimeSpan SecondEnter = TimeSpan.FromMilliseconds(500);

    private IInputElement? _goingFrom; // asked to go to the task from here, and it is still loading
    private bool _byEnter;
    private long? _enteredAt; // Enter on a row brought focus to the task then, and no other key has been pressed since

    private bool _escape; // the last key pressed was Esc, beside the list or in it

    private void AddWideKeys()
    {
        PreviewKeyDown += OnWideKey; // after HeldKeys
        PreviewTextInput += (_, e) => // as in the list: "/" by what it types
        {
            if (IsOnboardingOpen) return;
            if (IsGoing)
            {
                e.Handled = true; // meant for the update that is still loading, not for the list
                return;
            }
            if (e.Text != "/" || !_side || !_onTask || Keyboard.FocusedElement is TextBoxBase) return;
            AllTasksView.FocusSearch();
            e.Handled = true;
        };
        AllTasksView.TaskRequested += () => GoToTask(byEnter: true);
        // To the list only: a "Comment deleted · Undo" stays, so a task that has left the list must too.
        DetailView.ListRequested += () => AllTasksView.FocusList(select: _detail is not { HasDeletedComment: true });
    }

    /// <summary>The list's commands on the task at the right, and its clicks.</summary>
    private void ConnectTask(TaskDetailViewModel detail)
    {
        detail.UseList(_allTasks);
        detail.AfterDrop = BackToList;
        DetailView.TakesClicks = () => (_allTasks.SelectedId == detail.OpenId || detail.CanGoBack) && (detail.HasTask || detail.CanRetry);
    }

    /// <summary>Waiting in the list for the task to load.</summary>
    private bool IsGoing => _goingFrom is not null && ReferenceEquals(Keyboard.FocusedElement, _goingFrom);

    private static bool IsTyping(KeyEventArgs e) => e.KeyboardDevice.Modifiers is ModifierKeys.None or ModifierKeys.Shift &&
        e.Key is Key.Space or Key.LeftShift or Key.RightShift or (>= Key.D0 and <= Key.Z) or (>= Key.NumPad0 and <= Key.Divide) or (>= Key.Oem1 and <= Key.Oem102);

    private void OnWideKey(object sender, KeyEventArgs e)
    {
        if (IsOnboardingOpen) return;
        if (!e.IsRepeat) _escape = _side && e.Key == Key.Escape;
        else if (e.Key == Key.Escape && (_side || _escape)) // one press, one step; held, it would also close the window from Now. A menu keeps its own first Esc
        {
            e.Handled = true;
            return;
        }
        if (!_side) return;
        if (IsGoing && IsTyping(e)) // the start of their update: the jump still comes
        {
            e.Handled = e.Key == Key.E; // not the contact menu
            return;
        }
        if (e.Key != Key.Enter) _goingFrom = null; // they went on with something else
        if (_enteredAt is { } at)
        {
            // The Enter from the list, still held or pressed twice: not a new line in the update.
            if (e.Key == Key.Enter && (e.IsRepeat || Environment.TickCount64 - at < SecondEnter.TotalMilliseconds))
            {
                e.Handled = true;
                return;
            }
            _enteredAt = null;
        }
        var modifiers = e.KeyboardDevice.Modifiers;
        // A button pressed there often takes focus elsewhere: the same Enter does nothing more where it lands.
        if (e.Key == Key.Enter && modifiers == ModifierKeys.None && _onTask && Keyboard.FocusedElement is ButtonBase) _enteredAt = Environment.TickCount64;
        switch (e.Key)
        {
            case Key.F6 when modifiers is ModifierKeys.None or ModifierKeys.Shift:
                if (e.IsRepeat) break;
                if (_onTask) AllTasksView.FocusList(select: false);
                else GoToTask(byEnter: false);
                break;
            case Key.F when modifiers == ModifierKeys.Control && _onTask:
                AllTasksView.FocusSearch();
                break;
            case Key.E when modifiers == ModifierKeys.None && _onTask && Keyboard.FocusedElement is not TextBoxBase:
                AllTasksView.OpenContacts();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    /// <summary>To the update box of the selected row's task, now or as soon as the task has loaded.</summary>
    private void GoToTask(bool byEnter)
    {
        _allTasks.ShowNow();
        if (_detail?.OpenId is null) return; // nothing at the right
        (_goingFrom, _byEnter) = (Keyboard.FocusedElement, byEnter);
        ArriveAtTask();
    }

    private void ArriveAtTask()
    {
        if (_goingFrom is null || _detail is not ({ HasTask: true } or { CanRetry: true })) return;
        var stillThere = _side && ReferenceEquals(Keyboard.FocusedElement, _goingFrom);
        _goingFrom = null;
        if (!stillThere) return;
        Keyboard.Focus(DetailView.MainAction);
        if (_byEnter) _enteredAt = Environment.TickCount64;
    }
}
