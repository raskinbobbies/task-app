using System.IO;
using TaskApp.Core;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Settings;
using TaskApp.Ui.Sync;

namespace TaskApp.Ui.Tests;

/// <summary>A clock whose timers fire only when the test says so.</summary>
public sealed class ManualTimers : TimeProvider
{
    private readonly List<Timer> _timers = [];

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(callback, state) { Due = dueTime };
        _timers.Add(timer);
        return timer;
    }

    public bool AnyDue => _timers.Any(t => t.Due != Timeout.InfiniteTimeSpan);

    public void FireDue()
    {
        foreach (var t in _timers.Where(t => t.Due != Timeout.InfiniteTimeSpan).ToList())
        {
            t.Due = Timeout.InfiniteTimeSpan;
            t.Callback(t.State);
        }
    }

    private sealed class Timer(TimerCallback callback, object? state) : ITimer
    {
        public TimerCallback Callback { get; } = callback;
        public object? State { get; } = state;
        public TimeSpan Due { get; set; }
        public bool Change(TimeSpan dueTime, TimeSpan period) { Due = dueTime; return true; }
        public void Dispose() => Due = Timeout.InfiniteTimeSpan;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}

public sealed class SettingsViewModelTests
{
    private sealed class Registrar : IHotkeyRegistrar
    {
        public List<(HotkeySlot, string)> Calls { get; } = [];
        public string? Refuse { get; set; }
        public OldShortcut Old { get; set; }
        public Dictionary<HotkeySlot, string> Problems { get; } = [];
        public HotkeyRefusal? TryApply(HotkeySlot slot, string hotkey)
        {
            Calls.Add((slot, hotkey));
            if (Refuse is null) Problems.Remove(slot);
            return Refuse is null ? null : new HotkeyRefusal(Refuse, Old);
        }
        public string? ProblemWith(HotkeySlot slot) => Problems.GetValueOrDefault(slot);
    }

    private readonly Registrar _registrar = new();
    private readonly ManualTimers _timers = new();
    private readonly List<AppSettings> _saved = [];
    private readonly List<AppSettings> _applied = [];
    private readonly List<string> _opened = [];
    private Exception? _saveFails;

    private SettingsViewModel Create(AppSettings? settings = null, Func<CancellationToken, Task<string?>>? findModel = null,
        OlderMailReader.ReadBack? readOlderMail = null, Action<string>? openFile = null,
        Func<CancellationToken, Task<string?>>? findOutlookAddress = null, bool? showTrackWaiting = null)
    {
        var vm = new SettingsViewModel(settings ?? new AppSettings(), Path.Combine("data", "Task", "settings.json"),
            _registrar, s => { if (_saveFails is not null) throw _saveFails; _saved.Add(s); }, _opened.Add, _timers,
            findModel: findModel ?? (_ => Task.FromResult<string?>(null)), readOlderMail: readOlderMail,
            openFile: openFile, logPath: Path.Combine("data", "Task", "logs", "app.log"),
            findOutlookAddress: findOutlookAddress, showTrackWaiting: showTrackWaiting);
        vm.Applied += _applied.Add;
        return vm;
    }

    private static HotkeyField Quick(SettingsViewModel vm) => vm.Hotkeys[0];

    [Fact]
    public void Shared_focus_change_updates_the_toggle_without_reapplying_and_keeps_pending_edits()
    {
        using var vm = Create();
        vm.OwnerName = "Alex";
        vm.OpenFocusOnStart = true;
        _applied.Clear();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.ReloadFromSharedBridge(false);

        Assert.False(vm.OpenFocusOnStart);
        Assert.Equal(nameof(SettingsViewModel.OpenFocusOnStart), Assert.Single(changed));
        Assert.Empty(_applied);
        vm.Flush();
        var saved = Assert.Single(_saved);
        Assert.Equal("Alex", saved.OwnerName);
        Assert.False(saved.OpenFocusOnStart);
    }

    [Fact]
    public void Recording_a_combo_registers_it_applies_it_and_saves_after_a_pause()
    {
        var vm = Create();
        var field = Quick(vm);

        field.StartRecording();
        Assert.Equal("Press a shortcut…", field.Display);
        Assert.True(field.OnKeyDown(ctrl: true, alt: false, shift: true, win: false, "K"));

        Assert.False(field.IsRecording);
        Assert.Equal("Ctrl+Shift+K", field.Text);
        Assert.Null(field.Error);
        Assert.Equal([(HotkeySlot.QuickCapture, "Ctrl+Shift+K")], _registrar.Calls);
        Assert.Equal("Ctrl+Shift+K", Assert.Single(_applied).QuickCaptureHotkey);
        Assert.Empty(_saved);

        _timers.FireDue();
        Assert.Equal("Ctrl+Shift+K", Assert.Single(_saved).QuickCaptureHotkey);
    }

    [Fact]
    public void Holding_modifiers_shows_them_while_recording()
    {
        var field = Quick(Create());
        field.StartRecording();

        field.OnKeyDown(ctrl: true, alt: true, shift: false, win: false, "LeftAlt");

        Assert.True(field.IsRecording);
        Assert.Equal("Ctrl+Alt+…", field.Display);
    }

    [Fact]
    public void Escape_cancels_and_keeps_the_old_shortcut()
    {
        var field = Quick(Create());
        field.StartRecording();

        field.OnKeyDown(false, false, false, false, "Escape");

        Assert.False(field.IsRecording);
        Assert.Equal("Ctrl+Alt+Space", field.Text);
        Assert.Empty(_registrar.Calls);
    }

    [Fact]
    public void Backspace_turns_the_shortcut_off()
    {
        var vm = Create();
        var field = Quick(vm);
        field.StartRecording();

        field.OnKeyDown(false, false, false, false, "Back");

        Assert.Equal("", field.Text);
        Assert.Equal("Off", field.Display);
        Assert.Equal([(HotkeySlot.QuickCapture, "")], _registrar.Calls);
        Assert.Equal("", vm.Current.QuickCaptureHotkey);
    }

    [Fact]
    public void A_key_without_a_modifier_is_refused_and_recording_continues()
    {
        var field = Quick(Create());
        field.StartRecording();

        field.OnKeyDown(false, false, false, false, "K");

        Assert.True(field.IsRecording);
        Assert.NotNull(field.Error);
        Assert.Empty(_registrar.Calls);
    }

    [Theory]
    [InlineData("D5", "Ctrl+5")]
    [InlineData("Return", "Ctrl+Enter")]
    [InlineData("Next", "Ctrl+PageDown")]
    [InlineData("F12", "Ctrl+F12")]
    public void Wpf_key_names_map_to_shortcut_text(string key, string expected)
    {
        var field = Quick(Create());
        field.StartRecording();

        field.OnKeyDown(true, false, false, false, key);

        Assert.Equal(expected, field.Text);
    }

    [Fact]
    public void An_unsupported_key_shows_an_error_and_keeps_the_old_shortcut()
    {
        var field = Quick(Create());
        field.StartRecording();

        field.OnKeyDown(true, false, false, false, "OemComma");

        Assert.Equal("Ctrl+Alt+Space", field.Text);
        Assert.NotNull(field.Error);
        Assert.Empty(_registrar.Calls);
    }

    [Fact]
    public void A_shortcut_already_used_by_another_field_is_refused()
    {
        var vm = Create();
        var field = Quick(vm);
        field.StartRecording();

        // Same gesture as the clipboard default, typed in a different order.
        field.OnKeyDown(ctrl: true, alt: true, shift: false, win: false, "V");

        Assert.Equal("Ctrl+Alt+Space", field.Text);
        Assert.Equal("Ctrl+Alt+V is already used for clipboard capture.", field.Error);
        Assert.Empty(_registrar.Calls);
        Assert.Empty(_applied);
    }

