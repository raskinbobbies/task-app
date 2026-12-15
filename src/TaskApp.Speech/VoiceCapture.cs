namespace TaskApp.Speech;

/// <summary>Push-to-talk capture to text: <see cref="Begin"/> on key down, <see cref="EndAsync"/> on key up.</summary>
public sealed class VoiceCapture(PushToTalkRecorder recorder, ISpeechRecognizer recognizer)
{
    public bool IsRecording => recorder.State != RecorderState.Idle;

    public void Begin() => recorder.Start();

    /// <summary>Stops recording and returns the transcript ("" when nothing was said). The audio is cleared afterwards.</summary>
    public async Task<string> EndAsync(CancellationToken ct = default)
    {
        var audio = await recorder.StopAsync(ct).ConfigureAwait(false);
        try
        {
            return audio.Length == 0 ? "" : (await recognizer.TranscribeAsync(audio, ct).ConfigureAwait(false)).Trim();
        }
        finally
        {
            Array.Clear(audio);
        }
    }

    /// <summary>Stops recording and discards the audio.</summary>
    public void Cancel() => recorder.Cancel();
}
