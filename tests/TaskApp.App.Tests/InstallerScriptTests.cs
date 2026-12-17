using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using TaskApp.Core;

namespace TaskApp.App.Tests;

/// <summary>The setup script is plain text, so what it promises is checked against the code it has to agree with:
/// the autostart command line, the version, the single-instance name and the data folder.</summary>
public class InstallerScriptTests
{
    private static string Root([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    private static string Script => File.ReadAllText(Path.Combine(Root(), "installer", "Task.iss"));

    private static string Define(string name) =>
        Regex.Matches(Script, $"#define {name} \"([^\"]*)\"").Select(m => m.Groups[1].Value).Last(); // the real names come last, in the #else of the test build

    [Fact]
    public void Autostart_entry_passes_the_background_argument()
    {
        var entry = Regex.Match(Script, @"ValueData: (""""""\{app\}[^;\n]*);").Groups[1].Value;

        // The path is quoted (so a space in it is safe) and --background follows it.
        Assert.Equal("\"\"\"{app}\\Task.exe\"\" " + App.BackgroundArgument + "\"", entry);
        Assert.Contains(@"CurrentVersion\Run", Script);
        Assert.Contains("Tasks: autostart", Script);
    }

    [Fact]
    public void Settings_switch_and_installer_share_one_Run_value()
    {
        // The test build's names come first in the script (#ifdef TestBuild), the real ones in the #else.
        string First(string name) => Regex.Match(Script, $"#define {name} \"([^\"]*)\"").Groups[1].Value;

        Assert.Equal(TaskApp.Ui.Settings.SignInStart.RunValueName, Define("RunValueName"));
        Assert.Equal(TaskApp.Ui.Settings.SignInStart.TestBuildRunValueName, First("RunValueName"));
        Assert.Equal(TaskApp.Ui.Settings.SignInStart.TestBuildFolder, First("FolderName"));
        Assert.Equal("Task", Define("FolderName"));
        Assert.Equal(@"""C:\x\Task.exe"" " + App.BackgroundArgument, TaskApp.Ui.Settings.SignInStart.CommandFor(@"C:\x\Task.exe"));
    }

    private static string Body(string signature)
    {
        var start = Script.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, signature);
        var next = Regex.Match(Script[(start + signature.Length)..], @"(?m)^(procedure|function) ");
        return next.Success ? Script.Substring(start, signature.Length + next.Index) : Script[start..];
    }

    [Fact]
    public void Uninstall_removes_the_Run_value_whether_or_not_the_box_was_ticked()
    {
        // The Settings switch can write the value on an install where the box was unticked, and the value can start
        // another copy of Task, which uninsdeletevalue would delete all the same: only the checked delete is right.
        Assert.DoesNotMatch("(?m)^[^;\\n].*uninsdeletevalue", Script);
        var uninstall = Body("procedure CurUninstallStepChanged");

        Assert.Contains("RegDeleteValue(HKCU, RunKey, RunValue)", uninstall);
        Assert.Contains("RegDeleteValue(HKCU, RunApprovedKey, RunValue)", uninstall);
        Assert.Contains("unRunValueStartsApp(ExpandConstant('{app}'))", uninstall); // only this install's own entry
        Assert.Contains("RunValue = '{#RunValueName}'", Script);
    }

    [Fact]
    public void An_unticked_box_on_an_upgrade_never_undoes_the_Settings_switch()
    {
        var step = Body("procedure CurStepChanged");

        // Only deletes a value that starts this install's Task.exe, and the box is seeded from the Run value first.
        Assert.Contains("RunValueStartsApp(InstallDirectory())", step);
        Assert.Contains("WizardSelectTasks('autostart')", Script);
        Assert.Contains("WizardSelectTasks('!autostart')", Script);
        Assert.Contains("if CurPageID = wpSelectTasks then SeedAutostartFromRunValue()", Script);
        Assert.Contains("if WizardSilent then SeedAutostartFromRunValue()", Script);
    }

    [Fact]
    public void Version_has_one_source_and_the_script_requires_it()
    {
        var csproj = File.ReadAllText(Path.Combine(Root(), "src", "TaskApp.App", "TaskApp.App.csproj"));
        var build = File.ReadAllText(Path.Combine(Root(), "tools", "installer.ps1"));

        Assert.Matches(@"<Version>\d+\.\d+\.\d+</Version>", csproj);
        Assert.Contains("#error AppVersion is required", Script);
        Assert.DoesNotMatch(@"(?m)^#define AppVersion", Script);
        Assert.Contains("/DAppVersion=$version", build);
    }

    [Fact]
    public void Script_uses_the_apps_instance_name_and_data_folder()
    {
        var instance = File.ReadAllText(Path.Combine(Root(), "src", "TaskApp.App", "Shell", "SingleInstance.cs"));
        var name = Regex.Match(instance, "const string Name = \"([^\"]+)\"").Groups[1].Value;
        var dataFolder = Path.GetFileName(AppPaths.Resolve(null, @"C:\Users\x\AppData\Local").Path);

        Assert.Equal(name, Define("InstanceMutex"));
        Assert.Equal(dataFolder, Define("DataFolderName"));
    }

    [Fact]
    public void Install_is_per_user_and_offline_and_has_its_own_ids()
    {
        Assert.Contains("PrivilegesRequired=lowest", Script);
        Assert.DoesNotContain("PrivilegesRequiredOverridesAllowed=dialog", Script);
        Assert.DoesNotMatch(@"(?i)https?://|\.gguf|\.bin""", Script);
        Assert.DoesNotContain("HKLM", Script);

        var guids = Regex.Matches(Script, @"#define AppId ""\{\{([0-9A-F-]{36})\}""").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(2, guids.Count); // the test build's, then the real one (#else)
        Assert.NotEqual(guids[0], guids[1]);
        Assert.DoesNotContain("D5402D54", Script); // Drop's id
    }

    [Fact]
    public void Uninstall_keeps_data_unless_asked()
    {
        Assert.Contains("MB_DEFBUTTON2", Script);                // the box defaults to No
        Assert.Contains("not UninstallSilent", Script);          // never asked, never deleted, in a silent uninstall
        Assert.Contains("ExpandConstant('{param:DELETEDATA|0}') = '1'", Script); // only an explicit 1 deletes
        Assert.DoesNotMatch(@"\[UninstallDelete\][^\[]*DataFolderName", Script);
    }

    [Fact]
    public void Setup_asks_a_running_task_to_quit_before_anything_else()
    {
        Assert.True(App.IsQuitRequest(["--quit"]));
        Assert.True(App.IsQuitRequest(["--BACKGROUND", "--Quit"]));
        Assert.False(App.IsQuitRequest(["--background"]));
        Assert.False(App.IsQuitRequest([]));

        // Install and uninstall both send it (Exec of "--quit") and wait for the name to go. A copy that stays stops
        // setup with a message and Abort (an exception shows "Runtime error"); the uninstall does it after the
        // "Are you sure?" box (usUninstall), not in InitializeUninstall.
        Assert.Contains($"'{App.QuitArgument}'", Script);
        Assert.Contains("unCloseTask(", Script);
        Assert.Contains("CloseApplications=force", Script);
        Assert.DoesNotContain("RaiseException", Script);
        Assert.Matches(@"Stop\(MsgStays\);\s+Abort;", Script);
        Assert.DoesNotContain("InitializeUninstall", Script);
        Assert.Contains("CurUninstallStepChanged", Script);
        Assert.Contains("if CloseTask(InstallDirectory()) = TaskElsewhere then Result := MsgElsewhere;", Script);
    }

    [Fact]
    public void Silent_install_puts_task_back_in_the_tray()
    {
        Assert.Contains($"Parameters: \"{App.BackgroundArgument}\"; Flags: nowait skipifnotsilent; Check: StartAfterSilentInstall", Script);
        Assert.Contains("WasRunning or WizardIsTaskSelected('autostart')", Script);
    }

    [Fact]
    public void In_app_update_relaunches_visibly_when_show_after_update_is_set()
    {
        Assert.Contains(TaskApp.App.Updates.InstallerLauncher.ShowAfterUpdateParameter, TaskApp.App.Updates.InstallerLauncher.SilentArguments);
        Assert.Contains("Filename: \"{app}\\Task.exe\"; Flags: nowait skipifnotsilent; Check: ShowAfterUpdate", Script);
        Assert.Contains("ExpandConstant('{param:SHOWAFTERUPDATE|0}') = '1'", Script);
        Assert.Contains("not ShowAfterUpdate() and (WasRunning or WizardIsTaskSelected('autostart'))", Script);
    }

    [Fact]
    public void Upgrade_wipes_only_a_registered_install_and_refuses_a_downgrade()
    {
        Assert.Contains(@"Name: ""{app}\*""; Check: IsUpgrade", Script);
        Assert.Contains("RegKeyExists(HKCU,", Script);
        Assert.Contains("ComparePackedVersion(InstalledVersion, SetupVersion) > 0", Script);
        Assert.Contains("/ALLOWDOWNGRADE=1", Script);
    }

    [Fact]
    public void Test_build_leaves_autostart_off()
    {
        Assert.Matches(@"#ifdef TestBuild\s+Name: ""autostart""[^
]*Flags: unchecked\s+#else", Script);
    }
}
