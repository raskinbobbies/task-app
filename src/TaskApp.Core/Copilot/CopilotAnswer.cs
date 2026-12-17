using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TaskApp.Core.Copilot;

/// <summary>Where Copilot says it found an item. <see cref="Email"/> is still read: the prompt no longer asks for mail,
/// so F11c drops or flags these (Task reads that mail itself).</summary>
public enum CopilotSource { Teams, Meeting, Email, Other }

public enum CopilotStatus
{
    /// <summary>At least one item or unreadable line.</summary>
    Read,
    /// <summary><c>END TASKS 0</c> and nothing else.</summary>
    NothingFound,
    /// <summary>No TASK lines and no table: probably not Copilot's answer. Nothing is proposed.</summary>
    NoTaskLines,
    /// <summary>More than <see cref="CopilotAnswer.MaxBytes"/>: refused unread.</summary>
    TooLong,
}

public enum CopilotUnreadableReason { TooFewParts, PartsOutOfPlace, NoText }

/// <summary>One item read from a TASK line or a table row. <see cref="DueText"/> is what Copilot wrote when it wasn't a
/// <c>YYYY-MM-DD</c> date (the card shows "Copilot said due: Friday"); <see cref="Asked"/> is null when not a date.</summary>
public sealed record CopilotItem(
    DateOnly? Due, string? DueText, string From, string? FromAddress, bool FromOwner, CopilotSource Source,
    DateOnly? Asked, string What, string? Link)
{
    /// <summary>The due date as the extractor writes it: 23:59:59 local on that day.</summary>
    public DateTimeOffset? DueAt(TimeZoneInfo zone) => Due is { } d ? DueDate.EndOfDay(d, zone) : null;
}

/// <summary>A line Task couldn't read, cut to <see cref="CopilotAnswer.RawLength"/> characters.</summary>
public sealed record CopilotUnreadable(string Line, CopilotUnreadableReason Reason);

