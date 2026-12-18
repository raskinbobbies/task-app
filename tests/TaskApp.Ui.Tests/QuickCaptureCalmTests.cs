using TaskApp.Ui.Capture;
using TaskApp.Ui.Meetings;

namespace TaskApp.Ui.Tests;

/// <summary>The quick-capture box stays calm when idle: the voice row, placeholder and Discard follow state.</summary>
public class QuickCaptureCalmTests
{
    private sealed class Voice : IVoiceInput
    {
        public bool Installed { get; set; } = true;
        public bool Fail { get; set; }
        public TaskCompletionSource? Download { get; set; }
        public string ModelSizeText => "488 MB";
        public TimeSpan MaxRecording => TimeSpan.FromMinutes(2);
        public Task<bool> IsModelInstalledAsync(CancellationToken ct) => Task.FromResult(Installed);
        public async Task InstallModelAsync(IProgress<double> progress, CancellationToken ct)
        {
            if (Download is not null) await Download.Task.WaitAsync(ct);
            Installed = true;
        }
        public void Begin() { if (Fail) throw new InvalidOperationException("no mic"); }
        public Task<string> EndAsync(CancellationToken ct) => new TaskCompletionSource<string>().Task;
        public void Cancel() { }
    }

    private static async Task<QuickCaptureViewModel> Opened(Voice voice)
    {
        var vm = new QuickCaptureViewModel(voice, TimeProvider.System);
        await vm.OpenedAsync();
        return vm;
    }

    [Fact]
    public async Task The_voice_row_is_hidden_when_idle_or_needing_a_model()
    {
        var ready = await Opened(new Voice());
        Assert.Equal((MicState.Ready, false), (ready.Mic, ready.ShowMicStatus));
        var needs = await Opened(new Voice { Installed = false });
        Assert.Equal((MicState.NeedsModel, false), (needs.Mic, needs.ShowMicStatus));
        Assert.False(new QuickCaptureViewModel(null, TimeProvider.System).ShowMicStatus);
    }

    [Fact]
    public async Task The_voice_row_shows_while_recording_transcribing_or_downloading()
    {
        var vm = await Opened(new Voice());
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        await vm.PressMicAsync();
        Assert.True(vm.ShowMicStatus);
        Assert.Contains(nameof(QuickCaptureViewModel.ShowMicStatus), raised);
        var release = vm.ReleaseMicAsync(); // transcript never arrives: stays Transcribing
        Assert.Equal((MicState.Transcribing, true), (vm.Mic, vm.ShowMicStatus));

        var download = new TaskCompletionSource();
        var dl = await Opened(new Voice { Installed = false, Download = download });
        var press = dl.DownloadModelAsync();
        Assert.Equal((MicState.Downloading, true), (dl.Mic, dl.ShowMicStatus));
        Assert.True(dl.IsDownloading);
        download.SetResult();
        await press;
    }

    [Fact]
    public async Task The_voice_row_shows_for_an_error()
    {
        var vm = await Opened(new Voice { Fail = true });
        await vm.PressMicAsync();
        Assert.True(vm.HasError);
        Assert.True(vm.ShowMicStatus);
    }

    [Fact]
    public async Task The_placeholder_only_promises_Space_when_voice_is_ready()
    {
        Assert.Equal("Type a task, or hold Space to talk\u2026", (await Opened(new Voice())).PlaceholderText);
        Assert.Equal("Type a task\u2026", (await Opened(new Voice { Installed = false })).PlaceholderText);
        Assert.Equal("Type a task\u2026", new QuickCaptureViewModel(null, TimeProvider.System).PlaceholderText);
    }

    [Fact]
    public void Discard_needs_a_draft()
    {
        var vm = new QuickCaptureViewModel(null, TimeProvider.System);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        Assert.False(vm.HasDraft);
        vm.Text = "Book the room";
        Assert.True(vm.HasDraft);
        Assert.Contains(nameof(QuickCaptureViewModel.HasDraft), raised);
        vm.Text = "";
        Assert.False(vm.HasDraft);
    }
}