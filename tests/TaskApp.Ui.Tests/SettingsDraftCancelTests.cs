using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Tests;

public sealed class SettingsDraftCancelTests : IDisposable
{
    private readonly Harness _h = new();
    public void Dispose() => _h.Dispose();

    private sealed class Drafter(Func<CancellationToken, Task<WorkProfileDraftResult>> run) : IWorkProfileDrafter
    {
        public CancellationToken Seen;
        public Task<WorkProfileDraftResult> DraftAsync(WorkProfileDraftInput input, CancellationToken ct) { Seen = ct; return run(ct); }
    }

    private sealed class NoHotkeys : IHotkeyRegistrar
    {
        public HotkeyRefusal? TryApply(HotkeySlot slot, string hotkey) => null;
        public string? ProblemWith(HotkeySlot slot) => null;
    }

    private SettingsViewModel Create(IWorkProfileDrafter drafter) => new(
        new AppSettings(), Path.Combine("data", "Task", "settings.json"), new NoHotkeys(), _ => { }, _ => { }, _h.Clock,
        findModel: _ => Task.FromResult<string?>(null), core: _h.Core, memory: new MemoryStore(_h.Store, _h.Clock), workProfileDrafter: drafter);

    [Fact]
    public async Task Closing_settings_during_a_draft_cancels_it_without_throwing_or_touching_the_spinner_note()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drafter = new Drafter(async ct => { started.SetResult(); await Task.Delay(Timeout.Infinite, ct); return null!; });
        var vm = Create(drafter);
        await vm.LoadAsync();

        var draft = vm.DraftWorkProfileAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        vm.Dispose(); // must only cancel; the draft's finally owns the CTS
        await draft.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(drafter.Seen.IsCancellationRequested);
        Assert.False(vm.HasWorkProfileDraftNote);
    }

    [Fact]
    public async Task A_stalled_draft_times_out_with_a_note_and_clears_the_spinner()
    {
        var drafter = new Drafter(async ct => { await Task.Delay(Timeout.Infinite, ct); return null!; });
        using var vm = Create(drafter);
        vm.DraftTimeoutOverride = TimeSpan.FromMilliseconds(100);
        await vm.LoadAsync();

        await vm.DraftWorkProfileAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(vm.IsDraftingWorkProfile);
        Assert.Equal(WorkProfileDrafter.FailedMessage, vm.WorkProfileDraftNote);
    }
}
