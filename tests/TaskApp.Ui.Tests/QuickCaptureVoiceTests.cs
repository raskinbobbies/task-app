using TaskApp.Ui.Capture;
using TaskApp.Ui.Meetings;

namespace TaskApp.Ui.Tests;

public class QuickCaptureVoiceTests
{
    private sealed class Voice : IVoiceInput
    {
        public bool Installed { get; set; } = true;
        public string Transcript { get; set; } = "  Send the slides to Priya \n";
        public Exception? MicError { get; set; }
        public TaskCompletionSource<string>? Pending { get; set; }
        public bool Recording { get; private set; }
        public int Cancels { get; private set; }
        public TaskCompletionSource? Download { get; set; }
        public Exception? DownloadError { get; set; }
        public IProgress<double>? Progress { get; private set; }
        public string ModelSizeText => "488 MB";
        public TimeSpan MaxRecording => TimeSpan.FromMinutes(2);
        public Task<bool> IsModelInstalledAsync(CancellationToken ct) => Task.FromResult(Installed);
        public async Task InstallModelAsync(IProgress<double> progress, CancellationToken ct)
        {
            Progress = progress;
            if (Download is not null) await Download.Task.WaitAsync(ct);
            if (DownloadError is not null) throw DownloadError;
            Installed = true;
        }
        public void Begin() { if (MicError is not null) throw MicError; Recording = true; }
        public Task<string> EndAsync(CancellationToken ct) { Recording = false; return Pending?.Task ?? Task.FromResult(Transcript); }
        public void Cancel() { Recording = false; Cancels++; }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 10, 10, 2, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task<(QuickCaptureViewModel Vm, Voice Voice)> Opened(bool installed = true, Clock? clock = null)
    {
        var voice = new Voice { Installed = installed };
        var vm = new QuickCaptureViewModel(voice, clock ?? new Clock());
        await vm.OpenedAsync();
        return (vm, voice);
    }

    [Fact]
    public async Task Press_and_release_puts_the_trimmed_transcript_in_an_empty_box()
    {
        var (vm, voice) = await Opened();
        Assert.Equal((MicState.Ready, true, "Hold Space or mic to talk"), (vm.Mic, vm.ShowMic, vm.MicHint));
        await vm.PressMicAsync();
        Assert.True(voice.Recording);
        Assert.Equal((MicState.Recording, false, true), (vm.Mic, vm.CanAdd, vm.IsVoiceBusy));
        await vm.ReleaseMicAsync();
        Assert.Equal((MicState.Ready, "Send the slides to Priya", true), (vm.Mic, vm.Text, vm.CanAdd));
    }

    [Theory]
    [InlineData("Book the room", "Book the room Send the slides to Priya")]
    [InlineData("Book the room   ", "Book the room Send the slides to Priya")]
    [InlineData("Book the room\n", "Book the room\nSend the slides to Priya")]
    [InlineData("   ", "Send the slides to Priya")]
    public async Task What_is_said_goes_after_the_draft(string draft, string expected)
    {
        var (vm, _) = await Opened();
        vm.Text = draft;
        await vm.PressMicAsync();
        await vm.ReleaseMicAsync();
        Assert.Equal(expected, vm.Text);
    }

    [Fact]
    public async Task Transcribing_shows_its_hint_and_blocks_add_until_done()
    {
        var (vm, voice) = await Opened();
        vm.Text = "Draft";
        voice.Pending = new TaskCompletionSource<string>();
        await vm.PressMicAsync();
        var release = vm.ReleaseMicAsync();
        Assert.Equal((MicState.Transcribing, "Transcribing…", false, false), (vm.Mic, vm.MicHint, vm.CanAdd, vm.CanUseMic));
        voice.Pending.SetResult("more");
        await release;
        Assert.Equal(("Draft more", true), (vm.Text, vm.CanAdd));
    }

    [Fact]
    public async Task Recording_hint_shows_the_elapsed_time()
    {
        var clock = new Clock();
        var (vm, _) = await Opened(clock: clock);
        await vm.PressMicAsync();
        clock.Now = clock.Now.AddSeconds(7);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        vm.RefreshElapsed();
        Assert.Contains(nameof(QuickCaptureViewModel.MicHint), raised);
        Assert.StartsWith("Listening… 0:07 / 2:00", vm.MicHint);
    }

    [Fact]
    public async Task Silence_shows_nothing_heard_and_keeps_the_draft()
    {
        var (vm, voice) = await Opened();
        vm.Text = "Draft";
        voice.Transcript = "   ";
        await vm.PressMicAsync();
        await vm.ReleaseMicAsync();
        Assert.Equal(("Draft", MeetingPromptViewModel.NothingHeard), (vm.Text, vm.Error));
    }

