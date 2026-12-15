using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace TaskApp.Speech;

public enum RecorderState { Idle, Recording, Stopping }

/// <summary>The microphone could not be opened, uses an unsupported format, or failed before recording anything
/// (no device, access denied in Windows privacy settings, device unplugged).</summary>
public sealed class MicrophoneUnavailableException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>The microphone stopped on its own while recording. <see cref="Error"/> is null when no error was reported.</summary>
public sealed class DeviceLostEventArgs(Exception? error) : EventArgs
{
    public Exception? Error { get; } = error;
}

/// <summary>
/// Push-to-talk microphone recording: <see cref="Start"/>, then <see cref="StopAsync"/> returns mono 16 kHz float PCM.
/// Audio is held in process memory only (downmixed to mono as it arrives) and cleared after conversion. Recording
/// stops by itself at <see cref="MaxDuration"/>; the audio up to the limit is kept and <see cref="LimitReached"/> is
/// raised. If the device stops on its own, <see cref="DeviceLost"/> is raised and <see cref="StopAsync"/> still returns
/// what was recorded.
/// </summary>
public sealed class PushToTalkRecorder(Func<IWaveIn> openDevice, TimeSpan? maxDuration = null) : IDisposable
{
    private readonly object _gate = new();
    private IWaveIn? _device;
    private WaveFormat? _format;
    private float[] _mono = [];
    private int _frames;
    private int _maxFrames;
    private TaskCompletionSource? _stopped;
    private Exception? _failure;
    private bool _stopRequested;
    private bool _limitHit;
    private int _generation;

    /// <summary>Records from the Windows default microphone (WASAPI shared mode). Windows only.</summary>
    public static PushToTalkRecorder ForDefaultMicrophone(TimeSpan? maxDuration = null) => OperatingSystem.IsWindows()
        ? new PushToTalkRecorder(() => new WasapiCapture(), maxDuration)
        : throw new PlatformNotSupportedException("Microphone recording is only available on Windows.");

    public TimeSpan MaxDuration { get; } = maxDuration ?? TimeSpan.FromMinutes(2);

    public RecorderState State { get; private set; }

    /// <summary>Recording stopped at <see cref="MaxDuration"/>. Raised on the capture thread: marshal to the UI
    /// thread before touching UI (e.g. <c>Dispatcher.BeginInvoke</c>). Never call <see cref="Cancel"/>, <see cref="Dispose"/>
    /// or <see cref="StopAsync"/> inside the handler: do it from the marshalled callback. Call <see cref="StopAsync"/>
    /// to get the audio.</summary>
    public event EventHandler? LimitReached;

    /// <summary>The device stopped without being asked (unplugged, driver error). Raised on the capture thread (or the
    /// device's synchronization context): marshal to the UI thread before touching UI (e.g. <c>Dispatcher.BeginInvoke</c>).
    /// Never call <see cref="Cancel"/>, <see cref="Dispose"/> or <see cref="StopAsync"/> inside the handler: do it from
    /// the marshalled callback. Call <see cref="StopAsync"/> to get the audio recorded so far.</summary>
    public event EventHandler<DeviceLostEventArgs>? DeviceLost;

    public void Start()
    {
        lock (_gate)
        {
            if (State != RecorderState.Idle) throw new InvalidOperationException($"Can't start while {State}.");
            IWaveIn? device = null;
            try
            {
                device = openDevice();
                _format = SpeechAudio.Normalize(device.WaveFormat);
                _maxFrames = (int)Math.Min(Array.MaxLength, (long)_format.SampleRate * (long)Math.Ceiling(MaxDuration.TotalSeconds));
                _frames = 0;
                _failure = null;
                _stopRequested = _limitHit = false;
                _stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                device.DataAvailable += OnData;
                device.RecordingStopped += OnStopped;
                _device = device;
                device.StartRecording();
                State = RecorderState.Recording;
            }
            catch (Exception e)
            {
                // StartRecording failed, so no capture thread is running and disposing under _gate is safe.
                (_device is null ? device : Teardown())?.Dispose();
                throw e is NotSupportedException
                    ? new MicrophoneUnavailableException("The microphone uses an audio format this app can't read.", e)
                    : new MicrophoneUnavailableException("Couldn't open the microphone. Check that one is connected and " +
                        "that desktop apps may use it (Windows Settings > Privacy & security > Microphone).", e);
            }
        }
    }

