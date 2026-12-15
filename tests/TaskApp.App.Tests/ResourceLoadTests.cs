using System.Windows;
using System.Windows.Controls;

namespace TaskApp.App.Tests;

/// <summary>
/// Loads the app's real resource dictionaries in WPF, the way <c>App.xaml</c> merges them, and realizes every style,
/// template and trigger. The XAML text checks (tests/TaskApp.App.Xaml.Tests) read the files as XML, so they can't see
/// what only WPF's loader rejects: a Binding that sets both a static path and a RelativeSource threw only when the tray
/// menu's first MenuItem asked for its style, and crashed the first start on a real PC. Needs no desktop session.
/// </summary>
public class ResourceLoadTests
{
    /// <summary>Every value in the dictionary tree, which makes WPF parse each one (a Style's setters and triggers).</summary>
    private static IEnumerable<(object Key, object? Value)> Realize(ResourceDictionary root) =>
        Keys(root).Distinct().Select(key => (Key: key, Value: (object?)root[key]));  // through the root, so lookups see every merged dictionary

    private static IEnumerable<object> Keys(ResourceDictionary dictionary) =>
        dictionary.MergedDictionaries.SelectMany(Keys).Concat(dictionary.Keys.Cast<object>()).ToList();

    /// <summary>Realizes every style and template in a dictionary (and its merged ones): WPF parses a resource only
    /// when something looks it up, so a broken one nobody has asked for yet loads fine until it is used.</summary>
    internal static int CheckDictionary(ResourceDictionary dictionary)
    {
        var seen = 0;
        foreach (var (_, value) in Realize(dictionary))
        {
            seen++;
            CheckValues([value]);
        }
        return seen;
    }

    [Fact]
    public void Every_style_template_and_trigger_in_the_merged_dictionaries_loads()
    {
        var count = WpfHost.Run(() =>
        {
            var resources = WpfHost.AppResources();
            return CheckDictionary(resources);
        });
        Assert.True(count > 50, $"only {count} resources found; the dictionaries did not load");
    }

    /// <summary>Realizes everything a style carries: templates in its setters, its own resources, the styles its setters
    /// and triggers set (an ItemContainerStyle), and the setters of the triggers.</summary>
    private static void CheckStyle(Style? style)
    {
        for (; style is not null; style = style.BasedOn)
        {
            CheckValues(style.Setters.OfType<Setter>().Select(s => s.Value));
            foreach (var trigger in style.Triggers) CheckTrigger(trigger);
            CheckDictionary(style.Resources);
        }
    }

    private static void CheckTrigger(TriggerBase trigger)
    {
        var setters = trigger switch
        {
            Trigger t => t.Setters,
            DataTrigger d => d.Setters,
            MultiTrigger m => m.Setters,
            MultiDataTrigger m => m.Setters,
            _ => [],
        };
        CheckValues(setters.OfType<Setter>().Select(s => s.Value));
    }

    internal static void CheckValues(IEnumerable<object?> values)
    {
        foreach (var value in values)
        {
            switch (value)
            {
                case Style nested: CheckStyle(nested); break;
                case FrameworkTemplate template:
                    template.LoadContent();
                    if (template.Resources is { } own) CheckDictionary(own);
                    if (template is ControlTemplate control) foreach (var trigger in control.Triggers) CheckTrigger(trigger);
                    if (template is DataTemplate data) foreach (var trigger in data.Triggers) CheckTrigger(trigger);
                    break;
            }
        }
    }

    [Fact]
    public void Pack_uris_resolve_against_the_app_assembly()
    {
        // See ModuleInit: without it the window icon and the /Task;component/ dictionaries are looked up in the test host.
        Assert.Same(typeof(App).Assembly, WpfHost.Run(() => System.Windows.Application.ResourceAssembly));
        WpfHost.Run(() =>
        {
            WpfHost.AppResources();
            var icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/Assets/Icons/Task.ico", UriKind.Absolute));
            return icon.PixelWidth;
        });
    }

    [Fact]
    public void Every_screen_capture_style_loads()
    {
        // ScreenCaptureStyles.Apply merges this dictionary into a window only when one is built; walk its keys directly.
        var count = WpfHost.Run(() =>
        {
            WpfHost.AppResources();
            var dictionary = new ResourceDictionary { Source = new Uri("/Task;component/ScreenCapture/ScreenCaptureStyles.xaml", UriKind.Relative) };
            return CheckDictionary(dictionary);
        });
        Assert.True(count > 0, "ScreenCaptureStyles.xaml has no resources");
    }

    [Fact]
    public void The_tray_menu_items_take_their_style_and_template()
    {
        // What TrayIcon builds: a ContextMenu of MenuItems and a Separator, styled by the implicit styles.
        WpfHost.Run(() =>
        {
            WpfHost.AppResources();
            var menu = new ContextMenu();  // finds the styles through Application.Current, as TrayIcon's menu does
            foreach (var header in new[] { "Open", "Add a task", "Capture screen region", "End of day", "Settings", "Quit" })
            {
                var item = new MenuItem { Header = header };
                menu.Items.Add(item);
                Assert.True(item.ApplyTemplate(), $"{header}: no template applied");
            }
            menu.Items.Add(new Separator());
            Assert.True(menu.ApplyTemplate(), "ContextMenu: no template applied");
            return 0;
        });
    }
}
