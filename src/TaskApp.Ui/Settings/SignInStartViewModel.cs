namespace TaskApp.Ui.Settings;

/// <summary>The current user's "run at sign-in" list (HKCU\Software\Microsoft\Windows\CurrentVersion\Run). The
/// real one lives in the app; tests use a fake. Every member can throw (policy-blocked registry).</summary>
public interface IAutostartRegistry
{
    /// <summary>The command stored under <paramref name="valueName"/>, or null when there is none.</summary>
    string? Read(string valueName);

    void Write(string valueName, string command);

    /// <summary>Removes the value; fine if it isn't there.</summary>
    void Delete(string valueName);

    /// <summary>True when Windows (Task Manager's Startup tab, Settings > Startup apps) has this value turned off: it
    /// is in the Run list but does not start.</summary>
    bool IsDisabledInStartupApps(string valueName);

    /// <summary>Clears that "turned off" mark, so a value just written really starts.</summary>
    void EnableInStartupApps(string valueName);
}

/// <summary>Which Run value an install owns, and what goes in it. The installer (installer/Task.iss) writes the same
/// values, so its checkbox and the Settings switch are one setting.</summary>
public static class SignInStart
{
    /// <summary>Run value of a normal install, and of any folder build (it shares the slot on purpose: turning the
    /// switch on from a folder build points sign-in at that build).</summary>
    public const string RunValueName = "Task";

    /// <summary>The test-build installer's program folder and Run value (Task.iss, /DTestBuild). That install uses its
    /// own value so it never touches the real one.</summary>
    public const string TestBuildFolder = "Task-InstallerTest", TestBuildRunValueName = "TaskInstallerTest";

    /// <summary>The Run value for the Task.exe at <paramref name="exePath"/>: the test build's when it runs from the
    /// test build's folder, otherwise the normal one.</summary>
    public static string ValueNameFor(string exePath)
    {
        // Split by hand: a Windows path must work on any OS (the tests run on Mac too).
        var parts = exePath.Split('\\', '/');
        var folder = parts.Length >= 2 ? parts[^2] : "";
        return string.Equals(folder, TestBuildFolder, StringComparison.OrdinalIgnoreCase) ? TestBuildRunValueName : RunValueName;
    }

    /// <summary>The command Windows runs at sign-in: quoted path, tray only (CLAUDE.md "Start-up").</summary>
    public static string CommandFor(string exePath) => $"\"{exePath}\" --background";

    /// <summary>The program in a stored Run command (quoted or not), without its arguments.</summary>
    public static string ProgramIn(string command)
    {
        command = command.Trim();
        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            return end < 0 ? command[1..] : command[1..end];
        }
        var exe = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe < 0 ? command : command[..(exe + 4)];
    }

    /// <summary>Only a Task.exe registers itself: <c>dotnet Task.dll</c> would register dotnet.exe.</summary>
    public static bool IsTaskExe(string exePath) =>
        string.Equals(exePath.Split('\\', '/')[^1], "Task.exe", StringComparison.OrdinalIgnoreCase);

    public static bool SameProgram(string command, string exePath) =>
        string.Equals(Normalize(ProgramIn(command)), Normalize(exePath), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string path)
    {
        try { return Path.GetFullPath(Environment.ExpandEnvironmentVariables(path)); }
        catch (ArgumentException) { return path; }
    }
}

/// <summary>
/// Settings "Start Task in the tray when I sign in". Not a saved setting: the Run value is the truth and is read each
/// time the window opens. Turning it on writes this Task.exe quoted with --background (replacing whatever was there);
/// off deletes it. A value that starts some other Task.exe leaves the switch off and says so, and so does one that
/// Windows has turned off in Startup apps (turning the switch on clears that). If the registry can't be read or
/// written (policy), the switch goes back to what is really set and a quiet line says why.
/// </summary>
public sealed class SignInStartViewModel : Observable
{
    private readonly IAutostartRegistry? _registry;
    private readonly string _exePath, _valueName;
    private readonly Action<Action> _post;
    private bool _isOn, _canChange, _hasProblem;
    private string _note = "";

    /// <param name="registry">Null when there is no registry to use: the switch stays off and disabled.</param>
    /// <param name="exePath">This Task.exe. Anything else (<c>dotnet Task.dll</c>, no path) leaves the switch off and
    /// disabled: it would register the wrong program.</param>
    /// <param name="post">Runs an action after the current binding update (puts a refused switch back).</param>
    public SignInStartViewModel(IAutostartRegistry? registry, string exePath, Action<Action>? post = null)
    {
        _registry = SignInStart.IsTaskExe(exePath) ? registry : null;
        _exePath = exePath;
        _valueName = SignInStart.ValueNameFor(exePath);
        _post = post ?? (a => a());
        Reload();
    }

    /// <summary>The Run value this install owns.</summary>
    public string ValueName => _valueName;

    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (value == _isOn || !_canChange) return;
            if (HasProblem) Note = ""; // the same refusal again is a change a screen reader hears
            try
            {
                if (value)
                {
                    // Clear Windows' own "turned off" mark first, or the new value would sit in the list and not start.
                    _registry!.EnableInStartupApps(_valueName);
                    _registry.Write(_valueName, SignInStart.CommandFor(_exePath));
                }
                else _registry!.Delete(_valueName);
                _isOn = value;
                Note = "";
                HasProblem = false;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Note = "Windows didn't allow this change. Start-up is unchanged.";
                HasProblem = true;
            }
            // A refused change: the switch snaps back once the binding is done with its own update.
            Raise();
            _post(() => Raise(nameof(IsOn)));
        }
    }

    /// <summary>False when the setting can't be read, so there is nothing to switch.</summary>
    public bool CanChange { get => _canChange; private set => Set(ref _canChange, value); }

    /// <summary>A quiet line under the switch ("" for none): a different copy starts at sign-in, or a failure.</summary>
    public string Note { get => _note; private set => Set(ref _note, value); }

    /// <summary>The line is about something that went wrong (not just information): the Settings tab strip marks
    /// General with its problem dot while this is set.</summary>
    public bool HasProblem { get => _hasProblem; private set => Set(ref _hasProblem, value); }

    private void Reload()
    {
        if (_registry is null) { Note = "Start-up can't be changed from this copy of Task."; return; }
        try
        {
            var command = _registry.Read(_valueName);
            if (string.IsNullOrWhiteSpace(command)) { _isOn = false; Note = ""; }
            else if (!SignInStart.SameProgram(command, _exePath))
            {
                _isOn = false;
                Note = $"Starts a different copy of Task: {SignInStart.ProgramIn(command)}";
            }
            else if (_registry.IsDisabledInStartupApps(_valueName))
            {
                _isOn = false;
                Note = "Turned off in Windows Startup apps. Switching on turns it back on.";
            }
            else { _isOn = true; Note = ""; }
            _canChange = true;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _isOn = false;
            Note = "Couldn't read the start-up setting on this PC.";
            HasProblem = true;
        }
    }
}
