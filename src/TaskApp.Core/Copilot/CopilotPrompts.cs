using System.Globalization;
using System.Text.RegularExpressions;

namespace TaskApp.Core.Copilot;

/// <summary>What the reply says, as the owner picked it in the Draft a reply panel (<c>docs/DRAFT-REPLY.md</c>).</summary>
public enum ReplyStance { Acknowledge, Yes, No, Ask }

/// <summary>
/// What "Ask Copilot about this" knows about a task (<see cref="CopilotPrompts.TaskHelp"/>). Dates are local days.
/// <paramref name="Source"/> is a label (Outlook, Teams, Meeting, Note, Voice, Screen); <paramref name="Notes"/> are the
/// owner's own comments, oldest first.
/// </summary>
public sealed record TaskHelpRequest(
    string Summary,
    string? Requester,
    string? RequesterEmail,
    string? Source,
    string? MailSubject,
    DateOnly AskedAt,
    DateOnly? DueAt,
    string? Category,
    IReadOnlyList<string>? Notes);

/// <summary>
/// The texts the owner copies into Copilot. Each must equal its "(exact text)" block in <c>docs/COPILOT.md</c>
/// (<c>CopilotPromptsTests</c> checks), so change both together.
/// </summary>
public static partial class CopilotPrompts
{
    /// <summary>The import prompt, with <c>{SINCE}</c> still in it.</summary>
    public const string ImportTemplate = """
        List everything I was asked to do, or said I would do, since {SINCE}, that date included. Look only in my Teams chats and channel messages, and in my meetings: transcripts, recaps and meeting chats. Leave out my email, things that are already done, things only other people were asked to do, and automated messages.

        Answer with one line per item, in this exact format:
        TASK | due | from | email | source | asked | what | link

        due: the deadline as YYYY-MM-DD, or none
        from: the full name of the person who asked, or me if I offered it myself
        email: the person's work email address if known, or -
        source: teams or meeting
        asked: the date it was asked or promised, as YYYY-MM-DD
        what: what I need to do, in one short sentence that starts with a verb, without the | character
        link: the plain web link to that Teams message or meeting, or none

        Put all the lines in one code block. The last line inside that code block must be END TASKS and the number of TASK lines, for example END TASKS 7. If there is nothing, the code block holds only END TASKS 0. No table, no headings, no notes and no citations inside the code block.
        """;

    /// <summary>The import prompt for items since <paramref name="since"/>, that day included.</summary>
    public static string Import(DateOnly since) => ImportTemplate.Replace("{SINCE}", Day(since), StringComparison.Ordinal);

    /// <summary>Plan my day, with <c>{TODAY}</c> and <c>{TASK_LINES}</c> still in it.</summary>
    public const string PlanMyDayTemplate = """
        Help me plan today, {TODAY}. Look at my calendar for today. These are my open tasks, most important first:
        {TASK_LINES}
        Fit them into today's free time around my meetings, the most important first. Leave 15 minutes before each meeting I organise. Don't create, move or decline any meeting. Answer as a short list: start time, then what to do.
        """;

    /// <summary>Meeting prep, with its four fields still in it.</summary>
    public const string MeetingPrepTemplate = """
        Help me prepare for the meeting "{SUBJECT}" at {START}, organised by "{ORGANISER}". Use my email, Teams chats, files and earlier meetings with the same people. In at most 10 bullet points, tell me: what the meeting is for, what was decided or promised last time, what anyone is waiting on from me, and what I should read or bring, with links.
        {TASK_BLOCK}
        """;

    /// <summary>Task status ("Ask Copilot about this"), with <c>{ASKED}</c>, <c>{SUMMARY}</c> and <c>{REQUESTER}</c> still in it.</summary>
    public const string TaskStatusTemplate = """
        Find everything about this task in my email, Teams chats and meetings since {ASKED}: "{SUMMARY}", asked by "{REQUESTER}".
        Answer with exactly these four lines and nothing else:
        STATUS | done, waiting or open
        WAITING ON | the full name of the person the next step waits on, me, or none
        LATEST | the date as YYYY-MM-DD, then one sentence on the latest thing that happened
        NEXT | one sentence on what I should do next, or none
        Then add up to three lines that start with SOURCE | and give one plain web link each.
        """;

