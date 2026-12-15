namespace TaskApp.Outlook.Mapping;

/// <summary>Runs a read that may be unavailable (e.g. a missing folder) without failing the whole sync.</summary>
public static class OptionalRead
{
    /// <summary>
    /// Returns <paramref name="read"/>'s result, or <paramref name="fallback"/> after noting the error in
    /// <paramref name="skipped"/>. Errors for which <paramref name="isFatal"/> is true (Outlook closed, blocked,
    /// cancelled) still propagate.
    /// </summary>
    public static T Run<T>(Func<T> read, T fallback, Func<Exception, bool> isFatal, List<string> skipped, string what)
    {
        try { return read(); }
        catch (Exception e) when (!isFatal(e))
        {
            skipped.Add($"{what}: {e.GetType().Name}: {e.Message}");
            return fallback;
        }
    }
}
