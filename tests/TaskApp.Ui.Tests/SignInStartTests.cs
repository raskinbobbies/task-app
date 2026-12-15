using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Tests;

public class SignInStartTests
{
    private const string Exe = @"C:\Users\you\AppData\Local\Programs\Task\Task.exe";
    private const string TestExe = @"C:\Users\you\AppData\Local\Programs\Task-InstallerTest\Task.exe";

    private sealed class FakeRun : IAutostartRegistry
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Writes { get; } = [];
        public HashSet<string> Disabled { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool ReadFails, WriteFails;

        public bool IsDisabledInStartupApps(string valueName) => Disabled.Contains(valueName);

        public void EnableInStartupApps(string valueName)
        {
            if (WriteFails) throw new UnauthorizedAccessException();
            Disabled.Remove(valueName);
        }

        public string? Read(string valueName) =>
            ReadFails ? throw new UnauthorizedAccessException() : Values.GetValueOrDefault(valueName);

        public void Write(string valueName, string command)
        {
            if (WriteFails) throw new UnauthorizedAccessException();
            Values[valueName] = command;
            Writes.Add(valueName);
        }

        public void Delete(string valueName)
        {
            if (WriteFails) throw new UnauthorizedAccessException();
            Values.Remove(valueName);
            Writes.Add(valueName);
        }
    }

    private readonly FakeRun _run = new();

    private SignInStartViewModel Open(string exe = Exe, List<Action>? posted = null) =>
        new(_run, exe, posted is null ? null : posted.Add);

    [Fact]
    public void Opens_off_with_no_note_when_there_is_no_value()
    {
        var vm = Open();

        Assert.False(vm.IsOn);
        Assert.True(vm.CanChange);
        Assert.Equal("", vm.Note);
    }

    [Fact]
    public void Opens_on_when_the_value_starts_this_exe_however_it_is_spelled()
    {
        _run.Values["Task"] = $"\"{Exe.ToUpperInvariant()}\" --background";

        Assert.True(Open().IsOn);
        Assert.Equal("", Open().Note);
    }

    [Fact]
    public void Reads_the_value_again_each_time_it_opens()
    {
        Assert.False(Open().IsOn);
        _run.Values["Task"] = SignInStart.CommandFor(Exe);   // the installer's checkbox, say

        Assert.True(Open().IsOn);
    }

    [Fact]
    public void Turning_on_writes_this_exe_quoted_with_the_background_argument()
    {
        var vm = Open();

        vm.IsOn = true;

        Assert.True(vm.IsOn);
        Assert.Equal($"\"{Exe}\" --background", _run.Values["Task"]);
    }

    [Fact]
    public void Turning_off_deletes_the_value()
    {
        _run.Values["Task"] = SignInStart.CommandFor(Exe);
        var vm = Open();

        vm.IsOn = false;

        Assert.False(vm.IsOn);
        Assert.False(_run.Values.ContainsKey("Task"));
    }

    [Fact]
    public void A_path_with_spaces_stays_quoted_and_is_recognised()
    {
        const string spaced = @"C:\Program Files\My Task\Task.exe";
        var vm = Open(spaced);

        vm.IsOn = true;

        Assert.Equal("\"C:\\Program Files\\My Task\\Task.exe\" --background", _run.Values["Task"]);
        Assert.True(Open(spaced).IsOn);
    }

    [Theory]
    [InlineData("\"C:\\Other\\Task.exe\" --background", @"C:\Other\Task.exe")]
    [InlineData("C:\\Other\\Task.exe --background", @"C:\Other\Task.exe")]
    [InlineData("\"C:\\Old build\\Task.exe\"", @"C:\Old build\Task.exe")]
    public void A_value_that_starts_another_exe_leaves_the_switch_off_and_names_it(string stored, string path)
    {
        _run.Values["Task"] = stored;

        var vm = Open();

        Assert.False(vm.IsOn);
        Assert.Equal($"Starts a different copy of Task: {path}", vm.Note);
    }

