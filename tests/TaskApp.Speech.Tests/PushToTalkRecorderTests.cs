using NAudio.Wave;

namespace TaskApp.Speech.Tests;

public class PushToTalkRecorderTests
{
    private static readonly WaveFormat Pcm16k = new(16_000, 16, 1);

    [Fact]
    public async Task Start_then_stop_returns_the_recorded_audio_and_releases_the_device()
    {
        var mic = new FakeMicrophone(Pcm16k);
        using var recorder = new PushToTalkRecorder(() => mic);

        recorder.Start();
        Assert.Equal(RecorderState.Recording, recorder.State);
        Assert.True(mic.Started);
        mic.Feed(new byte[3200]);
        mic.Feed(new byte[3200]);

        var audio = await recorder.StopAsync();

        Assert.Equal(3200, audio.Length);
        Assert.Equal(RecorderState.Idle, recorder.State);
        Assert.True(mic.Disposed);
    }

    [Fact]
    public async Task Stop_waits_for_the_device_to_finish()
    {
        var mic = new FakeMicrophone(Pcm16k) { StopsLater = true };
        using var recorder = new PushToTalkRecorder(() => mic);
        recorder.Start();
        mic.Feed(new byte[320]);

        var stop = recorder.StopAsync();
        Assert.Equal(RecorderState.Stopping, recorder.State);
        Assert.False(stop.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => recorder.Start());

        mic.RaiseStopped();
        Assert.Equal(160, (await stop).Length);
        Assert.Equal(RecorderState.Idle, recorder.State);
    }

    [Fact]
    public async Task Each_start_opens_a_fresh_device()
    {
        var opened = 0;
        using var recorder = new PushToTalkRecorder(() => { opened++; return new FakeMicrophone(Pcm16k); });

        recorder.Start();
        await recorder.StopAsync();
        recorder.Start();
        recorder.Cancel();

        Assert.Equal(2, opened);
        Assert.Equal(RecorderState.Idle, recorder.State);
    }