/// <summary>
/// A pasted Copilot answer, read by code (no model): <c>docs/COPILOT.md</c>, "Parsing". Pure: no clock, no store.
/// </summary>
public sealed partial record CopilotAnswer(
    CopilotStatus Status, IReadOnlyList<CopilotItem> Items, IReadOnlyList<CopilotUnreadable> Unreadable,
    int LinesRead, int? EndCount, bool ReadAsTable)
{
    public const int MaxBytes = 200 * 1024;
    public const int WhatLength = 300;
    public const int FromLength = 100;
    public const int RawLength = 300;

    /// <summary>"END TASKS n" present and n isn't the number of lines Task read (a line repeated in the paste counts).</summary>
    public bool CountMismatch => Status == CopilotStatus.Read && EndCount is { } n && n != LinesRead;

    /// <summary>No END TASKS line: Copilot's answer may be cut off.</summary>
    public bool MaybeCutOff => Status == CopilotStatus.Read && EndCount is null && !ReadAsTable;

    /// <summary>The page's notes, in order. A count mismatch never drops a line.</summary>
    public IReadOnlyList<string> Notes()
    {
        var notes = new List<string>();
        if (ReadAsTable) notes.Add("Copilot answered with a table; Task read it by its column names.");
        if (CountMismatch) notes.Add($"Copilot said {EndCount}, Task read {LinesRead}.");
        if (MaybeCutOff) notes.Add("Copilot's answer may be cut off. Try a shorter range.");
        return notes;
    }

    /// <summary>Reads <paramref name="text"/>. <paramref name="options"/> gives the owner's names for <c>from</c>.</summary>
    public static CopilotAnswer Parse(string? text, CoreOptions? options = null)
    {
        text ??= "";
        if (Encoding.UTF8.GetByteCount(text) > MaxBytes) return Empty(CopilotStatus.TooLong, null);
        var owner = OwnerNames(options ?? new CoreOptions());
        var cleaned = Clean(text).Split('\n').Where(l => !Fence().IsMatch(l)).ToList();
        var lines = cleaned.Select(Unwrap).ToList();

        int? endCount = null;
        foreach (var l in lines)
            if (EndLine().Match(l) is { Success: true } m &&
                int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                endCount = n;

        var candidates = new List<(int Index, string[] Fields)>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (!Candidate().IsMatch(lines[i])) continue;
            var fields = Fields(lines[i]);
            if (!IsHeader(fields)) candidates.Add((i, fields));
        }

        var items = new List<CopilotItem>();
        var unreadable = new List<CopilotUnreadable>();
        var table = false;
        // A Copilot table whose header starts with "Task" ("| Task | Owner | Due |") looks like a TASK line too: when
        // no candidate has the parts of a real line and a table is there, the table is read instead.
        var tableRows = candidates.All(c => c.Fields.Length < 6) ? Table(lines) : null;
        var lineResults = new List<(int Index, object Result)>();
        if (tableRows is null && candidates.Count > 0)
        {
            var refs = References(cleaned.Skip(candidates[^1].Index + 1));
            foreach (var (index, fields) in candidates) lineResults.Add((index, ReadLine(fields, refs, owner)));
            // A wide table header that starts with "Task" and names at most one known column ("Task | Owner | Due |
            // Status | Priority | Notes") reads as a line with its parts out of place: when no candidate is an item
            // and a table is there, the table is read instead.
            if (lineResults.All(r => r.Result is not CopilotItem)) tableRows = Table(lines);
        }
        if (tableRows is null)
            foreach (var (index, result) in lineResults) Add(result, lines[index], items, unreadable);
        else
        {
            table = true;
            foreach (var (row, raw) in tableRows) Add(ReadRow(row, owner), raw, items, unreadable);
        }

        var read = table ? items.Count + unreadable.Count : candidates.Count;
        if (read == 0) return Empty(endCount == 0 ? CopilotStatus.NothingFound : CopilotStatus.NoTaskLines, endCount);
        // Same item twice: same folded from + what. A shared link is not enough (the actions of one meeting share its
        // recap link): the import compares their text. A hash set keeps a 20K-line paste linear.
        var distinct = items.DistinctBy(i => TaskSearch.Fold(i.From) + "\n" + TaskSearch.Fold(i.What)).ToList();
        return new CopilotAnswer(CopilotStatus.Read, distinct, unreadable, read, endCount, table);
    }

    private static CopilotAnswer Empty(CopilotStatus status, int? end) => new(status, [], [], 0, end, false);

    private static void Add(object result, string raw, List<CopilotItem> items, List<CopilotUnreadable> unreadable)
    {
        if (result is CopilotItem item) items.Add(item);
        else unreadable.Add(new CopilotUnreadable(Cut(raw, RawLength), (CopilotUnreadableReason)result));
    }

    /// <summary>Step 1 as lines, code-fence lines dropped. The task status paste-back reads its answer the same way.</summary>
    internal static List<string> CleanLines(string text) => Clean(text).Split('\n').Where(l => !Fence().IsMatch(l)).ToList();

    // Step 1: clean.
    internal static string Clean(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.Replace("\r\n", "\n").Replace('\r', '\n'))
            switch (c)
            {
                case (char)0x2028 or (char)0x2029 or (char)0x85: sb.Append('\n'); break;
                case '​' or '‌' or '‍' or '⁠' or '﻿': break;
                case '｜' or '│' or '¦': sb.Append('|'); break;
                case '“' or '”' or '„' or '″': sb.Append('"'); break;
                case '‘' or '’' or '‚' or '′': sb.Append('\''); break;
                case '\t' or '\n': sb.Append(c); break;
                default:
                    sb.Append(char.IsWhiteSpace(c) ? ' ' : c);
                    break;
            }
        return sb.ToString();
    }

    // Step 2: unwrap quote marks, bullets, whole-line emphasis, table edges and spaces, in a loop.
    // Index-based, so a line of 200K '|' or '> ' is linear. Whole-line emphasis is stripped only when the inside holds
    // no more of that mark, so each mark strips at most once and its inner scan runs at most three times.
    internal static string Unwrap(string line)
    {
        int s = 0, e = line.Length;
        while (true)
        {
            var (s0, e0) = (s, e);
            while (s < e && line[s] is ' ' or '\t') s++;
            while (e > s && line[e - 1] is ' ' or '\t') e--;
            s = SkipBullet(line, s, e);
            foreach (var mark in Marks)
                if (e - s > 2 * mark.Length && At(line, s, mark) && At(line, e - mark.Length, mark) &&
                    line.AsSpan(s + mark.Length, e - s - 2 * mark.Length).IndexOf(mark, StringComparison.Ordinal) < 0)
                    (s, e) = (s + mark.Length, e - mark.Length);
            if (s < e && line[s] == '|') s++;
            if (e > s && line[e - 1] == '|') e--;
            if (s == s0 && e == e0) return line[s..e];
        }
    }

    private static readonly string[] Marks = ["**", "__", "`"];

    private static bool At(string text, int index, string mark) => text.AsSpan(index).StartsWith(mark, StringComparison.Ordinal);

    // One quote mark (">"), bullet ("-", "*", "•") or number ("1.", "1)") and the spaces after it.
    private static int SkipBullet(string line, int s, int e)
    {
        var i = s;
        if (i < e && line[i] == '>') i++;
        else if (i + 1 < e && line[i] is '-' or '*' or '•' && char.IsWhiteSpace(line[i + 1])) i++;
        else
        {
            while (i < e && i - s < 3 && char.IsAsciiDigit(line[i])) i++;
            if (i == s || i + 1 >= e || line[i] is not ('.' or ')') || !char.IsWhiteSpace(line[i + 1])) return s;
            i++;
        }
        while (i < e && char.IsWhiteSpace(line[i])) i++;
        return i;
    }

    private static string[] Fields(string line) => Cells(line, line.Contains('|') ? '|' : '\t').Select(Emphasis).ToArray();

    // Split on the separator; "\|" is a literal "|" inside a cell, as in Markdown tables.
    private static List<string> Cells(string line, char sep)
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        for (var i = 0; i < line.Length; i++)
        {
            if (sep == '|' && line[i] == '\\' && i + 1 < line.Length && line[i + 1] == '|') { cell.Append('|'); i++; }
            else if (line[i] == sep) { cells.Add(cell.ToString().Trim()); cell.Clear(); }
            else cell.Append(line[i]);
        }
        cells.Add(cell.ToString().Trim());
        return cells;
    }

    internal static string Emphasis(string field)
    {
        int s = 0, e = field.Length;
        while (true)
        {
            while (s < e && field[s] == ' ') s++;
            while (e > s && field[e - 1] == ' ') e--;
            var stripped = false;
            foreach (var mark in Marks)
                if (e - s >= 2 * mark.Length && At(field, s, mark) && At(field, e - mark.Length, mark))
                {
                    (s, e) = (s + mark.Length, e - mark.Length);
                    stripped = true;
                }
            if (!stripped) return field[s..e];
        }
    }

    private static readonly HashSet<string> HeaderWords =
        ["task", "due", "from", "email", "e-mail", "address", "email address", "source", "asked", "what", "link", "action", "deadline", "requester", "asked by", "date", "url", "item"];

    // A header row names at least two columns after the first; Copilot's own headers may add columns we don't know
    // ("Notes"). A field that is a date or "none" is never a column name: a real TASK line whose from or what happens
    // to be a header word ("Requester", "Action Item") is read, or listed as unreadable, never skipped.
    private static bool IsHeader(string[] fields)
    {
        var rest = fields.Skip(1).ToList();
        if (rest.Any(f => IsNone(f) || Day(f) is not null)) return false;
        var known = rest.Count(f => HeaderWords.Contains(f.ToLowerInvariant()));
        return known >= 2 || (known == 1 && fields.Length == 2);
    }

    // Steps 5 and 6 for a TASK line read by position. Supports both the 8-column format
    // (TASK | due | from | email | source | asked | what | link) and the legacy 7-column format
    // (TASK | due | from | source | asked | what | link).
    private static object ReadLine(string[] f, Dictionary<string, string> refs, string[] owner)
    {
        if (f.Length < 6) return CopilotUnreadableReason.TooFewParts;

        var legacyOk = ValidSourceAndAsked(f, 3, out var legacySource, out var legacyAsked);
        var emailSource = CopilotSource.Other;
        DateOnly? emailAsked = null;
        var emailOk = f.Length >= 7 && ValidSourceAndAsked(f, 4, out emailSource, out emailAsked);
        bool hasEmail;
        if (emailOk && !legacyOk) hasEmail = true;
        else if (legacyOk && !emailOk) hasEmail = false;
        else if (emailOk && legacyOk)
            hasEmail = ParseEmail(f[3]) is not null || (emailSource != CopilotSource.Other && legacySource == CopilotSource.Other);
        else
            return CopilotUnreadableReason.PartsOutOfPlace;

        var emailField = hasEmail ? f[3] : null;
        var source = hasEmail ? emailSource : legacySource;
        var asked = hasEmail ? emailAsked : legacyAsked;
        var whatStart = hasEmail ? 6 : 5;

        // With a link field or more, the link starts at the first field after `what` that is a link (a link may hold
        // "|"), else it is the last field. It never joins `what`: Link drops what isn't a usable link. A field with
        // words after a URL ("https://x docs") is text, so it stays in `what`. A second link ends the first.
        var whatEnd = f.Length;
        string? link = null;
        if (f.Length > whatStart + 1)
        {
            var linkSearchStart = whatStart + 1;
            var start = Enumerable.Range(linkSearchStart, f.Length - linkSearchStart).FirstOrDefault(i => IsLinkField(f[i]));
            whatEnd = start > 0 ? start : f.Length - 1;
            var linkEnd = Enumerable.Range(whatEnd + 1, f.Length - whatEnd - 1).FirstOrDefault(i => IsLinkField(f[i]));
            // Another link after it: the first is that one field ("link | notes | link" must not glue "|notes" onto it).
            link = Link(string.Join("|", f[whatEnd..(linkEnd > 0 ? whatEnd + 1 : f.Length)]), refs);
        }
        return Item(f[1], f[2], emailField, source, asked, string.Join(" | ", f[whatStart..whatEnd]), link, owner);
    }

    private static bool ValidSourceAndAsked(string[] f, int sourceIdx, out CopilotSource source, out DateOnly? asked)
    {
        source = Source(f[sourceIdx]);
        asked = Day(f[sourceIdx + 1]);
        // A non-date asked means a field is missing or extra: everything after it would be the wrong text.
        return asked is not null || (IsNone(f[sourceIdx + 1]) && source != CopilotSource.Other);
    }

    /// <summary>Validates an optional email token (plain, angle-bracketed, or Markdown mailto link). Returns null for
    /// `-`, `none`, empty, or anything without a non-empty local part and a domain containing `.`.</summary>
    internal static string? ParseEmail(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();
        if (text.Length > 320 || IsNone(text)) return null;
        if (MarkdownLink().Match(text) is { Success: true } md)
            text = md.Groups[2].Value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                ? md.Groups[2].Value[7..].Trim()
                : md.Groups[1].Value.Trim();
        if (text.Length > 2 && text[0] == '<' && text[^1] == '>') text = text[1..^1].Trim();
        if (text.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) text = text[7..].Trim();
        var plain = ContactKeys.PlainAddress(text);
        if (plain is null) return null;
        var at = plain.IndexOf('@');
        if (at <= 0 || at == plain.Length - 1) return null;
        var domain = plain[(at + 1)..];
        if (!domain.Contains('.') || domain[0] == '.' || domain[^1] == '.' || domain.Contains("..", StringComparison.Ordinal))
            return null;
        return plain;
    }

    private static bool IsLinkField(string field)
    {
        var f = field.TrimStart('<');
        return (f.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !f.Any(char.IsWhiteSpace)) || LeadingLink().IsMatch(f);
    }

    /// <summary>A field read as one sentence: citation markers and Markdown link syntax removed (the link text stays), runs of
    /// spaces made one, cut to <paramref name="max"/>. Bounded before any regex.</summary>
    internal static string Sentence(string text, int max) =>
        Cut(Spaces().Replace(CitationInText().Replace(MarkdownLink().Replace(Cut(text, 2 * max), "$1"), ""), " ").Trim(), max);

    private static object Item(string due, string from, string? email, CopilotSource source, DateOnly? asked, string what, string? link, string[] owner)
    {
        // Bounded before any regex: the regexes are linear, but a 200 KB field still has no business going through them.
        what = Sentence(what, WhatLength);
        if (IsNone(what)) return CopilotUnreadableReason.NoText;
        var dueDay = Day(due);
        var dueText = dueDay is null && !IsNone(due) ? Cut(due, 40) : null;
        from = Cut(from.Trim(), 3 * FromLength);
        string? fromBracketAddress = null;
        if (Address().Match(from) is { Success: true } m)
        {
            fromBracketAddress = ParseEmail(m.Groups[1].Value);
            from = from[..m.Index].Trim().Trim('"');
        }
        var address = ParseEmail(email) ?? fromBracketAddress;
        from = Cut(from, FromLength);
        var self = owner.Contains(TaskSearch.Fold(from));
        return new CopilotItem(dueDay, dueText, from, address, self, source, asked, what, link);
    }

    internal static string? Link(string field, Dictionary<string, string> refs)
    {
        field = field.Trim();
        if (field.Length > LinkCheck.MaxLength + 200) return null;
        if (field.Length > 2 && field[0] == '<' && field[^1] == '>') field = field[1..^1];
        string? url = null;
        if (MarkdownLink().Match(field) is { Success: true } md) url = md.Groups[2].Value;
        else if (Citation().IsMatch(field)) refs.TryGetValue(Number(field), out url);
        else if (!IsNone(field)) url = field;
        // LinkCheck's shape rules (https, no userinfo, port or backslash, ASCII host); the host list is the page's.
        return url is not null && !url.Any(char.IsWhiteSpace) && LinkCheck.Normalise(url) is not null ? url : null;
    }

    // Reference lists after the last TASK line: "[1]: https://…", "[1] Title https://…", "1. Title - https://…", "[1](https://…)".
    internal static Dictionary<string, string> References(IEnumerable<string> after)
    {
        var refs = new Dictionary<string, string>();
        foreach (var line in after)
        {
            var raw = Cut(line, 4 * LinkCheck.MaxLength);
            foreach (Match m in InlineRef().Matches(raw)) refs.TryAdd(m.Groups[1].Value, m.Groups[2].Value);
            if (RefLine().Match(raw) is { Success: true } r && Url().Match(r.Groups[2].Value) is { Success: true } u)
                refs.TryAdd(r.Groups[1].Value, u.Value.TrimEnd('.', ',', ')', '>'));
        }
        return refs;
    }

    // Step 4: a Markdown or tab-separated table whose header names what (or task, action) and from or due.
    private static List<(Dictionary<string, string> Row, string Raw)>? Table(List<string> lines)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var sep = lines[i].Contains('|') ? '|' : '\t';
            var head = Cells(lines[i], sep).Select(h => Emphasis(h).ToLowerInvariant()).ToArray();
            var what = Array.FindIndex(head, h => h == "what");
            if (what < 0) what = Array.FindIndex(head, h => h is "task" or "action" or "item");
            if (what < 0 || !head.Select(Column).Any(h => h is "from" or "due") || head.Length < 2) continue;

            var rows = new List<(Dictionary<string, string>, string)>();
            foreach (var line in lines.Skip(i + 1))
            {
                if (TableRule().IsMatch(line)) continue;
                var cells = Cells(line, sep);
                if (cells.Count < 2) break;
                var row = new Dictionary<string, string>();
                for (var c = 0; c < Math.Min(cells.Count, head.Length); c++)
                    row[c == what ? "what" : Column(head[c])] = Emphasis(cells[c]);
                rows.Add((row, line));
            }
            return rows.Count > 0 ? rows : null;
        }
        return null;
    }

    private static string Column(string head) => head switch
    {
        "deadline" => "due",
        "requester" or "asked by" => "from",
        "e-mail" or "address" or "email address" => "email",
        "date" => "asked",
        "url" => "link",
        _ => head,
    };

    private static object ReadRow(Dictionary<string, string> row, string[] owner)
    {
        string Get(string k) => row.TryGetValue(k, out var v) ? v : "";
        return Item(Get("due"), Get("from"), Get("email"), Source(Get("source")), Day(Get("asked")), Get("what"),
            Link(Get("link"), []), owner);
    }

    internal static CopilotSource Source(string text)
    {
        var words = TaskSearch.Fold(text).Split([' ', '-', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Any(w => w is "meeting" or "meetings" or "transcript" or "recap")) return CopilotSource.Meeting;
        if (words.Any(w => w is "teams" or "chat" or "channel")) return CopilotSource.Teams;
        if (words.Any(w => w is "email" or "mail" or "outlook" or "e")) return CopilotSource.Email;
        return CopilotSource.Other;
    }

    private static DateOnly? Day(string text) =>
        DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    internal static bool IsNone(string text) => text.Trim().ToLowerInvariant() is "" or "none" or "n/a" or "-" or "—";

    private static string[] OwnerNames(CoreOptions options) =>
        new[] { "me", "myself", "i", options.OwnerName }.Concat(options.OwnerAliases)
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => TaskSearch.Fold(n.Trim())).ToArray();

    private static string Number(string citation) =>
        new(citation.Select(c => "⁰¹²³⁴⁵⁶⁷⁸⁹".IndexOf(c) is var i and >= 0 ? (char)('0' + i) : c).Where(char.IsAsciiDigit).ToArray());

    internal static string Cut(string text, int max)
    {
        if (text.Length <= max) return text;
        var keep = max - 1;
        if (keep > 0 && char.IsHighSurrogate(text[keep - 1])) keep--; // never leave half an emoji
        return text[..keep] + "…";
    }

    [GeneratedRegex(@"^\s*(```|~~~)")] private static partial Regex Fence();
    // Pasted text is untrusted: every unanchored pattern runs NonBacktracking (linear time), and inputs are cut first.
    private const RegexOptions Linear = RegexOptions.NonBacktracking;

    [GeneratedRegex(@"^(\*\*|__|`)*TASK(\*\*|__|`)*\s*[|\t]", RegexOptions.IgnoreCase | Linear)] private static partial Regex Candidate();
    [GeneratedRegex(@"^END TASKS:?\s*(\d{1,9})(?:[\s.(].*)?$", RegexOptions.IgnoreCase | Linear)] private static partial Regex EndLine();
    [GeneratedRegex(@"^\s*(?:\[\^?\d+\]|[¹²³⁴⁵⁶⁷⁸⁹⁰]+)\s*$", Linear)] private static partial Regex Citation();
    [GeneratedRegex(@"^\[[^\]]*\]\(", Linear)] private static partial Regex LeadingLink();
    [GeneratedRegex(@"\[\^?\d+\]|[¹²³⁴⁵⁶⁷⁸⁹⁰]+", Linear)] private static partial Regex CitationInText();
    [GeneratedRegex(@"\[([^\]]*)\]\((https?://[^)\s]+|[^)\s]*)\)", Linear)] private static partial Regex MarkdownLink();
    [GeneratedRegex(@"\[\^?(\d+)\]\((https?://[^)\s]+)\)", Linear)] private static partial Regex InlineRef();
    [GeneratedRegex(@"^\s*\[?\^?(\d+)(?:\]:?|[.)])\s*(.*)$", Linear)] private static partial Regex RefLine();
    [GeneratedRegex(@"https?://\S+", Linear)] private static partial Regex Url();
    [GeneratedRegex(@"<([^<>\s]+@[^<>\s]+)>\s*$", Linear)] private static partial Regex Address();
    [GeneratedRegex(@"^[\s|:\-]+$")] private static partial Regex TableRule();
    [GeneratedRegex(@"\s{2,}")] private static partial Regex Spaces();
}
