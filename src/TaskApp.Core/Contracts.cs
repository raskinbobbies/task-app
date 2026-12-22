namespace TaskApp.Core;

/// <summary>Where a message came from.</summary>
public enum SourceKind
{
    Email,
    TeamsDigest,
    Meeting,
    ManualCapture,
    Voice,

    /// <summary>
    /// Text OCR'd on-device from a region of the screen the owner chose (a Teams chat, an email, a ticket). The owner
    /// flagged it, so it likely holds an ask for the owner; the extractor should still find the requester, due date
    /// and summary. <see cref="SourceMessage.From"/> is the sender OCR could see, or empty when none was found.
    /// </summary>
    ScreenCapture,

    /// <summary>
    /// Mail the owner sent (Outlook Sent Items). The kind comes from the folder, never from the text. Stored as an int
    /// in <c>task.db</c> and <c>pipeline.db</c>, so it stays at its number (6). No source produces it yet. Until the Sent Items
    /// PRs (docs/SENT-ITEMS.md) a Sent message would be handled like generic mail (rule filter skipped, incoming-mail
    /// prompt, the owner as requester), so a Sent source must not rely on it being dropped.
    /// </summary>
    Sent,

    /// <summary>
    /// An item the owner kept from a Microsoft 365 Copilot answer they pasted in (docs/COPILOT.md, F11). Task never calls
    /// Copilot; the text arrives by the owner's paste. Stored as an int in <c>task.db</c>, so it stays at its number (7).
    /// Handled like <see cref="ManualCapture"/>: no address key for the contact (name only), no "Open in Outlook", no
    /// draft reply. Copilot items never enter <c>pipeline.db</c> or the extractor.
    /// </summary>
    Copilot,
}

/// <summary>A raw item from a source, before any extraction. Sources must not invent fields they don't have.</summary>
public sealed record SourceMessage(
    string SourceId,
    SourceKind Kind,
    string From,
    string? FromAddress,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    string Subject,
    string Body,
    DateTimeOffset ReceivedAt,
    string? ConversationId,
    bool AlreadyRead = false);

public enum Effort
{
    Unknown,
    Quick,   // under ~5 minutes
    Medium,  // under ~1 hour
    Large,
}

/// <summary>One ask the extractor found in a <see cref="SourceMessage"/>.</summary>
/// <remarks>
/// <see cref="DueAt"/> is in the owner's local time zone (with that local offset):
/// a date-only due date ("by Friday", "tomorrow") is 23:59:59 local on that day;
/// a due date with a time ("by 3pm Friday") keeps that local time; "EOD" is 17:30 local unless configured.
/// <see cref="AskedOf"/> is who the owner asked, as written in the message; only set for <see cref="SourceKind.Sent"/>
/// mail and null for everything else.
/// </remarks>
public sealed record ExtractedAsk(
    string SourceId,
    bool IsAsk,
    string? Summary,
    string? Requester,
    DateTimeOffset? DueAt,
    Effort Effort,
    double Confidence,
    string? AskedOf = null);

public enum ExtractionStatus
{
    /// <summary>The message was read. <see cref="ExtractionResult.Asks"/> may be empty (not an ask).</summary>
    Completed,

    /// <summary>Timed out, model busy or unavailable: the message was NOT processed and must be retried later.</summary>
    RetryLater,

    /// <summary>The message can never be processed (e.g. unreadable). Do not retry; keep it visible to the owner.</summary>
    Failed,
}

/// <summary>The result of reading one message. A Teams digest can hold several asks.</summary>
public sealed record ExtractionResult(
    string SourceId,
    ExtractionStatus Status,
    IReadOnlyList<ExtractedAsk> Asks,
    string? Error = null);

/// <summary>Turns a message into asks. Implementations run fully on-device and never throw for a bad message.</summary>
public interface IAskExtractor
{
    Task<ExtractionResult> ExtractAsync(SourceMessage message, CancellationToken cancellationToken);
}

/// <summary>A place messages come from (Outlook, capture, meetings).</summary>
public interface IMessageSource
{
    IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since, CancellationToken cancellationToken);
}
