using Microsoft.Win32;
using TaskApp.App.Shell;

namespace TaskApp.App.Tests;

/// <summary>The real registry class, on throwaway keys under HKCU\Software\TaskAppTests: never the real Run key.</summary>
public sealed class RunKeyAutostartTests : IDisposable
{
    private const string Command = "\"C:/x/Task.exe\" --background";
    private readonly string _root = @"Software\TaskAppTests\" + Guid.NewGuid().ToString("N");
    private string RunPath => _root + @"\Run";
    private string ApprovedPath => _root + @"\StartupApproved\Run";
    private RunKeyAutostart Create() => new(RunPath, ApprovedPath);

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);
        using var parent = Registry.CurrentUser.OpenSubKey(@"Software\TaskAppTests", writable: true);
        if (parent is { SubKeyCount: 0 }) Registry.CurrentUser.DeleteSubKey(@"Software\TaskAppTests", throwOnMissingSubKey: false);
    }

    [Fact]
    public void Writes_reads_and_deletes_a_string_value()
    {
        var run = Create();
        Assert.Null(run.Read("Task"));

        run.Write("Task", Command);
        Assert.Equal(Command, run.Read("Task"));

        run.Delete("Task");
        run.Delete("Task");
        Assert.Null(run.Read("Task"));
    }

    [Fact]
    public void A_value_of_the_wrong_type_reads_as_off_and_is_overwritten()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(RunPath)) key.SetValue("Task", 1, RegistryValueKind.DWord);
        var run = Create();

        Assert.Null(run.Read("Task"));

        run.Write("Task", Command);
        Assert.Equal(Command, run.Read("Task"));
    }

    [Theory]
    [InlineData(new byte[] { 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, false)]
    [InlineData(new byte[] { 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, false)]
    [InlineData(new byte[] { 0x03, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, true)]
    [InlineData(new byte[] { 0x07, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, true)]
    [InlineData(new byte[0], false)]
    public void Startup_apps_mark_is_read_from_the_first_byte(byte[] mark, bool disabled)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(ApprovedPath)) key.SetValue("Task", mark, RegistryValueKind.Binary);

        Assert.Equal(disabled, Create().IsDisabledInStartupApps("Task"));
    }

    [Fact]
    public void No_mark_or_a_mark_of_another_type_means_not_disabled()
    {
        var run = Create();
        Assert.False(run.IsDisabledInStartupApps("Task"));

        using (var key = Registry.CurrentUser.CreateSubKey(ApprovedPath)) key.SetValue("Task", 3, RegistryValueKind.DWord);
        Assert.False(run.IsDisabledInStartupApps("Task"));
    }

    [Fact]
    public void Enabling_clears_only_that_values_mark()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(ApprovedPath))
        {
            key.SetValue("Task", new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
            key.SetValue("Other", new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
        }
        var run = Create();

        run.EnableInStartupApps("Task");
        run.EnableInStartupApps("Task");

        Assert.False(run.IsDisabledInStartupApps("Task"));
        Assert.True(run.IsDisabledInStartupApps("Other"));
    }
}
