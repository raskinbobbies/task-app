using System.Diagnostics;
using System.Runtime.CompilerServices;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;

namespace TaskApp.UiTests;

/// <summary>
/// One test's world: an empty temp data folder, the processes it started and UI Automation. Disposing kills what
/// is left and deletes the folder. The real data folder is never used, and a Task that was already running is
/// never touched: the session refuses to start instead. Task always runs with <c>--fake-mail</c> (fixtures in
/// <see cref="MailDir"/>, none by default) and, unless <see cref="FakeModel"/> is false (the model tier), <c>--fake-model</c>,
/// so it never reaches Outlook, and only the model tier reaches the models.
/// </summary>
public sealed class TaskSession : IDisposable
{
    private const string DataDirVariable = "TASK_DATA_DIR";
    private const string NowVariable = "TASK_NOW";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly List<Process> _started = [];
    private readonly UIA3Automation _automation = new();

    static TaskSession() => Native.BeDpiAware();

    public TaskSession()
    {
        if (RunningTasks() > 0)
            throw new InvalidOperationException("A Task process is already running. Quit it, then run the UI tests again.");
        DataDir = Path.Combine(Path.GetTempPath(), "task-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(MailDir);
    }

    public string DataDir { get; }

    /// <summary>The <c>--fake-mail</c> folder: <c>mail.json</c> and <c>calendar.json</c> (WINDOWS-TEST-PLAN, "Fake mail fixtures").</summary>
    public string MailDir => Path.Combine(DataDir, "fake-mail");

    /// <summary>TASK_NOW for the next launch (ISO 8601); null runs on the real clock.</summary>
    public string? Now { get; set; }

    /// <summary>A WAV file for <c>--fake-voice</c> on the next launch (null: no fake microphone). With the fake model, the
    /// transcript is the text file beside it (<c>name.wav.txt</c>); see <see cref="WriteVoice"/>.</summary>
    public string? FakeVoiceWav { get; set; }

    /// <summary>False starts Task without <c>--fake-model</c>: the real extraction and speech models, installed with
    /// <see cref="ModelFiles.Install"/> (the model tier, <see cref="SlowFactAttribute"/>). True by default.</summary>
    public bool FakeModel { get; set; } = true;

    /// <summary>TASK_THEME for the next launch (light or dark); null follows Windows.</summary>
    public string? Theme { get; set; }

    /// <summary>TASK_SHOW_WAITING=1 for the next launch (shows Settings' "Track what I ask others"; only counts with TASK_DATA_DIR set).</summary>
    public bool ShowWaiting { get; set; }

    /// <summary>Writes mail.json whole (temp file, then rename), so a poll never reads it half-written.</summary>
    public void WriteMail(string json)
    {
        var temp = Path.Combine(MailDir, "mail.json.tmp");
        File.WriteAllText(temp, json);
        File.Move(temp, Path.Combine(MailDir, "mail.json"), overwrite: true);
    }

    /// <summary>mail.json with one unflagged message per subject (ids mail-1, mail-2, ...), newest first, from a
    /// fictional sender to the owner. Subjects follow the fake model's rules (FYI, UNREADABLE, BUSY).</summary>
    public void WriteAsks(params string[] subjects) => WriteMail(System.Text.Json.JsonSerializer.Serialize(
        subjects.Select((subject, i) => new
        {
            id = $"mail-{i + 1}", from = "Robin Vale", fromAddress = "robin.vale@example.test", to = new[] { "alex@example.test" },
            subject, body = "Could you take this one?", receivedAt = Ago(TimeSpan.FromMinutes(10 + i)),
        })));

    /// <summary>settings.json for the next launch: the owner's address and "Track what I ask others" on, so sent mail with an
    /// ask becomes a task waiting on its recipient. <c>WaitingDefaultApplied</c> is written so a false stays the owner's
    /// choice (a file without it gets tracking turned on once at load). The shortcuts are the usual test ones (see <see cref="WriteHotkeys"/>).</summary>
    public void WriteWaitingSettings(bool trackWaiting = true) =>
        File.WriteAllText(Path.Combine(DataDir, "settings.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            OwnerAddresses = new[] { OwnerAddress }, TrackWaiting = trackWaiting, WaitingDefaultApplied = true,
            QuickCaptureHotkey = QuickHotkey, ClipboardCaptureHotkey = ClipboardHotkey, ScreenCaptureHotkey = ScreenHotkey,
        }));