    [Fact]
    public async Task Stop_or_start_in_the_wrong_state_throws()
    {
        var mic = new FakeMicrophone(Pcm16k);
        using var recorder = new PushToTalkRecorder(() => mic);

        await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.StopAsync());
        recorder.Start();
        Assert.Throws<InvalidOperationException>(() => recorder.Start());
        recorder.Cancel();
        recorder.Cancel(); // idempotent
    }

    [Fact]
    public async Task Hitting_the_limit_stops_the_device_keeps_the_audio_and_ignores_the_rest()
    {
        var mic = new FakeMicrophone(Pcm16k) { StopsLater = true };
        using var recorder = new PushToTalkRecorder(() => mic, TimeSpan.FromSeconds(1));
        var limitRaised = 0;
        recorder.LimitReached += (_, _) => limitRaised++;
        recorder.Start();

        mic.Feed(new byte[20_000]);
        mic.Feed(new byte[20_000]);
        Assert.False(mic.Started);
        mic.Feed(new byte[20_000]);
        mic.RaiseStopped();

        Assert.Equal(1, limitRaised);
        Assert.Equal(SpeechAudio.SampleRate, (await recorder.StopAsync()).Length);
    }

    [Fact]
    public void Cancel_discards_audio_and_releases_the_device()
    {
        var mic = new FakeMicrophone(Pcm16k);
        using var recorder = new PushToTalkRecorder(() => mic);
        recorder.Start();
        mic.Feed(new byte[320]);

        recorder.Cancel();

        Assert.Equal(RecorderState.Idle, recorder.State);
        Assert.False(mic.Started);
        Assert.True(mic.Disposed);
    }

    [Fact]
    public async Task Device_that_fails_to_start_or_while_recording_gives_MicrophoneUnavailable()
    {
        var broken = new FakeMicrophone(Pcm16k) { FailOnStart = new UnauthorizedAccessException("denied") };
        using var recorder = new PushToTalkRecorder(() => broken);
        var e = Assert.Throws<MicrophoneUnavailableException>(() => recorder.Start());
        Assert.IsType<UnauthorizedAccessException>(e.InnerException);
        Assert.Equal(RecorderState.Idle, recorder.State);
        Assert.True(broken.Disposed);

        var flaky = new FakeMicrophone(Pcm16k) { StopsLater = true };
        using var recorder2 = new PushToTalkRecorder(() => flaky);
        recorder2.Start();
        var stop = recorder2.StopAsync();
        flaky.RaiseStopped(new IOException("unplugged"));
        await Assert.ThrowsAsync<MicrophoneUnavailableException>(() => stop);
        Assert.Equal(RecorderState.Idle, recorder2.State);
    }

    [Fact]
    public async Task Cancelling_stop_discards_the_recording()
    {
        var mic = new FakeMicrophone(Pcm16k) { StopsLater = true };
        using var recorder = new PushToTalkRecorder(() => mic);
        recorder.Start();
        using var cts = new CancellationTokenSource();

        var stop = recorder.StopAsync(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop);
        Assert.Equal(RecorderState.Idle, recorder.State);
        Assert.True(mic.Disposed);
    }

    [Fact]
    public async Task Cancel_while_stop_waits_ends_the_stop_and_does_not_touch_the_next_recording()
    {
        var mics = new List<FakeMicrophone>();
        using var recorder = new PushToTalkRecorder(() =>
        {
            var m = new FakeMicrophone(Pcm16k) { StopsLater = true };
            mics.Add(m);
            return m;
        });
        recorder.Start();
        var stop = recorder.StopAsync(); // key up
        recorder.Cancel();               // then Esc / window closed

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop);

        recorder.Start();
        mics[0].RaiseStopped(); // late event from the old device is ignored
        Assert.Equal(RecorderState.Recording, recorder.State);
        Assert.False(mics[1].Disposed);
        recorder.Cancel();
    }

    [Fact]
    public async Task Device_lost_while_recording_raises_DeviceLost_and_stop_returns_the_partial_audio()
    {
        var mic = new FakeMicrophone(Pcm16k);
        using var recorder = new PushToTalkRecorder(() => mic);
        DeviceLostEventArgs? lost = null;
        recorder.DeviceLost += (_, e) => lost = e;
        recorder.Start();
        mic.Feed(new byte[640]);

        var unplugged = new IOException("unplugged");
        mic.RaiseStopped(unplugged);

        Assert.Same(unplugged, lost?.Error);
        Assert.Equal(RecorderState.Recording, recorder.State);
        Assert.Equal(320, (await recorder.StopAsync()).Length);
    }

    [Fact]
    public async Task Normal_stop_and_limit_do_not_raise_DeviceLost()
    {
        var mic = new FakeMicrophone(Pcm16k);
        using var recorder = new PushToTalkRecorder(() => mic, TimeSpan.FromSeconds(1));
        var lost = 0;
        recorder.DeviceLost += (_, _) => lost++;
        recorder.Start();
        mic.Feed(new byte[40_000]);
        await recorder.StopAsync();

        Assert.Equal(0, lost);
    }

    [Fact]
    public async Task Stereo_float_limit_keeps_exactly_max_duration()
    {
        var mic = new FakeMicrophone(new WaveFormatExtensible(48_000, 32, 2)) { StopsLater = true };
        using var recorder = new PushToTalkRecorder(() => mic, TimeSpan.FromSeconds(1));
        var limitRaised = 0;
        recorder.LimitReached += (_, _) => limitRaised++;
        recorder.Start();

        var chunk = new byte[4_800 * 8]; // 100 ms
        for (var i = 0; i < 4_800 * 2; i++) BitConverter.TryWriteBytes(chunk.AsSpan(i * 4), 0.25f);
        for (var i = 0; i < 15; i++) mic.Feed(chunk);
        mic.RaiseStopped();

        var audio = await recorder.StopAsync();
        Assert.Equal(1, limitRaised);
        Assert.InRange(audio.Length, 15_900, SpeechAudio.SampleRate);
        Assert.InRange(audio[8_000], 0.24f, 0.26f);
    }

    [Fact]
    public void Unsupported_device_format_gives_MicrophoneUnavailable()
    {
        var mic = new FakeMicrophone(WaveFormat.CreateALawFormat(8_000, 1));
        using var recorder = new PushToTalkRecorder(() => mic);

        var e = Assert.Throws<MicrophoneUnavailableException>(() => recorder.Start());
        Assert.IsType<NotSupportedException>(e.InnerException);
        Assert.True(mic.Disposed);
    }
}
