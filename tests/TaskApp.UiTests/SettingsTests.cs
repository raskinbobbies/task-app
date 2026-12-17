using System.Diagnostics;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using static TaskApp.UiTests.TaskSession;

namespace TaskApp.UiTests;

/// <summary>Laptop guide section 2 (Settings): every setting saves to settings.json and is still there after Task is
/// closed and started again, and the shortcut fields record, refuse and clear like the guide says. The shortcuts start
/// as Ctrl+Alt+F6/F7/F8 and are changed to Ctrl+Alt+F9/F10/F11 (the defaults may be taken by other apps on the PC).
/// Win+L is not sent here: it would lock the PC. The view model's unit tests cover it.</summary>
[Trait("Tier", "UI")]
public class SettingsTests
{
    private const string Morning = "2026-12-09T09:00:00";
    private const string BelongsToWindows = "That combo belongs to Windows or editing. Try another.";

    private static readonly VirtualKeyShort Ctrl = VirtualKeyShort.CONTROL, Alt = VirtualKeyShort.ALT;

    private static Process Start(TaskSession session)
    {
        session.Now = Morning;
        session.WriteHotkeys();
        return Relaunch(session);
    }

    /// <summary>Starts Task again on the same data folder (settings.json is left as the last run saved it).</summary>
    private static Process Relaunch(TaskSession session)
    {
        session.Now = Morning;
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);
        return task;
    }

    private static AutomationElement Foreground(TaskSession session, Process task) =>
        WaitFor(() => session.Window(task, "SettingsWindow") is { } w && Native.IsForeground(w.Properties.NativeWindowHandle.Value) ? w : null,
            "Settings to be in the foreground");

    /// <summary>Settings has seven tabs and only the selected one has controls in the UI Automation tree, so every
    /// control is reached through its tab. Settings opens on General.</summary>
    private static string TabOf(string id) =>
        id.StartsWith("Settings.Categories.", StringComparison.Ordinal) ? "Categories"
        : id.StartsWith("Settings.Hotkey.", StringComparison.Ordinal) ? "Shortcuts"
        : id.StartsWith("Settings.Owner", StringComparison.Ordinal) ? "You"
        : id.StartsWith("Settings.Updates.", StringComparison.Ordinal) || id is "Settings.CheckForUpdates" or "Settings.RunSetupGuide" ? "UpdatesSetup"
        : "General";

    /// <summary>Selects a tab (General, Shortcuts, You or MailData) unless it is already selected.</summary>
    private static void SelectTab(TaskSession session, Process task, string tab) =>
        WaitUntil(() =>
        {
            var item = session.WaitForElement(task, $"Settings.Tab.{tab}").AsTabItem();
            if (!item.IsSelected) item.Select();
            return item.IsSelected;
        }, $"the {tab} tab to be selected");

    /// <summary>A Settings control: its tab is selected first, then it is waited for.</summary>
    private static AutomationElement Control(TaskSession session, Process task, string id)
    {
        SelectTab(session, task, TabOf(id));
        return session.WaitForElement(task, id);
    }

    /// <summary>Opens Settings from the header menu. A UI Automation call can fail for a moment while the menu is
    /// built (COMException, ElementNotAvailable), so the whole step is retried like any wait: the menu is opened only
    /// when it is closed and the item pressed once, and once Settings is up nothing more is done.</summary>
    private static void OpenSettings(TaskSession session, Process task)
    {
        WaitFor(() =>
        {
            if (session.Window(task, "SettingsWindow") is not null) return "open";
            if (session.Find(task, "HeaderMenu.Settings") is null) session.Click(task, "Header.Menu");
            WaitFor(() => session.Find(task, "HeaderMenu.Settings"), "the header menu", TimeSpan.FromSeconds(3))
                .AsMenuItem().Invoke();
            return "opened";
        }, "Settings to open from the header menu");
        session.WaitForWindow(task, "SettingsWindow");
        Foreground(session, task);
    }

    /// <summary>Esc closes Settings (when no shortcut is recording), which also saves at once. Waits until the window
    /// is gone from the process, not only hidden: Task takes its shortcuts back when the window has closed.</summary>
    private static void CloseSettings(TaskSession session, Process task)
    {
        Foreground(session, task);
        Keyboard.Type(VirtualKeyShort.ESCAPE);
        WaitUntil(() => session.Window(task, "SettingsWindow") is null
            && Native.Windows(task.Id).All(w => Native.Title(w) != "Settings"), "Esc to close Settings");
    }

    /// <summary>Quits Task and starts it again, Settings open.</summary>
    private static Process Restart(TaskSession session, Process task)
    {
        session.Quit(task);
        var next = Relaunch(session);
        OpenSettings(session, next);
        return next;
    }

    // --- Text boxes and switches ---

    /// <summary>Types into a text box as the owner would: click in, select all, type, Enter.</summary>
    private static void Type(TaskSession session, Process task, string id, string text)
    {
        Control(session, task, id).Focus();
        Foreground(session, task);
        Keyboard.TypeSimultaneously(Ctrl, VirtualKeyShort.KEY_A);
        Keyboard.Type(text);
        Keyboard.Type(VirtualKeyShort.ENTER);
    }

    private static string Text(TaskSession session, Process task, string id) => Control(session, task, id).AsTextBox().Text;

    /// <summary>The end-of-day drop-down: its shown time, and picking a time by its position (every 15 minutes from 00:00).</summary>
    private static string ShownTime(TaskSession session, Process task) =>
        Control(session, task, "Settings.EndOfDay").AsComboBox().SelectedItem?.Text ?? "";

    private static void PickTime(TaskSession session, Process task, TimeOnly time) =>
        Control(session, task, "Settings.EndOfDay").AsComboBox().Select(time.Hour * 4 + time.Minute / 15);

    private static string PcTime(TimeOnly time) => time.ToString("t", System.Globalization.CultureInfo.CurrentCulture);

    private static bool IsOn(TaskSession session, Process task, string id) =>
        Control(session, task, id).AsToggleButton().ToggleState == ToggleState.On;

    private static void Toggle(TaskSession session, Process task, string id, bool on)
    {
        Control(session, task, id).AsToggleButton().Toggle();
        WaitUntil(() => IsOn(session, task, id) == on, $"{id} to turn {(on ? "on" : "off")}");
    }

    private static string ErrorOf(TaskSession session, Process task, string id)
    {
        SelectTab(session, task, TabOf(id));
        return session.Find(task, id)?.Name ?? "";
    }

    // --- settings.json ---

    private static JsonElement Saved(TaskSession session) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(session.DataDir, "settings.json"))).RootElement.Clone();

    /// <summary>A text setting in settings.json; a field that isn't in the file is at its default.</summary>
    private static string? SavedText(TaskSession session, string name) =>
        Saved(session).TryGetProperty(name, out var value) ? value.GetString() : null;

    private static void WaitForSaved(TaskSession session, string name, string expected) =>
        WaitUntil(() => SavedText(session, name) == expected, $"settings.json to have {name} = \"{expected}\"");

    private static string[] SavedList(TaskSession session, string name) =>
        Saved(session).GetProperty(name).EnumerateArray().Select(e => e.GetString()!).ToArray();

    // --- Shortcut fields ---

    private static string FieldId(string slot) => $"Settings.Hotkey.{slot}";

    /// <summary>What the field shows ("Ctrl+Alt+F6", "Off", "Press a shortcut…"): its name is "label, shown".</summary>
    private static string Shown(TaskSession session, Process task, string slot)
    {
        var name = Control(session, task, FieldId(slot)).Name;
        return name[(name.IndexOf(", ", StringComparison.Ordinal) + 2)..];
    }

    private static string FieldError(TaskSession session, Process task, string slot) => ErrorOf(session, task, FieldId(slot) + ".Error");

    /// <summary>Clicks the field, so it listens for a combo.</summary>
    private static void StartRecording(TaskSession session, Process task, string slot)
    {
        Control(session, task, FieldId(slot)).Focus();
        Foreground(session, task);
        session.Click(task, FieldId(slot));
        WaitUntil(() => Shown(session, task, slot) == "Press a shortcut…", $"{slot} to start recording");
    }

    private static void SendKeys(TaskSession session, Process task, params VirtualKeyShort[] keys)
    {
        // Checked right before the keys, so they never go to another app (Alt+F4 would close it).
        Assert.True(Native.IsForeground(Foreground(session, task).Properties.NativeWindowHandle.Value), "Settings lost the foreground before a key press");
        Native.Chord(keys.Select(k => (ushort)k).ToArray());
    }

    /// <summary>Records a combo in a field: click it, press the keys.</summary>
    private static void Record(TaskSession session, Process task, string slot, params VirtualKeyShort[] keys)
    {
        StartRecording(session, task, slot);
        SendKeys(session, task, keys);
    }

    private static void WaitForShown(TaskSession session, Process task, string slot, string expected) =>
        WaitUntil(() => Shown(session, task, slot) == expected, $"{slot} to show {expected}");

    /// <summary>The shortcut opens this window; Esc hides it again.</summary>
    private static void Opens(TaskSession session, Process task, string shortcut, string windowId)
    {
        session.OpenWithHotkey(task, shortcut, windowId);
        Keyboard.Type(VirtualKeyShort.ESCAPE);
        WaitUntil(() => session.Window(task, windowId) is null, $"Esc to hide {windowId}");
    }

    private static void OpensNothing(TaskSession session, Process task, string shortcut)
    {
        PressHotkey(task, shortcut);
        Holds(() => session.Window(task, "QuickCaptureWindow") is null, $"{shortcut} opened the quick capture box");
    }

    // --- Tests ---

    [UiFact]
    public void Every_setting_is_saved_and_still_there_after_a_restart() => Run(session =>
    {
        var task = Start(session);
        OpenSettings(session, task);
        Assert.True(session.WaitForElement(task, "Settings.Tab.General").AsTabItem().IsSelected, "Settings opens on General");
        Assert.True(IsOn(session, task, "Settings.OfferTriage"));
        Assert.True(IsOn(session, task, "Settings.AskAfterMeetings"));
        Assert.Equal(PcTime(new TimeOnly(17, 30)), ShownTime(session, task));
        Assert.True(IsOn(session, task, "Settings.EndOfDayOn"));
        Assert.Equal([true, true, true, true, true, false, false],
            new[] { "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday" }.Select(d => IsOn(session, task, "Settings.Workday." + d)));

        Toggle(session, task, "Settings.OfferTriage", on: false);
        Toggle(session, task, "Settings.AskAfterMeetings", on: false);
        PickTime(session, task, new TimeOnly(20, 15));
        Toggle(session, task, "Settings.EndOfDayOn", on: false);
        Toggle(session, task, "Settings.Workday.Saturday", on: true);
        Type(session, task, "Settings.OwnerName", "Alex Rivera");
        Type(session, task, "Settings.OwnerAliases.Input", "Lex, AR");
        Type(session, task, "Settings.OwnerAddresses.Input", "alex@example.test, a.rivera@example.test");

        WaitUntil(() => Saved(session) is var file
            && file.GetProperty("OfferTriageOnFirstOpen").GetBoolean() == false
            && file.GetProperty("MeetingPrompt").GetBoolean() == false
            && file.GetProperty("EndOfDayAt").GetString() == "20:15"
            && file.GetProperty("EndOfDayEnabled").GetBoolean() == false
            && file.GetProperty("Workdays").GetArrayLength() == 6
            && file.GetProperty("OwnerName").GetString() == "Alex Rivera"
            && file.GetProperty("OwnerAliases").GetArrayLength() == 2
            && file.GetProperty("OwnerAddresses").GetArrayLength() == 2, "settings.json to hold every change");
        Assert.Equal(["Lex", "AR"], SavedList(session, "OwnerAliases"));
        Assert.Equal(["alex@example.test", "a.rivera@example.test"], SavedList(session, "OwnerAddresses"));
        CloseSettings(session, task);

        task = Restart(session, task);
        Assert.False(IsOn(session, task, "Settings.OfferTriage"));
        Assert.False(IsOn(session, task, "Settings.AskAfterMeetings"));
        Assert.Equal(PcTime(new TimeOnly(20, 15)), ShownTime(session, task));
        Assert.False(IsOn(session, task, "Settings.EndOfDayOn"));
        Assert.True(IsOn(session, task, "Settings.Workday.Saturday"));
        Assert.Equal("Alex Rivera", Text(session, task, "Settings.OwnerName"));
        // Each saved entry is a chip: its button is named after it.
        foreach (var chip in new[] { "Lex", "AR. Too short to spot in mail; Task's model still knows it.", "alex@example.test", "a.rivera@example.test" })
            Assert.NotNull(session.FindNamed(task, chip));
        session.Quit(task);
    });

    [UiFact]
    public void A_value_Task_cant_use_shows_its_message_and_the_last_good_one_is_kept() => Run(session =>
    {
        var task = Start(session);
        OpenSettings(session, task);

        Type(session, task, "Settings.OwnerAddresses.Input", "not-an-address");
        WaitUntil(() => ErrorOf(session, task, "Settings.OwnerAddresses.Error") == "Not a mail address: not-an-address", "the address message");

        // Nothing bad was saved over the good values. (Since F7 is on by default, the first start writes settings.json with the
        // defaults, so the file may exist; the end-of-day time in it is still the default.) The first Esc closes nothing:
        // the bad address goes back into its box ("Fix or clear this address first."); the second one closes.
        Foreground(session, task);
        Keyboard.Type(VirtualKeyShort.ESCAPE);
        WaitUntil(() => ErrorOf(session, task, "Settings.OwnerAddresses.Error") == "Fix or clear this address first.", "the fix-first message");
        Keyboard.Type(VirtualKeyShort.ESCAPE); // the box holds text: Esc clears it, and only then does Esc close
        CloseSettings(session, task);
        Assert.True(SavedText(session, "EndOfDayAt") is null or "17:30", $"EndOfDayAt was saved as {SavedText(session, "EndOfDayAt")}");
        Assert.False(Saved(session).TryGetProperty("OwnerAddresses", out var addresses) && addresses.GetArrayLength() > 0);

        task = Restart(session, task);
        Assert.Equal(PcTime(new TimeOnly(17, 30)), ShownTime(session, task));
        Assert.Null(session.FindNamed(task, "not-an-address"));
        session.Quit(task);
    });

    [UiFact]
    public void A_recorded_shortcut_works_at_once_and_after_a_restart() => Run(session =>
    {
        using var saved = new Clipboard();
        var task = Start(session);
        OpenSettings(session, task);
        Assert.Equal("Ctrl+Alt+F6", Shown(session, task, "QuickCapture"));

        Record(session, task, "QuickCapture", Ctrl, Alt, VirtualKeyShort.F9);
        Record(session, task, "ClipboardCapture", Ctrl, Alt, VirtualKeyShort.F10);
        Record(session, task, "ScreenCapture", Ctrl, Alt, VirtualKeyShort.F11);
        WaitForShown(session, task, "QuickCapture", "Ctrl+Alt+F9");
        WaitForShown(session, task, "ClipboardCapture", "Ctrl+Alt+F10");
        WaitForShown(session, task, "ScreenCapture", "Ctrl+Alt+F11");
        foreach (var slot in new[] { "QuickCapture", "ClipboardCapture", "ScreenCapture" })
            Assert.Equal("", FieldError(session, task, slot));
        WaitForSaved(session, "QuickCaptureHotkey", "Ctrl+Alt+F9");
        WaitForSaved(session, "ClipboardCaptureHotkey", "Ctrl+Alt+F10");
        WaitForSaved(session, "ScreenCaptureHotkey", "Ctrl+Alt+F11");

        // Live, with no restart: the new combo opens the box, the old one no longer does.
        Opens(session, task, "Ctrl+Alt+F9", "QuickCaptureWindow");
        OpensNothing(session, task, "Ctrl+Alt+F6");
        CloseSettings(session, task);

        task = Restart(session, task);
        Clipboard.Empty();
        Assert.Equal("Ctrl+Alt+F9", Shown(session, task, "QuickCapture"));
        Assert.Equal("Ctrl+Alt+F10", Shown(session, task, "ClipboardCapture"));
        Assert.Equal("Ctrl+Alt+F11", Shown(session, task, "ScreenCapture"));
        CloseSettings(session, task);
        Opens(session, task, "Ctrl+Alt+F9", "QuickCaptureWindow");
        OpensNothing(session, task, "Ctrl+Alt+F6");
        session.OpenWithHotkey(task, "Ctrl+Alt+F10", "QuickCaptureWindow");
        Assert.Equal("Capture from clipboard", session.WaitForElement(task, "QuickCapture.Heading").Name);
        session.Quit(task);
    });

    [UiFact]
    public void A_shortcut_another_Task_field_uses_is_refused_with_its_message() => Run(session =>
    {
        var task = Start(session);
        OpenSettings(session, task);

        Record(session, task, "QuickCapture", Ctrl, Alt, VirtualKeyShort.F7); // the clipboard shortcut
        WaitUntil(() => FieldError(session, task, "QuickCapture") == "Ctrl+Alt+F7 is already used for clipboard capture.",
            "the conflict message");
        Assert.Equal("Ctrl+Alt+F6", Shown(session, task, "QuickCapture"));
        Assert.Equal("Ctrl+Alt+F7", Shown(session, task, "ClipboardCapture"));
        Assert.Equal("Ctrl+Alt+F6", SavedText(session, "QuickCaptureHotkey"));
        Assert.Equal("Ctrl+Alt+F7", SavedText(session, "ClipboardCaptureHotkey"));

        // Both still work as before.
        Opens(session, task, "Ctrl+Alt+F6", "QuickCaptureWindow");
        session.OpenWithHotkey(task, "Ctrl+Alt+F7", "QuickCaptureWindow");
        Assert.Equal("Capture from clipboard", session.WaitForElement(task, "QuickCapture.Heading").Name);
        Keyboard.Type(VirtualKeyShort.ESCAPE);
        session.Quit(task);
    });

    [UiFact]
    public void Esc_cancels_recording_and_keeps_the_old_shortcut() => Run(session =>
    {
        var task = Start(session);
        OpenSettings(session, task);

        StartRecording(session, task, "QuickCapture");
        SendKeys(session, task, VirtualKeyShort.ESCAPE);
        WaitForShown(session, task, "QuickCapture", "Ctrl+Alt+F6");
        Assert.Equal("", FieldError(session, task, "QuickCapture"));
        Assert.NotNull(session.Window(task, "SettingsWindow")); // Esc went to the field, not to the window
        Assert.Equal("Ctrl+Alt+F6", SavedText(session, "QuickCaptureHotkey"));

        // Not recording any more, Esc closes Settings as usual.
        CloseSettings(session, task);
        Opens(session, task, "Ctrl+Alt+F6", "QuickCaptureWindow");
        session.Quit(task);
    });

    [UiFact]
    public void Backspace_turns_the_shortcut_off_and_a_new_combo_turns_it_on_again() => Run(session =>
    {
        var task = Start(session);
        OpenSettings(session, task);

        StartRecording(session, task, "QuickCapture");
        SendKeys(session, task, VirtualKeyShort.BACK);
        WaitForShown(session, task, "QuickCapture", "Off");
        WaitForSaved(session, "QuickCaptureHotkey", "");
        OpensNothing(session, task, "Ctrl+Alt+F6");
        Opens(session, task, "Ctrl+Alt+F7", "QuickCaptureWindow"); // the other shortcuts are not touched

        task = Restart(session, task);
        Assert.Equal("Off", Shown(session, task, "QuickCapture"));
        Record(session, task, "QuickCapture", Ctrl, Alt, VirtualKeyShort.F6);
        WaitForShown(session, task, "QuickCapture", "Ctrl+Alt+F6");
        WaitForSaved(session, "QuickCaptureHotkey", "Ctrl+Alt+F6");
        Opens(session, task, "Ctrl+Alt+F6", "QuickCaptureWindow");
        session.Quit(task);
    });

    [UiFact]
    public void Combos_that_would_break_typing_or_Windows_are_refused_with_a_message() => Run(session =>
    {
        var task = Start(session);
        OpenSettings(session, task);

        void Refused(string message, params VirtualKeyShort[] keys)
        {
            StartRecording(session, task, "QuickCapture");
            SendKeys(session, task, keys);
            WaitUntil(() => FieldError(session, task, "QuickCapture") == message, $"\"{message}\"");
            // Still recording after a bare key (it waits for a real combo); Esc ends that.
            if (Shown(session, task, "QuickCapture") == "Press a shortcut…") SendKeys(session, task, VirtualKeyShort.ESCAPE);
            WaitForShown(session, task, "QuickCapture", "Ctrl+Alt+F6");
            Assert.Equal("Ctrl+Alt+F6", SavedText(session, "QuickCaptureHotkey"));
            Assert.NotNull(session.Window(task, "SettingsWindow"));
        }

        Refused(BelongsToWindows, Ctrl, VirtualKeyShort.KEY_C);
        Refused(BelongsToWindows, Alt, VirtualKeyShort.F4); // would close the window if it got through
        Refused("Hold Ctrl, Alt, Shift or Win with the key.", VirtualKeyShort.KEY_K);
        Refused("Add Ctrl, Alt or Win (Shift alone would block typing).", VirtualKeyShort.SHIFT, VirtualKeyShort.KEY_K);

        Opens(session, task, "Ctrl+Alt+F6", "QuickCaptureWindow"); // the old shortcut is still registered
        session.Quit(task);
    });
}
