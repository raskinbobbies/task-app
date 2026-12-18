using TaskApp.Core;

namespace TaskApp.Ui;

/// <summary>Where a quick capture's text came from, as tagged by the user.</summary>
public enum CaptureOrigin
{
    Typed,
    Teams,
    Email,
    Other,
}

/// <summary>Optional metadata distilled from a clipboard capture (requester, due date, full pasted text as note, origin kind).</summary>
public sealed record CaptureMetadata(
    string? Requester = null,
    DateTimeOffset? DueAt = null,
    string? AttachedNotes = null,
    SourceKind? SourceKind = null);

/// <summary>Receives saved quick captures (<see cref="TaskCaptureSink"/> in the app).</summary>
public interface ICaptureSink
{
    Task SaveAsync(SourceMessage message, CaptureOrigin origin, CancellationToken cancellationToken);

    Task SaveAsync(SourceMessage message, CaptureOrigin origin, CaptureMetadata? metadata, CancellationToken cancellationToken) =>
        SaveAsync(message, origin, cancellationToken);
}

public static class CaptureMessageFactory
{
    /// <summary>Maps the quick-capture origin chip to a task <see cref="SourceKind"/>.</summary>
    public static SourceKind SourceKindFor(CaptureOrigin origin) => origin switch
    {
        CaptureOrigin.Teams => SourceKind.TeamsDigest,
        CaptureOrigin.Email => SourceKind.Email,
        _ => SourceKind.ManualCapture,
    };

    /// <summary>Builds the <see cref="SourceMessage"/> for a capture. Returns null for blank text.</summary>
    public static SourceMessage? Create(string text, CaptureOrigin origin, DateTimeOffset now)
    {
        var body = text.Trim();
        if (body.Length == 0) return null;

        return new SourceMessage(
            SourceId: $"capture-{origin.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}",
            Kind: SourceKind.ManualCapture,
            // Typed text is the owner's own; for pasted text the original sender is unknown.
            From: origin == CaptureOrigin.Typed ? "Me" : string.Empty,
            FromAddress: null,
            To: [],
            Cc: [],
            // The first line that isn't a greeting (or, for pasted text, a header); the whole text stays in the body.
            Subject: origin == CaptureOrigin.Typed ? CaptureText.Summary(body) : CaptureText.PastedSummary(body),
            Body: body,
            ReceivedAt: now,
            ConversationId: null);
    }
}

public static class CaptureDraft
{
    private static readonly string Separator = Environment.NewLine + Environment.NewLine;

    /// <summary>The quick capture text after a clipboard capture. An unsaved draft is kept and the clipboard text goes
    /// after it, unless the last paste already is that text (the shortcut pressed twice for the same copy). Only a
    /// whole earlier paste counts: "Follow up on invoice 42" plus a copied "42" still adds it.</summary>
    public static string WithClipboard(string draft, string clipboardText)
    {
        var pasted = clipboardText.Trim();
        if (pasted.Length == 0) return draft;
        var kept = draft.Trim();
        if (kept.Length == 0) return pasted;
        if (kept == pasted || kept.EndsWith(Separator + pasted, StringComparison.Ordinal)) return draft;
        return draft.TrimEnd() + Separator + pasted;
    }
}
