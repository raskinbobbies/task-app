using Microsoft.Extensions.Logging;

namespace TaskApp.Extraction;

/// <summary>
/// A native crash while the model loads (a bad Vulkan driver) ends the process with nothing logged. A marker file
/// exists for as long as a load runs, so one still there at the next load means the last one never finished, and that
/// load uses the CPU.
/// <para>There is one marker, so model loads must never overlap. In the app they don't: the status lines load the
/// model and offer no other load while one runs, a reload after an idle unload runs inside the generator's one-at-a-time
/// gate, and Task is single-instance.</para>
/// </summary>
public static class ModelLoadMarker
{
    public const string FileName = "model-load.pending";

    /// <summary>Runs <paramref name="load"/> between creating and deleting the marker. A load that throws has finished
    /// (the caller logs it); only a process that dies leaves the marker. A marker that can't be written or deleted
    /// never stops the load.</summary>
    /// <param name="load">Gets the preference to use, and whether it is the CPU because of an unfinished load.</param>
    public static T Run<T>(string? path, LlamaBackendPreference preferred, ILogger? log,
        Func<LlamaBackendPreference, bool, T> load)
    {
        var unfinished = path is not null && File.Exists(path);
        var preference = unfinished ? LlamaBackendPreference.Cpu : preferred;
        if (unfinished)
            log?.LogInformation("The last model load didn't finish; using the CPU for this one.");
        log?.LogInformation("Loading model (backend preference {Preference})", preference);
        if (path is not null)
            Try(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "");
            }, log);
        try
        {
            return load(preference, unfinished);
        }
        finally
        {
            if (path is not null)
                Try(() => File.Delete(path), log);
        }
    }

    private static void Try(Action action, ILogger? log)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.LogInformation("Model load marker: {Problem}", ex.GetType().Name);
        }
    }
}
