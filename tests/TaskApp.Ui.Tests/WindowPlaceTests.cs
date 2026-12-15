using System.IO;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Tests;

/// <summary>The main window's remembered size and place: what is saved, what is read back, and where it opens.</summary>
public class WindowPlaceTests
{
    private static readonly PixelRect Laptop = new(0, 0, 1920, 1008);          // 1920x1080 at 150 %
    private static readonly PixelRect External = new(1920, -200, 4480, 1192);  // 2560x1440 at 100 %, right of it
    private static readonly WindowPlace Wide = new(1280, 900, 2100, 100, false);

    private static SettingsLoadResult Load(string json)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, json);
            return new SettingsStore(path).Load();
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Settings_keep_the_place_and_an_older_file_has_none()
    {
        var path = Path.GetTempFileName();
        try
        {
            new SettingsStore(path).Save(new AppSettings { MainWindow = Wide with { Width = 853.33, Maximized = true } });
            Assert.Equal(Wide with { Width = 853.33, Maximized = true }, new SettingsStore(path).Load().Settings.MainWindow);
        }
        finally { File.Delete(path); }
        Assert.Null(Load("""{ "OwnerName": "Alex Rivera" }""").Settings.MainWindow);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"wide\"")]
    [InlineData("[1280, 900]")]
    [InlineData("""{ "Width": 1280 }""")]
    [InlineData("""{ "Width": "1280", "Height": 900, "Left": 0, "Top": 0 }""")]
    [InlineData("""{ "Width": 0, "Height": -5, "Left": 0, "Top": 0 }""")]
    [InlineData("""{ "Width": 1e300, "Height": 900, "Left": 0, "Top": 0 }""")]
    [InlineData("""{ "Width": 1280, "Height": 900, "Left": 99999999999, "Top": 0 }""")]
    public void A_damaged_place_is_dropped_and_the_other_settings_still_load(string value)
    {
        var (settings, problem) = Load($$"""{ "MainWindow": {{value}}, "OwnerName": "Alex Rivera" }""");
        Assert.Null(problem);
        Assert.Null(settings.MainWindow);
        Assert.Equal("Alex Rivera", settings.OwnerName);
    }

    [Fact]
    public void It_opens_at_the_same_app_size_on_every_scale() // in app units 1280 is 1280, so in pixels it grows
    {
        Assert.Equal(new PixelRect(2100, 100, 3380, 1000), Wide.On(External, 96));
        Assert.Equal((1280 * 5 / 4, 900 * 5 / 4), (Wide.On(External, 120).Width, Wide.On(External, 120).Height));
    }

    [Fact]
    public void Too_big_for_the_monitor_left_it_shrinks_inside_it_and_the_saved_size_stays()
    {
        Assert.Equal(Laptop, Wide.On(Laptop, 144)); // 1920x1350 px wanted: the external monitor is gone

        var keeper = new WindowPlaceKeeper(Wide);
        var shrunk = new PixelRect(0, 0, 1500, 900);
        Assert.True(keeper.Dragged(shrunk, new PixelRect(200, 50, 1700, 950), 144, resized: false)); // the owner only moves it
        Assert.Equal(Wide with { Left = 200, Top = 50 }, keeper.Place);
    }

    [Fact]
    public void Only_the_side_the_owner_drags_is_saved()
    {
        var keeper = new WindowPlaceKeeper(Wide);
        Assert.True(keeper.Dragged(new PixelRect(0, 0, 1920, 1008), new PixelRect(0, 0, 1500, 1008), 144, resized: true));
        Assert.Equal(new WindowPlace(1000, 900, 0, 0, false), keeper.Place); // 1008 px was Task's shrinking, not theirs
    }

    [Fact]
    public void A_click_on_the_title_bar_saves_nothing()
    {
        var at = new PixelRect(0, 0, 1920, 1008); // moved here by Task when the monitor went
        Assert.False(new WindowPlaceKeeper(Wide).Dragged(at, at, 144, resized: false));
    }

    [Fact]
    public void Maximise_and_restore_are_saved_and_keep_the_normal_size_and_place()
    {
        var keeper = new WindowPlaceKeeper(Wide);
        Assert.True(keeper.Maximised(true, External, 96));
        Assert.Equal(Wide with { Maximized = true }, keeper.Place);
        Assert.False(keeper.Maximised(true, Laptop, 144)); // still maximised, on the monitor that is left
        Assert.True(keeper.Maximised(false, Laptop, 144));
        Assert.Equal(Wide, keeper.Place);
    }

    [Fact]
    public void Maximised_on_another_monitor_it_opens_there_again()
    {
        var keeper = new WindowPlaceKeeper(new WindowPlace(440, 600, 100, 100, false));
        keeper.Maximised(true, External, 96);
        Assert.Equal(new WindowPlace(440, 600, External.Left, 100, true), keeper.Place);
    }

    [Fact]
    public void A_saved_size_comes_back_on_a_bigger_screen()
    {
        var width = new HeightFitter(440);
        width.Restore(1280);
        Assert.Equal(1000, width.Fit(1100, 1000, mayGrow: true)); // opened at 1100: the desktop was no wider
        Assert.Equal(1280, width.Fit(1000, 2560, mayGrow: true));
    }
}
