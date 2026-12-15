using NAudio.Wave;

namespace TaskApp.Speech.Tests;

/// <summary>An <see cref="IWaveIn"/> the test drives by hand. Stopping raises RecordingStopped synchronously, like a
/// device whose capture thread has already exited, unless <see cref="StopsLater"/> is set.</summary>
public sealed class FakeMicrophone(WaveFormat format) : IWaveIn
{
    public WaveFormat WaveFormat { get; set; } = format;
    public bool Started { get; private set; }
    public bool Disposed { get; private set; }
    public bool StopsLater { get; init; }
    public Exception? FailOnStart { get; init; }

    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public void StartRecording()
    {
        if (FailOnStart is not null) throw FailOnStart;
        Started = true;
    }

    public void StopRecording()
    {
        if (!Started) return;
        Started = false;
        if (!StopsLater) RaiseStopped();
    }

    public void Feed(byte[] bytes) => DataAvailable?.Invoke(this, new WaveInEventArgs(bytes, bytes.Length));

    public void RaiseStopped(Exception? error = null)
    {
        Started = false;
        RecordingStopped?.Invoke(this, new StoppedEventArgs(error));
    }

    public void Dispose() => Disposed = true;
}
