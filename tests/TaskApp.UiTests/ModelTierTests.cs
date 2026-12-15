using System.Diagnostics;
using FlaUI.Core.AutomationElements;
using static TaskApp.UiTests.TaskSession;

namespace TaskApp.UiTests;

/// <summary>
/// The model tier (WINDOWS-TEST-PLAN T6, <c>test-windows.ps1 -Model</c>): Task without <c>--fake-model</c>, so the real Qwen
/// model reads fixture mail and the real Whisper model hears a spoken sentence. They check answers, not speed. The model files
/// come from <see cref="ModelFiles"/> (a hard link in the test's data folder, hashed by the app on its first start); a
/// missing file skips the test and says what to download. Everything stays on this PC: nothing is downloaded.
/// </summary>
[Trait("Tier", "Slow")]
public class ModelTierTests
{
    // Loading 2.5 GB, hashing it, then reading each mail: much longer than the fakes' 60 s.
    private static readonly TimeSpan ModelWait = TimeSpan.FromMinutes(5);

    [SlowFact(ModelKind.Extraction)]
    public void The_real_model_turns_an_ask_into_a_task_and_leaves_an_FYI_out() => Run(session =>
    {
        session.FakeModel = false;
        ModelFiles.Install(session.DataDir, ModelKind.Extraction);
        // The FYI is older, so it is read first whichever way the mail is ordered: "Sort 1 new thing" then means both were read.
        session.WriteMail($$"""
            [
              { "id": "fyi-1", "from": "Facilities Desk", "fromAddress": "facilities@example.test", "to": ["alex@example.test"],
                "subject": "Lift maintenance on Friday",
                "body": "FYI: the lift in building B will be out of service on Friday morning. No action is needed from you.",
                "receivedAt": "{{session.Ago(TimeSpan.FromMinutes(40))}}" },
              { "id": "ask-1", "from": "Sam Porter", "fromAddress": "sam.porter@example.test", "to": ["alex@example.test"],
                "subject": "Q3 budget summary",
                "body": "Hi Alex, could you send me the Q3 budget summary by Friday afternoon? I need it for the board pack. Thanks, Sam",
                "receivedAt": "{{session.Ago(TimeSpan.FromMinutes(10))}}" }
            ]
            """);
        var task = session.Launch();
        session.WaitForActiveMainWindow(task);

        session.WaitForText(task, "Sort 1 new thing", ModelWait);
        Holds(() => session.Shows(task, "Sort 1 new thing"), "the FYI mail became a task as well");
        session.Click(task, "Now.Sort");
        session.WaitForText(task, "1 of 1");
        var texts = session.Texts(task);
        Assert.Contains(texts, t => t.Contains("budget", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(texts, t => t.Contains("lift", StringComparison.OrdinalIgnoreCase));
        session.Quit(task);
    });

    [SlowFact(ModelKind.Speech, ModelKind.Voice)]
    public void The_real_speech_model_writes_what_was_said_in_the_meeting_prompt() => Run(session =>
    {
        session.FakeModel = false;
        ModelFiles.Install(session.DataDir, ModelKind.Speech);
        session.FakeVoiceWav = SpokenWav(session.DataDir, "Book the venue for March.");
        session.WriteCalendar(Meeting("m-1", "Offsite planning"));
        var task = MeetingTests.Start(session);
        MeetingTests.ActivatePrompt(session, task);

        // The speech model is installed: no download is offered. Whisper loads on the first recording.
        Assert.StartsWith("Hold the mic", session.WaitForElement(task, "MeetingPrompt.MicHint").Name);
        MeetingTests.Speak(session, task, ModelWait);
        var text = session.WaitForElement(task, "MeetingPrompt.Text").AsTextBox().Text.ToLowerInvariant();
        Assert.Contains("venue", text);
        Assert.Contains("march", text);
        session.Quit(task);
    });

    /// <summary>A WAV (16 kHz mono) of Windows' own voice saying <paramref name="sentence"/>: fictional speech made on the spot,
    /// so no recording is kept in the repo.</summary>
    private static string SpokenWav(string folder, string sentence)
    {
        var wav = Path.Combine(folder, "spoken.wav");
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in new[]
        {
            "-NoProfile", "-NonInteractive", "-Command",
            "Add-Type -AssemblyName System.Speech; $s = New-Object System.Speech.Synthesis.SpeechSynthesizer; " +
            "$f = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(16000, [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen, [System.Speech.AudioFormat.AudioChannel]::Mono); " +
            "$s.SetOutputToWaveFile($env:TASK_TEST_WAV, $f); $s.Speak($env:TASK_TEST_SENTENCE); $s.Dispose()",
        }) start.ArgumentList.Add(arg);
        start.Environment["TASK_TEST_WAV"] = wav;
        start.Environment["TASK_TEST_SENTENCE"] = sentence;
        using var powershell = Process.Start(start)!;
        var error = powershell.StandardError.ReadToEnd();
        Assert.True(powershell.WaitForExit(60_000), "Windows' speech voice took over a minute");
        Assert.True(File.Exists(wav) && new FileInfo(wav).Length > 10_000, $"Windows' speech voice made no audio: {error}");
        return wav;
    }
}
