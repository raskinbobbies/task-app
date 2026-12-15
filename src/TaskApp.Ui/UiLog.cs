namespace TaskApp.Ui;

/// <summary>Where view models report errors. The app points this at its local log; never log task text.</summary>
public static class UiLog
{
    public static Action<string, Exception>? Sink { get; set; }

    /// <summary>One line of counts, never text.</summary>
    public static Action<string>? InfoSink { get; set; }

    public static void Info(string line) => InfoSink?.Invoke(line);

    public static void Error(string context, Exception ex) => Sink?.Invoke(context, ex);
}
