using System.Collections.Concurrent;
using TaskApp.Core;
using TaskApp.Ui.Now;
using TaskApp.Ui.Onboarding;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Tests;

public sealed class MarkOutlookReadTests : IDisposable
{
    private readonly Harness _h = new();

    private sealed class RecordingReadMarker : IMailReadMarker
    {
        public ConcurrentQueue<IReadOnlyList<string>> Calls { get; } = new();
        public TaskCompletionSource<bool> NextCall { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ResetSignal() => NextCall = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task MarkReadAsync(IReadOnlyList<string> entryIds, CancellationToken cancellationToken = default)
        {
            Calls.Enqueue(entryIds.ToList());
            NextCall.TrySetResult(true);
            return Task.CompletedTask;
        }
    }

    private sealed class StaticPreviewer : IMailPreview
    {
        public Task<MailPreview?> GetAsync(string entryId, CancellationToken cancellationToken) =>
            Task.FromResult<MailPreview?>(new MailPreview("Jordan Lee", DateTimeOffset.UtcNow, ["Please review."]));
    }

    [Fact]
    public void Defaults_to_false_in_AppSettings_and_OnboardingViewModel_and_persists_through_Settings_and_Onboarding()
    {
        var defaults = new AppSettings();
        Assert.False(defaults.MarkOutlookReadOnTriage);

        // SettingsViewModel.Merge preserves local change and Reload picks up disk change
        var mine = defaults with { MarkOutlookReadOnTriage = true };
        var merged = SettingsViewModel.Merge(defaults, mine, defaults);
        Assert.True(merged.MarkOutlookReadOnTriage);
        Assert.False(SettingsViewModel.SameEffect(defaults, merged));

        // OnboardingViewModel seeds from AppSettings, updates summary, and persists on Finish
        AppSettings? saved = null;
        var vm = new OnboardingViewModel(defaults, null, null, (s, _) => saved = s);
        Assert.False(vm.MarkOutlookReadOnTriage);
        Assert.Equal("Outlook read status: Leave unchanged (read-only)", vm.OutlookReadSummary);

        vm.MarkOutlookReadOnTriage = true;
        Assert.Equal("Outlook read status: Mark read on triage", vm.OutlookReadSummary);

        vm.SkipTour(); // Setup 1
        vm.GoNext();   // Setup 2
        vm.GoNext();   // Setup 3
        vm.Finish();

        Assert.NotNull(saved);
        Assert.True(saved!.MarkOutlookReadOnTriage);
        Assert.True(saved.OnboardingCompleted);
    }

    [Fact]
    public async Task Triage_actions_mark_read_only_when_enabled_and_never_on_passive_preview()
    {
        var marker = new RecordingReadMarker();
        var enabled = false;

        _h.Add("Item 1", TaskState.New, sourceId: "MAIL-1#0");
        _h.Add("Item 2", TaskState.New, sourceId: "MAIL-2");
        _h.Add("Item 3", TaskState.New, sourceId: "MAIL-3");
        _h.Add("Item 4", TaskState.New, sourceId: "MAIL-4");
        _h.Add("Item 5", TaskState.New, sourceId: "MAIL-5");
        _h.Add("Item 6", TaskState.New, sourceId: "MAIL-6");
        var nonEmail = _h.Add("Teams digest task", TaskState.New) with { SourceKind = SourceKind.TeamsDigest, SourceIds = ["TEAMS-1"] };
        _h.Store.Save(nonEmail);

        var vm = new TriageViewModel(_h.Core);
        vm.UsePreview(new StaticPreviewer());
        vm.UseMailReadMarker(marker, () => enabled);
        await vm.StartAsync();

        // Passive preview load never triggers mark read
        Assert.Empty(marker.Calls);

        // Disabled: Keep does not mark read
        var skippedId = TaskMail.IdOf(vm.Current);
        await vm.KeepCommand.ExecuteAsync();
        await Task.Delay(30);
        Assert.Empty(marker.Calls);

        // Enabled: Keep, Snooze, Done, Dismiss, NotForMe all mark read for email tasks; non-email never triggers
        enabled = true;
        var expected = new List<string>();
        var cmds = new[] { vm.KeepCommand, vm.SnoozeCommand, vm.DoneCommand, vm.DismissCommand, vm.NotForMeCommand, vm.KeepCommand };
        var cmdIndex = 0;
        while (vm.HasCurrent || vm.IsPaused)
        {
            if (vm.IsPaused) await vm.KeepGoingCommand.ExecuteAsync();
            if (!vm.HasCurrent) break;
            var currentId = TaskMail.IdOf(vm.Current);
            var cmd = cmds[Math.Min(cmdIndex++, cmds.Length - 1)];
            if (currentId is not null)
            {
                expected.Add(currentId);
                marker.ResetSignal();
                await cmd.ExecuteAsync();
                await marker.NextCall.Task.WaitAsync(TimeSpan.FromSeconds(2));
            }
            else
            {
                await cmd.ExecuteAsync();
                await Task.Delay(30);
            }
        }

        Assert.Equal(expected, marker.Calls.SelectMany(c => c).ToList());
        Assert.DoesNotContain("TEAMS-1", marker.Calls.SelectMany(c => c));
        if (skippedId is not null) Assert.DoesNotContain(skippedId, marker.Calls.SelectMany(c => c));
    }

