using TaskApp.Ui.Copilot;
using TaskApp.Ui.Now;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Tests;

public class MorningCopilotBannerTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly FakeCopilotHost _host = new();

    public void Dispose() => _h.Dispose();

    private NowViewModel MakeNow(
        bool enabled = true,
        string? dismissedOn = null,
        Action<string>? onDismiss = null,
        Func<bool>? isScanning = null)
    {
        var vm = new NowViewModel(_h.Core, _h.Clock);
        var savedDismiss = dismissedOn;
        vm.UseMorningCopilot(
            _host,
            isEnabled: () => enabled,
            dismissedOn: () => savedDismiss,
            saveDismissedOn: day =>
            {
                savedDismiss = day;
                onDismiss?.Invoke(day);
            },
            isScanningMail: isScanning);
        return vm;
    }

    [Fact]
    public void Banner_shows_when_enabled_not_imported_today_and_not_dismissed_today()
    {
        _host.Last = new DateOnly(2025, 12, 9); // yesterday
        var vm = MakeNow(enabled: true, dismissedOn: "2025-12-09");

        Assert.True(vm.ShowMorningCopilotBanner);
        Assert.False(vm.MorningCopilotCopied);
        Assert.Equal("Morning Copilot check-in", vm.MorningCopilotTitle);
        Assert.Equal("Copy today's prompt to pull Teams asks from Copilot.", vm.MorningCopilotSubtitle);
    }

    [Fact]
    public void Banner_uses_scanning_copy_while_mail_scan_runs()
    {
        var scanning = true;
        var vm = MakeNow(isScanning: () => scanning);

        Assert.True(vm.ShowMorningCopilotBanner);
        Assert.Equal("Scanning morning mail", vm.MorningCopilotTitle);
        Assert.Equal("Pull your Teams asks from Copilot while Outlook catches up.", vm.MorningCopilotSubtitle);

        scanning = false;
        vm.RefreshMorningCopilot();

        Assert.Equal("Morning Copilot check-in", vm.MorningCopilotTitle);
        Assert.Equal("Copy today's prompt to pull Teams asks from Copilot.", vm.MorningCopilotSubtitle);
    }

    [Theory]
    [InlineData(9, "Morning Copilot check-in")]
    [InlineData(14, "Afternoon Copilot check-in")]
    [InlineData(19, "Evening Copilot check-in")]
    public void Banner_title_reflects_local_time_of_day(int hour, string expectedTitle)
    {
        // Harness.Wed10am is 10:00 local.
        _h.Clock.Advance(TimeSpan.FromHours(hour - 10));
        var vm = MakeNow();

        Assert.True(vm.ShowMorningCopilotBanner);
        Assert.Equal(expectedTitle, vm.MorningCopilotTitle);
        Assert.Equal("Copy today's prompt to pull Teams asks from Copilot.", vm.MorningCopilotSubtitle);
    }

    [Theory]
    [InlineData(9, "Scanning morning mail")]
    [InlineData(14, "Scanning Outlook mail")]
    public void Banner_scanning_title_reflects_morning_vs_later(int hour, string expectedTitle)
    {
        _h.Clock.Advance(TimeSpan.FromHours(hour - 10));
        var vm = MakeNow(isScanning: () => true);

        Assert.True(vm.ShowMorningCopilotBanner);
        Assert.Equal(expectedTitle, vm.MorningCopilotTitle);
        Assert.Equal("Pull your Teams asks from Copilot while Outlook catches up.", vm.MorningCopilotSubtitle);
    }

    [Fact]
    public void Settings_label_is_time_neutral()
    {
        Assert.Equal("Daily Copilot check-in", SettingsViewModel.MorningCopilotCheckInLabel);
    }

    [Fact]
    public void Banner_hides_when_setting_is_disabled()
    {
        var vm = MakeNow(enabled: false);

        Assert.False(vm.ShowMorningCopilotBanner);
    }

    [Fact]
    public async Task Banner_hides_when_last_import_is_today_and_after_import_refresh()
    {
        var vm = MakeNow();
        Assert.True(vm.ShowMorningCopilotBanner);

        _host.RecordImport(new DateOnly(2025, 12, 10)); // Wed10am is 2025-12-10
        await vm.RefreshAsync();

        Assert.False(vm.ShowMorningCopilotBanner);
    }

    [Fact]
    public async Task Dismiss_persists_today_and_hides_banner_immediately()
    {
        string? persisted = null;
        var vm = MakeNow(onDismiss: d => persisted = d);
        Assert.True(vm.ShowMorningCopilotBanner);

        await vm.DismissMorningCopilotCommand.ExecuteAsync();

        Assert.Equal("2025-12-10", persisted);
        Assert.False(vm.ShowMorningCopilotBanner);
    }

    [Fact]
    public async Task Copy_command_copies_same_prompt_as_copilot_import_and_flips_copied_state()
    {
        _host.Last = new DateOnly(2025, 12, 8);
        var importVm = new CopilotImportViewModel(_h.Core, _host, _h.Clock);
        await importVm.OpenAsync();

        var vm = MakeNow();
        await vm.CopyMorningCopilotPromptCommand.ExecuteAsync();

        Assert.Equal(importVm.Prompt, _host.Copied);
        Assert.True(vm.MorningCopilotCopied);
        Assert.Equal("Prompt copied to clipboard", vm.MorningCopilotTitle);
        Assert.Equal("Paste it into Copilot, then click Paste reply when it answers.", vm.MorningCopilotSubtitle);
    }

    [Fact]
    public async Task Open_paste_command_raises_copilot_requested()
    {
        var vm = MakeNow();
        var raised = false;
        vm.CopilotRequested += () => raised = true;

        await vm.OpenMorningCopilotPasteCommand.ExecuteAsync();

        Assert.True(raised);
    }

    [Fact]
    public async Task Banner_reappears_next_day_after_dismiss_or_import_and_resets_copied_state()
    {
        var vm = MakeNow();
        await vm.CopyMorningCopilotPromptCommand.ExecuteAsync();
        Assert.True(vm.MorningCopilotCopied);

        await vm.DismissMorningCopilotCommand.ExecuteAsync();
        Assert.False(vm.ShowMorningCopilotBanner);

        _h.Clock.Advance(TimeSpan.FromDays(1));
        await vm.RefreshAsync();

        Assert.True(vm.ShowMorningCopilotBanner);
        Assert.False(vm.MorningCopilotCopied);
        Assert.Equal("Morning Copilot check-in", vm.MorningCopilotTitle);
    }

    [Fact]
    public void Settings_round_trip_and_merge_keep_morning_copilot_fields()
    {
        var dir = Path.Combine(Path.GetTempPath(), "task-morning-copilot-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SettingsStore(Path.Combine(dir, "settings.json"));
            var defaults = store.Load().Settings;
            Assert.True(defaults.MorningCopilotCheckIn);
            Assert.Null(defaults.MorningCopilotDismissedOn);

            var updated = defaults with { MorningCopilotCheckIn = false, MorningCopilotDismissedOn = "2025-12-10" };
            store.Save(updated);

            var reloaded = store.Load().Settings;
            Assert.False(reloaded.MorningCopilotCheckIn);
            Assert.Equal("2025-12-10", reloaded.MorningCopilotDismissedOn);

            // Three-way merge keeps disk's MorningCopilotDismissedOn when Settings window didn't change it.
            var merged = SettingsViewModel.Merge(
                baseline: defaults,
                mine: defaults with { MorningCopilotCheckIn = false },
                disk: defaults with { MorningCopilotDismissedOn = "2025-12-10" });
            Assert.False(merged.MorningCopilotCheckIn);
            Assert.Equal("2025-12-10", merged.MorningCopilotDismissedOn);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