    [Fact]
    public async Task Escape_cancels_a_recording_first_and_then_lets_the_box_hide()
    {
        var (vm, voice) = await Opened();
        vm.Text = "Keep me";
        await vm.PressMicAsync();
        Assert.True(vm.Escape());
        Assert.Equal((MicState.Ready, 1, false, "Keep me"), (vm.Mic, voice.Cancels, voice.Recording, vm.Text));
        Assert.False(vm.Escape()); // nothing to cancel: the window hides
        Assert.Equal(1, voice.Cancels);
    }

    [Fact]
    public async Task Cancelling_on_deactivation_discards_the_audio_and_a_late_release_does_nothing()
    {
        var (vm, voice) = await Opened();
        await vm.PressMicAsync();
        vm.CancelRecording();
        await vm.ReleaseMicAsync(); // the mic's LostMouseCapture after the cancel
        Assert.Equal((MicState.Ready, "", 1), (vm.Mic, vm.Text, voice.Cancels));
    }

    [Fact]
    public async Task StopTalking_writes_down_what_was_said()
    {
        var (vm, _) = await Opened();
        await vm.PressMicAsync();
        await vm.StopTalking();
        Assert.Equal("Send the slides to Priya", vm.Text);
    }

    [Fact]
    public async Task Microphone_problems_show_the_meeting_prompt_words()
    {
        var (vm, voice) = await Opened();
        voice.MicError = new MicrophoneProblemException(MicProblem.Blocked);
        await vm.PressMicAsync();
        Assert.Equal((MicState.Ready, MeetingPromptViewModel.MicrophoneBlocked), (vm.Mic, vm.Error));
    }

    [Fact]
    public async Task No_voice_hides_the_mic()
    {
        var vm = new QuickCaptureViewModel(null, new Clock());
        await vm.OpenedAsync();
        await vm.PressMicAsync();
        Assert.Equal((MicState.Unavailable, false, false), (vm.Mic, vm.ShowMic, vm.CanUseMic));
    }

    [Fact]
    public async Task Missing_model_downloads_with_progress_then_mic_is_ready()
    {
        var (vm, voice) = await Opened(installed: false);
        Assert.Equal(MicState.NeedsModel, vm.Mic);
        Assert.Contains("488 MB", vm.MicHint);
        await vm.PressMicAsync(); // Space never downloads
        Assert.Equal(MicState.NeedsModel, vm.Mic);

        voice.Download = new TaskCompletionSource();
        var download = vm.DownloadModelAsync();
        Assert.Equal((MicState.Downloading, true, false), (vm.Mic, vm.IsDownloading, vm.CanUseMic));
        voice.Download.SetResult();
        await download;
        Assert.Equal((MicState.Ready, false), (vm.Mic, vm.IsDownloading));
    }

    [Fact]
    public async Task Download_progress_updates_the_hint()
    {
        var (vm, voice) = await Opened(installed: false);
        voice.Download = new TaskCompletionSource();
        var download = vm.DownloadModelAsync();
        // Progress<T> posts to the captured context (none here: the thread pool), so wait for it.
        var reported = new TaskCompletionSource();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.DownloadProgress)) reported.TrySetResult(); };
        voice.Progress!.Report(0.42);
        await reported.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0.42, vm.DownloadProgress);
        Assert.Contains("42", vm.MicHint);
        voice.Download.SetResult();
        await download;
    }

    [Fact]
    public async Task Cancel_stops_the_download_without_an_error()
    {
        var (vm, voice) = await Opened(installed: false);
        voice.Download = new TaskCompletionSource();
        var download = vm.DownloadModelAsync();
        vm.CancelDownload();
        await download;
        Assert.Equal((MicState.NeedsModel, false, false), (vm.Mic, vm.HasError, vm.CanRetryDownload));
    }

    [Fact]
    public async Task Failed_download_offers_try_again_which_installs()
    {
        var (vm, voice) = await Opened(installed: false);
        voice.DownloadError = new HttpRequestException("offline");
        await vm.DownloadModelAsync();
        Assert.Equal((MicState.NeedsModel, MeetingPromptViewModel.DownloadFailed, true), (vm.Mic, vm.Error, vm.CanRetryDownload));

        voice.DownloadError = null;
        await vm.RetryDownload();
        Assert.Equal((MicState.Ready, false, false), (vm.Mic, vm.HasError, vm.CanRetryDownload));
    }

    [Fact]
    public async Task A_model_installed_elsewhere_is_picked_up_on_the_next_open()
    {
        var (vm, voice) = await Opened(installed: false);
        voice.Installed = true; // downloaded from the meeting prompt meanwhile (the same voice)
        await vm.OpenedAsync();
        Assert.Equal(MicState.Ready, vm.Mic);
    }

    [Fact]
    public async Task Saving_locks_the_mic()
    {
        var (vm, voice) = await Opened();
        vm.IsSaving = true;
        await vm.PressMicAsync();
        Assert.Equal((MicState.Ready, false, false), (vm.Mic, voice.Recording, vm.CanUseMic));
    }
}
