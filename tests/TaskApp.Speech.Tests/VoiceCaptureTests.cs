using System.Runtime.InteropServices;
using NAudio.Wave;

namespace TaskApp.Speech.Tests;

/// <summary>Contract between the recorder, a recognizer and callers, with a fake recognizer.</summary>
public class VoiceCaptureTests
{
    private sealed class FakeRecognizer(string reply) : ISpeechRecognizer
    {
        public List<float[]> Copies { get; } = [];
        public float[]? Original { get; private set; }

        public Task<string> TranscribeAsync(ReadOnlyMemory<float> audio, CancellationToken ct = default)
        {
            Copies.Add(audio.ToArray());
            Assert.True(MemoryMarshal.TryGetArray(audio, out var segment));
            Original = segment.Array;
            return Task.FromResult(reply);
        }
    }

    [Fact]
    public async Task Recognizer_gets_mono_16k_audio_and_the_caller_gets_the_trimmed_transcript()
    {
        var mic = new FakeMicrophone(new WaveFormatExtensible(48_000, 32, 2));
        var recognizer = new FakeRecognizer("  Send Dana the Q3 deck by Friday. ");
        var capture = new VoiceCapture(new PushToTalkRecorder(() => mic), recognizer);

        capture.Begin();
        Assert.True(capture.IsRecording);
        mic.Feed(new byte[48_000 * 2 * sizeof(float)]); // one second
        var text = await capture.EndAsync();

        Assert.Equal("Send Dana the Q3 deck by Friday.", text);
        Assert.False(capture.IsRecording);
        Assert.InRange(Assert.Single(recognizer.Copies).Length, 15_900, 16_100);
    }

    [Fact]
    public async Task Audio_buffer_is_cleared_after_transcription()
    {
        var mic = new FakeMicrophone(new WaveFormat(16_000, 16, 1));
        var recognizer = new FakeRecognizer("ok");
        var capture = new VoiceCapture(new PushToTalkRecorder(() => mic), recognizer);
        var loud = Enumerable.Repeat((byte)0x40, 3200).ToArray();

        capture.Begin();
        mic.Feed(loud);
        await capture.EndAsync();

        Assert.Contains(recognizer.Copies[0], s => s != 0);
        Assert.All(recognizer.Original!, s => Assert.Equal(0f, s));
    }

    [Fact]
    public async Task Nothing_recorded_skips_the_recognizer()
    {
        var mic = new FakeMicrophone(new WaveFormat(16_000, 16, 1));
        var recognizer = new FakeRecognizer("should not be called");
        var capture = new VoiceCapture(new PushToTalkRecorder(() => mic), recognizer);

        capture.Begin();
        Assert.Equal("", await capture.EndAsync());
        Assert.Empty(recognizer.Copies);
    }
}