    public const string OwnerAddress = "alex@example.test";

    /// <summary>sent.json: one mail the owner sent to one person per subject (ids sent-1, sent-2, ...), sent a minute after the
    /// app's clock starts (Sent Items is read from the start, not from before it). The fake model makes each an ask, which
    /// becomes a task waiting on that person; its chase is due three working days on.</summary>
    public void WriteSent(params string[] subjects) =>
        File.WriteAllText(Path.Combine(MailDir, "sent.json"), System.Text.Json.JsonSerializer.Serialize(
            subjects.Select((subject, i) => new
            {
                id = $"sent-{i + 1}", conversationId = $"conv-{i + 1}", from = "Alex Fox", fromAddress = OwnerAddress, to = new[] { "Sam Porter <sam.porter@example.test>" },
                subject, body = "Could you send this over?", receivedAt = Ago(TimeSpan.FromMinutes(-1 - i)),
            })));

    /// <summary>mail.json with one reply from Sam Porter on the first <see cref="WriteSent"/> thread (not an ask: "FYI"), ten minutes
    /// before the app's clock: the person asked has answered, so the waiting task shows the reply line.</summary>
    public void WriteReplyFromSam() => WriteMail(System.Text.Json.JsonSerializer.Serialize(new[]
    {
        new
        {
            id = "mail-reply-1", conversationId = "conv-1", from = "Sam Porter", fromAddress = "sam.porter@example.test",
            to = new[] { OwnerAddress }, subject = "FYI Re: Send me the vendor quote", body = "Sent it over just now.",
            receivedAt = Ago(TimeSpan.FromMinutes(10)),
        },
    }));

    /// <summary>calendar.json: meetings that ended <c>endedAgo</c> before the app's clock (Accepted, with attendees, by default).</summary>
    public void WriteCalendar(params (string Id, string Subject, TimeSpan EndedAgo, int Minutes, string Attendance, bool HasAttendees)[] meetings) =>
        File.WriteAllText(Path.Combine(MailDir, "calendar.json"), System.Text.Json.JsonSerializer.Serialize(meetings.Select(m => new
        {
            id = m.Id, subject = m.Subject, start = Ago(m.EndedAgo + TimeSpan.FromMinutes(m.Minutes)), end = Ago(m.EndedAgo),
            attendance = m.Attendance, hasAttendees = m.HasAttendees,
        })));

    public static (string, string, TimeSpan, int, string, bool) Meeting(string id, string subject, int endedMinutesAgo = 3,
        int minutes = 30, string attendance = "Accepted", bool hasAttendees = true) =>
        (id, subject, TimeSpan.FromMinutes(endedMinutesAgo), minutes, attendance, hasAttendees);

    /// <summary>A one-second WAV (a 440 Hz tone, 16 kHz mono) for <see cref="FakeVoiceWav"/>, and the text the fake model
    /// "hears" in it (none: the file is left out, so the fake model hears nothing).</summary>
    public string WriteVoice(string? transcript)
    {
        var wav = Path.Combine(DataDir, "voice.wav");
        var samples = Enumerable.Range(0, 16_000).Select(i => (short)(8000 * Math.Sin(2 * Math.PI * 440 * i / 16_000))).ToArray();
        using (var stream = File.Create(wav))
        using (var w = new BinaryWriter(stream))
        {
            w.Write("RIFF"u8); w.Write(36 + samples.Length * 2); w.Write("WAVEfmt "u8);
            w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(16_000); w.Write(32_000); w.Write((short)2); w.Write((short)16);
            w.Write("data"u8); w.Write(samples.Length * 2);
            foreach (var s in samples) w.Write(s);
        }
        if (transcript is not null) File.WriteAllText(wav + ".txt", transcript);
        return wav;
    }

