using System.Runtime.ExceptionServices;
using System.Windows.Threading;

namespace TaskApp.App.Shell;

/// <summary>A start-up notice that is up, or on its way up.</summary>
internal interface INotice
{
    bool Rendered { get; }
    void Close();
}

/// <summary>
/// Dispatcher errors around a start-up notice. The notice pumps messages, so a second error can reach the handler while
/// the first one is still in it. WPF reuses one event args object per dispatcher: <c>Handled = true</c> for the second
/// also marks the first as handled, can't be set back, and <c>Exception</c> is overwritten too.
/// </summary>
internal static class NoticeErrors
{
    /// <summary>True when the error is dealt with here: the notice failed before it was drawn (it is closed, so
    /// <see cref="NoticeWindow.ShowOrFallBack"/> falls back), or the start failure is already being reported.</summary>
    public static bool Swallow(DispatcherUnhandledExceptionEventArgs args, ref INotice? notice, bool startFailureShown,
        Action<string, Exception> log)
    {
        if (notice is { Rendered: false } undrawn)
        {
            log("dispatcher, while showing a start-up notice", args.Exception);
            notice = null;
            args.Dispatcher.BeginInvoke(undrawn.Close);
        }
        else if (startFailureShown) log("dispatcher, while reporting a failed start", args.Exception);
        else return false;
        // Left unhandled, this error would end the process and take the notice with it.
        args.Handled = true;
        return true;
    }

    /// <summary>Runs <paramref name="fatal"/> and makes sure the error still ends the process. If a nested error marked
    /// the shared args handled meanwhile, the first exception is thrown again.</summary>
    public static void KeepFatal(DispatcherUnhandledExceptionEventArgs args, Action<Exception> fatal)
    {
        var first = ExceptionDispatchInfo.Capture(args.Exception);
        fatal(first.SourceException);
        if (args.Handled) first.Throw();
    }
}