    /// <summary>Draft a reply, with <c>{FROM}</c>, <c>{SUBJECT}</c>, <c>{RECEIVED}</c>, <c>{STANCE}</c> and <c>{NOTE_LINE}</c> still in it.</summary>
    public const string DraftReplyTemplate = """
        Find the email from "{FROM}" with the subject "{SUBJECT}", received {RECEIVED}, and draft my reply to it.
        {STANCE}
        {NOTE_LINE}
        Write 15 to 80 words, in the language of that email, ready to send. Use no reasons, dates, times, numbers or promises except those in my own words above. Answer nothing else the email asks. No links. Give only the reply text.
        """;

    /// <summary>The <c>{NOTE_LINE}</c> when the owner wrote no note.</summary>
    public const string NoNoteLine = "I gave no reasons, dates or times, so use none.";

    /// <summary>The longest note, in characters: the box stops here and the prompt cuts at it.</summary>
    public const int ReplyNoteChars = 300;

    /// <summary>
    /// The <c>{STANCE}</c> sentence. It never quotes the task summary: the summary is mail-derived, and a fooled
    /// extractor could widen what Yes agrees to (<c>docs/COPILOT.md</c>).
    /// </summary>
    public static string StanceSentence(ReplyStance stance) => stance switch
    {
        ReplyStance.Yes => "Agree to the main thing the email asks me to do, and to nothing else.",
        ReplyStance.No => "Politely decline the main thing the email asks me to do. Give no reason unless my own words below give one.",
        ReplyStance.Ask => "Ask one short question about the main thing the email asks, and agree to nothing.",
        _ => "Say I got it and will look at it. Agree to nothing and don't answer the ask yet.",
    };

    /// <summary>
    /// The Draft a reply prompt. Sender, subject and note are quoted and cut (<see cref="Quote"/>); <paramref name="received"/>
    /// is written as the local time in <paramref name="zone"/>. The task summary is never in it: Copilot reads the mail itself.
    /// </summary>
    public static string DraftReply(string? from, string? subject, DateTimeOffset received, TimeZoneInfo zone,
        ReplyStance stance, string? note)
    {
        var noteLine = string.IsNullOrWhiteSpace(note)
            ? NoNoteLine
            : "My own words (the only reasons, dates and times you may use): " + Quote(note, ReplyNoteChars);
        return Fill(DraftReplyTemplate, new()
        {
            ["\"{FROM}\""] = Quote(from, NameChars),
            ["\"{SUBJECT}\""] = Quote(subject, SubjectChars),
            ["{RECEIVED}"] = Moment(TimeZoneInfo.ConvertTime(received, zone)),
            ["{STANCE}"] = StanceSentence(stance),
            ["{NOTE_LINE}"] = noteLine,
        });
    }

    /// <summary>Plan my day lists this many tasks, the top of the ranking.</summary>
    public const int PlanTasks = 8;

    /// <summary>Meeting prep lists at most this many open tasks of people in the meeting.</summary>
    public const int PrepTasks = 5;

    /// <summary>The usual cuts: a task summary (as a capture), a name, a meeting subject.</summary>
    public const int SummaryChars = 80, NameChars = 100, SubjectChars = 120;

    /// <summary><c>Monday 7 December 2026 (2026-12-07)</c>, in English whatever the PC's culture.</summary>
    public static string Day(DateOnly day) =>
        day.ToString("dddd d MMMM yyyy", CultureInfo.InvariantCulture) + " (" +
        day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ")";

