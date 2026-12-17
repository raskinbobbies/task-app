using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TaskApp.App.Controls;
using TaskApp.App.Now;
using TaskApp.App.Plan;
using TaskApp.App.Theme;
using TaskApp.App.Week;
using TaskApp.Ui.Now;
using TaskApp.Ui.Plan;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Week;

namespace TaskApp.App.Tests;

/// <summary>Verifies visual clickability affordances across button styles and clickable task rows in Light and Dark
/// themes without showing windows on screen.</summary>
public class ClickabilityAffordanceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ghost_quiet_icon_and_link_styles_distinguish_buttons_from_plain_text(bool dark) => WpfHost.Run(() =>
    {
        var resources = WpfHost.AppResources();
        var previousDark = ThemeManager.ForceDark;
        ThemeManager.ForceDark = dark;
        try
        {
            ThemeManager.Apply(resources);
            var buttonBg = Assert.IsType<SolidColorBrush>(resources["Brush.ButtonBg"]).Color;
            var buttonBorder = Assert.IsType<SolidColorBrush>(resources["Brush.ButtonBorder"]).Color;
            var subtleFill = Assert.IsType<SolidColorBrush>(resources["Brush.SubtleFill"]).Color;
            var ink = Assert.IsType<SolidColorBrush>(resources["Brush.Ink"]).Color;
            var muted = Assert.IsType<SolidColorBrush>(resources["Brush.Muted"]).Color;
            var accent = Assert.IsType<SolidColorBrush>(resources["Brush.Accent"]).Color;

            foreach (var key in new[] { "Button.Ghost", "Button.Ghost.Small" })
            {
                var button = new Button { Style = (Style)resources[key] };
                Assert.Equal(Cursors.Hand, button.Cursor);
                Assert.Equal(buttonBg, Assert.IsType<SolidColorBrush>(button.Background).Color);
                Assert.Equal(buttonBorder, Assert.IsType<SolidColorBrush>(button.BorderBrush).Color);
                Assert.Equal(ink, Assert.IsType<SolidColorBrush>(button.Foreground).Color);
            }

            foreach (var key in new[] { "Button.Subtle", "Button.Quiet", "Button.Subtle.Danger", "Button.Icon", "Button.Icon.Danger" })
            {
                var button = new Button { Style = (Style)resources[key] };
                Assert.Equal(Cursors.Hand, button.Cursor);
                Assert.Equal(subtleFill, Assert.IsType<SolidColorBrush>(button.Background).Color);
                Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(button.BorderBrush).Color);
                Assert.Equal(ink, Assert.IsType<SolidColorBrush>(button.Foreground).Color);
            }

            var back = new Button { Style = (Style)resources["Button.Back"] };
            Assert.Equal((Cursors.Hand, muted, Brushes.Transparent, Brushes.Transparent),
                (back.Cursor, Assert.IsType<SolidColorBrush>(back.Foreground).Color, back.Background, back.BorderBrush));

            var link = new Button { Style = (Style)resources["Button.Link"] };
            Assert.Equal((Cursors.Hand, accent, Brushes.Transparent, Brushes.Transparent),
                (link.Cursor, Assert.IsType<SolidColorBrush>(link.Foreground).Color, link.Background, link.BorderBrush));

            var rowButton = new Button { Style = (Style)resources["Button.Row"] };
            Assert.Equal((Cursors.Hand, Brushes.Transparent, Brushes.Transparent), (rowButton.Cursor, rowButton.Background, rowButton.BorderBrush));

            foreach (var key in new[] { "Button.Caption", "Button.Caption.Close" })
                Assert.Equal(Cursors.Arrow, new Button { Style = (Style)resources[key] }.Cursor);
        }
        finally
        {
            ThemeManager.ForceDark = previousDark;
            ThemeManager.Apply(resources);
        }
        return 0;
    });

    [Fact]
    public void Today_All_tasks_and_Week_rows_carry_hand_cursor_without_Today_chevrons() => WpfHost.Run(() =>
    {
        var resources = WpfHost.AppResources();
        ThemeManager.Apply(resources);
        var chevron = Application.Current.FindResource("Icon.ChevronRight");

        // Today: task and done rows keep Hand cursor and Button.Row hover surface, without trailing chevrons; meetings have no task button.
        var plan = new PlanView();
        var rowTemplate = (DataTemplate)plan.Resources["Row"];
        var taskHost = new ContentControl { Content = new PlanRow("Plan.Line.1", "09:00", "Send deck", "Due today", false, TaskId: Guid.NewGuid()), ContentTemplate = rowTemplate };
        var meetingHost = new ContentControl { Content = new PlanRow("Plan.Line.2", "10:00", "Design review", null, true), ContentTemplate = rowTemplate };
        var doneHost = new ContentControl { Content = new DoneTaskRow(Guid.NewGuid(), "Sent summary", "EndOfDay.Done.1"), ContentTemplate = (DataTemplate)plan.Resources["DoneRow"] };

        // Week -> Done row
        var weekDoneTemplate = LogicalDescendants<ItemsControl>(new WeekView())
            .Single(c => AutomationProperties.GetAutomationId(c) == "Week.Done.List").ItemTemplate;
        var weekDoneHost = new ContentControl { Content = new DoneRow(Guid.NewGuid(), "Shipped deck"), ContentTemplate = weekDoneTemplate };

        var window = new Window
        {
            Width = 600, Height = 500, Left = -32000, Top = -32000, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
            Content = new StackPanel { Children = { taskHost, meetingHost, doneHost, weekDoneHost } },
        };
        try
        {
            window.Show();
            window.UpdateLayout();

            var taskButton = Descendants<Button>(taskHost).Single(b => b.Visibility == Visibility.Visible && b.Style == (Style)plan.Resources["TaskRowButton"]);
            Assert.Equal(Cursors.Hand, taskButton.Cursor);
            Assert.DoesNotContain(Descendants<Icon>(taskButton), i => i.Data == chevron);

            Assert.DoesNotContain(Descendants<Button>(meetingHost), b => b.Visibility == Visibility.Visible && b.Style == (Style)plan.Resources["TaskRowButton"]);
            Assert.DoesNotContain(Descendants<Icon>(meetingHost), i => i.Data == chevron);

            var doneButton = Descendants<Button>(doneHost).Single(b => b.Style == (Style)plan.Resources["DoneRowButton"]);
            Assert.Equal(Cursors.Hand, doneButton.Cursor);
            Assert.DoesNotContain(Descendants<Icon>(doneButton), i => i.Data == chevron);

            var weekDoneButton = Descendants<Button>(weekDoneHost).Single();
            Assert.Equal(Cursors.Hand, weekDoneButton.Cursor);
            var weekChevron = Descendants<Icon>(weekDoneButton).Single(i => i.Name == "DoneChevron");
            Assert.Equal((Visibility.Visible, chevron), (weekChevron.Visibility, weekChevron.Data));
        }
        finally { window.Close(); }

        // All tasks -> WideList row
        var wideItem = new ListBoxItem { Style = (Style)new AllTasksView().Resources["WideRow"] };
        Assert.Equal(Cursors.Hand, wideItem.Cursor);
        return 0;
    });

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) yield return found;
            foreach (var inner in Descendants<T>(child)) yield return inner;
        }
    }

    private static IEnumerable<T> LogicalDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T found) yield return found;
            foreach (var inner in LogicalDescendants<T>(child)) yield return inner;
        }
    }
}
