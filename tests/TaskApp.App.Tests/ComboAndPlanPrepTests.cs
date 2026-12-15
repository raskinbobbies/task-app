using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TaskApp.Ui.Plan;

namespace TaskApp.App.Tests;

/// <summary>
/// Audit 2026-12-14 F2 and F3. F2: the app's ComboBox template must draw the selection from <c>DisplayMemberPath</c>,
/// an <c>ItemTemplate</c> or plain <c>ToString</c>, in the closed box and in the list. F3: a Plan row with no prep box
/// shows no prep panel.
/// </summary>
public class ComboAndPlanPrepTests
{
    // Records on purpose: their ToString is "Choice { Id = 1, Label = Today }", which must never reach the screen.
    private sealed record Choice(int Id, string Label);

    private sealed class Named
    {
        public override string ToString() => "Named by ToString";
    }

    private static Window Host(UIElement content)
    {
        var window = new Window
        {
            Width = 300, Height = 300, Left = -32000, Top = -32000, ShowActivated = false, ShowInTaskbar = false,
            WindowStyle = WindowStyle.None, Content = content,
        };
        return window;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t) yield return t;
            foreach (var inner in Descendants<T>(child)) yield return inner;
        }
    }

    /// <summary>The text drawn in the closed box (the popup is not in the visual tree while the list is shut).</summary>
    private static string[] ClosedBoxText(ComboBox box) =>
        Descendants<TextBlock>(box).Select(t => t.Text).Where(t => t.Length > 0).ToArray();

    private static string[] ListText(ComboBox box, int count)
    {
        box.IsDropDownOpen = true;
        box.UpdateLayout();
        return Enumerable.Range(0, count)
            .Select(i => (ComboBoxItem)box.ItemContainerGenerator.ContainerFromIndex(i))
            .Select(item => { item.ApplyTemplate(); item.UpdateLayout(); return string.Concat(Descendants<TextBlock>(item).Select(t => t.Text)); })
            .ToArray();
    }

    private static void Check(Func<ComboBox> make, string selected, string[] list) => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var box = make();
        var window = Host(box);
        try
        {
            window.Show();
            box.SelectedIndex = 1;
            window.UpdateLayout();
            Assert.Contains(selected, ClosedBoxText(box));
            Assert.DoesNotContain(ClosedBoxText(box), t => t.Contains('{'));
            Assert.Equal(list, ListText(box, list.Length));
        }
        finally { window.Close(); }
        return 0;
    });

    [Fact]
    public void A_box_with_DisplayMemberPath_shows_the_path_in_the_closed_box_and_the_list() =>
        Check(() => new ComboBox
        {
            DisplayMemberPath = "Label", SelectedValuePath = "Id",
            ItemsSource = new[] { new Choice(1, "Today"), new Choice(2, "Yesterday") },
        }, "Yesterday", ["Today", "Yesterday"]);

    [Fact]
    public void A_box_with_an_ItemTemplate_shows_the_template_in_the_closed_box_and_the_list()
    {
        Check(() =>
        {
            var template = new DataTemplate { DataType = typeof(Choice) };
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Label"));
            template.VisualTree = text;
            return new ComboBox { ItemTemplate = template, ItemsSource = new[] { new Choice(1, "Today"), new Choice(2, "Yesterday") } };
        }, "Yesterday", ["Today", "Yesterday"]);
    }

    [Fact]
    public void A_box_with_neither_shows_ToString_in_the_closed_box_and_the_list() =>
        Check(() => new ComboBox { ItemsSource = new object[] { new Named(), new Named() } },
            "Named by ToString", ["Named by ToString", "Named by ToString"]);

    private static PlanRow Row(MeetingPrepBox? prep) => new("Plan.Row", "09:00", "Write the report", null, prep is not null, prep);

    private static MeetingPrepBox Prep(bool open)
    {
        var box = new MeetingPrepBox("k", "Plan.Row", "Sync", "The prompt", _ => true, _ => { });
        if (open) box.ToggleCommand.Execute(null);
        return box;
    }

    /// <summary>Builds one row from the real Plan template and says whether its prep panel is on screen.</summary>
    private static bool PrepPanelShown(Func<PlanRow> make) => WpfHost.Run(() =>
    {
        WpfHost.AppResources();  // the app's styles, before the view asks for them
        var row = make();
        var view = new TaskApp.App.Plan.PlanView();
        var presenter = new ContentControl { Content = row, ContentTemplate = (DataTemplate)view.Resources["Row"] };
        var window = Host(presenter);
        try
        {
            window.Show();
            window.UpdateLayout();
            var prompt = Descendants<TextBox>(presenter).FirstOrDefault();
            var copy = Descendants<Button>(presenter).FirstOrDefault(b => Equals(b.Content, "Copy for Copilot"));
            Assert.Equal(prompt?.IsVisible ?? false, copy?.IsVisible ?? false);
            return prompt?.IsVisible ?? false;
        }
        finally { window.Close(); }
    });

    [Fact]
    public void A_plan_row_with_no_prep_hides_the_prep_panel() => Assert.False(PrepPanelShown(() => Row(null)));

    [Fact]
    public void A_plan_row_with_a_closed_prep_box_hides_the_prep_panel() => Assert.False(PrepPanelShown(() => Row(Prep(open: false))));

    [Fact]
    public void A_plan_row_with_an_open_prep_box_shows_the_prompt_and_Copy() => Assert.True(PrepPanelShown(() => Row(Prep(open: true))));
}
