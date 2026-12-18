using TaskApp.Ui.Capture;
using TaskApp.Ui.Meetings;

namespace TaskApp.Ui.Tests;

public class QuickCaptureDiscardRaceTests
{
    private sealed class Voice : IVoiceInput
    {
        public TaskCompletionSource<string> Pending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ModelSizeText => "488 MB";
        public TimeSpan MaxRecording => TimeSpan.FromMinutes(2);
        public Task<bool> IsModelInstalledAsync(CancellationToken ct) => Task.FromResult(true);
        public Task InstallModelAsync(IProgress<double> progress, CancellationToken ct) => Task.CompletedTask;
        public void Begin() { }
        public Task<string> EndAsync(CancellationToken ct) => Pending.Task;
        public void Cancel() { }
    }

    private static async Task<(QuickCaptureViewModel Vm, Voice Voice)> Transcribing()
    {
        var voice = new Voice();
        var vm = new QuickCaptureViewModel(voice, TimeProvider.System);
        await vm.OpenedAsync();
        await vm.PressMicAsync();
        return (vm, voice);
    }

    [Fact]
    public async Task Transcript_arriving_after_discard_is_ignored()
    {
        var (vm, voice) = await Transcribing();
        var release = vm.ReleaseMicAsync();
        Assert.Equal(MicState.Transcribing, vm.Mic);

        vm.ResetClipboardDistillation(); // what Discard does
        voice.Pending.SetResult("Send the slides to Priya");
        await release;

        Assert.Equal("", vm.Text);
        Assert.Equal(MicState.Ready, vm.Mic);
        Assert.False(vm.HasError);
    }

    [Fact]
    public async Task Transcript_without_discard_still_lands()
    {
        var (vm, voice) = await Transcribing();
        var release = vm.ReleaseMicAsync();
        voice.Pending.SetResult("Send the slides to Priya");
        await release;
        Assert.Equal("Send the slides to Priya", vm.Text);
    }
}
