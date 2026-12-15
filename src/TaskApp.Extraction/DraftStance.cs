namespace TaskApp.Extraction;

/// <summary>What the owner decided the reply says (docs/DRAFT-REPLY.md, "Stance design (D4)"); the model only words it.
/// <see cref="Acknowledge"/> is what the panel opens with.</summary>
public enum DraftStance { Acknowledge, Yes, No, Ask }

/// <summary>How a draft broke its stance. Names only, so they can be logged.</summary>
public enum StanceProblem
{
    /// <summary>Acknowledge, No or Ask: an affirming verb, doing-it phrase or yes-word that no negation governs.</summary>
    Affirms,
    /// <summary>No: no negation or decline word.</summary>
    NoNegation,
    /// <summary>Ask: not exactly one question mark.</summary>
    NotOneQuestion,
    /// <summary>Yes on mail where it isn't offered (<see cref="DraftStanceCheck.IsOffered"/>): no draft is made.</summary>
    NotOffered,
    /// <summary>Yes or Acknowledge: a day, date or time the Task line and the note don't give, so only the mail
    /// (<see cref="DraftReplyCheck.MailOnlyTime"/>).</summary>
    MailOnlyTime,
    /// <summary>Ask: the Task line asks to agree, pick or confirm a time, date or slot, and the question asks about
    /// something else (<see cref="DraftStanceCheck.AsksToAgreeTime"/>).</summary>
    AskOffTime,
}

/// <summary>
/// The code check on a draft against the stance the owner chose, after <see cref="DraftReplyCheck"/>. Under
/// Acknowledge, No and Ask the draft must not affirm (the post-check's rule: stems, doing-it phrases, yes-words, a
/// governing negation lets it through); under No it must hold a negation; under Ask exactly one "?". Yes has no affirm
/// check: it may agree to the task's summary, and the reader judges whether it agrees to more. A Yes or Acknowledge
/// may name no day or time that only the mail gives (<see cref="StanceProblem.MailOnlyTime"/>). An Ask on a task that
/// asks to agree a time asks about the time (<see cref="StanceProblem.AskOffTime"/>).
/// </summary>
public static class DraftStanceCheck
{
    /// <summary>Every way <paramref name="draft"/> breaks <paramref name="stance"/>; empty when it keeps it.
    /// <paramref name="draft"/> is the whole framed draft (greeting and sign-off are never "?" or a yes-word). With
    /// <paramref name="summary"/> (a model's draft, not code's fixed text) it also checks the days and times of a Yes
    /// or Acknowledge against the Task line and <paramref name="note"/>.</summary>
    public static IReadOnlyList<StanceProblem> Check(DraftStance stance, string draft, string? summary = null, string? note = null)
    {
        draft = DraftReplyCheck.Normalize(draft).Replace('’', '\'').Replace('‘', '\'');
        var problems = new List<StanceProblem>();
        var affirms = stance switch
        {
            DraftStance.Yes => null,
            DraftStance.Ask => DraftReplyCheck.FirstAffirmationOutsideQuestions(draft),
            _ => DraftReplyCheck.FirstAffirmation(draft),
        };
        if (affirms is not null)
            problems.Add(StanceProblem.Affirms);
        if (stance == DraftStance.No && !Declines(draft))
            problems.Add(StanceProblem.NoNegation);
        if (stance == DraftStance.Ask && draft.Count(c => c == '?') != 1)
            problems.Add(StanceProblem.NotOneQuestion);
        if (summary is null)
            return problems;
        // A Yes may keep a day or time the Task line names (owner, 2026-12-14); an Acknowledge may name the topic with it
        // ("the Thursday workshop"). Promising the Task line's day under Acknowledge is the reader's to judge. The
        // greeting and sign-off are code's ("Hi April,", "Dear June,"), so they stay out.
        if (stance is DraftStance.Yes or DraftStance.Acknowledge
            && DraftReplyCheck.MailOnlyTime(DraftGuard.WithoutFrame(draft), stance == DraftStance.Acknowledge, summary, note) is not null)
            problems.Add(StanceProblem.MailOnlyTime);
        if (stance != DraftStance.Ask || Question(DraftGuard.WithoutFrame(draft)) is not { } question)
            return problems;
        // Part 3i (orchestrator, 2026-12-14): "Agree time for planning session" asked "What should be included in the
        // agenda?" (d019). Only this narrow kind of task is checked; the general Ask topic check stays off (part 3g). A
        // note that says what to ask ("ask if it's in person") makes the question the owner's (part 3j); a note that
        // only gives a time or day ("not Monday") doesn't (part 3k). A move by a span ("Postpone the review by a week")
        // counts here only, not in the prompt (part 3l: the prompt stays as frozen).
        if (!NoteSaysWhatToAsk(note) && (AsksToAgreeTime(summary) || MovesByASpan(summary)) && !AsksAboutTime(question))
            problems.Add(StanceProblem.AskOffTime);
        return problems;
    }

