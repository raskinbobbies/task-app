namespace TaskApp.Speech;

/// <summary>Turns recorded speech into text, on the device.</summary>
public interface ISpeechRecognizer
{
    /// <summary>
    /// Transcribes mono 16 kHz float PCM (see <see cref="SpeechAudio.SampleRate"/>). Returns an empty string when the
    /// audio holds no speech. Never sends audio anywhere and never writes it to disk.
    /// </summary>
    Task<string> TranscribeAsync(ReadOnlyMemory<float> audio, CancellationToken ct = default);
}
