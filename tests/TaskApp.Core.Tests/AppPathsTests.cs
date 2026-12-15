namespace TaskApp.Core.Tests;

public sealed class AppPathsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Without_an_override_the_folder_is_Task_under_local_app_data(string? value) =>
        Assert.Equal(new DataFolder(Path.Combine("local", "Task"), false), AppPaths.Resolve(value, "local"));

    [Fact]
    public void An_override_wins_and_is_made_absolute() =>
        Assert.Equal(new DataFolder(Path.GetFullPath("scratch-data"), true), AppPaths.Resolve("scratch-data", "local"));

    [Fact]
    public void A_malformed_override_falls_back_to_the_default_and_says_so()
    {
        var folder = AppPaths.Resolve("bad\0value", "local");

        Assert.Equal((Path.Combine("local", "Task"), false), (folder.Path, folder.IsOverridden));
        Assert.Contains("TASK_DATA_DIR", folder.Problem);
    }
}
