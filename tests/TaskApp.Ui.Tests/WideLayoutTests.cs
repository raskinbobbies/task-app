namespace TaskApp.Ui.Tests;

public class WideLayoutTests
{
    [Theory]
    [InlineData(440, 1.0, false)]
    [InlineData(899, 1.0, false)]
    [InlineData(900, 1.0, true)]
    [InlineData(1349, 1.5, false)]
    [InlineData(1350, 1.5, true)]
    public void Wide_starts_at_900_times_the_text_size(double width, double textScale, bool wide) =>
        Assert.Equal(wide, new WideLayout { TextScale = textScale, WindowWidth = width }.IsWide);

    [Fact]
    public void It_says_when_it_changes_also_for_a_new_text_size_and_not_otherwise()
    {
        var layout = new WideLayout();
        var heard = new List<bool>();
        layout.PropertyChanged += (_, e) => { Assert.Equal(nameof(WideLayout.IsWide), e.PropertyName); heard.Add(layout.IsWide); };
        layout.WindowWidth = 1000;
        layout.WindowWidth = 1200;
        layout.TextScale = 1.5;
        layout.TextScale = 1;
        layout.WindowWidth = 640;
        Assert.Equal([true, false, true, false], heard);
    }
}
