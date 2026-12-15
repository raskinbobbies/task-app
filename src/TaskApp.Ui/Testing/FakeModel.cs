using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Pipeline;
using TaskApp.Ui.Sync;

namespace TaskApp.Ui.Testing;

/// <summary>
/// <c>--fake-model</c>: answers at once by a fixed rule instead of loading the model. A message whose subject (or body,
/// when the subject is empty) starts with "FYI" is not an ask; any other message is one ask, summarised as its subject
/// (else its first body line), from its sender, no due date, quick, confidence 0.9. For the status lines, a subject
/// starting with "UNREADABLE" fails (the message is skipped) and one starting with "BUSY" answers "retry later".
/// </summary>
public sealed class FakeAskExtractor : IAskExtractor
{
    public const string Unreadable = "UNREADABLE";
    public const string Busy = "BUSY";

    public Task<ExtractionResult> ExtractAsync(SourceMessage message, CancellationToken cancellationToken)
    {
        if (message.Subject.StartsWith(Unreadable, StringComparison.Ordinal))
            return Task.FromResult(new ExtractionResult(message.SourceId, ExtractionStatus.Failed, [], "Fake model: unreadable"));
        if (message.Subject.StartsWith(Busy, StringComparison.Ordinal))
            return Task.FromResult(new ExtractionResult(message.SourceId, ExtractionStatus.RetryLater, [], "Fake model: busy"));
        var summary = !string.IsNullOrWhiteSpace(message.Subject)
            ? message.Subject.Trim()
            : message.Body.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        IReadOnlyList<ExtractedAsk> asks = summary.Length == 0 || summary.StartsWith("FYI", StringComparison.OrdinalIgnoreCase)
            ? []
            : [new ExtractedAsk(message.SourceId, true, summary, NullIfEmpty(message.From), null, Effort.Quick, 0.9)];
        return Task.FromResult(new ExtractionResult(message.SourceId, ExtractionStatus.Completed, asks));
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;
}

/// <summary>Machine state for <c>--fake-model</c>: always on AC power, so the free fake never waits for power or idle.</summary>
public sealed class PluggedIn : ISystemConditions
{
    public bool OnAcPower => true;
    public TimeSpan IdleFor => TimeSpan.Zero;
}

/// <summary>A model that is always installed and never downloads; loading it gives <see cref="FakeAskExtractor"/>.</summary>
public sealed class FakeModelSetup : IModelSetup
{
    public const string Path = "fake-model";

    public long SizeBytes => 0;
    public Task<string?> FindInstalledAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(Path);

    public Task<string> DownloadAsync(IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("--fake-model never downloads.");

    public Task<string> ImportAsync(string file, IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("--fake-model never imports.");

    public void Dispose() { }
}