    [Fact]
    public void Turning_on_replaces_another_copys_entry_with_this_exe_and_clears_the_note()
    {
        _run.Values["Task"] = "\"C:\\Other\\Task.exe\" --background";
        var vm = Open();

        vm.IsOn = true;

        Assert.Equal(SignInStart.CommandFor(Exe), _run.Values["Task"]);
        Assert.Equal("", vm.Note);
        Assert.True(Open().IsOn);
    }

    [Fact]
    public void A_test_build_install_uses_its_own_value_and_never_touches_the_real_one()
    {
        const string real = "\"C:\\Real\\Task.exe\" --background";
        _run.Values["Task"] = real;
        var vm = Open(TestExe);

        Assert.Equal("TaskInstallerTest", vm.ValueName);
        Assert.False(vm.IsOn);
        Assert.Equal("", vm.Note);   // the real install's entry isn't "a different copy" for this one

        vm.IsOn = true;
        Assert.Equal(SignInStart.CommandFor(TestExe), _run.Values["TaskInstallerTest"]);
        Assert.Equal(real, _run.Values["Task"]);

        vm.IsOn = false;
        Assert.False(_run.Values.ContainsKey("TaskInstallerTest"));
        Assert.Equal(real, _run.Values["Task"]);
    }

    [Theory]
    [InlineData(@"C:\Users\you\AppData\Local\Programs\Task\Task.exe", "Task")]
    [InlineData(@"C:\Users\you\AppData\Local\Programs\Task-InstallerTest\Task.exe", "TaskInstallerTest")]
    [InlineData(@"c:\users\you\appdata\local\programs\task-installertest\task.exe", "TaskInstallerTest")]
    [InlineData(@"D:\build\TaskApp-win-x64\Task.exe", "Task")]
    public void Value_name_follows_the_install_folder(string exe, string name) =>
        Assert.Equal(name, SignInStart.ValueNameFor(exe));

    [Fact]
    public void A_refused_write_puts_the_switch_back_and_says_so_quietly()
    {
        var posted = new List<Action>();
        var vm = Open(posted: posted);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        _run.WriteFails = true;

        vm.IsOn = true;

        Assert.False(vm.IsOn);
        Assert.Empty(_run.Values);
        Assert.Contains("didn't allow", vm.Note);
        Assert.Contains(nameof(SignInStartViewModel.IsOn), raised);
        Assert.Single(posted);   // the binding is told again after its own update
    }

    [Fact]
    public void A_refused_delete_leaves_the_switch_on()
    {
        _run.Values["Task"] = SignInStart.CommandFor(Exe);
        var vm = Open();
        _run.WriteFails = true;

        vm.IsOn = false;

        Assert.True(vm.IsOn);
        Assert.True(_run.Values.ContainsKey("Task"));
        Assert.Contains("didn't allow", vm.Note);
    }

    [Fact]
    public void A_later_success_clears_the_failure_line()
    {
        var vm = Open();
        _run.WriteFails = true;
        vm.IsOn = true;
        _run.WriteFails = false;

        vm.IsOn = true;

        Assert.True(vm.IsOn);
        Assert.Equal("", vm.Note);
    }

    [Fact]
    public void An_unreadable_registry_disables_the_switch_with_a_quiet_line()
    {
        _run.ReadFails = true;

        var vm = Open();

        Assert.False(vm.CanChange);
        Assert.False(vm.IsOn);
        Assert.Contains("Couldn't read", vm.Note);
        vm.IsOn = true;
        Assert.Empty(_run.Writes);
    }

    [Fact]
    public void A_value_Windows_has_turned_off_reads_as_off_and_switching_on_turns_it_back_on()
    {
        _run.Values["Task"] = SignInStart.CommandFor(Exe);
        _run.Disabled.Add("Task");
        var vm = Open();

        Assert.False(vm.IsOn);
        Assert.Contains("Startup apps", vm.Note);
        Assert.False(vm.HasProblem);

        vm.IsOn = true;

        Assert.True(vm.IsOn);
        Assert.Empty(_run.Disabled);
        Assert.Equal("", vm.Note);
        Assert.True(Open().IsOn);
    }

