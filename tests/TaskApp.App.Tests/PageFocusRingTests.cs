using System.Windows;
using System.Windows.Controls;
using TaskApp.App.Controls;
using TaskApp.App.Copilot;
using TaskApp.App.Now;
using TaskApp.App.Plan;
using TaskApp.App.Rituals;
using TaskApp.App.Status;
using TaskApp.App.Week;

namespace TaskApp.App.Tests;

public class PageFocusRingTests
{
    public static TheoryData<string> PageViews() => new()
    {
        "Plan",
        "Week",
        "Triage",
        "AllTasks",
        "Copilot",
        "Status",
    };

    [Theory, MemberData(nameof(PageViews))]
    public void Page_scroll_viewers_have_no_focus_visual_style(string name)
    {
        WpfHost.Run(() =>
        {
            WpfHost.AppResources();
            FrameworkElement view = name switch
            {
                "Plan" => new PlanView(),
                "Week" => new WeekView(),
                "Triage" => new TriageView(),
                "AllTasks" => new AllTasksView(),
                "Copilot" => new CopilotView(),
                "Status" => new StatusView(),
                _ => throw new ArgumentException(name),
            };

            var scrollViewers = LogicalDescendants<ScrollViewer>(view).ToList();
            Assert.NotEmpty(scrollViewers);
            foreach (var sv in scrollViewers)
            {
                sv.ApplyTemplate();
                Assert.True(sv.FocusVisualStyle is null,
                    $"{name} ScrollViewer '{sv.Name}' must not draw a page-level focus ring.");
            }

            foreach (var side in LogicalDescendants<NamedSide>(view))
            {
                side.ApplyTemplate();
                Assert.True(side.FocusVisualStyle is null,
                    $"{name} NamedSide '{side.Name}' must not draw a container focus ring.");
            }

            return 0;
        });
    }

    [Fact]
    public void Implicit_container_styles_suppress_focus_visual_rings()
    {
        WpfHost.Run(() =>
        {
            WpfHost.AppResources();

            foreach (var type in new[] { typeof(ScrollViewer), typeof(GroupBox), typeof(NamedSide) })
            {
                var style = Assert.IsType<Style>(Application.Current.FindResource(type));
                var setter = Assert.Single(style.Setters.OfType<Setter>(), s => s.Property == FrameworkElement.FocusVisualStyleProperty);
                Assert.Null(setter.Value);
            }

            var scrollViewer = new ScrollViewer();
            var groupBox = new GroupBox();
            var namedSide = new NamedSide();
            foreach (FrameworkElement element in new FrameworkElement[] { scrollViewer, groupBox, namedSide })
            {
                element.BeginInit();
                element.EndInit();
                Assert.Null(element.FocusVisualStyle);
            }
            return 0;
        });
    }

    private static IEnumerable<T> LogicalDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T match) yield return match;
            foreach (var nested in LogicalDescendants<T>(child)) yield return nested;
        }
    }
}