    [Fact]
    public void A_shortcut_taken_by_another_app_keeps_the_old_one_and_says_why()
    {
        var field = Quick(Create());
        _registrar.Refuse = "Ctrl+Shift+K is already in use by another app.";
        field.StartRecording();

        field.OnKeyDown(true, false, true, false, "K");

        Assert.Equal("Ctrl+Alt+Space", field.Text);
        Assert.Equal("Ctrl+Shift+K is already in use by another app. Kept Ctrl+Alt+Space.", field.Error);
        Assert.Empty(_applied);
        _timers.FireDue();
        Assert.Empty(_saved);
    }

    [Fact]
    public void When_the_old_shortcut_cannot_be_restored_the_error_says_it_is_off()
    {
        var field = Quick(Create());
        _registrar.Refuse = "Ctrl+Shift+K is already in use by another app.";
        _registrar.Old = OldShortcut.Lost;
        field.StartRecording();

        field.OnKeyDown(true, false, true, false, "K");

        Assert.Equal("Ctrl+Shift+K is already in use by another app. The old shortcut couldn't be restored; it's off.",
            field.Error);
    }

    [Theory]
    [InlineData(false, false, true, false, "A")]      // Shift+A would block typing a capital A
    [InlineData(false, false, true, false, "Return")] // Shift+Enter
    [InlineData(true, false, false, false, "C")]      // Ctrl+C
    [InlineData(true, false, false, false, "V")]
    [InlineData(false, true, false, false, "F4")]     // Alt+F4
    [InlineData(false, true, false, false, "Space")]  // window menu
    [InlineData(false, false, false, true, "L")]      // Win+L
    [InlineData(true, true, false, false, "Delete")]
    public void Typing_and_system_combos_are_refused(bool ctrl, bool alt, bool shift, bool win, string key)
    {
        var field = Quick(Create());
        field.StartRecording();

        field.OnKeyDown(ctrl, alt, shift, win, key);

        Assert.Equal("Ctrl+Alt+Space", field.Text);
        Assert.NotNull(field.Error);
        Assert.Empty(_registrar.Calls);
    }

    [Theory]
    [InlineData(false, false, true, false, "F9", "Shift+F9")]
    [InlineData(false, false, false, true, "K", "Win+K")]
    [InlineData(false, false, true, true, "Q", "Shift+Win+Q")]
    public void Shift_with_an_f_key_and_win_combos_are_allowed(bool ctrl, bool alt, bool shift, bool win, string key, string text)
    {
        var field = Quick(Create());
        field.StartRecording();

        field.OnKeyDown(ctrl, alt, shift, win, key);

        Assert.Null(field.Error);
        Assert.Equal(text, field.Text);
    }

    [Fact]
    public void Ctrl_alt_with_a_letter_saves_with_an_altgr_warning()
    {
        var field = Quick(Create());
        field.StartRecording();
        field.OnKeyDown(true, true, false, false, "E");

        Assert.Equal("Ctrl+Alt+E", field.Text);
        Assert.Null(field.Error);
        Assert.Contains("AltGr", field.Warning);

        field.StartRecording();
        field.OnKeyDown(true, true, false, false, "F7");
        Assert.Null(field.Warning);
    }

    [Fact]
    public void A_hand_edit_is_merged_and_unsaved_window_changes_win()
    {
        AppSettings? disk = null;
        var vm = new SettingsViewModel(new AppSettings(), "settings.json", _registrar, _saved.Add, _opened.Add, _timers,
            findModel: _ => Task.FromResult<string?>(null), readIfEdited: () => { var d = disk; disk = null; return d; });
        vm.Applied += _applied.Add;
        vm.OwnerName = "Alex Rivera";

        // Meanwhile the owner edits the file by hand: end of day, the meeting prompt, and (older) owner name.
        disk = new AppSettings { EndOfDayAt = "18:15", MeetingPrompt = false, OwnerName = "Old Name" };
        vm.Flush();

        var saved = Assert.Single(_saved);
        Assert.Equal("Alex Rivera", saved.OwnerName);
        Assert.Equal("18:15", saved.EndOfDayAt);
        Assert.False(saved.MeetingPrompt);
        Assert.Equal(new TimeOnly(18, 15), vm.EndOfDayTime);
        Assert.False(vm.AskAfterMeetings);
    }

    [Fact]
    public void Reload_updates_shortcut_fields_and_applies()
    {
        var vm = Create();

        vm.Reload(new AppSettings { ScreenCaptureHotkey = "Win+Shift+S" });

        Assert.Equal("Win+Shift+S", vm.Hotkeys[2].Text);
        Assert.Equal("Win+Shift+S", Assert.Single(_applied).ScreenCaptureHotkey);
        Assert.Empty(_registrar.Calls); // the app registers hand-edited shortcuts itself
    }

    [Fact]
    public void A_mail_pause_from_the_file_is_applied_and_kept_by_the_windows_next_save()
    {
        var vm = Create();
        var until = new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);

        vm.Reload(new AppSettings { ReadingPausedUntil = until }); // the tray paused reading while the window was open
        Assert.Equal(until, Assert.Single(_applied).ReadingPausedUntil);

