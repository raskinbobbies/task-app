using System.Text.Json;
using TaskApp.Core;
using TaskApp.Core.ScreenCapture;

namespace TaskApp.Extraction;

/// <summary>
/// Reads the model's JSON into <see cref="ExtractedAsk"/>s. Never throws on bad output: anything it can't read
/// becomes "not an ask" with zero confidence, so a confused model can't invent tasks.
/// </summary>
public static class ExtractionParser
{
    public static ExtractedAsk NotAsk(SourceMessage message, double confidence = 0) =>
        new(message.SourceId, false, null, null, null, Effort.Unknown, confidence);

    /// <param name="sourceId">Id for the ask (defaults to the message id; digest chats pass "&lt;id&gt;#n").</param>
    /// <param name="defaultRequester">Requester when the model names nobody (a digest chat's sender).</param>
    public static ExtractedAsk ParseSingle(
        string output, SourceMessage message, DueDateResolver dates, string? sourceId = null, string? defaultRequester = null)
    {
        if (!TryParseObject(output, out var root))
            return NotAsk(message);

        using (root)
        {
            var e = root.RootElement;
            if (!e.TryGetProperty("is_ask", out var isAsk) || isAsk.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return NotAsk(message);
            var confidence = Confidence(e);
            return isAsk.GetBoolean()
                ? ToAsk(e, message, sourceId ?? message.SourceId, confidence, dates, defaultRequester)
                : NotAsk(message, confidence) with { SourceId = sourceId ?? message.SourceId };
        }
    }

    /// <summary>Digest output. Item ids are "&lt;SourceId&gt;#1", "#2", ... so each ask is unique downstream.</summary>
    public static IReadOnlyList<ExtractedAsk> ParseDigest(string output, SourceMessage message, DueDateResolver dates)
    {
        if (!TryParseObject(output, out var root))
            return [];

        using (root)
        {
            if (!root.RootElement.TryGetProperty("asks", out var asks) || asks.ValueKind != JsonValueKind.Array)
                return [];

            var result = new List<ExtractedAsk>();
            foreach (var item in asks.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || Summary(item) is null)
                    continue;
                result.Add(ToAsk(item, message, $"{message.SourceId}#{result.Count + 1}", Confidence(item), dates));
            }
            return result;
        }
    }

