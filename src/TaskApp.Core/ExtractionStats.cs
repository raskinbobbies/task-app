namespace TaskApp.Core;

/// <summary>What the model spent on one message: time in the model call(s) once it had the model, prompt tokens read
/// and tokens written (0 when the call never got that far), the wait for the model before that, and whether a call ran
/// out of its generation time limit. Numbers only, so it can go in the local log. A Teams digest sums its chats.</summary>
public sealed record ExtractionStats(
    TimeSpan ModelTime, int PromptTokens, int OutputTokens, TimeSpan Wait = default, bool TimedOut = false);

/// <summary>
/// An extractor that can say what its last message cost, for the timing line in the local log. Optional: not part of
/// <see cref="IAskExtractor"/>, so a fake or an older extractor needs nothing.
/// </summary>
public interface IExtractionStatsSource
{
    /// <summary>The stats of the extraction that finished last, once; null when there are none (no model call was made).</summary>
    ExtractionStats? TakeStats();
}