        vm.OfferTriageOnFirstOpen = false;
        vm.Flush();
        Assert.Equal((until, false), (_saved[^1].ReadingPausedUntil, _saved[^1].OfferTriageOnFirstOpen));
    }

    [Fact]
    public void A_moved_main_window_is_kept_by_the_windows_next_save_and_applies_nothing()
    {
        var vm = Create();
        var place = new WindowPlace(1280, 900, 100, 80, true);

        vm.Reload(new AppSettings { MainWindow = place }); // the owner moved the main window while Settings was open
        Assert.Empty(_applied);

        vm.OfferTriageOnFirstOpen = false;
        vm.Flush();
        Assert.Equal((place, false), (_saved[^1].MainWindow, _saved[^1].OfferTriageOnFirstOpen));
    }

    [Fact]
    public void Switching_offer_done_on_reply_on_keeps_when_and_off_clears_it()
    {
        var vm = Create();
        var before = DateTimeOffset.UtcNow;

        vm.OfferDoneOnReply = true;
        vm.Flush();
        Assert.InRange(_saved[^1].OfferDoneOnReplySince!.Value, before, DateTimeOffset.UtcNow);
        // Core gets it only while the switch is on (waiting on others then ignores replies sent before it).
        Assert.Equal(_saved[^1].OfferDoneOnReplySince, CoreSettings.OptionsFor(_saved[^1]).OfferDoneOnReplySince);

        vm.OfferDoneOnReply = false;
        vm.Flush();
        Assert.Null(_saved[^1].OfferDoneOnReplySince);
        Assert.Null(CoreSettings.OptionsFor(_saved[^1] with { OfferDoneOnReplySince = before }).OfferDoneOnReplySince);
    }

    [Fact]
    public void Read_older_mail_is_off_while_reading_is_paused_and_back_on_after_resume()
    {
        var until = new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);
        var vm = Create(new AppSettings { ReadingPausedUntil = until },
            readOlderMail: (_, _, _) => Task.FromResult(new TaskApp.Pipeline.ReadBackResult(0, TaskApp.Pipeline.ReadBackEnd.Done, null)));
        Assert.False(vm.ReadOlder.ReadNow.CanExecute(null)); // paused when the window opens

        vm.Reload(new AppSettings());
        Assert.True(vm.ReadOlder.ReadNow.CanExecute(null));
        vm.Reload(new AppSettings { ReadingPausedUntil = until });
        Assert.False(vm.ReadOlder.ReadNow.CanExecute(null));
    }

    [Fact]
    public void Reload_with_the_same_lists_is_not_a_change()
    {
        var vm = Create(new AppSettings { OwnerAliases = ["Lex"], OwnerAddresses = ["alex.rivera@example.test"] });
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.Reload(new AppSettings { OwnerAliases = ["Lex"], OwnerAddresses = ["alex.rivera@example.test"] });

        Assert.Empty(_applied);
        Assert.Empty(raised);
    }

    [Fact]
    public void Reload_raises_only_what_changed()
    {
        var vm = Create();
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.Reload(new AppSettings { EndOfDayAt = "18:00" });

        Assert.Equal([nameof(vm.EndOfDayTime), nameof(vm.EndOfDayError), nameof(vm.GeneralHasProblem)], raised);
        Assert.Equal(new TimeOnly(18, 0), vm.EndOfDayTime);
    }

    [Fact]
    public void Reload_leaves_text_being_typed_in_a_chip_box_alone_and_replaces_its_chips()
    {
        var vm = Create(new AppSettings { OwnerAliases = ["Lex"] });
        vm.OtherNames.Draft = "Riv";

        vm.Reload(new AppSettings { OwnerAliases = ["Ari"], EndOfDayAt = "18:00" });

        Assert.Equal("Riv", vm.OtherNames.Draft); // what is being typed stays
        Assert.Equal(["Ari"], vm.OtherNames.Values); // the file's names
        Assert.Equal(new TimeOnly(18, 0), vm.EndOfDayTime);
        Assert.Equal(["Ari"], vm.Current.OwnerAliases);
    }

    [Fact]
    public void A_chip_changed_in_the_window_beats_a_reload()
    {
        var vm = Create(new AppSettings { OwnerAliases = ["Lex"] });
        vm.OtherNames.Draft = "Rivers,";

        vm.Reload(new AppSettings { OwnerAliases = ["Ari"] });

        Assert.Equal(["Lex", "Rivers"], vm.OtherNames.Values);
        Assert.Equal(["Lex", "Rivers"], vm.Current.OwnerAliases);
    }

    [Fact]
    public void A_name_box_left_unchanged_after_a_skipped_reload_shows_the_file_value()
    {
        var vm = Create(new AppSettings { OwnerName = "Alex" });
        vm.SetEditing(nameof(vm.OwnerName), true);
        vm.Reload(new AppSettings { OwnerName = "Alex Rivera" });

        vm.OwnerName = "Alex"; // Enter on unchanged text commits the old value
        vm.SetEditing(nameof(vm.OwnerName), false);

        Assert.Equal("Alex Rivera", vm.OwnerName);
    }

    [Fact]
    public void When_the_old_shortcut_was_never_registered_the_error_only_names_the_new_one()
    {
        var field = Quick(Create());
        _registrar.Refuse = "Ctrl+Shift+K is already in use by another app.";
        _registrar.Old = OldShortcut.NotHeld;
        field.StartRecording();

        field.OnKeyDown(true, false, true, false, "K");

        Assert.Equal("Ctrl+Shift+K is already in use by another app.", field.Error);
    }

    [Fact]
    public void Shipped_default_shortcuts_show_no_altgr_warning()
    {
        var vm = Create();

        Assert.All(vm.Hotkeys, h => Assert.Null(h.Warning)); // Ctrl+Alt+Space, Ctrl+Alt+V, Win+Shift+A

        vm.Hotkeys[1].StartRecording();
        vm.Hotkeys[1].OnKeyDown(true, true, false, false, "B");
        Assert.NotNull(vm.Hotkeys[1].Warning); // picked by the owner
        vm.Hotkeys[1].StartRecording();
        vm.Hotkeys[1].OnKeyDown(true, true, false, false, "V");
        Assert.Null(vm.Hotkeys[1].Warning); // back to the default
    }

    [Theory]
    [InlineData("Ctrl+Alt+K", true)]
    [InlineData("Ctrl+Alt+Space", false)]
    [InlineData("Ctrl+Alt+V", true)] // not quick capture's default
    [InlineData("Win+Shift+A", false)]
    public void A_loaded_ctrl_alt_letter_shortcut_shows_the_altgr_warning(string hotkey, bool warns)
    {
        var field = Quick(Create(new AppSettings { QuickCaptureHotkey = hotkey, ClipboardCaptureHotkey = "" }));

        Assert.Equal(warns, field.Warning is not null);
    }

    [Fact]
    public void A_broken_file_is_said_once_the_save_error_adds_only_what_happens_to_changes()
    {
        var vm = Create();
        vm.SetLoadProblem("settings.json has a mistake on line 3. Using defaults.");
        _saveFails = new SettingsFileBrokenException("settings.json has a mistake on line 3. Task won't save over it.");
        vm.OwnerName = "Alex";

        _timers.FireDue();

        Assert.Equal("Changes here work until Task closes.", vm.SaveError);
    }

    [Fact]
    public void A_settings_file_that_does_not_parse_is_not_saved_over_and_the_window_says_why()
    {
        var vm = Create();
        _saveFails = new SettingsFileBrokenException("settings.json has a mistake, so Task didn't save over it.");
        vm.OwnerName = "Alex";

        _timers.FireDue();

        Assert.Equal("settings.json has a mistake, so Task didn't save over it.", vm.SaveError);
        Assert.Empty(_saved);
    }

    [Fact]
    public void A_shortcut_the_app_could_not_register_shows_its_reason_when_the_window_opens()
    {
        _registrar.Problems[HotkeySlot.QuickCapture] = HotkeyGesture.ProblemWithSaved("Shift+A")!;

        var field = Quick(Create(new AppSettings { QuickCaptureHotkey = "Shift+A" }));

        Assert.Equal("Shift+A can't be a shortcut. Add Ctrl, Alt or Win (Shift alone would block typing).", field.Error);
    }

    [Fact]
    public void A_hand_edited_shortcut_the_app_refuses_shows_its_reason_after_reload()
    {
        var vm = Create();
        vm.Applied += s => _registrar.Problems[HotkeySlot.ScreenCapture] = HotkeyGesture.ProblemWithSaved(s.ScreenCaptureHotkey)!;

        vm.Reload(new AppSettings { ScreenCaptureHotkey = "Shift+A" });

        Assert.Equal("Shift+A", vm.Hotkeys[2].Text);
        Assert.StartsWith("Shift+A can't be a shortcut.", vm.Hotkeys[2].Error);
        Assert.Null(vm.Hotkeys[0].Error);
    }

    [Fact]
    public void Cancelling_the_recording_shows_again_why_the_shortcut_does_not_work()
    {
        const string taken = "Ctrl+Alt+Space is already in use by another app.";
        _registrar.Problems[HotkeySlot.QuickCapture] = taken;
        var field = Quick(Create());

        field.StartRecording();
        Assert.Null(field.Error);
        field.OnKeyDown(false, false, false, false, "Escape");
        Assert.Equal(taken, field.Error);

        field.StartRecording();
        field.CancelRecording(); // the field lost the focus
        Assert.Equal(taken, field.Error);
    }

    [Fact]
    public void Leaving_a_field_that_is_not_recording_keeps_its_error()
    {
        var field = Quick(Create());
        field.StartRecording();
        field.OnKeyDown(true, true, false, false, "Escape"); // can't be a shortcut
        var error = field.Error;
        Assert.NotNull(error);

        field.CancelRecording();

        Assert.Equal(error, field.Error);
    }

    [Fact]
    public void Pressing_an_unregistered_saved_shortcut_again_retries_it()
    {
        _registrar.Problems[HotkeySlot.QuickCapture] = "Ctrl+Alt+Space is already in use by another app.";
        var vm = Create();
        var field = Quick(vm);

        field.StartRecording();
        field.OnKeyDown(true, true, false, false, "Space");

        Assert.Equal([(HotkeySlot.QuickCapture, "Ctrl+Alt+Space")], _registrar.Calls);
        Assert.Null(field.Error);
        Assert.Empty(_applied); // same text: nothing to save
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("Ctrl+Alt+Space", null)]
    [InlineData("Shift+F7", null)]
    [InlineData("Shift+A", "Shift+A can't be a shortcut. Add Ctrl, Alt or Win (Shift alone would block typing).")]
    [InlineData("Ctrl+C", "Ctrl+C can't be a shortcut. That combo belongs to Windows or editing. Try another.")]
    [InlineData("Hyper+Q", "Hyper+Q isn't a shortcut Task understands.")]
    public void Saved_shortcuts_are_checked_before_registering(string text, string? problem) =>
        Assert.Equal(problem, HotkeyGesture.ProblemWithSaved(text));

    [Fact]
    public void The_end_of_day_drop_down_offers_every_15_minutes_in_the_PC_format()
    {
        var vm = Create(new AppSettings { EndOfDayAt = "18:00" });
        // The PC's format by default; a test fixes it.
        var us = new SettingsViewModel(new AppSettings(), "s.json", _registrar, _saved.Add, _opened.Add, _timers,
            findModel: _ => Task.FromResult<string?>(null)) { Culture = new System.Globalization.CultureInfo("en-US") };
        var expected530 = new TimeOnly(17, 30).ToString("t", us.Culture);

        Assert.Equal(96, vm.EndOfDayChoices.Count);
        Assert.Equal(new TimeOnly(0, 0), vm.EndOfDayChoices[0].Time);
        Assert.Equal(new TimeOnly(23, 45), vm.EndOfDayChoices[^1].Time);
        // Linux ICU puts U+202F (narrow no-break space) before AM/PM while Windows uses an ASCII space.
        Assert.Equal("5:30 PM", expected530.Replace('\u202F', ' '));
        Assert.Contains(us.EndOfDayChoices, c => c.Time == new TimeOnly(17, 30) && c.Text == expected530);
        Assert.Equal(expected530, us.EndOfDayChoices.Single(c => c.Time == new TimeOnly(17, 30)).ToString()); // the item's name for a screen reader
        Assert.Equal(new TimeOnly(18, 0), vm.EndOfDayTime);
    }

    [Fact]
    public void Picking_a_time_applies_and_saves_it_in_24_hour_form()
    {
        var vm = Create(new AppSettings { EndOfDayAt = "18:00" });
        Assert.Equal(96, vm.EndOfDayChoices.Count); // the window has shown the list
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.EndOfDayTime = new TimeOnly(9, 5);
        vm.EndOfDayTime = new TimeOnly(9, 5); // the same again changes nothing

        Assert.Equal("09:05", Assert.Single(_applied).EndOfDayAt);
        Assert.Contains(nameof(vm.EndOfDayChoices), raised); // 09:05 isn't a step, so it's listed
        Assert.Contains(vm.EndOfDayChoices, c => c.Time == new TimeOnly(9, 5));
        _timers.FireDue();
        Assert.Equal("09:05", Assert.Single(_saved).EndOfDayAt);
    }

    [Fact]
    public void A_time_between_two_steps_from_a_hand_edit_is_listed_and_selected()
    {
        var vm = Create(new AppSettings { EndOfDayAt = "17:35" });

        Assert.Equal(97, vm.EndOfDayChoices.Count);
        Assert.Equal(new TimeOnly(17, 35), vm.EndOfDayTime);
        Assert.Equal(new TimeOnly(17, 35), vm.EndOfDayChoices.Single(c => c.Time.Minute == 35).Time);
        Assert.Null(vm.EndOfDayError);
    }

    [Fact]
    public void Picking_a_step_drops_the_odd_time_from_the_list()
    {
        var vm = Create(new AppSettings { EndOfDayAt = "17:20" });
        Assert.Equal(97, vm.EndOfDayChoices.Count); // the window has shown the list

        vm.EndOfDayTime = new TimeOnly(17, 45);

        Assert.Equal(new TimeOnly(17, 45), vm.EndOfDayTime);
        Assert.Equal(96, vm.EndOfDayChoices.Count);
        Assert.DoesNotContain(vm.EndOfDayChoices, c => c.Time == new TimeOnly(17, 20));
    }

    [Theory]
    [InlineData("25:00")]
    [InlineData("5pm")]
    [InlineData("")]
    public void A_saved_time_that_is_not_a_time_shows_a_message_and_uses_17_30_until_one_is_picked(string stored)
    {
        var vm = Create(new AppSettings { EndOfDayAt = stored });

        Assert.NotNull(vm.EndOfDayError);
        Assert.True(vm.GeneralHasProblem);
        Assert.Equal(new TimeOnly(17, 30), vm.EndOfDayTime);
        Assert.Empty(_applied);

        vm.EndOfDayTime = new TimeOnly(17, 30); // picking the same time still replaces the bad text
        Assert.Equal("17:30", vm.Current.EndOfDayAt);
        Assert.Null(vm.EndOfDayError);
        Assert.False(vm.GeneralHasProblem);
    }

    [Fact]
    public void The_end_of_day_switch_applies_and_saves_and_the_time_is_kept()
    {
        var vm = Create(new AppSettings { EndOfDayAt = "18:00" });
        Assert.True(vm.EndOfDayEnabled);

        vm.EndOfDayEnabled = false;

        Assert.False(Assert.Single(_applied).EndOfDayEnabled);
        Assert.Equal("18:00", vm.Current.EndOfDayAt);
        _timers.FireDue();
        Assert.False(Assert.Single(_saved).EndOfDayEnabled);
    }

    [Fact]
    public void Workdays_start_as_Monday_to_Friday_and_each_toggle_applies_in_week_order()
    {
        var vm = Create();
        Assert.Equal(["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"], vm.Workdays.Select(d => d.Name));
        Assert.Equal([true, true, true, true, true, false, false], vm.Workdays.Select(d => d.IsOn));
        Assert.Null(vm.WorkdaysNote);

        vm.Workdays[6].IsOn = true; // Sunday
        vm.Workdays[2].IsOn = false; // Wednesday

        Assert.Equal(["Mon", "Tue", "Thu", "Fri", "Sun"], vm.Current.Workdays);
        Assert.Equal(2, _applied.Count);
        _timers.FireDue();
        Assert.Equal(["Mon", "Tue", "Thu", "Fri", "Sun"], Assert.Single(_saved).Workdays);
    }

    [Fact]
    public void With_no_workday_on_a_note_says_nothing_will_be_offered()
    {
        var vm = Create(new AppSettings { Workdays = ["Mon"] });
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.Workdays[0].IsOn = false;

        Assert.Equal(SettingsViewModel.NoWorkdaysText, vm.WorkdaysNote);
        Assert.Contains(nameof(vm.WorkdaysNote), raised);
        vm.Workdays[0].IsOn = true;
        Assert.Null(vm.WorkdaysNote);
    }

    [Fact]
    public void An_old_settings_file_without_the_new_fields_loads_with_the_end_of_day_on_and_Monday_to_Friday()
    {
        var path = Path.Combine(Path.GetTempPath(), "task-tests-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{ \"EndOfDayAt\": \"16:45\", \"MeetingPrompt\": false }");
            var loaded = new SettingsStore(path).Load();

            Assert.Null(loaded.Problem);
            Assert.True(loaded.Settings.EndOfDayEnabled);
            Assert.Equal(["Mon", "Tue", "Wed", "Thu", "Fri"], loaded.Settings.Workdays);
            Assert.Equal("16:45", loaded.Settings.EndOfDayAt);
            var vm = Create(loaded.Settings);
            Assert.True(vm.EndOfDayEnabled);
            Assert.Equal(new TimeOnly(16, 45), vm.EndOfDayTime);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void The_new_settings_survive_a_save_and_load()
    {
        var path = Path.Combine(Path.GetTempPath(), "task-tests-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var store = new SettingsStore(path);
            store.Save(new AppSettings { EndOfDayEnabled = false, Workdays = ["Tue", "Sat"] });
            var loaded = store.Load().Settings;

            Assert.False(loaded.EndOfDayEnabled);
            Assert.Equal(["Tue", "Sat"], loaded.Workdays);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void A_hand_edit_of_the_switch_and_the_days_reaches_the_window_unless_it_changed_them_too()
    {
        var vm = Create();
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.Reload(new AppSettings { EndOfDayEnabled = false, Workdays = ["saturday", "Sun"] });

        Assert.False(vm.EndOfDayEnabled);
        Assert.Equal([false, false, false, false, false, true, true], vm.Workdays.Select(d => d.IsOn));
        Assert.Contains(nameof(vm.EndOfDayEnabled), raised);
        Assert.Contains(nameof(vm.WorkdaysNote), raised);

        vm.Workdays[0].IsOn = true; // Monday, now unsaved
        vm.Reload(new AppSettings { EndOfDayEnabled = false, Workdays = ["Tue"] });
        Assert.Equal(["Mon", "Sat", "Sun"], vm.Current.Workdays);
    }

    [Fact]
    public void Mail_reading_row_shows_when_the_pause_ends_and_resume_calls_back()
    {
        var resumed = 0;
        var vm = new SettingsViewModel(new AppSettings(), "s.json", _registrar, _saved.Add, _opened.Add, _timers,
            findModel: _ => Task.FromResult<string?>(null), resumeReading: () => resumed++) { Culture = System.Globalization.CultureInfo.InvariantCulture };
        Assert.False(vm.IsReadingPaused);
        Assert.Equal(SettingsViewModel.NotPausedText, vm.PauseText);

        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        var until = _timers.GetUtcNow().AddHours(2);
        vm.Reload(new AppSettings { ReadingPausedUntil = until });

        Assert.True(vm.IsReadingPaused);
        Assert.Contains(nameof(vm.IsReadingPaused), raised);
        Assert.StartsWith("Mail reading is paused until ", vm.PauseText);
        Assert.EndsWith(".", vm.PauseText);
        vm.ResumeReading.Execute(null);
        Assert.Equal(1, resumed);

        vm.Reload(new AppSettings { ReadingPausedUntil = DateTimeOffset.MaxValue });
        Assert.Equal("Mail reading is paused until you resume it.", vm.PauseText);
        vm.Reload(new AppSettings());
        Assert.False(vm.IsReadingPaused);
        Assert.Equal(SettingsViewModel.NotPausedText, vm.PauseText);
    }

    [Fact]
    public void Each_shortcut_says_what_it_does()
    {
        var vm = Create();
        Assert.Equal(["Opens the add box", "Opens the add box with what you copied", "Select part of the screen to make a task"],
            vm.Hotkeys.Select(h => h.Hint));
    }

    [Fact]
    public void Reset_brings_back_a_shortcut_that_Backspace_turned_off_and_a_changed_one()
    {
        var vm = Create();
        var field = Quick(vm);
        Assert.False(field.CanReset);

        field.StartRecording();
        field.OnKeyDown(false, false, false, false, "Back");
        Assert.Equal("", field.Text);
        Assert.True(field.CanReset);
        Assert.Equal("Reset quick capture to Ctrl+Alt+Space", field.ResetName);

        field.Reset.Execute(null);

        Assert.Equal("Ctrl+Alt+Space", field.Text);
        Assert.False(field.CanReset);
        Assert.Null(field.Error);
        Assert.Equal((HotkeySlot.QuickCapture, "Ctrl+Alt+Space"), _registrar.Calls[^1]);
        Assert.Equal("Ctrl+Alt+Space", vm.Current.QuickCaptureHotkey);

        field.StartRecording();
        field.OnKeyDown(ctrl: true, alt: false, shift: true, win: false, "K");
        Assert.Equal("Ctrl+Shift+K", field.Text);
        Assert.True(field.CanReset);
        field.Reset.Execute(null);
        Assert.Equal("Ctrl+Alt+Space", field.Text);
    }

    [Fact]
    public void Reset_that_clashes_with_another_shortcut_says_so_and_changes_nothing()
    {
        var vm = Create(new AppSettings { QuickCaptureHotkey = "Ctrl+Alt+K", ClipboardCaptureHotkey = "Ctrl+Alt+Space" });
        var field = Quick(vm);

        field.Reset.Execute(null);

        Assert.Equal("Ctrl+Alt+K", field.Text);
        Assert.Equal("Ctrl+Alt+Space is already used for clipboard capture.", field.Error);
    }

    [Fact]
    public void Ritual_time_parser_matches_the_settings_format()
    {
        Assert.True(RitualSettings.TryParseTime("7:45", out var t));
        Assert.Equal(new TimeOnly(7, 45), t);
        Assert.False(RitualSettings.TryParseTime("7:5", out _));
        Assert.False(RitualSettings.TryParseTime(null, out _));
    }

    [Fact]
    public void Triage_toggle_applies()
    {
        var vm = Create();

        vm.OfferTriageOnFirstOpen = false;

        Assert.False(Assert.Single(_applied).OfferTriageOnFirstOpen);
    }

    [Fact]
    public void Meeting_prompt_toggle_applies()
    {
        var vm = Create();

        vm.AskAfterMeetings = false;

        Assert.False(Assert.Single(_applied).MeetingPrompt);
    }

    [Fact]
    public void One_bad_address_is_left_out_and_the_others_still_save()
    {
        var vm = Create();

        vm.OwnAddresses.Draft = "alex.rivera@example.test, alex, ar@example.test;";

        Assert.Equal(["alex.rivera@example.test", "ar@example.test"], vm.Current.OwnerAddresses);
        Assert.Equal("Not a mail address: alex", vm.OwnAddresses.Problem);
        Assert.True(vm.YouHasProblem);
        Assert.Equal(["alex.rivera@example.test", "alex", "ar@example.test"], vm.OwnAddresses.Chips.Select(c => c.Text));
    }

    [Fact]
    public void Removing_the_bad_chip_clears_the_problem()
    {
        var vm = Create();
        vm.OwnAddresses.Draft = "alex, a@example.test,";

        vm.OwnAddresses.Remove(vm.OwnAddresses.Chips.First(c => !c.IsValid));

        Assert.Null(vm.OwnAddresses.Problem);
        Assert.False(vm.YouHasProblem);
        Assert.Equal(["a@example.test"], vm.Current.OwnerAddresses);
    }

    [Fact]
    public void A_bad_address_from_a_hand_edited_file_leaves_the_saved_list_when_its_chip_is_removed()
    {
        var vm = Create(new AppSettings { OwnerAddresses = ["alex.rivera@example.test", "alex"] });
        Assert.True(vm.YouHasProblem);
        Assert.Equal(["alex.rivera@example.test", "alex"], vm.Current.OwnerAddresses); // nothing changed yet

        vm.OwnAddresses.Remove(vm.OwnAddresses.Chips.Single(c => !c.IsValid));

        Assert.Equal(["alex.rivera@example.test"], vm.Current.OwnerAddresses);
        Assert.False(vm.YouHasProblem);
        Assert.False(vm.HoldCloseForAddress());
    }

    [Fact]
    public void Closing_with_a_bad_address_from_the_file_saves_the_list_without_it_before_Esc_clears_the_box()
    {
        var vm = Create(new AppSettings { OwnerAddresses = ["alex.rivera@example.test", "alex"] });

        Assert.True(vm.HoldCloseForAddress());
        Assert.Equal(["alex.rivera@example.test"], vm.Current.OwnerAddresses);

        vm.OwnAddresses.RestoreDraft(); // Esc clears the box
        Assert.Equal(["alex.rivera@example.test"], vm.Current.OwnerAddresses);
        Assert.False(vm.HoldCloseForAddress());
    }

    [Fact]
    public void A_pasted_header_with_a_quoted_comma_is_one_address()
    {
        var vm = Create();

        vm.OwnAddresses.Draft = "\"Rivera, Alex\" <alex.rivera@example.test>,";

        Assert.Equal(["alex.rivera@example.test"], vm.Current.OwnerAddresses);
        Assert.Null(vm.OwnAddresses.Problem);
    }

    [Fact]
    public void Esc_after_Backspace_leaves_the_saved_address_in_place()
    {
        var vm = Create(new AppSettings { OwnerAddresses = ["a@example.test", "b@example.test"] });

        vm.OwnAddresses.RemoveLast();
        vm.OwnAddresses.RestoreDraft();

        Assert.Equal(["a@example.test", "b@example.test"], vm.Current.OwnerAddresses);
    }

    [Theory]
    [InlineData("Alex Rivera <alex.rivera@example.test>", "alex.rivera@example.test")]
    [InlineData("<a@example.test>", "a@example.test")]
    [InlineData("a@example.test", "a@example.test")]
    [InlineData("Alex >broken", "Alex >broken")]
    public void A_pasted_address_with_a_display_name_is_the_part_in_angle_brackets(string pasted, string expected)
    {
        var vm = Create();

        vm.OwnAddresses.Draft = pasted + ",";

        Assert.Equal(expected, vm.OwnAddresses.Chips.Single().Text);
    }

    [Fact]
    public void An_empty_address_list_says_the_rule_is_off()
    {
        var vm = Create();
        Assert.Equal("Add your address to skip CC-only mail and to track what you ask others.", vm.NoAddressNote);

        vm.OwnAddresses.Draft = "a@example.test,";
        Assert.Null(vm.NoAddressNote);

        vm.OwnAddresses.Remove(vm.OwnAddresses.Chips[0]);
        Assert.Equal(SettingsViewModel.NoAddressText, vm.NoAddressNote);
        Assert.Empty(vm.Current.OwnerAddresses);
    }

    [Fact]
    public void Owner_name_and_aliases_feed_the_rule_filter()
    {
        var vm = Create();
        vm.OwnerName = "  Alex Rivera ";
        vm.OtherNames.Draft = "AR, Lex, alex,";
        vm.OwnAddresses.Draft = "alex.rivera@example.test,";

        var options = OwnerPreFilter.OptionsFor(vm.Current);

        Assert.Equal("Alex Rivera", vm.Current.OwnerName);
        Assert.Equal(["AR", "Lex", "alex"], vm.Current.OwnerAliases); // saved as typed: the model still gets "AR"
        Assert.Equal(["Alex Rivera", "Alex", "Lex"], options.OwnerNames); // "AR" is too short to match safely
        Assert.Equal(["alex.rivera@example.test"], options.OwnerAddresses);
    }

    [Fact]
    public void A_short_name_chip_is_kept_with_a_note_and_a_long_one_has_none()
    {
        var vm = Create();

        vm.OtherNames.Draft = "AR, Lex,";

        var shortChip = vm.OtherNames.Chips[0];
        Assert.True(shortChip.IsValid);
        Assert.Equal("Too short to spot in mail; Task's model still knows it.", shortChip.Note);
        Assert.Null(vm.OtherNames.Chips[1].Note);
        Assert.Equal("AR: Too short to spot in mail; Task's model still knows it.", vm.OtherNames.Notes);
        Assert.Equal(["AR", "Lex"], vm.Current.OwnerAliases);
    }

    [Fact]
    public void Esc_in_the_name_box_puts_back_the_saved_name_only_when_the_box_differs()
    {
        var vm = Create(new AppSettings { OwnerName = "Alex" });

        Assert.Null(vm.RestoreOwnerName("Alex"));
        Assert.Null(vm.RestoreOwnerName(" Alex "));
        Assert.Equal("Alex", vm.RestoreOwnerName("Alexa"));
    }

    [Fact]
    public void Esc_in_a_chip_box_clears_the_typed_text_once_then_there_is_nothing_to_undo()
    {
        var vm = Create();
        vm.OwnAddresses.Draft = "half-typed";

        Assert.True(vm.OwnAddresses.RestoreDraft());
        Assert.Equal("", vm.OwnAddresses.Draft);
        Assert.False(vm.OwnAddresses.RestoreDraft());
        Assert.Empty(vm.OwnAddresses.Chips);
    }

    [Fact]
    public void Closing_with_a_bad_address_puts_it_back_in_its_box_once_then_lets_go()
    {
        var vm = Create();
        vm.SelectedTab = SettingsTab.General;
        vm.OwnAddresses.Draft = "a@example.test, not-an-address,";

        Assert.True(vm.HoldCloseForAddress());
        Assert.Equal(SettingsTab.You, vm.SelectedTab);
        Assert.Equal("not-an-address", vm.OwnAddresses.Draft);
        Assert.Equal(SettingsViewModel.FixAddressFirstText, vm.OwnAddresses.Problem);
        Assert.Equal(["a@example.test"], vm.Current.OwnerAddresses);

        Assert.False(vm.HoldCloseForAddress()); // the second close goes ahead
        Assert.Equal(["a@example.test"], vm.Current.OwnerAddresses);
    }

    [Fact]
    public void Closing_with_a_good_address_still_being_typed_keeps_it()
    {
        var vm = Create();
        vm.OwnAddresses.Draft = "a@example.test";

        Assert.False(vm.HoldCloseForAddress());
        Assert.Equal(["a@example.test"], vm.Current.OwnerAddresses);
    }

    [Fact]
    public void Quitting_keeps_what_was_typed_and_a_bad_address_does_not_hold_it_up()
    {
        var vm = Create();
        vm.OwnAddresses.Draft = "a@example.test";
        vm.OtherNames.Draft = "Lex";
        Assert.False(vm.HoldCloseForAddress(quitting: true));
        Assert.Equal(["a@example.test"], vm.Current.OwnerAddresses);
        Assert.Equal(["Lex"], vm.OtherNames.Values);

        vm.OwnAddresses.Draft = "jane_d";
        Assert.False(vm.HoldCloseForAddress(quitting: true));
        Assert.Equal(["a@example.test"], vm.Current.OwnerAddresses);
    }

    [Fact]
    public async Task Use_my_Outlook_address_adds_a_chip_and_says_why_when_it_cant()
    {
        string? found = "alex.rivera@example.test";
        var vm = Create(findOutlookAddress: _ => Task.FromResult<string?>(found));
        Assert.True(vm.CanUseOutlookAddress);

        await ((AsyncCommand)vm.UseOutlookAddress).ExecuteAsync();
        Assert.Equal(["alex.rivera@example.test"], vm.OwnAddresses.Values);
        Assert.Null(vm.OutlookAddressNote);

        await ((AsyncCommand)vm.UseOutlookAddress).ExecuteAsync();
        Assert.Equal("That address is in the list already.", vm.OutlookAddressNote);

        found = null;
        await ((AsyncCommand)vm.UseOutlookAddress).ExecuteAsync();
        Assert.Equal("Couldn't read your address from Outlook. Type it instead.", vm.OutlookAddressNote);
        Assert.False(Create().CanUseOutlookAddress);
    }

    [Fact]
    public void Short_first_names_and_aliases_are_left_out_of_the_rule_filter()
    {
        var options = OwnerPreFilter.OptionsFor(new AppSettings { OwnerName = "Al Rivera", OwnerAliases = ["A", "AR", "Ari"] });

        Assert.Equal(["Al Rivera", "Ari"], options.OwnerNames);
    }

    [Theory]
    [InlineData("Al", true)]
    [InlineData(" AR ", true)]
    [InlineData("Lex", false)]
    [InlineData("Ari", false)]
    public void A_name_under_three_characters_is_too_short_for_the_CC_rule(string name, bool tooShort)
    {
        Assert.Equal(tooShort, OwnerPreFilter.IsTooShort(name));
    }

    [Fact]
    public void Owner_filter_update_applies_to_the_next_message()
    {
        var filter = new OwnerPreFilter(new AppSettings());
        var mail = new SourceMessage("m1", SourceKind.Email, "Sam Lee", "sam@example.test",
            ["team@example.test"], ["alex.rivera@example.test"], "Budget", "FYI the budget is attached.",
            DateTimeOffset.Parse("2025-12-10T09:00:00Z"), "c1");
        Assert.True(filter.Evaluate(mail).Keep);

        filter.Update(new AppSettings { OwnerAddresses = ["alex.rivera@example.test"] });

        Assert.False(filter.Evaluate(mail).Keep);
    }

    [Fact]
    public void Many_changes_in_a_row_save_once()
    {
        var vm = Create();
        vm.OwnerName = "A";
        vm.OwnerName = "Al";
        vm.OwnerName = "Alex";

        _timers.FireDue();

        Assert.Equal("Alex", Assert.Single(_saved).OwnerName);
        Assert.Equal(3, _applied.Count);
    }

    [Fact]
    public void Flush_saves_pending_changes_now_and_only_once()
    {
        var vm = Create();
        vm.OfferTriageOnFirstOpen = false;

        vm.Flush();
        vm.Flush();
        _timers.FireDue();

        Assert.Single(_saved);
    }

    [Fact]
    public void A_failed_save_says_so_and_retries_on_the_next_flush()
    {
        var vm = Create();
        _saveFails = new IOException("disk full");
        vm.OwnerName = "Alex";

        vm.Flush();
        Assert.NotNull(vm.SaveError);
        Assert.Equal("Alex", vm.Current.OwnerName);

        _saveFails = null;
        vm.Flush();
        Assert.Null(vm.SaveError);
        Assert.Equal("Alex", Assert.Single(_saved).OwnerName);
    }

    [Fact]
    public async Task Model_status_shows_installed_or_not()
    {
        var missing = Create();
        Assert.Equal("Checking…", missing.ModelPath);
        await missing.LoadAsync();
        Assert.Equal("Not installed", missing.ModelStatus);
        Assert.False(missing.ModelInstalled);
        Assert.NotNull(missing.ModelPath);

        var installed = Create(findModel: _ => Task.FromResult<string?>("/models/model.gguf"));
        await installed.LoadAsync();
        Assert.Equal("Installed", installed.ModelStatus);
        Assert.Equal("/models/model.gguf", installed.ModelPath);
        Assert.EndsWith("GB", installed.ModelSize);
    }

    [Fact]
    public async Task Model_summary_gives_the_size_only_when_it_is_installed()
    {
        var vm = Create(findModel: _ => Task.FromResult<string?>("/models/model.gguf"));
        Assert.Equal("Checking…", vm.ModelSummary);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await vm.LoadAsync();

        Assert.Equal($"Installed · {vm.ModelSize}", vm.ModelSummary);
        Assert.Contains(nameof(SettingsViewModel.ModelSummary), changed);

        var missing = Create();
        await missing.LoadAsync();
        Assert.Equal("Not installed", missing.ModelSummary);

        var broken = Create(findModel: _ => throw new InvalidOperationException("boom"));
        await broken.LoadAsync();
        Assert.Equal("Couldn't check", broken.ModelSummary);
    }

    [Fact]
    public void A_failed_save_says_what_happened_without_a_file_name_and_clears_when_it_works()
    {
        var vm = Create();
        Assert.False(vm.HasSaveError);
        _saveFails = new IOException("disk full");
        vm.OwnerName = "Alex";

        vm.Flush();

        Assert.Equal(SettingsViewModel.SaveFailedText, vm.SaveError);
        Assert.DoesNotContain("settings.json", vm.SaveError);
        Assert.True(vm.HasSaveError);

        _saveFails = null;
        vm.Flush();
        Assert.False(vm.HasSaveError);
    }

    [Fact]
    public void The_saves_automatically_line_is_hidden_while_the_file_did_not_load_or_a_save_failed()
    {
        var vm = Create();
        Assert.True(vm.ShowAutoSaveNote);
        Assert.Null(vm.LoadProblem);

        _saveFails = new IOException("disk full");
        vm.OwnerName = "Alex";
        vm.Flush();
        Assert.False(vm.ShowAutoSaveNote);
        _saveFails = null;
        vm.Flush();
        Assert.True(vm.ShowAutoSaveNote);

        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        vm.SetLoadProblem("settings.json has a mistake on line 3. Using defaults.");
        Assert.Equal("settings.json has a mistake on line 3. Task won't save over it until it's fixed.", vm.LoadProblem);
        Assert.False(vm.ShowAutoSaveNote);
        Assert.Contains(nameof(SettingsViewModel.ShowAutoSaveNote), changed);
    }

    [Fact]
    public void The_data_section_shows_the_folder_not_the_settings_file_and_Open_log_opens_the_log()
    {
        var vm = Create();
        Assert.Equal(Path.Combine("data", "Task"), vm.DataFolder);
        Assert.Equal(Path.Combine("data", "Task", "logs", "app.log"), vm.LogPath);

        vm.OpenLog.Execute(null);
        Assert.Equal([Path.Combine("data", "Task", "logs")], _opened); // no file opener: the folder

        var files = new List<string>();
        Create(openFile: files.Add).OpenLog.Execute(null);
        Assert.Equal([Path.Combine("data", "Task", "logs", "app.log")], files);
    }

    [Fact]
    public void Dispose_stops_the_save_timer_and_flush_still_saves()
    {
        var vm = Create();
        vm.OwnerName = "Alex";

        vm.Flush();
        vm.Dispose();
        _timers.FireDue();

        Assert.False(_timers.AnyDue);
        Assert.Equal("Alex", Assert.Single(_saved).OwnerName);
    }

    [Fact]
    public void Open_folder_commands_open_the_data_and_model_folders()
    {
        var vm = Create();

        vm.OpenDataFolder.Execute(null);
        vm.OpenModelFolder.Execute(null);

        Assert.Equal([Path.Combine("data", "Task"), vm.ModelFolder], _opened);
    }

    [Fact]
    public void Settings_opens_on_General_and_the_index_follows_the_tab()
    {
        var vm = Create();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.Equal(SettingsTab.General, vm.SelectedTab);
        Assert.Equal(0, vm.SelectedTabIndex);

        vm.SelectedTab = SettingsTab.You;
        Assert.Equal(3, vm.SelectedTabIndex);
        Assert.Contains(nameof(SettingsViewModel.SelectedTabIndex), changed);

        vm.SelectedTabIndex = 1;
        Assert.Equal(SettingsTab.Categories, vm.SelectedTab);

        vm.SelectedTabIndex = 4; // the left nav rail's two-way binding
        Assert.Equal(SettingsTab.Mail, vm.SelectedTab);

        vm.SelectedTabIndex = 5;
        Assert.Equal(SettingsTab.ModelAndData, vm.SelectedTab);

        vm.SelectedTabIndex = 6;
        Assert.Equal(SettingsTab.UpdatesAndSetup, vm.SelectedTab);

        vm.SelectedTabIndex = -1; // nothing selected while the rail rebuilds: kept as it was
        vm.SelectedTabIndex = 9;
        Assert.Equal(SettingsTab.UpdatesAndSetup, vm.SelectedTab);
    }

    [Fact]
    public void A_tab_shows_a_problem_when_a_field_on_it_has_an_error()
    {
        var vm = Create();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.False(vm.GeneralHasProblem || vm.ShortcutsHasProblem || vm.YouHasProblem);

        vm.Reload(new AppSettings { EndOfDayAt = "25:99" }); // a hand edit

        vm.OwnAddresses.Draft = "not-an-address,";
        Assert.True(vm.GeneralHasProblem);
        Assert.True(vm.YouHasProblem);
        Assert.False(vm.ShortcutsHasProblem);
        Assert.Contains(nameof(SettingsViewModel.GeneralHasProblem), changed);
        Assert.Contains(nameof(SettingsViewModel.YouHasProblem), changed);

        vm.EndOfDayTime = new TimeOnly(18, 0);
        vm.OwnAddresses.Remove(vm.OwnAddresses.Chips[0]);
        Assert.False(vm.GeneralHasProblem);
        Assert.False(vm.YouHasProblem);
    }

    [Fact]
    public void A_refused_shortcut_marks_the_Shortcuts_tab_until_it_is_fixed()
    {
        _registrar.Refuse = "Another app has that.";
        var vm = Create();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Quick(vm).StartRecording();
        Quick(vm).OnKeyDown(ctrl: true, alt: false, shift: true, win: false, "K");
        Assert.True(vm.ShortcutsHasProblem);
        Assert.Contains(nameof(SettingsViewModel.ShortcutsHasProblem), changed);

        _registrar.Refuse = null;
        Quick(vm).StartRecording();
        Quick(vm).OnKeyDown(ctrl: true, alt: false, shift: true, win: false, "L");
        Assert.False(vm.ShortcutsHasProblem);
    }
    [Fact]
    public void The_reply_offer_switch_is_off_until_the_owner_turns_it_on_and_is_saved_and_applied()
    {
        var vm = Create();
        Assert.False(vm.OfferDoneOnReply);

        vm.OfferDoneOnReply = true;
        vm.Flush();

        Assert.True(_saved[^1].OfferDoneOnReply);
        Assert.True(_applied[^1].OfferDoneOnReply);
        Assert.Equal("Offer Done when I reply to a task", SettingsViewModel.OfferDoneOnReplyLabel);
        Assert.Equal("Reads only subjects, times and threads of your sent mail.", SettingsViewModel.OfferDoneOnReplyHelp);
    }

    [Fact]
    public void A_reply_offer_switch_changed_in_the_file_is_picked_up_and_not_undone_by_the_windows_next_save()
    {
        var vm = Create();
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.Reload(new AppSettings { OfferDoneOnReply = true });

        Assert.True(vm.OfferDoneOnReply);
        Assert.Contains(nameof(SettingsViewModel.OfferDoneOnReply), raised);
        vm.OfferTriageOnFirstOpen = false;
        vm.Flush();
        Assert.True(_saved[^1].OfferDoneOnReply);
    }

    // ---- "Track what I ask others" (docs/SENT-ITEMS.md, F7; Sent Items PR S9a) ----

    private SettingsViewModel Waiting(bool shown, params string[] addresses) =>
        Create(new AppSettings { OwnerAddresses = addresses }, showTrackWaiting: shown);

    [Fact]
    public void The_waiting_switch_is_released_and_can_still_be_hidden_by_the_caller()
    {
        Assert.True(WaitingSwitch.Released);
        Assert.True(WaitingSwitch.Shown);
        Assert.True(Create().ShowTrackWaiting);
        Assert.False(Waiting(false).ShowTrackWaiting);
    }

    [Fact]
    public void The_waiting_switch_cannot_go_on_without_an_address_and_says_why()
    {
        var vm = Waiting(true);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.TrackWaiting = true;
        vm.Flush();

        Assert.False(vm.TrackWaiting);
        Assert.Contains(nameof(SettingsViewModel.TrackWaiting), changed); // the checked switch is put back
        Assert.Equal(SettingsViewModel.TrackWaitingNeedsAddress, vm.TrackWaitingNote);
        Assert.Empty(_saved);
    }

    [Fact]
    public void Tracking_is_on_by_default_with_an_address_and_the_owner_can_turn_it_off_and_on()
    {
        var vm = Waiting(true, "alex@example.test");
        Assert.True(vm.TrackWaiting);
        Assert.Equal(SettingsViewModel.TrackWaitingHelp, vm.TrackWaitingNote);

        vm.TrackWaiting = false;
        vm.Flush();
        Assert.False(_saved[^1].TrackWaiting);

        vm.TrackWaiting = true;
        vm.Flush();
        Assert.True(_saved[^1].TrackWaiting);
    }

    [Fact]
    public void Removing_the_last_address_shows_the_switch_off_with_the_reason_but_keeps_the_stored_choice()
    {
        var vm = Waiting(true, "alex@example.test");

        vm.OwnAddresses.Remove(vm.OwnAddresses.Chips.Single());
        vm.Flush();

        Assert.False(vm.TrackWaiting);
        Assert.False(vm.CanTrackWaiting);
        Assert.Equal(SettingsViewModel.TrackWaitingNeedsAddress, vm.TrackWaitingNote);
        Assert.True(_saved[^1].TrackWaiting); // not the owner's choice: back on when an address is added

        vm.OwnAddresses.Add("alex@example.test");
        Assert.True(vm.TrackWaiting);
    }

    [Fact]
    public void Core_waits_on_others_only_with_the_switch_shown_set_and_an_address_and_keeps_it_for_the_session()
    {
        var on = new AppSettings { TrackWaiting = true, OwnerAddresses = ["alex@example.test"] };

        Assert.True(CoreSettings.OptionsFor(on).TrackWaiting);
        Assert.False(CoreSettings.OptionsFor(on, switchShown: false).TrackWaiting); // the switch is turned off in code: a hand edit does nothing
        Assert.False(CoreSettings.OptionsFor(on with { OwnerAddresses = [] }).TrackWaiting); // no address: nothing is read as "not yours"
        Assert.False(CoreSettings.OptionsFor(on with { TrackWaiting = false }).TrackWaiting);
        Assert.True(CoreSettings.OptionsFor(new AppSettings { OwnerAddresses = ["alex@example.test"] }).TrackWaiting); // the default

        // A later settings change keeps what the sources were wired with at start.
        var started = CoreSettings.OptionsFor(on);
        Assert.True(CoreSettings.OptionsFor(on with { TrackWaiting = false }, started).TrackWaiting);
        Assert.False(CoreSettings.OptionsFor(on, started with { TrackWaiting = false }).TrackWaiting);
    }

    [Fact]
    public void A_settings_file_from_before_the_release_gets_tracking_on_once_and_then_the_owners_choice_stands()
    {
        // Fresh install: the defaults.
        var fresh = new AppSettings();
        Assert.True(fresh.TrackWaiting);
        Assert.False(fresh.WaitingDefaultApplied);
        var freshLoaded = CoreSettings.WithWaitingDefault(fresh);
        Assert.True(freshLoaded.TrackWaiting);
        Assert.True(freshLoaded.WaitingDefaultApplied);

        // An existing file: the switch was hidden, so its "false" is the old default, not a choice.
        var oldFile = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("""{ "TrackWaiting": false, "OwnerAddresses": ["alex@example.test"] }""")!;
        Assert.False(oldFile.TrackWaiting);
        var migrated = CoreSettings.WithWaitingDefault(oldFile);
        Assert.True(migrated.TrackWaiting);
        Assert.True(migrated.WaitingDefaultApplied);
        Assert.True(CoreSettings.OptionsFor(migrated).TrackWaiting);

        // An existing file without the field at all (an even older one) is on too.
        Assert.True(CoreSettings.WithWaitingDefault(System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{}")!).TrackWaiting);

        // After that, an off (the switch, or a hand edit) is the owner's and stays, and the same instance comes back.
        var off = migrated with { TrackWaiting = false };
        Assert.Same(off, CoreSettings.WithWaitingDefault(off));
        Assert.False(CoreSettings.OptionsFor(off).TrackWaiting);
    }

    [Fact]
    public void Tracking_with_no_address_reads_no_sent_mail_as_not_the_owners()
    {
        var noAddress = new AppSettings { TrackWaiting = true, OwnerAddresses = [] };

        var options = CoreSettings.OptionsFor(noAddress);

        Assert.False(options.TrackWaiting);   // the Sent Items source is not wired for waiting, so nothing is judged by the owner's address
        Assert.Empty(options.OwnerAddresses);
        Assert.Empty(options.LastOwnerAddresses);
        Assert.Equal(SettingsViewModel.TrackWaitingNeedsAddress, Waiting(true).TrackWaitingNote);
    }

    [Fact]
    public void Removing_the_last_address_mid_session_keeps_only_the_sent_owner_fallback_while_tracking()
    {
        var on = new AppSettings { TrackWaiting = true, OwnerAddresses = ["alex@example.test"] };
        var started = CoreSettings.OptionsFor(on, switchShown: true);

        // The owner removes the only address (the switch goes off in settings), then adds another.
        var later = CoreSettings.OptionsFor(on with { TrackWaiting = false, OwnerAddresses = [] }, started);
        Assert.True(later.TrackWaiting);
        Assert.Empty(later.OwnerAddresses); // gone from every use at once
        Assert.Equal(["alex@example.test"], later.LastOwnerAddresses); // sent mail is still told apart until restart
        var again = CoreSettings.OptionsFor(on with { OwnerAddresses = ["alex2@example.test"] }, later);
        Assert.Equal(["alex2@example.test"], again.OwnerAddresses); // the old one is not kept beside the new one
        Assert.Equal(["alex2@example.test"], again.LastOwnerAddresses);

        // Not tracking: the settings are the whole story, as before.
        Assert.Empty(CoreSettings.OptionsFor(on with { OwnerAddresses = [] }, new CoreOptions { OwnerAddresses = ["alex@example.test"] }).OwnerAddresses);
    }

    [Fact]
    public void Cleaned_resets_an_invalid_ThemeMode_enum_value_to_System()
    {
        var invalid = new AppSettings { Theme = (ThemeMode)999 };
        Assert.Equal(ThemeMode.System, invalid.Cleaned().Theme);

        var valid = new AppSettings { Theme = ThemeMode.Dark };
        Assert.Equal(ThemeMode.Dark, valid.Cleaned().Theme);
    }
}
