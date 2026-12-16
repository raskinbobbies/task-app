using TaskApp.Core;
using TaskApp.Ui.Meetings;

namespace TaskApp.Ui.Tests;

public class MeetingPromptTests
{
    private sealed class Sink : ICaptureSink
    {
        public List<SourceMessage> Saved { get; } = [];
        public Exception? Fail { get; set; }
        public Task SaveAsync(SourceMessage message, CaptureOrigin origin, CancellationToken cancellationToken)
        {
            if (Fail is not null) throw Fail;
            Saved.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class Voice : IVoiceInput
    {
        public bool Installed { get; set; } = true;
        public string Transcript { get; set; } = "Send the slides to Priya";
        public Exception? MicError { get; set; }
        public TaskCompletionSource<string>? Pending { get; set; }
        public bool Cancelled { get; private set; }
        public TaskCompletionSource? Download { get; set; }
        public Exception? DownloadError { get; set; }
        public string ModelSizeText => "488 MB";
        public TimeSpan MaxRecording => TimeSpan.FromMinutes(2);
        public Task<bool> IsModelInstalledAsync(CancellationToken ct) => Task.FromResult(Installed);
        public async Task InstallModelAsync(IProgress<double> progress, CancellationToken ct)
        {
            if (Download is not null) await Download.Task.WaitAsync(ct);
            if (DownloadError is not null) throw DownloadError;
            Installed = true;
        }
        public void Begin() { if (MicError is not null) throw MicError; }
        public Task<string> EndAsync(CancellationToken ct) => Pending?.Task ?? Task.FromResult(Transcript);
        public void Cancel() => Cancelled = true;
    }

    private static readonly MeetingEnded Review = new("m1@20261210T090000Z", "Design review", new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero));
    private static readonly MeetingEnded Standup = new("m2@20261210T103000Z", "Team standup", new DateTimeOffset(2026, 12, 10, 10, 45, 0, TimeSpan.Zero));

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 10, 10, 2, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static (MeetingPromptViewModel Vm, Sink Sink, Voice Voice) Make(bool withVoice = true, Clock? clock = null)
    {
        var sink = new Sink();
        var voice = new Voice();
        return (new MeetingPromptViewModel(sink, withVoice ? voice : null, clock ?? new Clock()), sink, voice);
    }

    [Fact]
    public async Task Add_saves_a_meeting_task_with_the_subject_as_context()
    {
        var (vm, sink, _) = Make();
        var closed = 0;
        vm.Closed += () => closed++;
        await vm.ShowAsync(Review);
        Assert.Equal("Any actions from Design review?", vm.Heading);
        vm.Text = "Book the follow-up\nwith the vendor";
        await vm.AddAsync();

        var m = Assert.Single(sink.Saved);
        Assert.Equal((SourceKind.Meeting, "Book the follow-up", Review.MeetingId), (m.Kind, m.Subject, m.ConversationId));
        Assert.EndsWith("From meeting: Design review", m.Body);
        Assert.Equal("Book the follow-up", TaskCaptureSink.ToAsk(m).Summary);
        Assert.Equal((1, false, ""), (closed, vm.IsOpen, vm.Text));
    }

    [Fact]
    public async Task Failed_save_keeps_the_text()
    {
        var (vm, sink, _) = Make();
        sink.Fail = new IOException("disk full");
        await vm.ShowAsync(Review);
        vm.Text = "Draft the summary";
        await vm.AddAsync();
        Assert.Equal(("Draft the summary", MeetingPromptViewModel.NotSaved, true), (vm.Text, vm.Error, vm.IsOpen));
    }

    [Fact]
    public async Task Blank_text_cannot_be_added()
    {
        var (vm, sink, _) = Make();
        await vm.ShowAsync(Review);
        vm.Text = "   ";
        Assert.False(vm.CanAdd);
        await vm.AddAsync();
        Assert.Empty(sink.Saved);
    }

