namespace TaskApp.Ui;

/// <summary>
/// Where the model's one-sentence mail summaries outlive the screen, keyed by mail id, so each mail is summarized once.
/// Holds summaries only, never mail bodies.
/// </summary>
public interface IMailSummaryCache
{
    /// <summary>The kept summary of <paramref name="mailId"/>, or null when none is kept.</summary>
    Task<string?> GetAsync(string mailId, CancellationToken cancellationToken);

    /// <summary>Keeps <paramref name="summary"/> for <paramref name="mailId"/>, replacing any kept before.</summary>
    Task SetAsync(string mailId, string summary);
}

/// <summary>The SQLite <c>mail_summaries</c> table, through <see cref="CoreGateway"/> (off the UI thread).</summary>
public sealed class CoreMailSummaryCache(CoreGateway core) : IMailSummaryCache
{
    public Task<string?> GetAsync(string mailId, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<string?>(cancellationToken);
        var work = core.RunAsync(s => s.GetMailSummary(mailId));
        _ = work.ContinueWith(
            t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return work.WaitAsync(cancellationToken);
    }

    public Task SetAsync(string mailId, string summary) =>
        core.RunAsync(s => { s.SetMailSummary(mailId, summary); return true; });
}