    /// <summary>A fixture time <paramref name="ago"/> before the app's clock: TASK_NOW when set, else the real time.
    /// Mail stamped after the app's "now" is clamped by the watermark, so fixtures should use this.</summary>
    public string Ago(TimeSpan ago) =>
        ((Now is { } now ? DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture) : DateTimeOffset.UtcNow) - ago)
        .ToString("O");

    /// <summary>The shortcuts for the next launch, written to settings.json. The defaults (Ctrl+Alt+Space, Ctrl+Alt+V,
    /// Win+Shift+A) may be taken by the owner's other apps, so tests use these Ctrl+Alt+F-key ones, which nothing else uses.</summary>
    public const string QuickHotkey = "Ctrl+Alt+F6", ClipboardHotkey = "Ctrl+Alt+F7", ScreenHotkey = "Ctrl+Alt+F8";

    public void WriteHotkeys(string quick = QuickHotkey, string clipboard = ClipboardHotkey, string screen = ScreenHotkey) =>
        File.WriteAllText(Path.Combine(DataDir, "settings.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            QuickCaptureHotkey = quick, ClipboardCaptureHotkey = clipboard, ScreenCaptureHotkey = screen,
        }));

    /// <summary>Types the shortcut as the owner would, whichever window has the focus (Task picks it up globally).</summary>
    public static void PressHotkey(string shortcut)
    {
        var keys = shortcut.Split('+').Select(part => part switch
        {
            "Ctrl" => VirtualKeyShort.CONTROL, "Alt" => VirtualKeyShort.ALT, "Shift" => VirtualKeyShort.SHIFT, "Win" => VirtualKeyShort.LWIN,
            _ => Enum.Parse<VirtualKeyShort>(part, ignoreCase: true),
        }).Select(k => (ushort)k).ToArray();
        Native.Chord(keys);
    }

    /// <summary>Fails at once, naming the process, when another app holds the foreground: the keys would go to it
    /// and the test would only report "box not shown" 30 s later. A window being replaced leaves no foreground for
    /// a moment, so Task gets a second to take it. This is a check, not a retry: the press itself is never repeated.</summary>
    public static void RequireTaskForeground(Process process)
    {
        var clock = Stopwatch.StartNew();
        int owner;
        do
        {
            owner = Native.ForegroundProcessId();
            if (owner == process.Id) return;
            Thread.Sleep(50);
        } while (clock.Elapsed < TimeSpan.FromSeconds(1));
        throw new InvalidOperationException($"desktop busy: {Native.ProcessName(owner)} holds the foreground");
    }

    /// <summary>Presses the shortcut after checking that a Task window holds the foreground (see <see cref="RequireTaskForeground"/>).</summary>
    public static void PressHotkey(Process process, string shortcut)
    {
        RequireTaskForeground(process);
        PressHotkey(shortcut);
    }

    /// <summary>Presses the shortcut once and waits for the window with this AutomationId. Task has its shortcuts
    /// registered before its main window shows, so the first press must work.</summary>
    public AutomationElement OpenWithHotkey(Process process, string shortcut, string windowId)
    {
        PressHotkey(process, shortcut);
        return WaitFor(() => Window(process, windowId), $"{shortcut} to open {windowId}");
    }

    /// <summary>Types text into the window once it has the foreground (a key never goes to another app).</summary>
    public void TypeInto(Process process, string windowId, string text)
    {
        RequireForeground(process, windowId);
        Keyboard.Type(text);
    }

    /// <summary>Waits until the window holds the foreground, and checks again right before the caller sends keys.</summary>
    public void RequireForeground(Process process, string windowId)
    {
        var window = WaitFor(() => Window(process, windowId) is { } w && Native.IsForeground(w.Properties.NativeWindowHandle.Value) ? w : null,
            $"{windowId} to be in the foreground");
        Assert.True(Native.IsForeground(window.Properties.NativeWindowHandle.Value), $"{windowId} lost the foreground before typing");
    }

    public string LogPath => Path.Combine(DataDir, "logs", "app.log");

    public static int RunningTasks()
    {
        var found = Process.GetProcessesByName("Task");
        foreach (var process in found) process.Dispose();
        return found.Length;
    }

    public Process Launch(params string[] args)
    {
        var exe = Environment.GetEnvironmentVariable(UiFactAttribute.ExeVariable)!;
        Assert.True(File.Exists(exe), $"{UiFactAttribute.ExeVariable} is not a file: {exe}");
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var arg in FakeModel ? new[] { "--fake-mail", MailDir, "--fake-model" } : ["--fake-mail", MailDir]) start.ArgumentList.Add(arg);
        start.Environment[DataDirVariable] = DataDir;
        if (FakeVoiceWav is not null) { start.ArgumentList.Add("--fake-voice"); start.ArgumentList.Add(FakeVoiceWav); }
        if (Theme is null) start.Environment.Remove("TASK_THEME");
        else start.Environment["TASK_THEME"] = Theme;
        if (ShowWaiting) start.Environment["TASK_SHOW_WAITING"] = "1";
        else start.Environment.Remove("TASK_SHOW_WAITING");
        if (Now is null) start.Environment.Remove(NowVariable);
        else start.Environment[NowVariable] = Now;
        RefuseRealData(start);

        // A key nothing uses: having sent the last input, this process may hand the foreground on.
        Keyboard.Press((VirtualKeyShort)0xE8);
        Keyboard.Release((VirtualKeyShort)0xE8);
        Native.AllowAnyForeground();

        var process = Process.Start(start)!;
        _started.Add(process);
        return process;
    }

    private static void RefuseRealData(ProcessStartInfo start)
    {
        var dir = start.Environment.TryGetValue(DataDirVariable, out var value) ? value : null;
        var temp = Path.GetFullPath(Path.GetTempPath());
        if (string.IsNullOrWhiteSpace(dir) || !Path.GetFullPath(dir).StartsWith(temp, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{DataDirVariable} must be a folder under {temp}, got '{dir}'.");
    }

    /// <summary>Retries until <paramref name="probe"/> returns something. UI Automation throws while a window is
    /// still being built, so errors are retried too.</summary>
    public static T WaitFor<T>(Func<T?> probe, string what, TimeSpan? timeout = null)
    {
        var clock = Stopwatch.StartNew();
        Exception? last = null;
        do
        {
            try
            {
                if (probe() is { } found) return found;
            }
            catch (Exception ex) { last = ex; }
            Thread.Sleep(100);
        } while (clock.Elapsed < (timeout ?? Patience));
        throw new TimeoutException($"Timed out waiting for {what}.", last);
    }

    public static void WaitUntil(Func<bool> condition, string what, TimeSpan? timeout = null) =>
        WaitFor(() => condition() ? "" : null, what, timeout);

    /// <summary>For "nothing happens" checks: the condition must hold the whole time.</summary>
    public static void Holds(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        do
        {
            Assert.True(condition(), what);
            Thread.Sleep(100);
        } while (clock.Elapsed < TimeSpan.FromSeconds(3));
    }

    /// <summary>Waits until startup is over: the tray window exists and its thread is handling messages.</summary>
    public static IntPtr WaitForStartup(Process process)
    {
        var tray = IntPtr.Zero;
        WaitUntil(() =>
        {
            Assert.False(process.HasExited, "Task exited during startup.");
            tray = Native.Windows(process.Id).FirstOrDefault(w => Native.Title(w) == "Task tray");
            return tray != IntPtr.Zero && Native.Responds(tray);
        }, "Task to start");
        return tray;
    }

    /// <summary>The visible window with this AutomationId, or null.</summary>
    public AutomationElement? Window(Process process, string automationId) =>
        Native.VisibleWindows(process.Id).Select(_automation.FromHandle)
            .FirstOrDefault(w => w.Properties.AutomationId.ValueOrDefault == automationId);

    public AutomationElement WaitForWindow(Process process, string automationId) =>
        WaitFor(() => Window(process, automationId), $"the window {automationId}");

    /// <summary>The main window, once it is visible and in the foreground.</summary>
    public AutomationElement WaitForActiveMainWindow(Process process) => WaitFor(() =>
    {
        var window = Window(process, "MainWindow");
        return window is not null && Native.IsForeground(window.Properties.NativeWindowHandle.Value) ? window : null;
    }, "the main window to be shown and active");

    /// <summary>An element in any of the process's windows (menus are popups of their own).</summary>
    public AutomationElement? Find(Process process, string automationId) =>
        Native.VisibleWindows(process.Id)
            .Select(w => _automation.FromHandle(w).FindFirstDescendant(cf => cf.ByAutomationId(automationId)))
            .FirstOrDefault(e => e is not null);

    public AutomationElement WaitForElement(Process process, string automationId) =>
        WaitFor(() => Find(process, automationId), $"the element {automationId}");

    /// <summary>The names of everything in the main window (text, buttons, list rows), for wording checks. Zero-height
    /// elements (collapsed parts) are left out. The status lines' screen-reader announcer is zero-height but reports the
    /// bounds of its text, so it counts: it holds the last announcement until that line goes.</summary>
    public string[] Texts(Process process) =>
        Window(process, "MainWindow")?.FindAllDescendants()
            .Where(e => e.BoundingRectangle.Height > 0).Select(e => e.Name ?? "").ToArray() ?? [];

    public bool Shows(Process process, string text) => Texts(process).Any(t => t.Contains(text, StringComparison.Ordinal));

    public void WaitForText(Process process, string text, TimeSpan? timeout = null) =>
        WaitUntil(() => Shows(process, text), $"the text \"{text}\"", timeout);

    public void WaitForNoText(Process process, string text)
    {
        try { WaitUntil(() => !Shows(process, text), $"the text \"{text}\" to go"); }
        catch (TimeoutException ex)
        {
            var still = Window(process, "MainWindow")?.FindAllDescendants().Where(e => (e.Name ?? "").Contains(text))
                .Select(e => $"{e.ControlType} '{e.Name}' at {e.BoundingRectangle}") ?? [];
            throw new TimeoutException($"{ex.Message} Still there: {string.Join("; ", still)}", ex);
        }
    }

    /// <summary>Presses a button through UI Automation (no mouse).</summary>
    public void Click(Process process, string automationId) => WaitForElement(process, automationId).AsButton().Invoke();

    /// <summary>Presses a button or menu item that has no AutomationId (status line buttons, menu items) by its name.</summary>
    public void ClickNamed(Process process, string name) =>
        WaitFor(() => FindNamed(process, name), $"the button \"{name}\"").Patterns.Invoke.Pattern.Invoke();

    /// <summary>Picks an item from the Now card's More menu. The menu is opened again only when it is closed (a popup
    /// closes when another window takes the focus); the item is invoked once, so a retry never acts on the next task.</summary>
    public void ChooseFromMore(Process process, string item) => WaitFor(() =>
    {
        if (FindNamed(process, item) is { } shown) return shown;
        if (FindNamed(process, "Pick a day…") is null) Click(process, "Now.More");
        return WaitFor(() => FindNamed(process, item), "the More menu", TimeSpan.FromSeconds(3));
    }, $"the More menu item \"{item}\"").Patterns.Invoke.Pattern.Invoke();

    public AutomationElement? FindNamed(Process process, string name) => Native.VisibleWindows(process.Id)
        .Select(w => _automation.FromHandle(w).FindFirstDescendant(cf => cf.ByName(name)))
        .FirstOrDefault(e => e is not null);

    /// <summary>The Now card's title, or null when there is no card.</summary>
    public string? CardSummary(Process process) => Find(process, "Now.Summary")?.Name;

    /// <summary>Waits for the main window to be active and types one key into it.</summary>
    public void Press(Process process, VirtualKeyShort key)
    {
        var window = WaitForActiveMainWindow(process);
        // Checked again right before the key, so a key never goes to another app.
        Assert.True(Native.IsForeground(window.Properties.NativeWindowHandle.Value), "Task lost the foreground before a key press");
        Keyboard.Type(key);
    }

    /// <summary>Launches with fixture mail (one ask per subject) and keeps every ask in triage, so they reach Now.</summary>
    public Process LaunchWithTasks(params string[] subjects)
    {
        WriteAsks(subjects);
        var task = Launch();
        WaitForActiveMainWindow(task);
        OpenTriage(task, subjects.Length);
        KeepAllInTriage(task, subjects.Length);
        return task;
    }

    /// <summary>Waits for "Sort N new things" on the Now card and opens triage.</summary>
    public void OpenTriage(Process process, int count)
    {
        WaitForText(process, count == 1 ? "Sort 1 new thing" : $"Sort {count} new things", TimeSpan.FromSeconds(60));
        Click(process, "Now.Sort");
    }

    /// <summary>In triage: keeps each of <paramref name="count"/> tasks and goes back to the Now card.</summary>
    public void KeepAllInTriage(Process process, int count)
    {
        for (var i = 1; i <= count; i++)
        {
            WaitForText(process, $"{i} of {count}");
            Click(process, "Triage.Keep");
        }
        WaitForText(process, "All sorted.");
        Click(process, "Triage.Back");
        WaitForElement(process, "Now.Done");
    }

    /// <summary>Quits through the tray menu and checks every Task process ended.</summary>
    public void Quit(Process process)
    {
        OpenTrayMenu(process, "Tray.Quit").AsMenuItem().Invoke();
        Assert.True(process.WaitForExit(10_000), "Task still running 10 s after Quit");
        Assert.Equal(0, process.ExitCode);
        WaitUntil(() => RunningTasks() == 0, "every Task process to end", TimeSpan.FromSeconds(10));
    }

    /// <summary>Opens the tray menu (asking again until it is up) and returns one of its items.</summary>
    public AutomationElement OpenTrayMenu(Process process, string itemId)
    {
        var tray = WaitForStartup(process);
        var screen = _automation.GetDesktop().BoundingRectangle;
        return WaitFor(() =>
        {
            if (Find(process, itemId) is { } item) return item;
            Native.AllowAnyForeground();
            Native.OpenTrayMenu(tray, screen.Width / 2, screen.Height / 2);
            return WaitFor(() => Find(process, itemId), "the tray menu", TimeSpan.FromSeconds(3));
        }, $"the tray menu item {itemId}");
    }

    /// <summary>Runs a test body; on failure keeps a screenshot and app.log in artifacts/test-windows/&lt;test&gt;/.</summary>
    public static void Run(Action<TaskSession> test, [CallerMemberName] string name = "")
    {
        using var session = new TaskSession();
        try { test(session); }
        catch
        {
            session.SaveEvidence(name);
            throw;
        }
    }

    /// <summary>artifacts/test-windows/ in the repo (screenshots, the gallery).</summary>
    public static string ResultsFolder
    {
        get
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, "TaskApp.sln"))) root = root.Parent;
            return Path.Combine(root?.FullName ?? AppContext.BaseDirectory, "artifacts", "test-windows");
        }
    }

    public void SaveEvidence(string name)
    {
        // Evidence must never replace the test's own failure.
        var folder = Path.Combine(ResultsFolder, name);
        Directory.CreateDirectory(folder);
        try
        {
            using var shot = Capture.Screen();
            shot.ToFile(Path.Combine(folder, "screen.png"));
        }
        catch (Exception ex) { File.WriteAllText(Path.Combine(folder, "screenshot-error.txt"), ex.ToString()); }
        try
        {
            if (File.Exists(LogPath)) File.Copy(LogPath, Path.Combine(folder, "app.log"), overwrite: true);
        }
        catch (IOException ex) { File.WriteAllText(Path.Combine(folder, "app-log-error.txt"), ex.ToString()); }
    }

    public void Dispose()
    {
        foreach (var process in _started)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                process.WaitForExit(10_000);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            process.Dispose();
        }
        _automation.Dispose();
        DeleteDataDir();
    }

    /// <summary>A killed process can hold its files for a moment. What is still locked after a few tries is left
    /// for tools\test-windows.ps1 to remove.</summary>
    private void DeleteDataDir()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(DataDir, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }
}