    [Fact]
    public async Task Open_prompt_is_never_overwritten_until_closed()
    {
        var (vm, _, _) = Make();
        Assert.True(await vm.ShowAsync(Review));
        Assert.Equal(Review, vm.Meeting);

        // Even while untouched, a newer meeting never overwrites an open prompt.
        Assert.False(await vm.ShowAsync(Standup));
        Assert.Equal(Review, vm.Meeting);

        // Once closed, the next meeting can open.
        vm.Dismiss();
        Assert.True(await vm.ShowAsync(Standup));
        Assert.Equal(Standup, vm.Meeting);

        vm.Text = "Follow up on the budget";
        Assert.False(await vm.ShowAsync(Review));
        Assert.Equal(Standup, vm.Meeting);
    }

    [Fact]
    public async Task Hold_to_talk_appends_the_transcript()
    {
        var (vm, _, _) = Make();
        await vm.ShowAsync(Review);
        vm.Text = "Call Alex.";
        await vm.PressMicAsync();
        Assert.Equal(MicState.Recording, vm.Mic);
        Assert.False(vm.CanAdd);
        await vm.ReleaseMicAsync();
        Assert.Equal((MicState.Ready, "Call Alex. Send the slides to Priya"), (vm.Mic, vm.Text));
    }

    [Fact]
    public async Task Silence_says_so()
    {
        var (vm, _, voice) = Make();
        voice.Transcript = "";
        await vm.ShowAsync(Review);
        await vm.PressMicAsync();
        await vm.ReleaseMicAsync();
        Assert.Equal(("", "Didn't catch that. Try again, or type it."), (vm.Text, vm.Error));
    }

    [Fact]
    public async Task Press_never_downloads_only_a_click_does()
    {
        var (vm, _, voice) = Make();
        voice.Installed = false;
        await vm.ShowAsync(Review);
        Assert.Equal(MicState.NeedsModel, vm.Mic);
        Assert.Equal("Click the mic to download the speech model (488 MB, once; stays on this PC)", vm.MicHint);
        await vm.PressMicAsync(); // Space in the empty box, or a hold
        Assert.Equal(MicState.NeedsModel, vm.Mic);
        await vm.DownloadModelAsync();
        Assert.Equal(MicState.Ready, vm.Mic);
        await vm.PressMicAsync();
        Assert.Equal(MicState.Recording, vm.Mic);
    }

    [Fact]
    public async Task Downloading_keeps_the_prompt_and_can_be_cancelled()
    {
        var (vm, _, voice) = Make();
        voice.Installed = false;
        voice.Download = new TaskCompletionSource();
        await vm.ShowAsync(Review);
        var download = vm.DownloadModelAsync();
        Assert.Equal((MicState.Downloading, true, false), (vm.Mic, vm.IsBusy, vm.CanUseMic));
        Assert.False(await vm.ShowAsync(Standup)); // busy: not replaced
        vm.CancelDownload();
        await download;
        Assert.Equal((MicState.NeedsModel, false, false), (vm.Mic, vm.HasError, vm.IsBusy));
    }

    [Fact]
    public async Task Failed_download_offers_retry()
    {
        var (vm, _, voice) = Make();
        voice.Installed = false;
        voice.DownloadError = new HttpRequestException("No such host is known (huggingface.co)");
        await vm.ShowAsync(Review);
        await vm.DownloadModelAsync();
        Assert.Equal((MicState.NeedsModel, MeetingPromptViewModel.DownloadFailed, true),
            (vm.Mic, vm.Error, vm.CanRetryDownload));
        voice.DownloadError = null;
        await vm.DownloadModelAsync();
        Assert.Equal((MicState.Ready, false, false), (vm.Mic, vm.HasError, vm.CanRetryDownload));
    }

    [Theory]
    [InlineData(MicProblem.NotFound, MeetingPromptViewModel.NoMicrophone)]
    [InlineData(MicProblem.Blocked, MeetingPromptViewModel.MicrophoneBlocked)]
    [InlineData(MicProblem.Failed, MeetingPromptViewModel.MicrophoneFailed)]
    public async Task Mic_error_is_fixed_copy_and_typing_still_works(MicProblem problem, string expected)
    {
        var (vm, _, voice) = Make();
        voice.MicError = new MicrophoneProblemException(problem, new UnauthorizedAccessException("0x80070005"));
        await vm.ShowAsync(Review);
        await vm.PressMicAsync();
        Assert.Equal((MicState.Ready, expected), (vm.Mic, vm.Error));
        vm.Text = "Type it instead";
        Assert.True(vm.CanAdd);
    }

