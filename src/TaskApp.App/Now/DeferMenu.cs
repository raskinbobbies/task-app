using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Threading;
using TaskApp.Ui.Now;

namespace TaskApp.App.Now;

internal static class DeferMenu
{
    internal static void AddChoices(ContextMenu menu, IEnumerable<SnoozeChoice> choices, ICommand command,
        string prefix, Action pickDay)
    {
        menu.Items.Add(new Separator());
        foreach (var choice in choices)
        {
            var item = new MenuItem { Header = choice.Label, Command = command, CommandParameter = choice };
            var id = choice.Label switch
            {
                "Tomorrow" or "Tomorrow morning" or "This morning" => "Tomorrow",
                "Next week" => "Snooze.NextWeek",
                _ => "Snooze.LaterToday",
            };
            AutomationProperties.SetAutomationId(item, prefix + id);
            menu.Items.Add(item);
        }
        var pick = new MenuItem { Header = "Pick a day…" };
        pick.Click += (_, _) => pickDay();
        menu.Items.Add(pick);
    }

    internal static Popup OpenDayPicker(FrameworkElement anchor, DateOnly firstDay, Func<DateOnly, Task> choose, Action? closed = null)
    {
        var first = firstDay.ToDateTime(TimeOnly.MinValue);
        var calendar = new Calendar { DisplayDateStart = first, SelectedDate = first, DisplayDate = first };
        AutomationProperties.SetName(calendar, "Snooze until the morning of");
        var popup = new Popup
        {
            PlacementTarget = anchor, Placement = PlacementMode.Bottom, StaysOpen = false, Child = calendar,
            AllowsTransparency = true,
        };
        void Choose()
        {
            if (calendar.SelectedDate is not { } d) return;
            popup.IsOpen = false;
            _ = choose(DateOnly.FromDateTime(d));
        }
        calendar.PreviewMouseUp += (_, _) => { if (Mouse.Captured is CalendarItem) Mouse.Capture(null); };
        // A click on a day picks it; arrow keys only move, Enter picks. Read from the day button, not from
        // SelectedDatesChanged: the first day starts selected, so clicking it changes nothing.
        calendar.PreviewMouseLeftButtonUp += (_, e) =>
        {
            for (var at = e.OriginalSource as DependencyObject; at is System.Windows.Media.Visual and not Calendar;
                 at = System.Windows.Media.VisualTreeHelper.GetParent(at))
            {
                if (at is not CalendarDayButton { IsBlackedOut: false, DataContext: DateTime day }) continue;
                calendar.SelectedDate = day;
                Choose();
                return;
            }
        };
        Shell.HeldKeys.IgnoreRepeats(calendar); // the Enter on "Pick a day…", still held, must not pick the first day
        // Preview: a day button takes Enter itself, so KeyDown never reaches the calendar. Enter on the month arrows and
        // the header is left to them.
        calendar.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            if (e.OriginalSource is CalendarDayButton { IsBlackedOut: false, DataContext: DateTime day }) calendar.SelectedDate = day;
            // On the calendar itself only the day on screen: not from the month or year view, or from a month paged away from.
            else if (e.OriginalSource != calendar || calendar.DisplayMode != CalendarMode.Month || calendar.SelectedDate is not { } at
                     || (at.Year, at.Month) != (calendar.DisplayDate.Year, calendar.DisplayDate.Month)) return;
            Choose();
            e.Handled = true;
        };
        calendar.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { popup.IsOpen = false; e.Handled = true; }
        };
        if (closed is not null) popup.Closed += (_, _) => closed();
        popup.IsOpen = true;
        // Only while this opening is still up in the window the owner is in: a picker already closed, or one in a window
        // left behind, takes no focus.
        calendar.Dispatcher.BeginInvoke(() =>
        {
            if (popup.IsOpen && Window.GetWindow(anchor)?.IsActive == true) calendar.Focus();
        }, DispatcherPriority.Input);
        return popup;
    }
}
