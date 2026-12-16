using TaskApp.Core;

namespace TaskApp.Ui.Meetings;

/// <summary>Push-to-talk speech, on the device (VoiceCapture plus the speech model installer in the app).</summary>
public interface IVoiceInput
{
    /// <summary>Size of the one-off model download, for the mic hint ("488 MB").</summary>
    string ModelSizeText { get; }

    /// <summary>Longest recording; the recorder stops by itself after this.</summary>
    TimeSpan MaxRecording { get; }

    Task<bool> IsModelInstalledAsync(CancellationToken cancellationToken);

    /// <summary>Downloads and verifies the model; progress is 0–1. Cancelling the token stops the download. Safe to
    /// call again after a failure or cancel (resumes).</summary>
    Task InstallModelAsync(IProgress<double> progress, CancellationToken cancellationToken);

    /// <summary>Starts recording. Throws <see cref="MicrophoneProblemException"/> when the microphone can't be
    /// opened.</summary>
    void Begin();

    /// <summary>Stops recording and returns the transcript ("" for silence).</summary>
    Task<string> EndAsync(CancellationToken cancellationToken);

    /// <summary>Stops recording and discards the audio.</summary>
    void Cancel();
}

public enum MicProblem { NotFound, Blocked, Failed }

/// <summary>Why the microphone didn't open, so the prompt can say what to do (not the raw OS message).</summary>
public sealed class MicrophoneProblemException(MicProblem problem, Exception? inner = null)
    : Exception($"Microphone {problem}", inner)
{
    public MicProblem Problem { get; } = problem;
}

public enum MicState { Ready, NeedsModel, Downloading, Recording, Transcribing, Unavailable }

public static class MeetingCaptureFactory
{
    /// <summary>A task from the meeting prompt: the owner's text, with the meeting as context. Null for blank text.</summary>
    public static SourceMessage? Create(string text, MeetingEnded meeting, DateTimeOffset now)
    {
        var message = CaptureMessageFactory.Create(text, CaptureOrigin.Typed, now);
        return message is null ? null : message with
        {
            SourceId = $"meeting-{Guid.NewGuid():N}",
            Kind = SourceKind.Meeting,
            Body = $"{message.Body}\n\nFrom meeting: {meeting.Subject}",
            ConversationId = meeting.MeetingId,
        };
    }
}

/// <summary>
/// "Any actions from &lt;subject&gt;?" Non-modal: Add saves the text as a task, Nothing (or being ignored) hides it.
/// One prompt at a time: a newer meeting never replaces the open one; it is shown after the open one is saved or
/// dismissed (the watcher offers it again on its next check).
/// <para>
/// Errors are fixed sentences per case (the details go to the log), never the raw exception message.
/// </para>
/// </summary>
public sealed class MeetingPromptViewModel(ICaptureSink sink, IVoiceInput? voice, TimeProvider clock) : Observable, IMeetingPromptHost
{
    public const string NoMicrophone = "No microphone found. Plug one in, or type instead.";
    public const string MicrophoneBlocked =
        "Windows is blocking the microphone. Turn on Settings > Privacy & security > Microphone > " +
        "Let desktop apps access your microphone, or type instead.";
    public const string MicrophoneFailed = "The microphone didn't start. Try again, or type instead.";
    public const string NothingHeard = "Didn't catch that. Try again, or type it.";
    public const string TranscribeFailed = "Couldn't turn that into text. Try again, or type it.";
    public const string DownloadFailed = "The speech model didn't download. Check the connection, then try again.";
    public const string NotSaved = "Not saved. Your text is still here; try Add task again.";

    private MeetingEnded? _meeting;
    private string _text = "";
    private MicState _mic = voice is null ? MicState.Unavailable : MicState.Ready;
    private double _progress;
    private string? _error;
    private bool _canRetry;
    private bool _saving;
    private bool _modelChecked;
    private DateTimeOffset _recordingSince;
    private CancellationTokenSource? _download;

    /// <summary>The prompt should hide (saved, Nothing, or ignored).</summary>
    public event Action? Closed;

    event Action? IMeetingPromptHost.PromptClosed
    {
        add => Closed += value;
        remove => Closed -= value;
    }

    public MeetingEnded? Meeting => _meeting;
    public string Heading => _meeting?.Prompt ?? "";
    public string DismissLabel => _meeting?.Tentative == true ? "Didn't attend" : "Nothing";
    public bool IsOpen => _meeting is not null;