    /// <summary>
    /// Sent-mail output: what the owner asked others to do. Ids are "&lt;SourceId&gt;#1", "#2", ... An item is kept
    /// only when its <c>asked_of</c> names exactly one To or Cc recipient of the mail who isn't the owner (a recipient at
    /// one of <paramref name="ownerAddresses"/> doesn't count), and isn't itself one of <paramref name="ownerNames"/> or
    /// an owner address. So "Sam" to "Sam Lee" from the owner "Sam Rivera" is kept, and "Sam Rivera" never is.
    /// <c>asked_of</c> is the field an injection would aim at, so a name that isn't a recipient drops the ask
    /// (docs/SENT-ITEMS.md, "Privacy and injection"). <c>AskedOf</c> stays as written; requester is empty and effort Unknown.
    /// </summary>
    public static IReadOnlyList<ExtractedAsk> ParseSent(
        string output, SourceMessage message, DueDateResolver dates, IEnumerable<string>? ownerNames = null,
        IEnumerable<string>? ownerAddresses = null)
    {
        if (!TryParseObject(output, out var root))
            return [];

        using (root)
        {
            if (!root.RootElement.TryGetProperty("asks", out var asks) || asks.ValueKind != JsonValueKind.Array)
                return [];

            var recipients = message.To.Concat(message.Cc).ToList();
            var names = (ownerNames ?? []).ToList();
            var addresses = (ownerAddresses ?? []).ToList();
            var result = new List<ExtractedAsk>();
            foreach (var item in asks.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || Summary(item) is not { } summary || Text(item, "asked_of") is not { } askedOf)
                    continue;
                // The one rule sent ingest uses too (TaskService), so an ask kept here is never dropped there.
                if (AskedOfMatch.Recipient(askedOf, recipients, names, addresses) is null)
                    continue;
                var asked = AskedOfMatch.NameTokens(askedOf);
                if (result.Any(a => AskedOfMatch.NameTokens(a.AskedOf!).SetEquals(asked) && a.Summary == summary))
                    continue;
                result.Add(new ExtractedAsk($"{message.SourceId}#{result.Count + 1}", true, summary, null,
                    dates.Resolve(Text(item, "due"), message.ReceivedAt), Effort.Unknown, Confidence(item), askedOf));
            }
            return result;
        }
    }

    private static ExtractedAsk ToAsk(
        JsonElement e, SourceMessage message, string sourceId, double confidence, DueDateResolver dates, string? defaultRequester = null)
    {
        // An email ask with no named requester came from the sender (a digest chat: its sender). Owner notes keep "nobody".
        var requester = Text(e, "requester") ?? defaultRequester;
        if (requester is null && message.Kind == SourceKind.Email)
            requester = message.From;
        // An empty forward: the forwarder asks, never the forwarded text's author; its dates count from when that text
        // was sent, and only a date with its year is kept when that wasn't read (EmptyForward).
        var forward = EmptyForward.Is(message);
        if (forward) requester = message.From;
        var anchor = forward ? EmptyForward.DateAnchor(message) : message.ReceivedAt;

        return new ExtractedAsk(
            sourceId,
            true,
            Summary(e),
            requester,
            anchor is { } at ? dates.Resolve(Text(e, "due"), at) : AbsoluteDue(Text(e, "due"), message.ReceivedAt, dates),
            ParseEffort(Text(e, "effort")),
            confidence);
    }

    /// <summary>
    /// The due date of a phrase whose day of writing is unknown: kept only when it has its year (or is ISO), which is
    /// when it reads the same counted from the arrival and from 400 days before (another year, month and weekday). So
    /// "Friday", "next week", "the 15th" and "3 April" give none.
    /// </summary>
    private static DateTimeOffset? AbsoluteDue(string? phrase, DateTimeOffset receivedAt, DueDateResolver dates) =>
        dates.Resolve(phrase, receivedAt) is { } due && dates.Resolve(phrase, receivedAt.AddDays(-400)) == due ? due : null;

    /// <summary>
    /// True when the answer stopped before its end. The generator's own report (it reached the token cap without
    /// ending) decides. For a generator that doesn't report it, JSON that stops before its closing brace counts too
    /// (the grammar allows nothing after the last brace). Such output says nothing about whether the message is an ask.
    /// </summary>
    public static bool IsCutOff(GenerationResult result)
    {
        var text = result.Text.AsSpan().TrimEnd();
        return result.HitCap || (text.IndexOf('{') >= 0 && text[^1] != '}');
    }

    private static bool TryParseObject(string output, out JsonDocument doc)
    {
        doc = null!;
        var start = output.IndexOf('{');
        var end = output.LastIndexOf('}');
        if (start < 0 || end <= start)
            return false;
        try
        {
            doc = JsonDocument.Parse(output.AsMemory(start, end - start + 1));
        }
        catch (JsonException)
        {
            return false;
        }
        if (doc.RootElement.ValueKind == JsonValueKind.Object)
            return true;
        doc.Dispose();
        return false;
    }

    /// <summary>The summary without a "[Screen: …]" context line the model may have echoed; null when nothing is left.</summary>
    private static string? Summary(JsonElement e) =>
        Text(e, "summary") is { } s && ScreenSource.StripContextLine(s) is { Length: > 0 } stripped ? stripped : null;

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { } s
        && !string.IsNullOrWhiteSpace(s) && !IsNone(s)
            ? s.Trim()
            : null;

    private static bool IsNone(string s) =>
        s.Trim().ToLowerInvariant() is "none" or "null" or "n/a" or "unknown" or "-" or "no deadline";

    private static double Confidence(JsonElement e) =>
        e.TryGetProperty("confidence", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetDouble(out var d)
            ? Math.Clamp(d, 0, 1)
            : 0.5;

    private static Effort ParseEffort(string? s) => s?.ToLowerInvariant() switch
    {
        "quick" => Effort.Quick,
        "medium" => Effort.Medium,
        "large" => Effort.Large,
        _ => Effort.Unknown,
    };
}
