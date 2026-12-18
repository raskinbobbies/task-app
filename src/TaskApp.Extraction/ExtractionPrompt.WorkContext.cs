using TaskApp.Core;

namespace TaskApp.Extraction;

public static partial class ExtractionPrompt
{
    /// <summary>
    /// Single-message extraction request with optional <see cref="WorkContext"/> injected into the system prompt.
    /// When <paramref name="context"/> is null or empty for this message, returns the exact same prompt as
    /// <see cref="Single(SourceMessage, ExtractorOptions, int?)"/>.
    /// (Lives in a separate partial file because <c>ExtractionPrompt.cs</c> is pinned by <c>DraftFreezeTests</c>.)
    /// </summary>
    public static GenerationRequest Single(SourceMessage message, ExtractorOptions options, WorkContext? context, int? maxBodyChars = null) =>
        WithWorkContext(Single(message, options, maxBodyChars), message, options, context);

    /// <summary>Whole-digest extraction request with optional <see cref="WorkContext"/>.</summary>
    public static GenerationRequest Digest(SourceMessage message, ExtractorOptions options, WorkContext? context, int? maxBodyChars = null) =>
        WithWorkContext(Digest(message, options, maxBodyChars), message, options, context);

    /// <summary>Single Teams-digest chat extraction request with optional <see cref="WorkContext"/>.</summary>
    public static GenerationRequest Chat(SourceMessage digest, DigestChat chat, ExtractorOptions options, WorkContext? context, int? maxBodyChars = null) =>
        WithWorkContext(Chat(digest, chat, options, maxBodyChars), digest, options, context,
            senderOverride: chat.Sender, bodyOverride: chat.Header + "\n" + chat.Text);

    /// <summary>
    /// Injects a compact fenced <see cref="WorkContext"/> block into the system prompt right after the owner identity
    /// lines. Returns <paramref name="request"/> unchanged when <paramref name="context"/> is null/empty or the
    /// message is <see cref="SourceKind.Sent"/>.
    /// </summary>
    public static GenerationRequest WithWorkContext(
        GenerationRequest request, SourceMessage message, ExtractorOptions options, WorkContext? context,
        string? senderOverride = null, string? bodyOverride = null)
    {
        if (context is null || context.IsEmpty || message.Kind == SourceKind.Sent)
            return request;

        var owner = WorkContext.Clean(options.OwnerName, MaxOwnerNameChars);
        if (owner.Length == 0) owner = "the owner";

        var block = context.FormatForExtraction(
            owner,
            message.Subject,
            senderOverride ?? message.From,
            bodyOverride ?? message.Body);
        if (block is null)
            return request;

        var system = request.System;
        var anchor = FindWorkContextAnchor(system);
        if (anchor < 0)
            return request with { System = system + "\n" + block };

        var prefix = system[..anchor].TrimEnd(' ');
        var suffix = system[anchor..];
        return request with { System = prefix + "\n" + block + "\n" + suffix };
    }

    private static int FindWorkContextAnchor(string system)
    {
        var idx = system.IndexOf("Decide whether the message asks ", StringComparison.Ordinal);
        if (idx >= 0) return idx;
        return system.IndexOf("The message is a digest of several chat messages.", StringComparison.Ordinal);
    }
}
