namespace TaskApp.Extraction;

/// <summary>What the model wrote. <paramref name="HitCap"/>: it reached <see cref="GenerationRequest.MaxTokens"/>
/// without ending its answer, so the text is cut off (even if it happens to end at a brace).</summary>
public sealed record GenerationResult(string Text, bool HitCap = false);

/// <summary>Runs one grammar-constrained completion. The seam between extraction logic and llama.cpp.</summary>
public interface ITextGenerator
{
    Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken cancellationToken);
}

/// <summary>Outcome of a non-blocking, try-only model call (<see cref="ITryTextGenerator"/>).</summary>
public enum TryGenerateStatus { Ok, ModelUnavailable, Busy }

/// <summary>Result of <see cref="ITryTextGenerator.TryGenerateAsync"/>.</summary>
public sealed record TryGenerationResult(TryGenerateStatus Status, GenerationResult? Result = null);

/// <summary>Optional capability on a generator: run a call only if the inference gate is immediately free, and
/// optionally only when the model is already resident in memory (no cold load).</summary>
public interface ITryTextGenerator
{
    Task<TryGenerationResult> TryGenerateAsync(GenerationRequest request, bool requireResident, CancellationToken cancellationToken);
}

/// <summary>An extractor that can lend its model for another prompt (the reflect call), so there is still only one
/// model and one inference at a time.</summary>
public interface IGeneratorSource
{
    ITextGenerator Generator { get; }
}

/// <summary>The sampling loop, apart from llama.cpp so the token cap can be tested.</summary>
public static class GenerationLoop
{
    /// <summary>Takes tokens until the end token. After <paramref name="maxTokens"/> it samples once more, so an
    /// answer of exactly that length that ends there isn't called cut off.</summary>
    /// <returns>True when the model had more to write.</returns>
    public static async Task<bool> RunAsync<T>(int maxTokens, Func<T> sample, Func<T, bool> isEnd, Func<T, Task> take)
    {
        for (var n = 0; ; n++)
        {
            var token = sample();
            if (isEnd(token))
                return false;
            if (n == maxTokens)
                return true;
            await take(token).ConfigureAwait(false);
        }
    }
}

/// <summary>The message text couldn't be found exactly once in the templated prompt, so it can't be tokenized as
/// plain text. The generator refuses rather than let message text become control tokens.</summary>
public sealed class UserTurnNotFoundException() : Exception("the message text couldn't be placed safely in the model's prompt");

/// <summary>
/// Splits a templated prompt around the user text. Only the template's own text may become control tokens; the user
/// text (which holds the untrusted message) is tokenized as plain text, so "&lt;|im_end|&gt;" inside a mail is
/// ordinary characters to the model whatever its vocabulary.
/// </summary>
public static class PromptPieces
{
    /// <summary>Template text before the user text (special), the user text (plain), template text after it
    /// (special). Throws <see cref="UserTurnNotFoundException"/> unless the user text is in the prompt exactly once:
    /// a template that altered or repeated it gives no safe way to tell message from template.</summary>
    public static IReadOnlyList<(string Text, bool Special)> Split(string prompt, string user)
    {
        var at = user.Length == 0 ? -1 : prompt.IndexOf(user, StringComparison.Ordinal);
        if (at < 0 || prompt.IndexOf(user, at + 1, StringComparison.Ordinal) >= 0)
            throw new UserTurnNotFoundException();
        return [(prompt[..at], true), (user, false), (prompt[(at + user.Length)..], true)];
    }
}
