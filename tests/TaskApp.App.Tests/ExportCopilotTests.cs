using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using TaskApp.App.Export;
using TaskApp.App.Week;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Export;
using TaskApp.Ui.Week;

namespace TaskApp.App.Tests;

/// <summary>Done tasks for a period, copied as a Copilot summary prompt: the Export window's choices and Week's entry point. Nothing is shown.</summary>
public class ExportCopilotTests
{
    private static CoreGateway Gateway() =>
        new(new TaskService(TaskStore.InMemory(), new CoreOptions(), TimeProvider.System));

    // Bindings attach at DataBind priority: let them run (never to idle, which would end the shared Application).
    private static void Settle() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

    private static T ById<T>(DependencyObject root, string id) where T : DependencyObject =>
        All<T>(root).Single(e => AutomationProperties.GetAutomationId(e) == id);

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T found) yield return found;
            foreach (var inner in All<T>(child)) yield return inner;
        }
    }

    [Fact]
    public void The_window_has_Done_a_period_and_the_Copilot_format_and_follows_the_view_model() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var files = new ExportFiles();
        var vm = new ExportViewModel(Gateway(), files, copyToClipboard: _ => true);
        var window = new ExportWindow(vm, files);
        var done = ById<RadioButton>(window, "Export.Scope.Done");
        var copilot = ById<RadioButton>(window, "Export.Format.Copilot");
        var month = ById<RadioButton>(window, "Export.Period.Month");
        var period = (FrameworkElement)LogicalTreeHelper.GetParent(LogicalTreeHelper.GetParent(month));
        Settle();

        Assert.True(ById<RadioButton>(window, "Export.Scope.Open").IsChecked);
        Assert.Equal(Visibility.Collapsed, period.Visibility);
        Assert.Equal("Export…", window.ExportButton.Content);

        done.IsChecked = true;
        Settle();
        Assert.Equal(ExportScope.Done, vm.Scope);
        Assert.Equal(Visibility.Visible, period.Visibility);
        Assert.True(month.IsChecked);
        ById<RadioButton>(window, "Export.Period.Year").IsChecked = true;
        Assert.Equal(ExportPeriod.LastYear, vm.Period);
        ById<RadioButton>(window, "Export.Period.All").IsChecked = true;
        Assert.Equal(ExportPeriod.AllTime, vm.Period);

        copilot.IsChecked = true;
        Settle();
        Assert.Equal(ExportFormat.CopilotPrompt, vm.Format);
        Assert.Equal("Copy prompt", window.ExportButton.Content);

        // The preset, applied after the window was made, moves the buttons with it.
        ById<RadioButton>(window, "Export.Scope.Open").IsChecked = true;
        Assert.True(ById<RadioButton>(window, "Export.Format.Copilot").IsChecked != true);
        vm.ApplyCopilotDonePreset();
        Assert.True(done.IsChecked);
        Assert.True(month.IsChecked);
        Assert.True(copilot.IsChecked);
        window.Close();
        return 0;
    });

    [Fact]
    public void A_preset_applied_before_the_window_is_made_is_what_it_shows() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var files = new ExportFiles();
        var vm = new ExportViewModel(Gateway(), files, copyToClipboard: _ => true);
        vm.ApplyCopilotDonePreset();
        var window = new ExportWindow(vm, files);
        Settle();

        Assert.True(ById<RadioButton>(window, "Export.Scope.Done").IsChecked);
        Assert.True(ById<RadioButton>(window, "Export.Period.Month").IsChecked);
        Assert.True(ById<RadioButton>(window, "Export.Format.Copilot").IsChecked);
        Assert.Equal(ExportFormat.CopilotPrompt, vm.Format);
        Assert.Equal("Copy prompt", window.ExportButton.Content);
        var notice = ById<TextBlock>(window, "Export.Notice");
        Assert.Equal(Visibility.Collapsed, notice.Visibility);
        window.Close();
        return 0;
    });

    [Fact]
    public void Week_Done_card_has_Summarize_for_Copilot_wired_to_its_request() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var vm = new WeekViewModel(Gateway(), TimeProvider.System);
        var view = new WeekView { DataContext = vm };
        Settle();
        var button = ById<Button>(view, "Week.Done.SummarizeForCopilot");
        var asked = 0;
        vm.SummarizeForCopilotRequested += () => asked++;

        Assert.Equal("Summarize for Copilot…", button.Content);
        Assert.Same(vm.SummarizeForCopilotCommand, button.Command);
        Assert.True(button.Command.CanExecute(null));
        button.Command.Execute(null);
        Assert.Equal(1, asked);
        return 0;
    });
}