    [Fact]
    public async Task Now_actions_mark_read_only_when_enabled_and_never_on_preview_load()
    {
        var marker = new RecordingReadMarker();
        var enabled = false;

        _h.Add("Now 1", TaskState.Active, sourceId: "NOW-1");
        _h.Add("Now 2", TaskState.Active, sourceId: "NOW-2");
        _h.Add("Now 3", TaskState.Active, sourceId: "NOW-3");
        _h.Add("Now 4", TaskState.Active, sourceId: "NOW-4");
        _h.Add("Now 5", TaskState.Active, sourceId: "NOW-5");

        var vm = new NowViewModel(_h.Core, _h.Clock);
        vm.UsePreview(new StaticPreviewer());
        vm.UseMailReadMarker(marker, () => enabled);
        await vm.RefreshAsync();

        // Passive preview load never triggers mark read
        Assert.Empty(marker.Calls);

        // Disabled: Done does not mark read
        await vm.DoneCommand.ExecuteAsync();
        await Task.Delay(30);
        Assert.Empty(marker.Calls);

        // Enabled: Done, SnoozeTomorrow, Dismiss, NotMine all mark read
        enabled = true;
        foreach (var cmd in new[] { vm.DoneCommand, vm.SnoozeTomorrowCommand, vm.DismissCommand, vm.NotMineCommand })
        {
            marker.ResetSignal();
            await cmd.ExecuteAsync();
            await marker.NextCall.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }

        Assert.Equal(4, marker.Calls.Count);
    }

    [Fact]
    public async Task TaskDetail_actions_mark_read_only_when_enabled_and_never_on_passive_open()
    {
        var marker = new RecordingReadMarker();
        var enabled = false;

        var t1 = _h.Add("Detail 1", TaskState.Active, sourceId: "DET-1");
        var t2 = _h.Add("Detail 2", TaskState.Active, sourceId: "DET-2");
        var t3 = _h.Add("Detail 3", TaskState.Active, sourceId: "DET-3");
        var t4 = _h.Add("Detail 4", TaskState.Active, sourceId: "DET-4");
        var t5 = _h.Add("Detail 5", TaskState.Active, sourceId: "DET-5");

        var vm = new TaskDetailViewModel(_h.Core, _h.Clock);
        vm.UsePreview(new StaticPreviewer());
        vm.UseMailReadMarker(marker, () => enabled);

        // Passive open + preview load never triggers mark read
        await vm.OpenAsync(t1.Id);
        Assert.Empty(marker.Calls);

        // Disabled: Done does not mark read
        await vm.DoneCommand.ExecuteAsync();
        await Task.Delay(30);
        Assert.Empty(marker.Calls);

        // Enabled: Done, Snooze, Dismiss, NotForMe all mark read
        enabled = true;

        marker.ResetSignal();
        await vm.OpenAsync(t2.Id);
        await vm.DoneCommand.ExecuteAsync();
        await marker.NextCall.Task.WaitAsync(TimeSpan.FromSeconds(2));

        marker.ResetSignal();
        await vm.OpenAsync(t3.Id);
        await vm.SnoozeCommand.ExecuteAsync(vm.SnoozeChoices[0]);
        await marker.NextCall.Task.WaitAsync(TimeSpan.FromSeconds(2));

        marker.ResetSignal();
        await vm.OpenAsync(t4.Id);
        await vm.DismissCommand.ExecuteAsync();
        await marker.NextCall.Task.WaitAsync(TimeSpan.FromSeconds(2));

        marker.ResetSignal();
        await vm.OpenAsync(t5.Id);
        await vm.NotForMeCommand.ExecuteAsync();
        await marker.NextCall.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(["DET-2", "DET-3", "DET-4", "DET-5"], marker.Calls.SelectMany(c => c).ToList());
    }

    public void Dispose() => _h.Dispose();
}