    /// <summary>Stops recording and returns the audio as mono 16 kHz float PCM. Throws
    /// <see cref="OperationCanceledException"/> if <see cref="Cancel"/> is called while it waits.</summary>
    public async Task<float[]> StopAsync(CancellationToken ct = default)
    {
        Task stopped;
        int generation;
        lock (_gate)
        {
            if (State != RecorderState.Recording) throw new InvalidOperationException($"Can't stop while {State}.");
            State = RecorderState.Stopping;
            stopped = _stopped!.Task;
            generation = _generation;
            RequestStop();
        }

        try
        {
            await stopped.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Cancel(generation);
            throw;
        }

        IWaveIn? toDispose = null;
        try
        {
            lock (_gate)
            {
                if (generation != _generation) throw new OperationCanceledException("The recording was cancelled.");
                try
                {
                    if (_failure is not null && _frames == 0)
                        throw new MicrophoneUnavailableException("The microphone stopped before recording anything.", _failure);
                    return SpeechAudio.Resample(_mono.AsSpan(0, _frames), _format!.SampleRate);
                }
                finally
                {
                    toDispose = Teardown();
                }
            }
        }
        finally
        {
            toDispose?.Dispose();
        }
    }

    /// <summary>Stops recording and discards the audio. Safe to call in any state; a pending
    /// <see cref="StopAsync"/> throws <see cref="OperationCanceledException"/>.</summary>
    public void Cancel() => Cancel(null);

    public void Dispose() => Cancel();

    private void Cancel(int? generation)
    {
        IWaveIn? toDispose;
        lock (_gate)
        {
            if (State == RecorderState.Idle || (generation is not null && generation != _generation)) return;
            RequestStop();
            toDispose = Teardown();
        }
        toDispose?.Dispose();
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        var raiseLimit = false;
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _device) || _limitHit) return;
            var format = _format!;
            var take = Math.Min(e.BytesRecorded / format.BlockAlign, _maxFrames - _frames);
            Grow(_frames + take);
            SpeechAudio.DownmixToMono(e.Buffer.AsSpan(0, take * format.BlockAlign), format, _mono.AsSpan(_frames, take));
            _frames += take;
            if (_frames == _maxFrames)
            {
                _limitHit = raiseLimit = true;
                RequestStop();
            }
        }
        if (raiseLimit) LimitReached?.Invoke(this, EventArgs.Empty);
    }

    private void OnStopped(object? sender, StoppedEventArgs e)
    {
        bool lost;
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _device)) return;
            if (e.Exception is not null) _failure ??= e.Exception;
            lost = !_stopRequested;
            _stopped?.TrySetResult();
        }
        if (lost) DeviceLost?.Invoke(this, new DeviceLostEventArgs(e.Exception));
    }

    // Caller holds _gate. Old buffers are cleared so no copy of the audio lingers in memory.
    private void Grow(int needed)
    {
        if (needed <= _mono.Length) return;
        var next = new float[Math.Min(_maxFrames, Math.Max(needed, Math.Max(SpeechAudio.SampleRate, _mono.Length * 2L)))];
        _mono.AsSpan(0, _frames).CopyTo(next);
        Array.Clear(_mono);
        _mono = next;
    }

    // Caller holds _gate.
    private void RequestStop()
    {
        _stopRequested = true;
        try
        {
            _device?.StopRecording();
        }
        catch (Exception e)
        {
            _failure ??= e;
            _stopped?.TrySetResult();
        }
    }

    // Caller holds _gate. Returns the device for the caller to dispose after releasing _gate: disposing a WASAPI
    // capture joins its capture thread, which may be waiting for _gate in OnData or OnStopped.
    private IWaveIn? Teardown()
    {
        var device = _device;
        if (device is not null)
        {
            device.DataAvailable -= OnData;
            device.RecordingStopped -= OnStopped;
        }
        _device = null;
        Array.Clear(_mono);
        _mono = [];
        _frames = 0;
        _stopped?.TrySetCanceled();
        _stopped = null;
        _generation++;
        State = RecorderState.Idle;
        return device;
    }
}
