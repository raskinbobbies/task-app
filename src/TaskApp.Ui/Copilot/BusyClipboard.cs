using System.Runtime.InteropServices;

namespace TaskApp.Ui.Copilot;

/// <summary>Retries a clipboard call while another program holds the clipboard. It runs on the window's thread, so all of it
/// stays within about <see cref="Budget"/>. WPF already retries inside one call for up to about a second: such a slow failure
/// is final, and only a quick one is tried again.</summary>
public static class BusyClipboard
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(50);

    /// <summary>Throws the last <see cref="COMException"/> when another try as long as the last would pass the budget.</summary>
    public static T Retry<T>(Func<T> call, TimeProvider? clock = null, Action<TimeSpan>? sleep = null)
    {
        clock ??= TimeProvider.System;
        sleep ??= Thread.Sleep;
        var start = clock.GetTimestamp();
        while (true)
        {
            var attempt = clock.GetTimestamp();
            try { return call(); }
            catch (COMException) when (clock.GetElapsedTime(start) + Pause + clock.GetElapsedTime(attempt) <= Budget) { }
            sleep(Pause);
        }
    }
}
