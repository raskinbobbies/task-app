using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using TaskApp.App.Copilot;
using TaskApp.App.Now;
using TaskApp.App.Plan;
using TaskApp.App.Status;
using TaskApp.App.Week;

namespace TaskApp.App.Tests;

/// <summary>UI audit F32: one section label style and 4-pt spacing.</summary>
public class SectionSpacingTests
{
    [Fact]
    public void Section_labels_and_spacing_follow_one_rule() => WpfHost.Run(() =>
    {
        var resources = WpfHost.AppResources();
        var section = resources["Text.Section"] ?? Application.Current.FindResource("Text.Section");
        var plan = new PlanView();
        var week = new WeekView();
        var copilot = new CopilotView();

        foreach (var (view, text, id, margin) in new (DependencyObject, string, string?, Thickness)[]
        {
            (plan, "Remaining today", "Plan.Schedule.Heading", new Thickness(0, 0, 0, 8)),
            (plan, "Won't fit today", "Plan.WontFit.Heading", new Thickness(0, 0, 0, 8)),
            (plan, "Done today & wrap up", "Plan.WrapUp.Heading", new Thickness(0, 0, 0, 8)),
            (week, "Done", "Week.Done.Heading", new Thickness(0, 0, 0, 8)),
            (week, "Slipped", "Week.Slipped.Heading", new Thickness(0, 0, 0, 8)),
            (week, "Who you owe", "Week.Owed.Heading", new Thickness(0, 0, 0, 8)),
            (copilot, "1. Copy prompt", null, new Thickness(0, 0, 0, 8)),
            (copilot, "2. Paste answer", null, new Thickness(0, 0, 0, 8)),
        })
        {
            var label = id is null ? Label(view, text) : All<TextBlock>(view).Single(t => AutomationProperties.GetAutomationId(t) == id);
            Assert.Equal(text, label.Text);
            Assert.Same(section, label.Style);
            Assert.Equal(margin, label.Margin);
        }

        Assert.Equal(new Thickness(0, 0, 0, 12), ((Border)((StackPanel)Label(plan, "Won't fit today").Parent).Parent).Margin);
        Assert.Equal(new Thickness(0, 0, 0, 8), ((Grid)((DataTemplate)plan.Resources["Row"]).LoadContent()).Margin);

        // The page title sits in the header row Plan and Week have.
        var header = Assert.IsType<Border>(Label(new AllTasksView(), "All tasks").Parent);
        Assert.Equal((28d, new Thickness(0, 0, 0, 12)), (header.MinHeight, header.Margin));

        var summary = All<TextBlock>(new TaskDetailView()).Single(t => AutomationProperties.GetAutomationId(t) == "Detail.Summary");
        Assert.Equal(new Thickness(0, 4, 0, 0), summary.Margin);

        var status = (StackPanel)new StatusView().Content;
        Assert.Equal(new Thickness(24, -8, 0, 8), status.Children.OfType<Button>().Single().Margin);
        return 0;
    });

    private static TextBlock Label(DependencyObject root, string text) => All<TextBlock>(root).Single(t => t.Text == text);

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T found) yield return found;
            foreach (var inner in All<T>(child)) yield return inner;
        }
    }
}