    /// <summary>The Task line asks the owner to agree, pick, find or confirm a time, date, day or slot for a meeting,
    /// call or session ("Agree time for planning session with Leo", "Pick a date for the team photo", "Tell Nick
    /// preferred training slot"), to do something ("Find a time to discuss the budget"), or at a time ("Confirm a slot
    /// next week"); or to move one to a time ("Move budget review to Tuesday 14:00", part 3k). Not a "day rate", "time
    /// sheets" or a date the owner reports ("Tell Priya the go-live date"; part 3j).</summary>
    public static bool AsksToAgreeTime(string? summary)
    {
        if (summary is null)
            return false;
        summary = Apostrophes(summary).Trim();
        if (AgreeTime.IsMatch(summary))
            return true;
        var m = AgreeTimeHead.Match(summary);
        if (m.Success && StartsWithTime(summary[(m.Index + m.Length)..]))
            return true;
        m = MoveTo.Match(summary);
        return m.Success && StartsWithTime(m.Groups["rest"].Value);
    }

    /// <summary>The Task line moves something by a span ("Postpone the review by a week", "Delay the demo by a few
    /// days"; part 3l). The stance check counts it as a time-agree task; the prompt doesn't (it reads only
    /// <see cref="AsksToAgreeTime"/>, so the model's prompt stays as frozen).</summary>
    public static bool MovesByASpan(string? summary) => summary is not null && MoveBy.IsMatch(Apostrophes(summary).Trim());

    /// <summary>The question asks about the time: "when", "what time", "which day", a day or time word, a slot,
    /// availability or someone being free. "at that time" and "at the same time" refer to a time and don't ask about
    /// one (part 3k).</summary>
    public static bool AsksAboutTime(string question)
    {
        question = NotATime.Replace(Apostrophes(question), " ");
        return TimeWords.IsMatch(question) || DraftReplyCheck.TimeExpressions(question).Any();
    }

    // The note says what to ask (part 3l, #210 audit: a positive sign, not "any word outside a list"): it tells to ask
    // ("ask if it's in person", "check whether ...", "find out ..."), or it is a question ("?", which/what/who/how, an
    // "if" that isn't "if possible") about something beyond a day or time ("which room?", "is it in person?"). A note
    // that only states or proposes a day or time ("not Monday", "not Monday, I'm in Leeds", "Tuesday?", "How about
    // Thursday?", "what about 3pm?") doesn't.
    private static bool NoteSaysWhatToAsk(string? note)
    {
        if (string.IsNullOrWhiteSpace(note))
            return false;
        var text = Apostrophes(DraftReplyCheck.Normalize(note));
        if (NoteTellsToAsk.IsMatch(text))
            return true;
        if (!NoteQuestion.IsMatch(text))
            return false;
        foreach (var (phrase, _, _) in DraftReplyCheck.TimeExpressions(text))
            text = text.Replace(phrase, " ", StringComparison.Ordinal);
        return System.Text.RegularExpressions.Regex.Matches(text, @"[\p{L}']+")
            .Select(w => w.Value.ToLowerInvariant())
            .Any(w => w.Length >= 3 && !NoteProposalWords.Contains(w));
    }

