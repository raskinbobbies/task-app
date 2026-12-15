namespace TaskApp.Core.ScreenCapture;

public static partial class ScreenCaptureMessageFactory
{
    [System.Text.RegularExpressions.GeneratedRegex(@"^Me(?: \([^()]*\))?:")]
    private static partial System.Text.RegularExpressions.Regex OwnerLabel();

    /// <summary>Builds the message for a screen capture the owner accepted. <paramref name="body"/> is the text as
    /// the owner left it in the confirmation box. Returns null for blank text. When the app the box was on is known,
    /// the body starts with its context line ("[Screen: Teams · Project sync]"); the subject comes from the owner's
    /// text only, so it never becomes the task summary.</summary>
    public static SourceMessage? Create(ScreenTextDraft draft, string body, DateTimeOffset now, ScreenSource? source = null)
    {
        body = body.Trim();
        if (body.Length == 0) return null;
        var subject = Subject(body);
        if (source is not null) body = source.ContextLine + "\n" + body;
        return new SourceMessage(
            SourceId: $"screen-{Guid.NewGuid():N}",
            Kind: SourceKind.ScreenCapture,
            From: draft.From,
            FromAddress: draft.FromAddress,
            To: [],
            Cc: [],
            Subject: subject,
            Body: body,
            ReceivedAt: now,
            ConversationId: null);
    }

    /// <summary>The first line with real words that isn't just a greeting, without a "Name:" sender label, cut to 80 characters. The owner's
    /// own messages (every line of a paragraph that starts "Me:" or "Me (10:42 AM):") are skipped unless there is nothing else.</summary>
    public static string Subject(string body)
    {
        var paragraphs = body.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        static string[] Lines(IEnumerable<string> ps) =>
            ps.SelectMany(p => p.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).ToArray();
        var others = Lines(paragraphs.Where(p => !OwnerLabel().IsMatch(p)));
        var lines = Lines(paragraphs);
        // A label with no message text on its line ("Ana Lima (10:42 AM):" above a bullet list) is never the subject.
        static bool HasWords(string l) => l.Count(char.IsLetter) >= 3 && !ScreenText.IsSenderLabel(l);
        static string Unlabelled(string l)
        {
            var colon = l.IndexOf(": ", StringComparison.Ordinal);
            return colon > 0 && ScreenText.IsSenderLabel(l[..(colon + 1)]) ? l[(colon + 2)..].Trim() : l;
        }
        // "Ana Lima (10:42 AM): Hi Alex," greets and no more: the ask is on a later line.
        static bool Says(string l) => HasWords(l) && !CaptureText.IsGreeting(CaptureText.Title(Unlabelled(l)));
        var first = others.FirstOrDefault(Says) ?? lines.FirstOrDefault(Says)
            ?? others.FirstOrDefault(HasWords) ?? lines.FirstOrDefault(HasWords)
            ?? lines.FirstOrDefault() ?? string.Empty;
        return CaptureText.Title(Unlabelled(first));
    }
}

/// <summary>Receives screen captures the owner accepted.</summary>
/// <remarks>Today <see cref="ScreenCaptureTaskSink"/> makes the task straight away. The pipeline hookup replaces it
/// with a sink that queues the message for <see cref="IAskExtractor"/>, which can find the requester and due date.
/// </remarks>
public interface IScreenCaptureSink
{
    Task SaveAsync(SourceMessage message, CancellationToken cancellationToken);
}

/// <summary>Makes a task from a screen capture directly, like a manual capture: summary is the subject line.</summary>
public sealed class ScreenCaptureTaskSink(TaskService service) : IScreenCaptureSink
{
    public Task SaveAsync(SourceMessage message, CancellationToken cancellationToken) =>
        Task.Run(() => service.Ingest(message, ToAsk(message)), cancellationToken);

    public static ExtractedAsk ToAsk(SourceMessage message) =>
        new(message.SourceId, IsAsk: true, Summary: Summary(message),
            Requester: string.IsNullOrWhiteSpace(message.From) ? null : message.From,
            DueAt: null, Effort: Effort.Unknown, Confidence: 1);

    /// <summary>The subject, never starting with the "[Screen: …]" context line.</summary>
    private static string Summary(SourceMessage message)
    {
        var summary = ScreenSource.StripContextLine(message.Subject);
        return summary.Length > 0 ? summary : ScreenCaptureMessageFactory.Subject(ScreenSource.StripContextLine(message.Body));
    }
}