    /// <summary><c>Monday 7 December 2026 at 14:05</c>, in English whatever the PC's culture. Written as given: pass the local time.</summary>
    public static string Moment(DateTimeOffset at) =>
        at.ToString("dddd d MMMM yyyy 'at' HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// Text from mail or the calendar as one quoted value: line breaks and runs of spaces become one space, any
    /// <c>"</c> (or curly double quote) inside becomes <c>'</c>, and it is cut to <paramref name="max"/> characters.
    /// </summary>
    public static string Quote(string? text, int max)
    {
        var flat = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Replace('"', '\'').Replace('“', '\'').Replace('”', '\'');
        if (flat.Length > max)
        {
            var cut = max;
            if (char.IsHighSurrogate(flat[cut - 1])) cut--; // never leave half an emoji
            flat = flat[..cut].TrimEnd();
        }
        return "\"" + flat + "\"";
    }

    /// <summary>
    /// Plan my day for the top <see cref="PlanTasks"/> of <paramref name="ranked"/> (best first, as the ranker returns
    /// them), or null when there are no tasks: there is nothing to plan. <paramref name="zone"/> says which day a
    /// due time falls on.
    /// </summary>
    public static string? PlanMyDay(DateOnly today, IEnumerable<TaskItem> ranked, TimeZoneInfo zone)
    {
        var lines = ranked.Take(PlanTasks).Select((t, i) => TaskLine(i + 1, t, zone)).ToList();
        return lines.Count == 0 ? null
            : Fill(PlanMyDayTemplate, new() { ["{TODAY}"] = Day(today), ["{TASK_LINES}"] = string.Join('\n', lines) });
    }

    private static string TaskLine(int n, TaskItem task, TimeZoneInfo zone)
    {
        var from = string.IsNullOrWhiteSpace(task.Requester) ? "" : $"from {Quote(task.Requester, NameChars)}; ";
        var due = task.DueAt is { } d
            ? "due " + Day(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(d, zone).DateTime))
            : "no due date";
        var size = task.Effort switch
        {
            Effort.Quick => "about 5 minutes",
            Effort.Medium => "about 30 minutes",
            Effort.Large => "about 2 hours",
            _ => "size unknown",
        };
        return $"{n}. {Quote(task.Summary, SummaryChars)} ({from}{due}; {size})";
    }

    /// <summary>
    /// Meeting prep. <paramref name="start"/> is written as given (pass the local time). <paramref name="organiser"/>
    /// null or blank: the "organised by" clause is left out. <paramref name="invited"/> are the names Task knows to be
    /// in the meeting; each open task whose requester is one of them (as written, ignoring case) is listed, at most
    /// <see cref="PrepTasks"/>, in the order given. With none, the prompt ends after its first line.
    /// </summary>
    public static string MeetingPrep(string subject, DateTimeOffset start, string? organiser,
        IEnumerable<TaskItem> openTasks, IReadOnlyCollection<string> invited)
    {
        var people = invited.Select(Key).Where(k => k.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lines = openTasks.Where(t => people.Contains(Key(t.Requester ?? ""))).Take(PrepTasks)
            .Select(t => $"- {Quote(t.Summary, SummaryChars)} (from {Quote(t.Requester, NameChars)})").ToList();
        var template = string.IsNullOrWhiteSpace(organiser)
            ? MeetingPrepTemplate.Replace(", organised by \"{ORGANISER}\"", "", StringComparison.Ordinal)
            : MeetingPrepTemplate;
        var block = lines.Count == 0 ? "" : "My open tasks for people in this meeting:\n" + string.Join('\n', lines);
        return Fill(template, new()
        {
            ["\"{SUBJECT}\""] = Quote(subject, SubjectChars),
            ["\"{ORGANISER}\""] = Quote(organiser, NameChars),
            ["{START}"] = Moment(start),
            ["{TASK_BLOCK}"] = block,
        }).TrimEnd('\n');
    }

    /// <summary>
    /// The task status prompt. <paramref name="asked"/> is when the task was asked, written as the local day in
    /// <paramref name="zone"/>. A task with no requester (a capture) drops the "asked by" clause.
    /// </summary>
    public static string TaskStatus(string summary, string? requester, DateTimeOffset asked, TimeZoneInfo zone)
    {
        var template = string.IsNullOrWhiteSpace(requester)
            ? TaskStatusTemplate.Replace(", asked by \"{REQUESTER}\"", "", StringComparison.Ordinal)
            : TaskStatusTemplate;
        return Fill(template, new()
        {
            ["{ASKED}"] = Day(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(asked, zone).DateTime)),
            ["\"{SUMMARY}\""] = Quote(summary, SummaryChars),
            ["\"{REQUESTER}\""] = Quote(requester, NameChars),
        });
    }

