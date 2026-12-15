using System.IO;
using System.Reflection;
using TaskApp.Ui.Settings;
using TaskApp.Core;

namespace TaskApp.Ui.Tests;

public class HotkeyGestureTests
{
    [Theory]
    [InlineData("Ctrl+Alt+Space", HotkeyGesture.ModControl | HotkeyGesture.ModAlt, 0x20u)]
    [InlineData("ctrl + alt + v", HotkeyGesture.ModControl | HotkeyGesture.ModAlt, 'V')]
    [InlineData("Win+Shift+F12", HotkeyGesture.ModWin | HotkeyGesture.ModShift, 0x7Bu)]
    public void Parses_valid_shortcuts(string text, uint modifiers, uint key)
    {
        Assert.True(HotkeyGesture.TryParse(text, out var gesture));
        Assert.Equal(new HotkeyGesture(modifiers, key), gesture);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Space")]
    [InlineData("Ctrl+Ctrl+A")]
    [InlineData("Ctrl+Banana")]
    [InlineData("Hyper+A")]
    [InlineData("Ctrl+F25")]
    public void Rejects_invalid_shortcuts(string text) => Assert.False(HotkeyGesture.TryParse(text, out _));
}

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "taskapp-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Missing_file_is_created_with_defaults()
    {
        var store = new SettingsStore(Path.Combine(_dir, "settings.json"));

        var (settings, problem) = store.Load();

        Assert.Null(problem);
        Assert.Equal("Ctrl+Alt+Space", settings.QuickCaptureHotkey);
        Assert.Equal("Ctrl+Alt+V", settings.ClipboardCaptureHotkey);
        Assert.True(File.Exists(store.Path));
    }

    /// <summary>Every setting that can't be null, so a new one is covered too.</summary>
    public static TheoryData<string> NeverNull()
    {
        var nulls = new NullabilityInfoContext();
        return new(typeof(AppSettings).GetProperties()
            .Where(p => p.CanWrite && !p.PropertyType.IsValueType && nulls.Create(p).ReadState == NullabilityState.NotNull)
            .Select(p => p.Name));
    }

    [Theory]
    [MemberData(nameof(NeverNull))]
    public void A_null_in_a_hand_edit_is_the_default(string name)
    {
        Directory.CreateDirectory(_dir);
        var store = new SettingsStore(Path.Combine(_dir, "settings.json"));
        File.WriteAllText(store.Path, $"{{ \"{name}\": null, \"MeetingPrompt\": false }}");

        var (settings, problem) = store.Load();

        Assert.Null(problem);
        Assert.False(settings.MeetingPrompt); // the rest of the file counts
        var property = typeof(AppSettings).GetProperty(name)!;
        Assert.NotNull(property.GetValue(settings));
        Assert.Equal(property.GetValue(new AppSettings()), property.GetValue(settings));
    }

    [Fact]
    public void Nulls_inside_a_hand_edited_list_are_dropped()
    {
        Directory.CreateDirectory(_dir);
        var store = new SettingsStore(Path.Combine(_dir, "settings.json"));
        File.WriteAllText(store.Path, """
            { "Workdays": ["Mon", null], "OwnerAliases": [null, "Lex"], "OwnerAddresses": [null, "alex@example.com"] }
            """);

        var settings = store.Load().Settings;

        Assert.Equal(["Mon"], settings.Workdays);
        Assert.Equal(["Lex"], settings.OwnerAliases);
        Assert.Equal(["alex@example.com"], settings.OwnerAddresses);
    }

    [Fact]
    public void Saved_settings_round_trip()
    {
        var store = new SettingsStore(Path.Combine(_dir, "settings.json"));
        store.Save(new AppSettings { QuickCaptureHotkey = "Ctrl+Shift+K" });

        Assert.Equal("Ctrl+Shift+K", store.Load().Settings.QuickCaptureHotkey);
    }

    [Fact]
    public void Owner_fields_round_trip_and_unknown_fields_are_kept()
    {
        var path = Path.Combine(_dir, "settings.json");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(path, "{ \"QuickCaptureHotkey\": \"Ctrl+Shift+K\", \"HandFlag\": false, \"Later\": { \"x\": [1, 2] } }");
        var store = new SettingsStore(path);

        var loaded = store.Load().Settings;
        store.Save(loaded with { OwnerName = "Alex Rivera", OwnerAddresses = ["alex.rivera@example.test"], OwnerAliases = ["AR"], MeetingPrompt = false });
        var again = store.Load().Settings;

        Assert.Equal("Ctrl+Shift+K", again.QuickCaptureHotkey);
        Assert.Equal("Alex Rivera", again.OwnerName);
        Assert.Equal(["alex.rivera@example.test"], again.OwnerAddresses);
        Assert.Equal(["AR"], again.OwnerAliases);
        Assert.False(again.MeetingPrompt);
        Assert.False(again.Extra!["HandFlag"].GetBoolean());
        Assert.Equal(2, again.Extra["Later"].GetProperty("x").GetArrayLength());
    }

    [Fact]
    public void Broken_file_falls_back_to_defaults_and_is_left_alone()
    {
        var path = Path.Combine(_dir, "settings.json");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(path, "{ not json");

        var (settings, problem) = new SettingsStore(path).Load();

        Assert.Equal("Ctrl+Alt+Space", settings.QuickCaptureHotkey);
        Assert.NotNull(problem);
        Assert.Equal("{ not json", File.ReadAllText(path));
    }

    [Fact]
    public void Comments_and_trailing_commas_are_accepted()
    {
        var path = Path.Combine(_dir, "settings.json");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(path, "{\n  // my shortcut\n  \"QuickCaptureHotkey\": \"Ctrl+Shift+K\",\n}");

        var (settings, problem) = new SettingsStore(path).Load();

        Assert.Null(problem);
        Assert.Equal("Ctrl+Shift+K", settings.QuickCaptureHotkey);
    }

    [Fact]
    public void Unreadable_location_gives_defaults_instead_of_throwing()
    {
        // A file where the settings folder should be makes directory creation fail with an IOException.
        Directory.CreateDirectory(_dir);
        var blocker = Path.Combine(_dir, "blocker");
        File.WriteAllText(blocker, "");

        var (settings, problem) = new SettingsStore(Path.Combine(blocker, "settings.json")).Load();

        Assert.Equal("Ctrl+Alt+Space", settings.QuickCaptureHotkey);
        Assert.NotNull(problem);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}
