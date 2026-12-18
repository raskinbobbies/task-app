using System.Windows.Threading;
using TaskApp.Extraction;
using TaskApp.Outlook.Mapping;
using TaskApp.Speech;
using TaskApp.Speech.Testing;
using TaskApp.Ui.Meetings;

namespace TaskApp.App.Meetings;

/// <summary>Outlook meetings as the meeting-end scheduler sees them.</summary>
internal static class MeetingMap
{
    // ToMeeting dropped all-day, cancelled and declined; EndedWithin already dropped solo blocks (HasOtherAttendees is false for them anyway).
    public static CalendarMeeting ToCalendar(Meeting m) => new(m.Id, m.Subject, m.Start, m.End,
        m.Response switch
        {
            MeetingResponse.Organized => MeetingAttendance.Organizer,
            MeetingResponse.Accepted => MeetingAttendance.Accepted,
            MeetingResponse.Tentative => MeetingAttendance.Tentative,
            MeetingResponse.Declined => MeetingAttendance.Declined,
            _ => MeetingAttendance.NotResponded,
        },
        m.ShowAs switch
        {
            MeetingShowAs.Free => MeetingBusy.Free,
            MeetingShowAs.Tentative => MeetingBusy.Tentative,
            MeetingShowAs.OutOfOffice => MeetingBusy.OutOfOffice,
            MeetingShowAs.WorkingElsewhere => MeetingBusy.WorkingElsewhere,
            _ => MeetingBusy.Busy,
        },
        HasAttendees: MeetingRules.HasOtherAttendees(m), Organizer: m.Organizer);
}

/// <summary>
/// Push-to-talk for the meeting prompt and the quick-capture box (one instance, shared): the default microphone and local Whisper (TaskApp.Speech). The model is
/// downloaded on first use through <see cref="ModelInstaller"/>; one download at a time, which keeps going if the
/// prompt is dismissed and stops on Cancel (the caller's token) or exit. The recorder's LimitReached/DeviceLost come on the capture thread and are only marshalled
/// to the UI thread (<paramref name="stoppedByItself"/>); the stop happens there.
/// Test seams (<see cref="TaskApp.Ui.Testing.TestSeams"/>): <paramref name="fakeWav"/> is <c>--fake-voice</c> (a WAV file for the microphone);
/// with <paramref name="fakeModel"/> too, the model counts as installed and the text comes from the file beside the WAV.
/// </summary>
internal sealed class MeetingVoice(Dispatcher ui, Action stoppedByItself, string? fakeWav = null, bool fakeModel = false)
    : IVoiceInput, IAsyncDisposable
{
    private static readonly ModelSpec Spec = SpeechModelCatalog.Default;
    private string? _modelPath;
    private Task<string>? _install;
    private CancellationTokenSource? _installStop;
    private readonly CancellationTokenSource _stop = new(); // cancelled on exit: stops a running download
    private IProgress<double>? _progress;
    private PushToTalkRecorder? _recorder;
    private ISpeechRecognizer? _recognizer;
    private VoiceCapture? _capture;

    public string ModelSizeText => $"{Spec.SizeBytes / 1_000_000} MB";

    public TimeSpan MaxRecording { get; } = TimeSpan.FromMinutes(2);

    private bool Fixture => fakeWav is not null && fakeModel;

    public async Task<bool> IsModelInstalledAsync(CancellationToken cancellationToken) =>
        Fixture || (_modelPath ??= await ModelInstaller.FindInstalledAsync(Spec, cancellationToken: cancellationToken)) is not null;

    public async Task InstallModelAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        _progress = progress;
        if (_install is null)
        {
            _installStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            var stop = _installStop.Token;
            _install = Task.Run(async () =>
            {
                using var http = ModelInstaller.CreateHttpClient();
                return await new ModelInstaller(http).InstallAsync(Spec,
                    progress: new Progress<ModelDownloadProgress>(p => _progress?.Report(p.BytesTotal > 0 ? (double)p.BytesDone / p.BytesTotal : 0)),
                    cancellationToken: stop).ConfigureAwait(false);
            }, stop);
        }
        var install = _install;
        var installStop = _installStop!;
        // The prompt's Cancel cancels the caller's token: that stops the download itself (the part file is kept).
        using var cancelOnRequest = cancellationToken.Register(installStop.Cancel);
        try { _modelPath = await install; }
        finally
        {
            if (ReferenceEquals(_install, install)) { _install = null; _installStop = null; installStop.Dispose(); }
        }
    }

    public void Begin()
    {
        if (_capture is null)
        {
            var path = Fixture ? "" : _modelPath ?? throw new InvalidOperationException("The speech model isn't installed.");
            _recorder = fakeWav is { } wav ? new PushToTalkRecorder(() => new WavFileMicrophone(wav), MaxRecording)
                : PushToTalkRecorder.ForDefaultMicrophone(MaxRecording);
            // Capture thread: marshal only. Never Cancel/Dispose/Stop inside these handlers.
            _recorder.LimitReached += (_, _) => ui.BeginInvoke(stoppedByItself);
            _recorder.DeviceLost += (_, _) => ui.BeginInvoke(stoppedByItself);
            _recognizer = Fixture ? new FixtureSpeechRecognizer(fakeWav!) : new WhisperSpeechRecognizer(new SpeechRecognizerOptions { ModelPath = path });
            _capture = new VoiceCapture(_recorder, _recognizer);
        }
        try { _capture.Begin(); }
        catch (MicrophoneUnavailableException e) { throw new MicrophoneProblemException(Classify(e), e); }
    }

    // WASAPI: no capture endpoint is E_NOTFOUND (0x80070490); the privacy switch shows up as E_ACCESSDENIED.
    private static MicProblem Classify(Exception e)
    {
        for (var x = e.InnerException; x is not null; x = x.InnerException)
        {
            if (x is UnauthorizedAccessException || x.HResult == unchecked((int)0x80070005)) return MicProblem.Blocked;
            if (x.HResult is unchecked((int)0x80070490) or unchecked((int)0x88890004)) return MicProblem.NotFound; // not found, device invalidated
        }
        return MicProblem.Failed;
    }

    // Off the UI thread: the first transcription loads the Whisper model (seconds).
    public Task<string> EndAsync(CancellationToken cancellationToken) => _capture is { } capture
        ? Task.Run(() => capture.EndAsync(cancellationToken), cancellationToken)
        : Task.FromResult("");

    public void Cancel() => _capture?.Cancel();

    public async ValueTask DisposeAsync()
    {
        // ConfigureAwait(false): App.OnExit blocks the UI thread on this.
        _stop.Cancel();
        _recorder?.Dispose();
        if (_recognizer is IAsyncDisposable recognizer) await recognizer.DisposeAsync().ConfigureAwait(false);
    }
}
