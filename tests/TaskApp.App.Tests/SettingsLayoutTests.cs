using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using TaskApp.App.Settings;
using TaskApp.App.Theme;
using TaskApp.Extraction;
using TaskApp.Ui.Settings;
using ThemeMode = TaskApp.Ui.Settings.ThemeMode;

namespace TaskApp.App.Tests;

/// <summary>Left-rail Settings layout: keyboard navigation, all 7 sections reachable, compact page height, no clipping
/// at 150 % text size, and Appearance persistence + live ThemeManager application.</summary>
public class SettingsLayoutTests
{
    [Fact]
    public void Left_rail_switches_all_seven_sections_with_Up_Down_Home_End_and_keeps_TabControl_roles() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var vm = CreateVm();
        var window = new SettingsWindow(vm, loadProblem: null)
        {
            Left = -32000, Top = -32000, ShowActivated = false, ShowInTaskbar = false,
        };
        try
        {
            window.Show();
            window.UpdateLayout();
            var tabs = (TabControl)window.FindName("Tabs");
            Assert.Equal(7, tabs.Items.Count);
            Assert.Equal(
                ["Settings.Tab.General", "Settings.Tab.Categories", "Settings.Tab.Shortcuts", "Settings.Tab.You",
                    "Settings.Tab.Mail", "Settings.Tab.ModelData", "Settings.Tab.UpdatesSetup"],
                tabs.Items.Cast<TabItem>().Select(AutomationProperties.GetAutomationId));

            var source = PresentationSource.FromVisual(tabs)!;
            void Press(Key key)
            {
                var current = (TabItem)tabs.ItemContainerGenerator.ContainerFromIndex(tabs.SelectedIndex);
                current.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = UIElement.PreviewKeyDownEvent });
                window.UpdateLayout();
            }

            Assert.Equal(SettingsTab.General, vm.SelectedTab);
            Press(Key.Down);
            Assert.Equal(SettingsTab.Categories, vm.SelectedTab);
            Press(Key.Down);
            Assert.Equal(SettingsTab.Shortcuts, vm.SelectedTab);
            Press(Key.Down);
            Assert.Equal(SettingsTab.You, vm.SelectedTab);
            Press(Key.Down);
            Assert.Equal(SettingsTab.Mail, vm.SelectedTab);
            Press(Key.Down);
            Assert.Equal(SettingsTab.ModelAndData, vm.SelectedTab);
            Press(Key.Down);
            Assert.Equal(SettingsTab.UpdatesAndSetup, vm.SelectedTab);
            Press(Key.Down); // wraps around
            Assert.Equal(SettingsTab.General, vm.SelectedTab);
            Press(Key.Up); // wraps backwards
            Assert.Equal(SettingsTab.UpdatesAndSetup, vm.SelectedTab);
            Press(Key.Home);
            Assert.Equal(SettingsTab.General, vm.SelectedTab);
            Press(Key.End);
            Assert.Equal(SettingsTab.UpdatesAndSetup, vm.SelectedTab);
        }
        finally
        {
            window.Close();
            vm.Dispose();
        }
        return 0;
    });

    [Fact]
    public void Every_tab_fits_within_two_pages_of_height_in_the_default_window() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var vm = CreateVm();
        var window = new SettingsWindow(vm, loadProblem: null);
        try
        {
            var root = (FrameworkElement)window.Content;
            var tabs = (TabControl)window.FindName("Tabs");
            Assert.Equal(7, tabs.Items.Count);
            for (var i = 0; i < tabs.Items.Count; i++)
            {
                tabs.SelectedIndex = i;
                root.Measure(new Size(720, 560));
                root.Arrange(new Rect(0, 0, 720, 560));
                root.UpdateLayout();

                var page = (ScrollViewer)tabs.Template.FindName("PART_Page", tabs);
                Assert.True(page.ViewportHeight > 300, $"Tab {i} viewport height {page.ViewportHeight}");
                Assert.True(page.ExtentHeight <= page.ViewportHeight * 2.0,
                    $"Tab {i} ({AutomationProperties.GetAutomationId((TabItem)tabs.Items[i])}) extent={page.ExtentHeight:0.0} exceeds 2 pages (2x viewport={page.ViewportHeight * 2.0:0.0})");
            }
        }
        finally
        {
            window.Close();
            vm.Dispose();
        }
        return 0;
    });

    [Theory]
    [InlineData(600)]
    [InlineData(720)]
    public void Every_section_fits_at_150_percent_text_size_without_horizontal_clipping(double width) => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        using var scale = new TextSize(Application.Current.Resources, 1.5);
        var vm = CreateVm();
        var window = new SettingsWindow(vm, loadProblem: null);
        try
        {
            var root = (FrameworkElement)window.Content;
            var tabs = (TabControl)window.FindName("Tabs");
            for (var i = 0; i < tabs.Items.Count; i++)
            {
                tabs.SelectedIndex = i;
                root.Measure(new Size(width, 560));
                root.Arrange(new Rect(0, 0, width, 560));
                root.UpdateLayout();

                var page = (ScrollViewer)tabs.Template.FindName("PART_Page", tabs);
                Assert.True(page.ActualWidth > 300, $"Tab {i} page width {page.ActualWidth}");

                // Every visible ComboBox, Button, and ToggleButton inside the page stays within the page's horizontal bounds.
                foreach (var fe in Descendants<FrameworkElement>(page)
                    .Where(e => e is ComboBox or Button or ToggleButton && e.IsVisible && e.ActualWidth > 0))
                {
                    var right = fe.TranslatePoint(new Point(fe.ActualWidth, 0), page).X;
                    Assert.True(right <= page.ActualWidth + 1,
                        $"Tab {i}: {fe.GetType().Name} ({AutomationProperties.GetAutomationId(fe)}) right={right:0.0} exceeds page={page.ActualWidth:0.0} at width={width}");
                }
            }
        }
        finally
        {
            window.Close();
            vm.Dispose();
        }
        return 0;
    });

    [Fact]
    public void Appearance_persists_in_settings_json_and_switches_ThemeManager_brushes() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var dir = Directory.CreateTempSubdirectory("task-theme-test-").FullName;
        var prevForced = ThemeManager.ForceDark;
        var prevMode = ThemeManager.Mode;
        try
        {
            var store = new SettingsStore(Path.Combine(dir, "settings.json"));
            var vm = new SettingsViewModel(new AppSettings(), store.Path, new NoHotkeys(),
                store.Save, _ => { }, TimeProvider.System);
            Assert.Equal(ThemeMode.System, vm.Theme);
            Assert.True(vm.IsThemeSystem);

            vm.IsThemeDark = true;
            Assert.Equal(ThemeMode.Dark, vm.Theme);
            Assert.True(vm.IsThemeDark);
            Assert.False(vm.IsThemeLight);
            vm.Flush();
            vm.Dispose();

            var loaded = store.Load();
            Assert.Null(loaded.Problem);
            Assert.Equal(ThemeMode.Dark, loaded.Settings.Theme);

            // ThemeManager applies Light and Dark brushes according to Mode when ForceDark is null, and SetMode raises Applied.
            ThemeManager.ForceDark = null;
            var appliedCount = 0;
            Action onApplied = () => appliedCount++;
            ThemeManager.Applied += onApplied;
            try
            {
                ThemeManager.Mode = ThemeMode.Light;
                ThemeManager.Apply(Application.Current.Resources);
                var lightBg = ((SolidColorBrush)Application.Current.Resources["Brush.Bg"]).Color;
                Assert.Equal(1, appliedCount);

                ThemeManager.SetMode(ThemeMode.Dark);
                Application.Current.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                var darkBg = ((SolidColorBrush)Application.Current.Resources["Brush.Bg"]).Color;
                Assert.Equal(2, appliedCount);
                Assert.NotEqual(lightBg, darkBg);

                // ForceDark (TASK_THEME test seam) takes precedence over Mode.
                ThemeManager.ForceDark = false;
                ThemeManager.Apply(Application.Current.Resources);
                var forcedLightBg = ((SolidColorBrush)Application.Current.Resources["Brush.Bg"]).Color;
                Assert.Equal(lightBg, forcedLightBg);
            }
            finally { ThemeManager.Applied -= onApplied; }
        }
        finally
        {
            ThemeManager.ForceDark = prevForced;
            ThemeManager.Mode = prevMode;
            ThemeManager.Apply(Application.Current.Resources);
            Directory.Delete(dir, recursive: true);
        }
        return 0;
    });

    private static SettingsViewModel CreateVm() => new(
        new AppSettings(), "settings.json", new NoHotkeys(), _ => { }, _ => { }, TimeProvider.System,
        model: ModelCatalog.Default, findModel: _ => Task.FromResult<string?>(null),
        exePath: @"C:\Fictional\Task\Task.exe");

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var sub in Descendants<T>(child)) yield return sub;
        }
    }

    private sealed class NoHotkeys : IHotkeyRegistrar
    {
        public HotkeyRefusal? TryApply(HotkeySlot slot, string hotkey) => null;
        public string? ProblemWith(HotkeySlot slot) => null;
    }
}
