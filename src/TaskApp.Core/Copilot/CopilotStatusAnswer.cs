using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TaskApp.Core.Copilot;

/// <summary>What Copilot said the task's status is. Offered to the owner, never applied.</summary>
public enum CopilotTaskStatus { Unknown, Done, Waiting, Open }

/// <summary>
/// Copilot's answer to the task status prompt (<c>docs/COPILOT.md</c>, "Task status"), read by code (no model). Pure: no
/// clock, no store. The same cleaning as the import (<see cref="CopilotAnswer"/>), then lines by label
/// (<c>STATUS | …</c>), in any case and order; other lines are ignored. Nothing it holds is acted on: the page proposes
/// <see cref="Comment"/> and offers <see cref="Status"/>, and each is the owner's own click.
/// </summary>
public sealed partial record CopilotStatusAnswer(
    bool Recognised, bool TooLong, CopilotTaskStatus Status, string? WaitingOn, DateOnly? LatestOn, string? Latest, string? Next,
    IReadOnlyList<string> Links, int LinksLeftOut)
{
    /// <summary>LATEST's sentence and NEXT are cut to this.</summary>
    public const int PartLength = 300;
    /// <summary>The person the next step waits on is cut to this.</summary>
    public const int NameLength = 100;
    /// <summary>Only the first three SOURCE lines are read (the prompt asks for up to three).</summary>
    public const int MaxSources = 3;

    /// <summary>Nothing read: no label, an empty paste, or too long (<see cref="TooLong"/>).</summary>
    public static readonly CopilotStatusAnswer Unread = new(false, false, CopilotTaskStatus.Unknown, null, null, null, null, [], 0);

    /// <summary>Copilot said the next step waits on the owner (<c>me</c>): the task isn't waiting on someone else.</summary>
    public bool WaitingOnMe => WaitingOn is not null && TaskSearch.Fold(WaitingOn.TrimEnd('.', ' ')) is "me" or "myself" or "i";

    /// <summary>
    /// <c>From Copilot: &lt;LATEST&gt;. Next: &lt;NEXT&gt;. Waiting on: &lt;WAITING ON&gt;.</c> with each part left out when Copilot gave
    /// none, then the allowed links one to a line, cut to <see cref="CaptureText.NotesLength"/> (the length
    /// <c>TaskService.AddComment</c> keeps; a link that would not fit whole is left out, never cut). Null when there is no
    /// part to say.
    /// </summary>
    public string? Comment
    {
        get
        {
            var latest = Latest is null ? LatestOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : LatestOn is { } d ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " - " + Latest : Latest;
            var parts = new[] { latest, Next is null ? null : "Next: " + Next, WaitingOn is null ? null : "Waiting on: " + WaitingOn }
                .Select(p => p?.TrimEnd(' ', '.')).Where(p => !string.IsNullOrEmpty(p)).ToList();
            if (parts.Count == 0) return null;
            var text = "From Copilot: " + string.Join(". ", parts) + ".";
            if (text.Length > CaptureText.NotesLength) return CaptureText.Cut(text, CaptureText.NotesLength, CaptureText.CutMarker);
            foreach (var link in Links)
            {
                if (text.Length + 1 + link.Length > CaptureText.NotesLength) break;
                text += "\n" + link;
            }
            return text;
        }
    }

    /// <summary>Reads <paramref name="text"/>. Only <paramref name="tenantHosts"/> (the owner's confirmed SharePoint hosts) and
    /// the Microsoft hosts of <see cref="LinkCheck"/> keep a SOURCE link; any other is left out and counted.</summary>
    public static CopilotStatusAnswer Parse(string? text, IEnumerable<string> tenantHosts)
    {
        if (string.IsNullOrWhiteSpace(text)) return Unread;
        if (Encoding.UTF8.GetByteCount(text) > CopilotAnswer.MaxBytes) return Unread with { TooLong = true };

        var cleaned = CopilotAnswer.CleanLines(text);
        var lines = cleaned.Select(CopilotAnswer.Unwrap).ToList();
        string? status = null, waiting = null, latest = null, next = null;
        var sources = new List<(int Index, string Value)>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (Split(lines[i]) is not var (label, value)) continue;
            // What the prompt itself said ("done, waiting or open"): an echoed prompt isn't an answer.
            if (Placeholders.TryGetValue(label, out var echo) && Fold(value) == echo) continue;
            switch (label)
            {
                case "STATUS": if (ReadStatus(value) != CopilotTaskStatus.Unknown) status ??= value; break;
                // The first usable line wins: a "none" or empty line doesn't hide a later real one.
                case "WAITING ON": if (!IsNone(value)) waiting ??= value; break;
                case "LATEST": if (!IsNone(value)) latest ??= value; break;
                case "NEXT": if (!IsNone(value)) next ??= value; break;
                case "SOURCE" when sources.Count < MaxSources: sources.Add((i, value)); break;
            }
        }

        // The reference list is read unwrapped, then as it came: unwrapping takes the number off "1. Title - https://…". A
        // numbered answer line ("2. SOURCE | …") is not a reference.
        var after = sources.Count == 0 ? []
            : Enumerable.Range(sources[0].Index + 1, lines.Count - sources[0].Index - 1).Where(i => Split(lines[i]) is null).ToList();
        var refs = CopilotAnswer.References(after.Select(i => lines[i]).Concat(after.Select(i => cleaned[i].TrimStart(' ', '\t', '>', '-', '*', '•'))));
        var (links, left) = ReadLinks(sources.Select(s => s.Value), refs, tenantHosts.ToList());
        var (day, sentence) = ReadLatest(latest);
        var answer = new CopilotStatusAnswer(true, false, status is null ? CopilotTaskStatus.Unknown : ReadStatus(status),
            Name(waiting), day, sentence, Part(next), links, left);
        return answer.Comment is null && answer.Status == CopilotTaskStatus.Unknown ? Unread : answer;
    }

    // "STATUS | done": the label, folded to upper case with single spaces, and the value after the first separator, "|" or
    // tab, whichever comes first.
    private static (string Label, string Value)? Split(string line)
    {
        var bar = line.IndexOf('|');
        var tab = line.IndexOf('\t');
        var at = bar < 0 ? tab : tab < 0 ? bar : Math.Min(bar, tab);
        if (at < 1 || at > 24) return null;
        var label = string.Join(' ', line[..at].Trim().Trim('*', '_', '`').Replace('_', ' ').Replace('-', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
        return Labels.Contains(label) ? (label, Flat(line[(at + 1)..])) : null;
    }

    // A value is one line: more "|" and any odd whitespace become single spaces, emphasis and one pair of outer quotes go.
    private static string Flat(string value)
    {
        var flat = string.Join(' ', value.Replace('|', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        flat = CopilotAnswer.Emphasis(flat).Trim();
        return flat.Length > 1 && flat[0] == '"' && flat[^1] == '"' && flat.IndexOf('"', 1) == flat.Length - 1 ? flat[1..^1].Trim() : flat;
    }

    private static CopilotTaskStatus ReadStatus(string value) => value.Trim(' ', '.', '*', '_', '`').ToLowerInvariant() switch
    {
        "done" => CopilotTaskStatus.Done,
        "waiting" => CopilotTaskStatus.Waiting,
        "open" => CopilotTaskStatus.Open,
        _ => CopilotTaskStatus.Unknown,
    };

    private static string? Name(string? value) =>
        value is null || IsNone(value) ? null : CopilotAnswer.Sentence(value, NameLength) is { Length: > 0 } n ? n : null;

    private static string? Part(string? value) =>
        value is null || IsNone(value) ? null : CopilotAnswer.Sentence(value, PartLength) is { Length: > 0 } p ? p : null;

    // LATEST: a leading YYYY-MM-DD, then the sentence. A date that isn't a real day (2026-13-45) is dropped, not guessed at.
    private static (DateOnly? Day, string? Sentence) ReadLatest(string? value)
    {
        if (value is null || IsNone(value)) return (null, null);
        DateOnly? day = null;
        if (LeadingDate().Match(value) is { Success: true } m && (m.Length == value.Length || !char.IsAsciiDigit(value[m.Length])))
        {
            if (DateOnly.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) day = d;
            value = value[m.Length..];
        }
        return (day, Part(value.Trim(' ', ',', ':', ';', '-', '–', '—').Trim()));
    }

    private static (List<string> Links, int Left) ReadLinks(IEnumerable<string> values, Dictionary<string, string> refs, List<string> tenantHosts)
    {
        var links = new List<string>();
        var left = 0;
        foreach (var value in values)
        {
            var url = CopilotAnswer.Link(value, refs) ?? (Url().Match(value) is { Success: true } u ? u.Value.TrimEnd('.', ',', ';') : null);
            if (url is null) continue;
            if (LinkCheck.Check(url, tenantHosts) != LinkVerdict.Allowed || LinkCheck.Parse(url) is not { } uri) left++;
            else if (!links.Contains(uri.AbsoluteUri)) links.Add(uri.AbsoluteUri);
        }
        return (links, left);
    }

    // "none", "n/a", "-" or nothing, with or without a full stop.
    private static bool IsNone(string value) => CopilotAnswer.IsNone(value.TrimEnd('.', ' '));

    private static string Fold(string value) => value.TrimEnd('.', ' ').ToLowerInvariant();

    private static readonly HashSet<string> Labels = new(["STATUS", "WAITING ON", "LATEST", "NEXT", "SOURCE"]);

    // The prompt's own words for each label, read from the template so the two can't drift: an AI that echoes the prompt
    // back ("STATUS | done, waiting or open") is not answering it.
    private static readonly Dictionary<string, string> Placeholders = CopilotPrompts.TaskStatusTemplate.Split('\n')
        .Select(l => l.Split(" | ", 2)).Where(p => p.Length == 2 && Labels.Contains(p[0])).ToDictionary(p => p[0], p => Fold(p[1]));

    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2})", RegexOptions.NonBacktracking)] private static partial Regex LeadingDate();
    [GeneratedRegex(@"https?://[^\s<>""')\]]+", RegexOptions.NonBacktracking)] private static partial Regex Url();
}
