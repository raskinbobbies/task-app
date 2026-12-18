using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Ui.Meetings;

namespace TaskApp.Ui.Capture;

/// <summary>
/// Push-to-talk for the quick-capture box (Ctrl+Alt+Space): the same on-device speech (<see cref="IVoiceInput"/>, the
/// app's one MeetingVoice) and the same states, words and download flow as the meeting prompt. What is said goes after
/// the draft in <see cref="Text"/>. Also coordinates cancellable background distillation of long/multi-line clipboard
/// pastes via <see cref="IClipboardTaskExtractor"/> so the box opens immediately and swaps in a clean 1-line title
/// without overwriting manual edits.
/// <para>
/// A recording never outlives the box: hiding it, Esc or the window losing focus cancels the recording (the audio is
/// thrown away, the draft stays); a focus move inside the box (Tab off the mic) stops it and writes it down.
/// </para>
/// </summary>
public sealed class QuickCaptureViewModel(
    IVoiceInput? voice,
    TimeProvider clock,
    IClipboardTaskExtractor? clipboardExtractor = null) : Observable
{
    private string _text = "";
    private MicState _mic = voice is null ? MicState.Unavailable : MicState.Ready;
    private double _progress;
    private string? _error;
    private bool _canRetry;
    private bool _saving;
    private bool _modelChecked;
    private DateTimeOffset _recordingSince;
    private CancellationTokenSource? _download;

    private CancellationTokenSource? _distillCts;
    private int _distillGeneration;
    private int _draftGeneration; // bumped when the draft is reset/discarded: a late transcript is then ignored
    private bool _isDistilling;
    private bool _settingTextProgrammatically;
    private bool _userEditedDuringDistill;
    private string? _distillSourceText;
    private string? _attachedNotes;
    private string? _extractedRequester;
    private DateTimeOffset? _extractedDueAt;

    /// <summary>The draft, bound two-way to the capture box.</summary>
    public string Text
    {
        get => _text;
        set
        {
            if (!Set(ref _text, value ?? "")) return;
            Raise(nameof(CanAdd)); Raise(nameof(HasDraft));
            if (!_settingTextProgrammatically && _distillCts is not null)
            {
                _userEditedDuringDistill = true;
                CancelDistillation();
            }
        }
    }

    public bool IsDistilling
    {
        get => _isDistilling;
        private set
        {
            if (!Set(ref _isDistilling, value)) return;
            Raise(nameof(DistillHint));
            Raise(nameof(ShowDistillBar));
        }
    }

    /// <summary>Original pasted clipboard text attached as the task's note after smart distillation.</summary>
    public string? AttachedNotes
    {
        get => _attachedNotes;
        private set
        {
            if (!Set(ref _attachedNotes, value)) return;
            Raise(nameof(HasAttachedNotes)); Raise(nameof(HasDraft));
            Raise(nameof(DistillHint));
            Raise(nameof(ShowDistillBar));
        }
    }

    public bool HasAttachedNotes => !string.IsNullOrEmpty(AttachedNotes);

    public string? ExtractedRequester
    {
        get => _extractedRequester;
        private set => Set(ref _extractedRequester, value);
    }

    public DateTimeOffset? ExtractedDueAt
    {
        get => _extractedDueAt;
        private set => Set(ref _extractedDueAt, value);
    }

    public bool ShowDistillBar => IsDistilling || HasAttachedNotes;

    public string DistillHint => IsDistilling
        ? "Summarizing pasted text…"
        : HasAttachedNotes
            ? "Full pasted text attached as note"
            : "";

    public MicState Mic
    {
        get => _mic;
        private set
        {
            if (!Set(ref _mic, value)) return;
            Raise(nameof(MicHint)); Raise(nameof(CanAdd)); Raise(nameof(IsDownloading)); Raise(nameof(IsRecording));
            Raise(nameof(CanUseMic)); Raise(nameof(ShowMic)); Raise(nameof(IsVoiceBusy));
            Raise(nameof(ShowMicStatus)); Raise(nameof(PlaceholderText));
        }
    }

    public double DownloadProgress
    {
        get => _progress;
        private set { if (Set(ref _progress, value)) Raise(nameof(MicHint)); }
    }

    public bool IsDownloading => Mic == MicState.Downloading;
    public bool IsRecording => Mic == MicState.Recording;

    /// <summary>Recording or writing it down: the box can't be saved yet.</summary>
    public bool IsVoiceBusy => Mic is MicState.Recording or MicState.Transcribing;

    /// <summary>The mic button is shown at all (hidden when voice isn't available on this PC).</summary>
    public bool ShowMic => Mic != MicState.Unavailable;

    /// <summary>The mic button can be pressed: not while transcribing, downloading or saving.</summary>
    public bool CanUseMic => !_saving && Mic is MicState.Ready or MicState.NeedsModel or MicState.Recording;

    /// <summary>Set by the box while a save runs: the text is locked, so the mic is too.</summary>
    public bool IsSaving
    {
        get => _saving;
        set { if (Set(ref _saving, value)) { Raise(nameof(CanUseMic)); Raise(nameof(CanAdd)); } }
    }

    /// <summary>Add task can run: some text, not saving, and no recording or transcription under way.</summary>
    public bool CanAdd => !_saving && Text.Trim().Length > 0 && !IsVoiceBusy;

    /// <summary>A mic or download error, shown in the error style.</summary>
    public string? Error { get => _error; private set { if (Set(ref _error, value)) { Raise(nameof(HasError)); Raise(nameof(ShowMicStatus)); } } }
    public bool HasError => !string.IsNullOrEmpty(Error);

    /// <summary>The error is a failed download: show Try again.</summary>
    public bool CanRetryDownload { get => _canRetry; private set => Set(ref _canRetry, value); }

    /// <summary>The voice row under the box: only while voice is doing something or has failed.</summary>
    public bool ShowMicStatus => Mic is MicState.Recording or MicState.Transcribing or MicState.Downloading || HasError;

    /// <summary>Discard is offered only when there is a draft (typed text or attached pasted notes).</summary>
    public bool HasDraft => !string.IsNullOrEmpty(Text) || HasAttachedNotes;

    public string PlaceholderText => Mic is MicState.Ready or MicState.Recording or MicState.Transcribing
        ? "Type a task, or hold Space to talk…"
        : "Type a task…";

    public string MicHint => Mic switch
    {
        MicState.NeedsModel => $"Click the mic to download the speech model ({voice?.ModelSizeText}, once; stays on this PC)",
        MicState.Downloading => $"Downloading the speech model… {DownloadProgress:P0}",
        MicState.Recording => $"Listening… {Clock(clock.GetUtcNow() - _recordingSince)} / {Clock(voice!.MaxRecording)} — let go to stop",
        MicState.Transcribing => "Transcribing…",
        MicState.Unavailable => "",
        _ => "Hold Space or mic to talk",
    };

    private static string Clock(TimeSpan t) => t < TimeSpan.Zero ? "0:00" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    /// <summary>The box is opening: checks once whether the speech model is there (again while it isn't, so a model
    /// downloaded from the meeting prompt is picked up). Clears an old mic error.</summary>
    public async Task OpenedAsync()
    {
        ClearError();
        if (voice is null) return;
        if (Mic == MicState.NeedsModel || (Mic == MicState.Ready && !_modelChecked))
        {
            _modelChecked = true;
            try { Mic = await voice.IsModelInstalledAsync(CancellationToken.None) ? MicState.Ready : MicState.NeedsModel; }
            catch (Exception e) { UiLog.Error("speech model check", e); Mic = MicState.NeedsModel; }
        }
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
                MicProblem.NotFound => MeetingPromptViewModel.NoMicrophone,
                MicProblem.Blocked => MeetingPromptViewModel.MicrophoneBlocked,
                _ => MeetingPromptViewModel.MicrophoneFailed,
            });
        }
        return Task.CompletedTask;
    }

    /// <summary>Mic button or Space released, or the recorder stopped by itself (time limit, device lost): writes it
    /// down and puts it after the draft.</summary>
    public async Task ReleaseMicAsync()
    {
        if (voice is null || Mic != MicState.Recording) return;
        Mic = MicState.Transcribing;
        var draft = _draftGeneration;
        try
        {
            var said = (await voice.EndAsync(CancellationToken.None)).Trim();
            if (draft != _draftGeneration) return; // discarded while transcribing: the late text isn't wanted
            if (said.Length > 0) Text = Append(Text, said);
            else ShowError(MeetingPromptViewModel.NothingHeard);
        }
        catch (Exception e)
        {
            UiLog.Error("transcribe", e);
            if (draft != _draftGeneration) return;
            ShowError(VcRuntime.IsMissing(e) ? VcRuntime.MissingMessage : MeetingPromptViewModel.TranscribeFailed);
        }
        finally { Mic = MicState.Ready; }
    }

    /// <summary>The draft with <paramref name="said"/> after it: a space after a line of text, nothing extra after a
    /// draft that already ends in a line break.</summary>
    public static string Append(string draft, string said)
    {
        if (draft.Trim().Length == 0) return said;
        var kept = draft.TrimEnd(' ', '\t');
        return kept.EndsWith('\n') ? kept + said : $"{draft.TrimEnd()} {said}";
    }

    /// <summary>Focus moved off the mic or the empty box inside the window: stop and write it down.</summary>
    public Task StopTalking() => ReleaseMicAsync();

    /// <summary>Stops a recording and throws the audio away; the draft stays.</summary>
    public void CancelRecording()
    {
        if (Mic != MicState.Recording) return;
        voice?.Cancel();
        Mic = MicState.Ready;
    }

    /// <summary>Esc: cancels a recording and returns true (the box stays); false when there was none to cancel (the
    /// box hides).</summary>
    public bool Escape()
    {
        if (Mic != MicState.Recording) return false;
        CancelRecording();
        return true;
    }

    /// <summary>Mic clicked while the model is missing: the one-off download, with progress, Cancel and Try again.</summary>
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
            ShowError(MeetingPromptViewModel.DownloadFailed);
            CanRetryDownload = true;
        }
        finally { _download = null; }
    }

    /// <summary>Cancel during the download. What's downloaded so far is kept for next time.</summary>
    public void CancelDownload() => _download?.Cancel();

    /// <summary>Try again after a failed download.</summary>
    public Task RetryDownload() => DownloadModelAsync();

    /// <summary>Sets <see cref="Text"/> from a clipboard paste without marking it as a manual user edit.</summary>
    public void SetClipboardText(string text) => SetTextProgrammatically(text);

    /// <summary>
    /// Runs local Qwen distillation in the background for multi-line or long clipboard text.
    /// Short 1-line pastes skip distillation. If the user edits <see cref="Text"/>, presses Esc, or discards before
    /// completion, the result is ignored cleanly.
    /// </summary>
    public async Task DistillClipboardAsync(string clipboardText)
    {
        CancelDistillation();
        ClearDistilledMetadata();

        if (clipboardExtractor is null || !ClipboardTaskExtractor.ShouldDistill(clipboardText))
            return;

        var trimmed = clipboardText.Trim();
        if (trimmed.Length == 0)
            return;

        if (_text.Length == 0)
            SetTextProgrammatically(trimmed);

        var generation = ++_distillGeneration;
        var cts = _distillCts = new CancellationTokenSource();
        var expectedSource = _text;
        _distillSourceText = expectedSource;
        _userEditedDuringDistill = false;
        IsDistilling = true;

        try
        {
            var result = await clipboardExtractor.DistillAsync(trimmed, clock.GetLocalNow(), cts.Token);
            if (generation != _distillGeneration || cts.IsCancellationRequested || _userEditedDuringDistill)
                return;
            if (result is null || string.IsNullOrWhiteSpace(result.Title))
                return;
            if (!string.Equals(_text, expectedSource, StringComparison.Ordinal))
                return;

            AttachedNotes = trimmed;
            ExtractedRequester = result.Requester;
            ExtractedDueAt = result.DueAt;
            SetTextProgrammatically(result.Title);
        }
        catch (OperationCanceledException)
        {
            // Cancelled cleanly on Esc, Discard, or manual edit.
        }
        catch (Exception ex)
        {
            UiLog.Error("clipboard distill", ex);
        }
        finally
        {
            if (generation == _distillGeneration)
            {
                IsDistilling = false;
                if (ReferenceEquals(_distillCts, cts))
                    _distillCts = null;
            }
            cts.Dispose();
        }
    }

    /// <summary>Reverts <see cref="Text"/> back to the original raw pasted text and clears distilled metadata.</summary>
    public void UseRawText()
    {
        CancelDistillation();
        var raw = _distillSourceText ?? AttachedNotes;
        ClearDistilledMetadata();
        if (raw is not null)
            SetTextProgrammatically(raw);
    }

    /// <summary>Cancels any in-flight clipboard distillation without discarding the draft.</summary>
    public void CancelDistillation()
    {
        _distillGeneration++;
        var cts = _distillCts;
        _distillCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        IsDistilling = false;
    }

    /// <summary>Cancels any in-flight distillation and clears attached notes and extracted fields.</summary>
    public void ResetClipboardDistillation()
    {
        _draftGeneration++;
        CancelDistillation();
        ClearDistilledMetadata();
    }

    /// <summary>Builds origin-aware capture metadata for saving a clipboard capture (null for plain typed captures).</summary>
    public CaptureMetadata? BuildCaptureMetadata(CaptureOrigin origin)
    {
        if (origin == CaptureOrigin.Typed)
            return null;

        return new CaptureMetadata(
            Requester: ExtractedRequester,
            DueAt: ExtractedDueAt,
            AttachedNotes: AttachedNotes,
            SourceKind: CaptureMessageFactory.SourceKindFor(origin));
    }

    private void SetTextProgrammatically(string value)
    {
        _settingTextProgrammatically = true;
        try { Text = value; }
        finally { _settingTextProgrammatically = false; }
    }

    private void ClearDistilledMetadata()
    {
        _distillSourceText = null;
        _userEditedDuringDistill = false;
        AttachedNotes = null;
        ExtractedRequester = null;
        ExtractedDueAt = null;
    }

    private void ShowError(string message) { CanRetryDownload = false; Error = message; }

    private void ClearError() { CanRetryDownload = false; Error = null; }
}