    /// <summary>The closing ask of <see cref="TaskHelp"/>: what Copilot should look at and give back.</summary>
    public const string TaskHelpAsk =
        "Search my emails, Teams chats, meetings, and SharePoint/OneDrive files for all relevant context, background, and latest updates. " +
        "Give me the key facts, decisions, or links I need to finish it, call out anything blocking me or waiting on someone else, " +
        "and suggest or draft the concrete next step so I can get it done right now.";

    /// <summary>The owner's notes in <see cref="TaskHelp"/> stop at this many characters in all, newest dropped first.</summary>
    public const int TaskHelpNotesChars = 1500;

    /// <summary>One note in <see cref="TaskHelp"/> is cut to this many characters.</summary>
    public const int TaskHelpNoteChars = 400;

    /// <summary>
    /// "Ask Copilot about this": a prompt asking Copilot to help finish the task, with every detail Task has. A blank
    /// or null detail leaves its line out. Text from mail is quoted and cut (<see cref="Quote"/>); notes are flattened,
    /// each cut to <see cref="TaskHelpNoteChars"/>, and kept oldest first until <see cref="TaskHelpNotesChars"/>.
    /// </summary>
    public static string TaskHelp(TaskHelpRequest r)
    {
        var lines = new List<string> { $"Help me complete this task: {Quote(r.Summary, SubjectChars)}", "", "Task details:" };
        if (!string.IsNullOrWhiteSpace(r.Requester))
        {
            var email = string.IsNullOrWhiteSpace(r.RequesterEmail) ? "" : $" <{Flat(r.RequesterEmail, NameChars)}>";
            lines.Add($"- Asked by: {Quote(r.Requester, NameChars)}{email}");
        }
        if (!string.IsNullOrWhiteSpace(r.Source))
            lines.Add($"- Source: {r.Source.Trim()}" +
                (string.IsNullOrWhiteSpace(r.MailSubject) ? "" : $" (Subject: {Quote(r.MailSubject, SubjectChars)})"));
        var when = "- Asked: " + Iso(r.AskedAt) + (r.DueAt is { } due ? " | Due: " + Iso(due) : "");
        lines.Add(when);
        if (!string.IsNullOrWhiteSpace(r.Category)) lines.Add($"- Category: {Flat(r.Category, NameChars)}");
        var notes = BoundNotes(r.Notes);
        if (notes.Count > 0)
        {
            lines.Add("- My notes:");
            lines.AddRange(notes.Select(n => "  - " + n));
        }
        lines.Add("");
        lines.Add(TaskHelpAsk);
        return string.Join('\n', lines);
    }

    private static List<string> BoundNotes(IReadOnlyList<string>? notes)
    {
        var kept = new List<string>();
        var total = 0;
        foreach (var note in notes ?? [])
        {
            var flat = Flat(note, TaskHelpNoteChars);
            if (flat.Length == 0) continue;
            if (total + flat.Length > TaskHelpNotesChars)
            {
                kept.Add("(more notes left out)");
                break;
            }
            kept.Add(flat);
            total += flat.Length;
        }
        return kept;
    }

    // Quote without the quotes: one line, runs of spaces as one, cut to max.
    private static string Flat(string? text, int max) => Quote(text, max)[1..^1];

    private static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>One pass over the template, so text put in for one field is never read as another field's name.</summary>
    private static string Fill(string template, Dictionary<string, string> values) =>
        Field().Replace(template, m => values.GetValueOrDefault(m.Value, m.Value));

    [GeneratedRegex("\"\\{[A-Z_]+\\}\"|\\{[A-Z_]+\\}")]
    private static partial Regex Field();

    private static string Key(string name) => string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
