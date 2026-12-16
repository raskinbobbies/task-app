namespace TaskApp.Ui.Tests;

public class WideLayoutTests
{
    [Theory]
    [InlineData(0, 1.0)]
    [InlineData(440, 1.0)]
    [InlineData(899, 1.0)]
    [InlineData(900, 1.0)]
    [InlineData(1349, 1.5)]
    [InlineData(1350, 2.0)]
    public void It_is_always_wide_whatever_the_width_and_text_size(double width, double textScale) =>
        Assert.True(new WideLayout { TextScale = textScale, WindowWidth = width }.IsWide);

    [Fact]
    public void It_never_says_it_changes()
    {
        var layout = new WideLayout();
        var heard = 0;
        layout.PropertyChanged += (_, _) => heard++;
        layout.WindowWidth = 1000;
        layout.TextScale = 1.5;
        layout.WindowWidth = 640;
        Assert.Equal(0, heard);
        Assert.True(layout.IsWide);
    }

    [Theory]
    [InlineData(440, 600, 1160, 720)]
    [InlineData(899, 800, 1160, 800)]
    [InlineData(900, 600, 900, 600)]
    [InlineData(1400, 900, 1400, 900)]
    public void A_size_from_the_old_narrow_window_opens_at_the_wide_default(double width, double height, double wantWidth, double wantHeight)
    {
        var place = new WindowPlace(width, height, 10, 20, true).WidenedFromNarrow();
        Assert.Equal(new WindowPlace(wantWidth, wantHeight, 10, 20, true), place);
    }
}