    [Fact]
    public async Task Transcribe_failure_is_fixed_copy()
    {
        var (vm, _, voice) = Make();
        voice.Pending = new TaskCompletionSource<string>();
        await vm.ShowAsync(Review);
        await vm.PressMicAsync();
        var release = vm.ReleaseMicAsync();
        voice.Pending.SetException(new InvalidOperationException("ggml: out of memory"));
        await release;
        Assert.Equal((MicState.Ready, MeetingPromptViewModel.TranscribeFailed), (vm.Mic, vm.Error));
    }

    [Fact]
    public async Task Recording_hint_shows_elapsed_and_limit()
    {
        var clock = new Clock();
        var (vm, _, _) = Make(clock: clock);
        await vm.ShowAsync(Review);
        await vm.PressMicAsync();
        clock.Now += TimeSpan.FromSeconds(12);
        Assert.Equal("Listening… 0:12 / 2:00 — let go to stop", vm.MicHint);
    }

    [Fact]
    public async Task First_escape_while_recording_cancels_only_the_recording()
    {
        var (vm, _, voice) = Make();
        await vm.ShowAsync(Review);
        vm.Text = "Call Alex.";
        await vm.PressMicAsync();
        vm.Escape();
        Assert.Equal((true, MicState.Ready, true, "Call Alex."), (voice.Cancelled, vm.Mic, vm.IsOpen, vm.Text));
        vm.Escape();
        Assert.False(vm.IsOpen);
    }

    [Fact]
    public async Task No_voice_means_unavailable()
    {
        var (vm, _, _) = Make(withVoice: false);
        await vm.ShowAsync(Review);
        await vm.PressMicAsync();
        Assert.Equal((MicState.Unavailable, false, false), (vm.Mic, vm.ShowMic, vm.CanUseMic));
    }

    [Fact]
    public async Task Dismiss_while_recording_discards_audio()
    {
        var (vm, _, voice) = Make();
        await vm.ShowAsync(Review);
        await vm.PressMicAsync();
        vm.Dismiss();
        Assert.Equal((true, MicState.Ready, false), (voice.Cancelled, vm.Mic, vm.IsOpen));
    }

    [Fact]
    public async Task Transcript_arriving_after_dismiss_is_dropped()
    {
        var (vm, _, voice) = Make();
        voice.Pending = new TaskCompletionSource<string>();
        await vm.ShowAsync(Review);
        await vm.PressMicAsync();
        var release = vm.ReleaseMicAsync();
        vm.Dismiss();
        await vm.ShowAsync(Standup);
        voice.Pending.SetResult("Late words");
        await release;
        Assert.Equal(("", MicState.Ready), (vm.Text, vm.Mic));
    }

    [Fact]
    public async Task Tentative_meeting_shows_did_you_attend_prompt_and_dismiss_label()
    {
        var (vm, _, _) = Make();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await vm.ShowAsync(Review);
        Assert.Equal("Any actions from Design review?", vm.Heading);
        Assert.Equal("Nothing", vm.DismissLabel);
        Assert.Contains(nameof(MeetingPromptViewModel.DismissLabel), changed);

        vm.Dismiss();
        changed.Clear();
        var tentative = Review with { Tentative = true };
        Assert.True(await vm.ShowAsync(tentative));
        Assert.Equal("Did you attend Design review? Any actions?", vm.Heading);
        Assert.Equal("Didn't attend", vm.DismissLabel);
        Assert.Contains(nameof(MeetingPromptViewModel.DismissLabel), changed);

        changed.Clear();
        vm.Dismiss();
        Assert.Equal("Nothing", vm.DismissLabel);
        Assert.Contains(nameof(MeetingPromptViewModel.DismissLabel), changed);
    }
}
