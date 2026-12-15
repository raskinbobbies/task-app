using TaskApp.Speech.Testing;

namespace TaskApp.Speech.Tests;

/// <summary>The <c>--fake-voice</c> microphone: a WAV file through the real recorder.</summary>
public class WavFileMicrophoneTests : IDisposable
{
    private readonly string _wav = Path.Combine(Path.GetTempPath(), "task-fake-voice-" + Guid.NewGuid().ToString("N") + ".wav");

    public void Dispose()
    {
        File.Delete(_wav);
        File.Delete(_wav + ".txt");
    }

    /// <summary>A 16-bit mono WAV of <paramref name="seconds"/> seconds of a tone at <paramref name="rate"/> Hz.</summary>
    private void WriteWav(int rate, double seconds)
    {
        using var stream = File.Create(_wav);
        using var w = new BinaryWriter(stream);
        var count = (int)(rate * seconds);
        w.Write("RIFF"u8); w.Write(36 + count * 2); w.Write("WAVEfmt "u8);
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(count * 2);
        for (var i = 0; i < count; i++) w.Write((short)(8000 * Math.Sin(2 * Math.PI * 440 * i / rate)));
    }

    [Fact]
    public async Task The_recorder_hears_the_whole_file_resampled_to_16k()
    {
        WriteWav(rate: 44_100, seconds: 1);
        using var recorder = new PushToTalkRecorder(() => new WavFileMicrophone(_wav));

        recorder.Start();
        await Task.Delay(300); // the file arrives at once; the recorder goes on until it is stopped
        var audio = await recorder.StopAsync();

        Assert.InRange(audio.Length, 15_900, 16_100);
        Assert.Contains(audio, s => Math.Abs(s) > 0.1f);
    }

    [Fact]
    public async Task A_file_longer_than_the_limit_stops_the_recording_there()
    {
        WriteWav(rate: 16_000, seconds: 3);
        using var recorder = new PushToTalkRecorder(() => new WavFileMicrophone(_wav), TimeSpan.FromSeconds(1));
        var limit = new TaskCompletionSource();
        recorder.LimitReached += (_, _) => limit.TrySetResult();

        recorder.Start();
        await limit.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var audio = await recorder.StopAsync();

        Assert.Equal(16_000, audio.Length);
    }

    /// <summary>Writes the WAV bytes as given, for headers <see cref="WriteWav"/> won't make.</summary>
    private void WriteRaw(Action<BinaryWriter> write)
    {
        using var stream = File.Create(_wav);
        using var w = new BinaryWriter(stream);
        write(w);
    }

    [Fact]
    public async Task A_stop_straight_after_the_start_still_gets_the_whole_file()
    {
        WriteWav(rate: 16_000, seconds: 2);
        using var recorder = new PushToTalkRecorder(() => new WavFileMicrophone(_wav));

        recorder.Start();
        var audio = await recorder.StopAsync(); // no wait: the file is delivered before the stop is reported

        Assert.Equal(32_000, audio.Length);
    }

    [Fact]
    public async Task Chunks_before_the_data_chunk_are_skipped()
    {
        WriteRaw(w =>
        {
            w.Write("RIFF"u8); w.Write(4 + 24 + 12 + 8 + 3200); w.Write("WAVE"u8);
            w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(16_000); w.Write(32_000); w.Write((short)2); w.Write((short)16);
            w.Write("LIST"u8); w.Write(4); w.Write("INFO"u8);
            w.Write("data"u8); w.Write(3200);
            for (var i = 0; i < 1600; i++) w.Write((short)(8000 * Math.Sin(2 * Math.PI * 440 * i / 16_000)));
        });
        using var recorder = new PushToTalkRecorder(() => new WavFileMicrophone(_wav));

        recorder.Start();
        var audio = await recorder.StopAsync();

        Assert.Equal(1600, audio.Length);
        Assert.Contains(audio, s => Math.Abs(s) > 0.1f);
    }

    [Fact]
    public void A_file_that_ends_before_its_data_chunk_says_is_refused_by_name()
    {
        WriteRaw(w =>
        {
            w.Write("RIFF"u8); w.Write(36 + 32_000); w.Write("WAVEfmt "u8);
            w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(16_000); w.Write(32_000); w.Write((short)2); w.Write((short)16);
            w.Write("data"u8); w.Write(32_000);
            w.Write(new byte[1000]); // a second of audio promised, 1000 bytes there
        });

        var e = Assert.Throws<InvalidDataException>(() => new WavFileMicrophone(_wav));
        Assert.Contains("truncated", e.Message);
    }

    [Fact]
    public void A_header_cut_short_or_a_file_that_is_not_a_wav_is_refused()
    {
        WriteRaw(w => w.Write("RIFF"u8));
        Assert.Throws<InvalidDataException>(() => new WavFileMicrophone(_wav));

        WriteRaw(w => w.Write("this is not a wav file at all, only text"u8));
        Assert.Throws<InvalidDataException>(() => new WavFileMicrophone(_wav));
    }

    [Fact]
    public void A_format_the_recorder_can_not_read_is_refused_when_opened()
    {
        WriteRaw(w => // A-law (6), 8-bit: neither PCM nor float
        {
            w.Write("RIFF"u8); w.Write(36 + 800); w.Write("WAVEfmt "u8);
            w.Write(16); w.Write((short)6); w.Write((short)1); w.Write(8000); w.Write(8000); w.Write((short)1); w.Write((short)8);
            w.Write("data"u8); w.Write(800); w.Write(new byte[800]);
        });
        Assert.Throws<NotSupportedException>(() => new WavFileMicrophone(_wav));

        using var recorder = new PushToTalkRecorder(() => new WavFileMicrophone(_wav));
        Assert.Throws<MicrophoneUnavailableException>(recorder.Start); // what the app sees
    }

    [Fact]
    public async Task The_fixture_recognizer_says_what_the_text_file_beside_the_wav_holds_and_nothing_without_it()
    {
        var recognizer = new FixtureSpeechRecognizer(_wav);
        Assert.Equal("", await recognizer.TranscribeAsync(new float[100]));

        File.WriteAllText(_wav + ".txt", "Book the venue for March\n");
        Assert.Equal("Book the venue for March", await recognizer.TranscribeAsync(new float[100]));
        Assert.Equal("", await recognizer.TranscribeAsync(ReadOnlyMemory<float>.Empty));
    }

    [Fact]
    public void A_missing_file_is_an_error_when_the_recorder_opens_it()
    {
        using var recorder = new PushToTalkRecorder(() => new WavFileMicrophone(_wav));
        Assert.Throws<MicrophoneUnavailableException>(recorder.Start);
    }
}