    [Fact]
    public void Another_copys_value_that_is_turned_off_still_reads_as_another_copy()
    {
        _run.Values["Task"] = "\"C:\\Other\\Task.exe\" --background";
        _run.Disabled.Add("Task");

        Assert.StartsWith("Starts a different copy", Open().Note);
    }

    [Fact]
    public void Failures_set_HasProblem_and_a_later_success_clears_it()
    {
        var vm = Open();
        _run.WriteFails = true;
        vm.IsOn = true;
        Assert.True(vm.HasProblem);

        _run.WriteFails = false;
        vm.IsOn = true;
        Assert.False(vm.HasProblem);

        _run.ReadFails = true;
        Assert.True(Open().HasProblem);
    }

    [Fact]
    public void A_different_copy_is_information_not_a_problem()
    {
        _run.Values["Task"] = "\"C:\\Other\\Task.exe\" --background";

        Assert.False(Open().HasProblem);
    }

    [Fact]
    public void A_failed_switch_marks_the_General_tab()
    {
        var vm = new SettingsViewModel(new AppSettings(), "settings.json", new NoHotkeys(), _ => { }, _ => { },
            TimeProvider.System, findModel: _ => Task.FromResult<string?>(null), autostart: _run, exePath: Exe);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        Assert.False(vm.GeneralHasProblem);
        _run.WriteFails = true;

        vm.SignIn.IsOn = true;

        Assert.True(vm.GeneralHasProblem);
        Assert.Contains(nameof(SettingsViewModel.GeneralHasProblem), raised);
    }

    [Theory]
    [InlineData(@"C:\Program Files\dotnet\dotnet.exe")]
    [InlineData(@"C:\Users\you\Task\Task.dll")]
    [InlineData(@"C:\Users\you\Task\Other.exe")]
    public void Only_a_Task_exe_can_register_itself(string path)
    {
        var vm = Open(path);
        vm.IsOn = true;

        Assert.False(vm.CanChange);
        Assert.False(vm.IsOn);
        Assert.Empty(_run.Writes);
    }

    [Fact]
    public void The_file_stand_in_keeps_values_in_a_file_and_never_reports_disabled()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "autostart-test.json");
        try
        {
            var fake = new FileAutostart(path);
            Assert.Null(fake.Read("Task"));
            fake.Write("Task", "x");
            Assert.Equal("x", new FileAutostart(path).Read("Task"));
            Assert.False(fake.IsDisabledInStartupApps("Task"));
            fake.Delete("Task");
            fake.Delete("Task");
            Assert.Null(new FileAutostart(path).Read("Task"));
            File.WriteAllText(path, "not json");
            Assert.Null(fake.Read("Task"));
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch (IOException) { } }
    }

    [Fact]
    public void Without_a_registry_or_exe_path_nothing_is_written()
    {
        var none = new SignInStartViewModel(null, Exe);
        var noExe = new SignInStartViewModel(_run, "");

        none.IsOn = true;
        noExe.IsOn = true;

        Assert.False(none.CanChange);
        Assert.False(noExe.CanChange);
        Assert.Empty(_run.Writes);
    }

    [Fact]
    public void The_settings_window_carries_the_switch_and_never_stores_it_in_settings_json()
    {
        var saved = new List<AppSettings>();
        var vm = new SettingsViewModel(new AppSettings(), "settings.json", new NoHotkeys(), saved.Add, _ => { },
            TimeProvider.System, findModel: _ => Task.FromResult<string?>(null), autostart: _run, exePath: Exe);

        vm.SignIn.IsOn = true;
        vm.Flush();

        Assert.True(vm.SignIn.IsOn);
        Assert.Empty(saved);
    }

    private sealed class NoHotkeys : IHotkeyRegistrar
    {
        public HotkeyRefusal? TryApply(HotkeySlot slot, string hotkey) => null;
        public string? ProblemWith(HotkeySlot slot) => null;
    }
}
