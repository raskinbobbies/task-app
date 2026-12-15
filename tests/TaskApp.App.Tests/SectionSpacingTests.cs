using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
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

        foreach (var (view, text, margin) in new (DependencyObject, string, Thickness)[]
        {
            (plan, "Won't fit today", new Thickness(0, 0, 0, 8)),
            (plan, "For Copilot", new Thickness(0, 0, 0, 4)),
            (week, "Slipped", new Thickness(0, 24, 0, 8)),
            (week, "Who you owe most", new Thickness(0, 24, 0, 8)),
        })
        {
            var label = Label(view, text);
            Assert.Same(section, label.Style);
            Assert.Equal(margin, label.Margin);
        }

        Assert.Equal(new Thickness(0, 8, 0, 0), ((StackPanel)Label(plan, "Won't fit today").Parent).Margin);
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