    public string Text
    {
        get => _text;
        set { if (Set(ref _text, value ?? "")) { Raise(nameof(CanAdd)); Raise(nameof(IsBusy)); } }
    }

    public MicState Mic
    {
        get => _mic;
        private set
        {
            if (!Set(ref _mic, value)) return;
            Raise(nameof(MicHint)); Raise(nameof(IsBusy)); Raise(nameof(CanAdd)); Raise(nameof(IsDownloading));
            Raise(nameof(IsRecording)); Raise(nameof(CanUseMic)); Raise(nameof(ShowMic));
        }
    }

    public double DownloadProgress
    {
        get => _progress;
        private set { if (Set(ref _progress, value)) Raise(nameof(MicHint)); }
    }

    public bool IsDownloading => Mic == MicState.Downloading;
    public bool IsRecording => Mic == MicState.Recording;

    /// <summary>The mic button is shown at all (hidden when voice isn't available on this PC).</summary>
    public bool ShowMic => Mic != MicState.Unavailable;

    /// <summary>The mic button can be pressed: not while transcribing, downloading or saving.</summary>
    public bool CanUseMic => !_saving && Mic is MicState.Ready or MicState.NeedsModel or MicState.Recording;

    /// <summary>A save, mic or download error, shown in the error style.</summary>
    public string? Error { get => _error; private set { if (Set(ref _error, value)) Raise(nameof(HasError)); } }
    public bool HasError => !string.IsNullOrEmpty(Error);

    /// <summary>The error is a failed download: show Retry.</summary>
    public bool CanRetryDownload { get => _canRetry; private set => Set(ref _canRetry, value); }

    public string MicHint => Mic switch
    {
        MicState.NeedsModel => $"Click the mic to download the speech model ({voice?.ModelSizeText}, once; stays on this PC)",
        MicState.Downloading => $"Downloading the speech model… {DownloadProgress:P0}",
        MicState.Recording => $"Listening… {Clock(clock.GetUtcNow() - _recordingSince)} / {Clock(voice!.MaxRecording)} — let go to stop",
        MicState.Transcribing => "Writing down what you said…",
        MicState.Unavailable => "Voice isn't available on this PC. Type instead.",
        _ => "Hold the mic, or Space while the box is empty, to talk",
    };

    private static string Clock(TimeSpan t) => t < TimeSpan.Zero ? "0:00" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    public bool CanAdd => !_saving && Text.Trim().Length > 0 && Mic is not (MicState.Recording or MicState.Transcribing);

    /// <summary>The owner is using the prompt: don't replace or auto-hide it.</summary>
    public bool IsBusy => _saving || Text.Trim().Length > 0
        || Mic is MicState.Recording or MicState.Transcribing or MicState.Downloading;

    /// <summary>Shows the prompt for <paramref name="meeting"/>. False when a prompt is already open (it is kept).</summary>
    public async Task<bool> ShowAsync(MeetingEnded meeting)
    {
        if (IsOpen) return false; // never overwrite an open prompt; the watcher offers it again once this one closes
        _meeting = meeting;
        Text = "";
        ClearError();
        Raise(nameof(Meeting)); Raise(nameof(Heading)); Raise(nameof(DismissLabel)); Raise(nameof(IsOpen));
        if (voice is not null && !_modelChecked && Mic == MicState.Ready)
        {
            _modelChecked = true;
            try { if (!await voice.IsModelInstalledAsync(CancellationToken.None)) Mic = MicState.NeedsModel; }
            catch (Exception e) { UiLog.Error("speech model check", e); Mic = MicState.NeedsModel; }
        }
        return true;
    }

    /// <summary>Called about once a second while recording so the elapsed time in <see cref="MicHint"/> moves.</summary>
    public void RefreshElapsed() { if (Mic == MicState.Recording) Raise(nameof(MicHint)); }