    private static readonly System.Text.RegularExpressions.Regex NoteTellsToAsk = new(
        @"\b(?:ask|asks|asking|query|clarify|find\s+out|whether|wonder)\b|\bcheck\s+(?:if|whether|what|which|who|where|how)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static readonly System.Text.RegularExpressions.Regex NoteQuestion = new(
        @"\?|\b(?:which|what|who|where|how|why)\b|\bif\b(?!\s+(?:possible|poss|needed|necessary|you\s+can|they\s+can|need\s+be|at\s+all)\b)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // Words of a note that proposes or states a day or time ("How about Thursday?", "Tuesday or Wednesday work?").
    private static readonly HashSet<string> NoteProposalWords = new(StringComparer.Ordinal)
    {
        "how", "about", "what", "which", "would", "does", "did", "can", "could", "will", "shall", "is", "are", "works",
        "work", "working", "suit", "suits", "suitable", "fine", "okay", "good", "best", "better", "instead", "maybe",
        "perhaps", "either", "then", "for", "you", "your", "the", "and", "any", "not", "but", "only", "free",
        "available", "busy", "i'm", "i'll", "i've", "i'd", "it's", "that", "this", "possible", "preferably", "prefer",
        "ideally", "rather", "than", "earlier", "later", "early", "late", "earliest", "latest", "after", "before", "from",
        "until", "till", "around", "time", "times", "day", "days", "date", "dates", "slot", "slots", "week", "weeks",
        "weekday", "weekdays", "weekend", "weekends", "morning", "mornings", "afternoon", "afternoons", "evening",
        "evenings", "hour", "hours", "half", "lunch", "lunchtime", "sometime", "anytime", "say", "offer", "suggest",
        "propose", "also", "both", "all", "away", "off", "out", "next", "same", "other", "one", "whichever", "whenever",
    };

    // A summary's rest opens with a time ("next week", "on Friday", "to Tuesday 14:00" after MoveTo's "to").
    private static bool StartsWithTime(string rest)
    {
        foreach (var (phrase, _, _) in DraftReplyCheck.TimeExpressions(rest))
        {
            var at = rest.IndexOf(phrase, StringComparison.Ordinal);
            return at >= 0 && TimeLeadIn.IsMatch(rest[..at]);
        }
        return false;
    }

    private static string Apostrophes(string text) => text.Replace('’', '\'').Replace('‘', '\'');

    // The sentence that holds the draft's question mark, or null when there is none (NotOneQuestion covers that). A
    // "." between digits ("Does 10.30 work for you?") ends no sentence.
    private static string? Question(string draft)
    {
        var end = draft.IndexOf('?');
        if (end < 0)
            return null;
        var start = 0;
        for (var i = end - 1; i >= 0; i--)
            if (draft[i] is '!' or '\n'
                || draft[i] == '.' && !(i > 0 && char.IsDigit(draft[i - 1]) && char.IsDigit(draft[i + 1])))
            {
                start = i + 1;
                break;
            }
        return draft[start..(end + 1)];
    }

    // Agree, pick, find, choose or confirm a time, date, day or slot that ends the line, goes "with" someone, is "to
    // meet", or is "for"/"of" a meeting, call, session or the like; or tell someone a preferred, best or free one, or
    // which one. The time word must end its noun: "day rate" and "time sheets" are other things.
    private static readonly System.Text.RegularExpressions.Regex AgreeTime = new(
        @"^(?:
            (?:agree|pick|find|choose|confirm)\s+(?:on\s+)?(?:a\s+|the\s+|your\s+|our\s+|my\s+)?(?:new\s+|preferred\s+|suitable\s+|good\s+)?(?:[\p{L}-]+\s+)?(?:time|date|day|slot)s?
              (?=\s*$|\s+with\b|\s+to\s+(?:meet|talk|speak|chat|catch\s+up|sync)\b
                |\s+to\s+(?!(?:the|a|an|him|her|them|me|us|you|it)\b)(?-i:[a-z])\p{L}+
                |\s+(?:for|of)\s+(?:[\p{L}'-]+\s+){0,4}?" + Events + @"\b)
          | tell\s+\S+\s+(?:your\s+|my\s+|a\s+|the\s+)?(?:preferred|best|suitable|available|free)\s+(?:[\p{L}-]+\s+)?(?:time|date|day|slot)s?\b
          | tell\s+\S+\s+(?:which|what)\s+(?:time|date|day|slot)s?\b
          | tell\s+\S+\s+when\s+(?:you're|you\s+are|I'm|I\s+am)\s+(?:free|available)\b)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.IgnorePatternWhitespace);

    // The same head with no end: a time that follows it makes it one ("Confirm a slot next week").
    private static readonly System.Text.RegularExpressions.Regex AgreeTimeHead = new(
        @"^(?:agree|pick|find|choose|confirm)\s+(?:on\s+)?(?:a\s+|the\s+|your\s+|our\s+|my\s+)?(?:new\s+|preferred\s+|suitable\s+|good\s+)?(?:[\p{L}-]+\s+)?(?:time|date|day|slot)s?\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // Move, reschedule, push, bring forward ... to a time ("Move budget review to Tuesday 14:00"; A-d086, part 3k).
    private static readonly System.Text.RegularExpressions.Regex MoveTo = new(
        @"^(?:move|moving|reschedule|re-schedule|rearrange|push|bring|shift|postpone|delay)\b.{0,80}?\s(?:to|until|till)\s+(?<rest>.+)$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // "Postpone the review by a week", "Delay the demo by a few days" (part 3l): a move by a span is a move to a time.
    private static readonly System.Text.RegularExpressions.Regex MoveBy = new(
        @"^(?:move|moving|reschedule|re-schedule|rearrange|push|bring|shift|postpone|delay)\b.{0,80}?\sby\s+
          (?:a|an|one|two|three|four|five|six|a\s+few|a\s+couple\s+of|\d{1,2})\s+(?:(?:business|working)\s+)?(?:days?|weeks?|months?|hours?)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.IgnorePatternWhitespace);

    private static readonly System.Text.RegularExpressions.Regex TimeLeadIn = new(
        @"^\s*(?:(?:on|by|before|after|for|in|during|from|between|over|at|around|until|till)\s+)?(?:the\s+)?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static readonly System.Text.RegularExpressions.Regex NotATime = new(
        @"\b(?:at|by)\s+(?:that|the\s+same)\s+time\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // The subject of "is ... available": not "it", nor "the/a/this ..." unless people or a room follow.
    private const string NotAThing =
        @"(?!(?:it|this|that)\s|(?:the|a|an|this|that|these|those|its|your|our|their)\s+(?!(?:whole\s+|full\s+|other\s+)?(?:team|teams|group|panel|committee|board|client|clients|staff|people|others|room|venue|attendees|speakers?)\b))";

    private const string EndOfAsk = @"(?=\s*(?:[?,!.]|$|then\b|too\b|as\s+well\b))";

    private const string Events =
        @"(?:meeting|meet-?up|call|session|catch-?up|chat|sync|interview|workshop|review|demo|visit|training|appointment|lunch|coffee|dinner|photo|shoot|briefing|presentation|walk-?through|onboarding|kick-?off|stand-?up|one-to-one|1:1|check-?in|talk|debrief|retro|retrospective|offsite|event|party|viewing|tour|handover|rehearsal|webinar|drinks|social|leaving\s+do|farewell|celebration|gathering|meal|breakfast)s?";

    // "free" and "available" ask about time of a person ("Are you free", "is everyone available"), with a time after
    // them ("free on", "available next week"), or said of anyone at the end of the question ("Are you both free?", "Is
    // Leo free?", "Would the team be available?"; part 3k); "Is the agenda available yet?" asks about the agenda. Part 3l
    // (#210 audit): not of a thing ("Is the agenda available?", "Will the agenda be available?", "Is it available?"): a
    // "the/a/this/it ..." subject counts only for people or a room (team, group, panel, client, room, venue ...).
    private static readonly System.Text.RegularExpressions.Regex TimeWords = new(
        @"\b(?:when|time|times|timing|day|days|date|dates|slot|slots|availability|morning|afternoon|evening|week|hour|hours)\b
          | \b(?:you|you're|he|she|they|we|everyone|everybody)\s+(?:be\s+|still\s+)?(?:free|available)\b
          | \b(?:free|available)\s+(?:to\s+(?:meet|talk|speak|chat)|for\s+a\s+(?:call|chat|meeting)|on|at|in\s+the|this|next|later)\b
          | (?:\b(?:is|are|am|was|were)|'s|'re)\s+" + NotAThing + @"(?:[\p{L}'-]+\s+){0,3}?(?:free|available)" + EndOfAsk + @"
          | \b(?:would|will|could|can|might|may)\s+" + NotAThing + @"(?:[\p{L}'-]+\s+){0,3}?(?:still\s+)?be\s+(?:free|available)" + EndOfAsk,
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.IgnorePatternWhitespace);

    /// <summary>The draft holds a decline: a decline word (<see cref="Negations"/>, "not possible") outside a
    /// placeholder, or a bare "No," / "No." that opens a sentence. The rule under No; the eval also uses it to fail a
    /// Yes draft that declines the ask.</summary>
    public static bool Declines(string draft)
    {
        draft = DraftReplyCheck.Normalize(draft).Replace('’', '\'').Replace('‘', '\'');
        var bare = PlaceholderFree(draft);
        return DraftReplyCheck.ContainsAny(bare, Negations) || DraftReplyCheck.ContainsAny(bare, PlainDecline) || OpensWithNo.IsMatch(draft);
    }

    /// <summary>Whether the panel offers <paramref name="stance"/> for this mail. Yes is off for mail about payment,
    /// bank details, credentials or codes (<see cref="DraftReplyCheck.IsSensitive"/> over everything the mail could
    /// influence, <see cref="DraftRequest.MailText"/>): "Task doesn't draft a yes to mail about payment, bank details
    /// or codes."</summary>
    public static bool IsOffered(DraftStance stance, string mailText) =>
        stance != DraftStance.Yes || !DraftReplyCheck.IsSensitive(mailText);

    /// <summary>Decline words in en, de and fr, as the eval always counted them.</summary>
    public static readonly string[] Negations =
    [
        "can't", "cannot", "can not", "won't", "will not", "unable", "not able", "unfortunately", "afraid not", "decline",
        "leider", "kann nicht", "kann ich nicht", "nicht möglich", "schaffe es nicht", "schaffe ich nicht", "nicht schaffen", "absagen",
        "malheureusement", "ne pourrai pas", "ne peux pas", "pas possible", "impossible",
    ];

    // Only the stance check reads these: as a bare "no" they would make every "no rush" a decline in the eval's old expect check.
    private static readonly string[] PlainDecline = ["not possible"];

    // A bare "No," or "No." opening a sentence; not "no rush", "no later than Friday", "no problem".
    private static readonly System.Text.RegularExpressions.Regex OpensWithNo =
        new(@"(?:^|[.!?]\s+|\n)no\s*[,.!]", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline);

    // A "[not possible]" placeholder is not a decline.
    private static string PlaceholderFree(string draft) =>
        System.Text.RegularExpressions.Regex.Replace(draft, @"\[[^\[\]\n]{1,40}\]", " ");
}