    /// <summary>Mic button or Space pressed: starts recording. Never starts the model download (that's a click,
    /// <see cref="DownloadModelAsync"/>).</summary>
    public Task PressMicAsync()
    {
        if (voice is null || _saving || Mic != MicState.Ready) return Task.CompletedTask;
        try
        {
            voice.Begin();
            ClearError();
            _recordingSince = clock.GetUtcNow();
            Mic = MicState.Recording;
        }
        catch (Exception e)
        {
            UiLog.Error("microphone", e);
            ShowError((e as MicrophoneProblemException)?.Problem switch
            {
                MicProblem.NotFound => NoMicrophone,
                MicProblem.Blocked => MicrophoneBlocked,
                _ => MicrophoneFailed,
            });
        }
        return Task.CompletedTask;
    }

    /// <summary>Mic button or Space released, focus lost, or the recorder stopped by itself (time limit, device
    /// lost).</summary>
    public async Task ReleaseMicAsync()
    {
        if (voice is null || Mic != MicState.Recording) return;
        Mic = MicState.Transcribing;
        var forMeeting = _meeting;
        try
        {
            var said = await voice.EndAsync(CancellationToken.None);
            if (!ReferenceEquals(forMeeting, _meeting)) return; // dismissed meanwhile: drop it
            if (said.Length > 0) Text = Text.Trim().Length == 0 ? said : $"{Text.TrimEnd()} {said}";
            else ShowError(NothingHeard);
        }
        catch (Exception e)
        {
            UiLog.Error("transcribe", e);
            ShowError(VcRuntime.IsMissing(e) ? VcRuntime.MissingMessage : TranscribeFailed);
        }
        finally { Mic = MicState.Ready; }
    }

    /// <summary>Stops a recording and throws the audio away; the prompt and its text stay.</summary>
    public void CancelRecording()
    {
        if (Mic != MicState.Recording) return;
        voice?.Cancel();
        Mic = MicState.Ready;
    }

    /// <summary>Esc: cancels a recording first; otherwise it's Nothing.</summary>
    public void Escape()
    {
        if (Mic == MicState.Recording) CancelRecording();
        else Dismiss();
    }

    /// <summary>Mic clicked while the model is missing, or Retry: the one-off download. The prompt stays open
    /// meanwhile.</summary>
    public async Task DownloadModelAsync()
    {
        if (voice is null || Mic != MicState.NeedsModel) return;
        using var cancel = _download = new CancellationTokenSource();
        Mic = MicState.Downloading;
        DownloadProgress = 0;
        ClearError();
        try
        {
            await voice.InstallModelAsync(new Progress<double>(p => { if (Mic == MicState.Downloading) DownloadProgress = p; }),
                cancel.Token);
            Mic = MicState.Ready;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Mic = MicState.NeedsModel;
        }
        catch (Exception e)
        {
            UiLog.Error("speech model download", e);
            Mic = MicState.NeedsModel;
            ShowError(DownloadFailed);
            CanRetryDownload = true;
        }
        finally { _download = null; }
    }

    /// <summary>Cancel during the download. What's downloaded so far is kept for next time.</summary>
    public void CancelDownload() => _download?.Cancel();

    /// <summary>Add: saves the text as a task and closes. On failure the text is kept and the error shown.</summary>
    public async Task AddAsync()
    {
        if (!CanAdd || _meeting is null) return;
        var message = MeetingCaptureFactory.Create(Text, _meeting, clock.GetLocalNow());
        if (message is null) return;
        _saving = true;
        Raise(nameof(CanAdd)); Raise(nameof(IsBusy)); Raise(nameof(CanUseMic));
        try
        {
            await sink.SaveAsync(message, CaptureOrigin.Typed, CancellationToken.None);
            _saving = false;
            Close();
        }
        catch (Exception e)
        {
            UiLog.Error("meeting capture save", e);
            ShowError(NotSaved);
        }
        finally
        {
            _saving = false;
            Raise(nameof(CanAdd)); Raise(nameof(IsBusy)); Raise(nameof(CanUseMic));
        }
    }

    /// <summary>Nothing, or the auto-hide: discards any recording and closes. A running download carries on.</summary>
    public void Dismiss()
    {
        if (_saving) return;
        CancelRecording();
        Close();
    }

    private void ShowError(string message) { CanRetryDownload = false; Error = message; }

    private void ClearError() { CanRetryDownload = false; Error = null; }

    private void Close()
    {
        _meeting = null;
        Text = "";
        ClearError();
        Raise(nameof(Meeting)); Raise(nameof(Heading)); Raise(nameof(DismissLabel)); Raise(nameof(IsOpen));
        Closed?.Invoke();
    }
}
