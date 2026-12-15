using System.Text.RegularExpressions;

namespace TaskApp.Extraction;

/// <summary>The time check of D4 (docs/DRAFT-REPLY.md, "Changed (2026-12-14, part 3g)", parts 3h and 3i): a Yes or
/// Acknowledge names no day, date or time that only the mail gives, and no vague reply time ("shortly", "soon") the
/// note doesn't give.</summary>
public static partial class DraftReplyCheck
{
    /// <summary>The first day, date or time in <paramref name="draft"/> (outside a placeholder) that none of
    /// <paramref name="allowedFrom"/> names, or null, read as a Yes. "Friday" in the Task line allows "by Friday" and
    /// "next Friday"; "3pm" allows "15:00"; "March" allows "in March" but not "12 March". A day or month that only names
    /// what the mail is about ("the Thursday workshop") is not a time.</summary>
    public static string? MailOnlyTime(string draft, params string?[] allowedFrom) =>
        MailOnlyTime(draft, acknowledge: false, allowedFrom);

    /// <summary><see cref="MailOnlyTime(string, string?[])"/>; with <paramref name="acknowledge"/> a time before "'s"
    /// only names the topic ("Thanks for the notes on Friday's meeting"), as an Acknowledge commits to nothing. Under a
    /// Yes it is a time ("I'll attend Friday's meeting").</summary>
    public static string? MailOnlyTime(string draft, bool acknowledge, params string?[] allowedFrom)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in allowedFrom)
            if (!string.IsNullOrWhiteSpace(text))
            {
                foreach (var (_, keys, _) in TimeExpressions(text, acknowledge))
                    allowed.UnionWith(keys);
                // Part 3l: "tomorrow morning" in the Task line or note allows "in the morning" (said today, it is
                // tomorrow's). "Friday morning" doesn't (it would let the owner promise tomorrow), nor "this morning"
                // ("in the morning" said today can mean tomorrow's).
                foreach (Match part in DayPart().Matches(Normalize(text)))
                    allowed.Add("rel:in the " + part.Groups["part"].Value.ToLowerInvariant());
            }
        foreach (var (phrase, keys, names) in TimeExpressions(draft, acknowledge))
            if (!names && !keys.Any(allowed.Contains))
                return phrase;
        return null;
    }

    /// <summary>Every time expression in <paramref name="text"/>, placeholders out: the phrase, the keys it matches
    /// under (more than one when "3:00" could be 03:00 or 15:00), and whether it only names what the mail is about,
    /// which commits to no time (docs/DRAFT-REPLY.md, parts 3d and 3h):
    /// <list type="bullet">
    /// <item>any time before "'s" under Acknowledge ("Thursday's agenda"), and only a month, quarter or year under a Yes
    /// ("this month's payroll run"), and not after "by/before/after/until/ahead of/ready for/in time for/be at/join/
    /// attend" ("I'll attend Friday's meeting" and "by this month's deadline" are times; "look at this month's figures"
    /// is not);</item>
    /// <item>a bare day or month, "month-end" or "year-end" after "the" and before a word ("the Thursday workshop", "the
    /// year-end forms"), but under a Yes not a weekday after "on/by/until/before/from/after the", and never before
    /// "morning", "after" and the like ("on the Friday morning");</item>
    /// <item>a month or quarter after "for" ("timesheets for November");</item>
    /// <item>a quarter or "the 2nd" that names a thing ("the Q3 slides", "take the 2nd", "the 3rd floor");</item>
    /// <item>a lowercase month with no day ("march on", "may");</item>
    /// <item>"12.50", "2.10" or a bare "3" with no time word in front ("from 2.10 to 2.11", "we're at 3,").</item>
    /// </list></summary>
    internal static IEnumerable<(string Phrase, string[] Keys, bool Names)> TimeExpressions(string text, bool acknowledge = false)
    {
        text = PlaceholderRegex().Replace(Normalize(text).Replace('’', '\''), " ");
        foreach (Match m in TimeRegex().Matches(text))
        {
            var g = m.Groups;
            var before = text[..m.Index];
            var after = text[(m.Index + m.Length)..];
            string[] keys;
            var names = false;
            if (g["wd"].Success)
                keys = ["wd:" + Weekday(g["wd"].Value)];
            else if (g["rel"].Success)
                keys = ["rel:" + Relative(g["rel"].Value)];
            else if (g["vague"].Success)
            {
                // "shortly", "soon", "asap": a reply time the owner commits to, like any other (part 3i), unless it
                // plainly names the mail's own event ("the new portal launches soon", "the soon to be released
                // policy"; parts 3j and 3k).
                keys = ["vague:soon"];
                names = NamesMailsEvent(text, m);
            }
            else if (g["hol"].Success)
                keys = ["hol:" + Spaces().Replace(g["hol"].Value.ToLowerInvariant().Replace("'s", ""), " ")];
            else if (g["mon"].Success)
            {
                var word = g["mon"].Value;
                var month = word.ToLowerInvariant()[..3];
                var day = g["d"].Success ? g["d"].Value : null;
                keys = day is null ? ["mon:" + month] : [$"date:{month}-{int.Parse(day)}"];
                // "march on", "we may": a month only counts in capitals, and "May" only with a day.
                names = char.IsLower(word[0]) && (day is null || month == "may");
            }
            else if (g["ord"].Success)
            {
                var day = int.Parse(g["ord"].Value);
                if (day is < 1 or > 31)
                    continue;
                keys = ["ord:" + day];
                // "on the 3rd", "the 18th works", "the 3rd of": a day; "take the 2nd", "the 3rd floor": a thing.
                var noun = NounAfter().IsMatch(after);
                names = noun || !(DateWordBefore().IsMatch(before[..^4]) || TimeFollows().IsMatch(after) || OfOrAt().IsMatch(after));
            }
            else if (g["num"].Success)
            {
                if (g["num"].Value == "24/7")
                    continue;
                keys = ["num:" + string.Join('/', NumericDateParts().Split(g["num"].Value).Select(p => int.Parse(p).ToString()))];
            }
            else if (g["numdot"].Success)
            {
                // "on 18.12." is a date and "by 11.30." a time; both keys, and neither without a word in front.
                var parts = g["numdot"].Value.Split('.').Select(int.Parse).ToArray();
                var list = new List<string>();
                if (parts[0] is >= 1 and <= 31 && parts[1] is >= 1 and <= 12)
                    list.Add($"num:{parts[0]}/{parts[1]}");
                if (parts[0] <= 23 && parts[1] <= 59)
                    list.AddRange(ClockKeys(parts[0], g["numdot"].Value.Split('.')[1].PadLeft(2, '0'), null));
                if (list.Count == 0)
                    continue;
                keys = [.. list];
                names = !DateWordBefore().IsMatch(before) && !ClockWordBefore().IsMatch(before);
            }
            else if (g["q"].Success)
            {
                keys = ["q:" + g["q"].Value[1]];
                names = !QuarterTimeBefore().IsMatch(before) && !EndOfClause().IsMatch(after) && !TimeFollows().IsMatch(after);
            }
            else if (g["named"].Success)
                keys = [g["named"].Value.Equals("midnight", StringComparison.OrdinalIgnoreCase) ? "t:0:00" : "t:12:00"];
            else if (g["hw"].Success)
            {
                var hour = HourWord(g["hw"].Value);
                if (hour is < 1 or > 12)
                    continue;
                var (h, minute) = Spaces().Replace(g["part"].Value.ToLowerInvariant(), " ") switch
                {
                    "half past" or "half" => (hour, "30"),
                    "quarter past" => (hour, "15"),
                    _ => (hour == 1 ? 12 : hour - 1, "45"), // quarter to
                };
                keys = ClockKeys(h, minute, null);
            }
            else if (g["bare"].Success)
            {
                // "at 3", "by 3", "from 2 until 4": a time when the clause ends or a time-ish word follows; "we're at
                // 3," states a number.
                keys = ClockKeys(int.Parse(g["bare"].Value), "00", null);
                names = StateBefore().IsMatch(before) || !(EndOfClause().IsMatch(after) || BareHourFollows().IsMatch(after));
            }
            else
            {
                var hour = int.Parse(g["h"].Value);
                var minute = g["mm"].Success ? g["mm"].Value : "00";
                var half = g["ap"].Success ? char.ToLowerInvariant(g["ap"].Value[0]) : (char?)null;
                if (hour > 23 || (half is not null && hour > 12))
                    continue;
                // "12.50" and "2.10" are amounts or versions unless a time word stands in front ("at 11.30").
                names = g["dot"].Success && !ClockWordBefore().IsMatch(before);
                keys = ClockKeys(hour, minute, half);
            }
            var bare = keys[0].StartsWith("wd:", StringComparison.Ordinal) || keys[0].StartsWith("mon:", StringComparison.Ordinal) || m.Value.Contains('-');
            var possessive = after.StartsWith("'s", StringComparison.Ordinal);
            if (possessive && !acknowledge && LongSpan(keys[0]))
                // Under a Yes a month's, quarter's or year's "'s" is a time only after a tying word, whatever else
                // would hold ("ready for Q3's review", "ready for March's board meeting").
                names = !PeriodTimeBefore().IsMatch(before);
            else
                names = names
                    || possessive && acknowledge
                    || bare && before.EndsWith("the ", StringComparison.OrdinalIgnoreCase) && WordAfter().IsMatch(after)
                        && !TimeWordAfter().IsMatch(after)
                        && (acknowledge || !keys[0].StartsWith("wd:", StringComparison.Ordinal) || !DateWordBefore().IsMatch(before[..^4]))
                    || (keys[0].StartsWith("mon:", StringComparison.Ordinal) || keys[0].StartsWith("q:", StringComparison.Ordinal))
                        && before.EndsWith("for ", StringComparison.OrdinalIgnoreCase);
            yield return (m.Value, keys, names);
            // A date names its month and its day too, so "12 March" in the Task line allows "in March" and "the 12th".
            if (keys[0].StartsWith("date:", StringComparison.Ordinal))
            {
                yield return (m.Value, ["mon:" + keys[0][5..8]], false);
                yield return (m.Value, ["ord:" + keys[0][9..]], false);
            }
        }
    }

    // "this month's payroll run", "March's figures": a month, quarter or year before "'s" names a period, not a day the
    // owner is tied to, unless a tying word stands in front (PeriodTimeBefore) ("by this month's deadline", "ready for
    // next month's review", "join this year's audit"), as for a day's possessive under a Yes.
    private static bool LongSpan(string key) =>
        key.StartsWith("mon:", StringComparison.Ordinal) || key.StartsWith("q:", StringComparison.Ordinal)
        || key.StartsWith("rel:", StringComparison.Ordinal) && (key.EndsWith("month", StringComparison.Ordinal)
            || key.EndsWith("year", StringComparison.Ordinal) || key.EndsWith("quarter", StringComparison.Ordinal));

    // "3:00" with no am/pm could be either; "3pm" and "15:00" are the same time.
    private static string[] ClockKeys(int hour, string minute, char? half) => half switch
    {
        'a' => [$"t:{hour % 12}:{minute}"],
        'p' => [$"t:{hour % 12 + 12}:{minute}"],
        _ => hour is >= 1 and <= 12 ? [$"t:{hour}:{minute}", $"t:{hour % 12 + 12}:{minute}"] : [$"t:{hour}:{minute}"],
    };

    private static string Weekday(string word) => word.ToLowerInvariant().TrimEnd('.', 's')[..3] switch
    {
        "mon" => "monday", "tue" => "tuesday", "wed" => "wednesday", "thu" => "thursday", "fri" => "friday",
        "sat" => "saturday", _ => "sunday",
    };

    private static string Relative(string phrase)
    {
        var rel = Spaces().Replace(phrase.ToLowerInvariant(), " ");
        if (rel.StartsWith("first thing ", StringComparison.Ordinal))
            rel = rel["first thing ".Length..];
        if (FromNow().Match(rel) is { Success: true } fromNow)
            rel = $"in {fromNow.Groups["n"].Value} {fromNow.Groups["u"].Value}";
        if (rel.EndsWith("fortnight", StringComparison.Ordinal))
            return "in 2 week";
        if (InSpan().Match(rel) is { Success: true } span)
        {
            var count = span.Groups["n"].Value switch
            {
                "a" or "an" or "one" => "1",
                "a couple of" or "couple of" => "2",
                "a few" => "few",
                var n => HourWord(n) is var w and > 0 ? w.ToString() : n,
            };
            return $"in {count} {span.Groups["u"].Value.TrimEnd('s')}";
        }
        rel = rel.Replace("the ", "");
        return rel switch
        {
            "month-end" => "end of month",
            "year-end" => "end of year",
            "eod" or "cob" or "close of business" or "close of play" or "end of business" or "end of play" => "end of day",
            "within hour" or "in next hour" or "within next hour" => "in 1 hour",
            _ when rel.EndsWith(" weekend", StringComparison.Ordinal) && !rel.StartsWith("this", StringComparison.Ordinal)
                && !rel.StartsWith("next", StringComparison.Ordinal) && !rel.StartsWith("coming", StringComparison.Ordinal) => "this weekend",
            _ => rel,
        };
    }

    private static int HourWord(string word) => word.ToLowerInvariant() switch
    {
        "one" => 1, "two" => 2, "three" => 3, "four" => 4, "five" => 5, "six" => 6, "seven" => 7, "eight" => 8,
        "nine" => 9, "ten" => 10, "eleven" => 11, "twelve" => 12, "fifteen" => 15, "twenty" => 20, "thirty" => 30,
        "forty" => 40, "forty-five" => 45, "sixty" => 60, "ninety" => 90,
        var n => int.TryParse(n, out var h) ? h : 0,
    };

    // Vague reply times ("shortly", "soon", "soon-ish", "asap", "a.s.a.p.", "as soon as possible", "in a bit", "right
    // away", "promptly", "in due course", "first thing", a bare "later"; parts 3i and 3j), not "soon-to-launch", "as
    // soon as it arrives", "first thing tomorrow" (the day is the time) or "later today"; weekdays, long or capitalised short ("Fri"); relative spans ("in two
    // weeks", "two weeks from now", "a fortnight", "in 30 minutes", "within the hour", "in the next few days", "close of
    // business", "end of play", "over the weekend"); holidays after a time word ("before Christmas"); month names, long or short, with or without a day
    // (short ones with a day or after a time word: "by Jan"; "May" only with a day); "the 18th"; numeric dates (12/03,
    // 2026-12-14, 12.03.2026, "on 18.12."); quarters (Q1); clock times (11:00, 11.30, 3pm, 3 p.m., noon, "at 3", "by 3",
    // "3 o'clock", "half past three", "half three").
    [GeneratedRegex(@"(?ix)
        \b(?<wd>monday|tuesday|wednesday|thursday|friday|saturday|sunday)s?\b
      | \b(?<wd>(?-i:Mon|Tue|Tues|Wed|Thu|Thur|Thurs|Fri|Sat|Sun))\b
      | \b(?<rel>today|tonight|tomorrow|(?:this|next|coming)\s+(?:week(?:end)?|month|year|quarter|morning|afternoon|evening)
          |end\s+of\s+(?:the\s+)?(?:day|week|month|year|quarter|business|play)|close\s+of\s+(?:business|play)|month-end|year-end|eod|cob
          |(?:over|during|at|on|by)\s+the\s+weekend
          |within\s+the\s+hour|(?:in|within)\s+the\s+next\s+hour|(?:first\s+thing\s+)?in\s+the\s+(?:morning|afternoon|evening)
          |(?:in|within|over)\s+the\s+(?:next|coming)\s+(?:few\s+|couple\s+of\s+|\w+\s+)?(?:days|weeks|months|hours)
          |(?:in\s+|within\s+)?a\s+fortnight
          |(?:a|one|two|three|four|five|six|seven|eight|nine|ten|\d{1,2})\s+(?:days?|weeks?|months?|hours?)\s+from\s+(?:now|today)
          |(?:in|within)\s+(?:\d{1,3}|five|ten|fifteen|twenty|thirty|forty|forty-five|sixty|ninety)\s+minutes
          |(?:in|within)\s+(?:a|an|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|a\s+few|a\s+couple\s+of|couple\s+of|\d{1,2})
            \s+(?:(?:business|working)\s+)?(?:days?|weeks?|months?|hours?))\b
      | \b(?<vague>(?:shortly|asap|as\s+soon\s+as\s+(?:possible|I\s+can|we\s+can)|soon-?ish|(?<!\bas\s+)soon(?!-)
          |in\s+a\s+(?:bit|moment|while)|in\s+due\s+course|promptly|before\s+long|right\s+away|straight\s+away|immediately
          |first\s+thing(?!\s+(?:on|in|at|tomorrow|today|tonight|this|next|monday|tuesday|wednesday|thursday|friday|saturday|sunday)\b)
          |later(?=[\ \t]*(?:on\b|[.,!;)\n]|$)))\b|a\.s\.a\.p\.?)
      | (?<=\b(?:before|by|after|over|until|till|around|at|from|since)\s+)(?<hol>christmas|easter|thanksgiving|new\s+year(?:'s)?(?:\s+(?:eve|day))?)\b
      | \b(?<d>[0-3]?\d)(?:st|nd|rd|th)?\s+(?:of\s+)?(?:(?<mon>january|february|march|april|may|june|july|august|september|october|november|december)
          |(?<mon>jan|feb|mar|apr|jun|jul|aug|sept?|oct|nov|dec)\b)
      | \b(?<mon>january|february|march|april|june|july|august|september|october|november|december)(?:\s+(?<d>[0-3]?\d)(?:st|nd|rd|th)?\b)?\b
      | \b(?<mon>may|jan|feb|mar|apr|jun|jul|aug|sept?|oct|nov|dec)\b\.?\s+(?<d>[0-3]?\d)(?:st|nd|rd|th)?\b
      | (?<=\b(?:by|in|until|till|before|from|after|since)\s+)(?<mon>(?-i:Jan|Feb|Mar|Apr|Jun|Jul|Aug|Sept?|Oct|Nov|Dec))\b
      | (?<=\bthe\s+)(?<ord>[0-3]?\d)(?:st|nd|rd|th)\b
      | \b(?<num>\d{4}-\d{1,2}-\d{1,2}|\d{1,2}/\d{1,2}(?:/\d{2,4})?|\d{1,2}\.\d{1,2}\.\d{2,4})\b
      | \b(?<numdot>\d{1,2}\.\d{1,2})(?=\.(?!\d))
      | \b(?<q>Q[1-4])\b
      | \b(?<named>noon|midday|midnight)\b
      | \b(?<part>half\s+past|quarter\s+past|quarter\s+to|half)\s+(?<hw>one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|1[0-2]|0?[1-9])\b
      | \b(?<h>[0-2]?\d)(?:[:.](?<mm>[0-5]\d))?\s*(?<ap>am|pm|a\.m\.|p\.m\.)(?![a-z])
      | \b(?<h>1[0-2]|0?[1-9])\s*o'?clock\b
      | (?<=\b(?:at|by|until|till|before|after|from)\s+)(?<bare>1[0-2]|0?[1-9])\b(?![.:,]\d)
      | \b(?<h>[0-2]?\d)(?::|(?<dot>\.))(?<mm>[0-5]\d)\b(?![.:]\d)")]
    private static partial Regex TimeRegex();

    // Part 3k (#210 review): a vague time counts by default, as part 3i had it; it names the mail's own event only on a
    // positive sign: "the/a/an soon to be ..." ("the soon to be released policy"), or a clause with no "I", "we" or
    // "you" that is "soon to launch/start ..." or whose subject is a thing of the mail and whose verb is an event's
    // ("the new portal launches soon", "the portal, which goes live shortly"). "You'll have it soon", "It'll be with you
    // shortly" and "I'm sending it right away" count. Part 3l (#210 audit): the person check runs before everything but
    // "the soon to be", so "I'll look into this shortly" counts; "soon - just finishing" and "soon to go over" are no
    // event; a payment that "goes ahead" or a refund "expected" soon is the owner's report, not the mail's event; "it's
    // soon to be reviewed" is the owner's (only "the/a/an soon to be" names a thing).
    private static bool NamesMailsEvent(string text, Match m)
    {
        var before = text[..m.Index];
        var after = text[(m.Index + m.Length)..];
        var soon = m.Value.StartsWith("soon", StringComparison.OrdinalIgnoreCase);
        if (soon && VagueDeterminerBefore().IsMatch(before) && SoonToBeAfter().IsMatch(after))
            return true;
        var sentence = before[SentenceStart(before)..];
        var clause = sentence;
        var cut = ClauseBreak().Matches(sentence).LastOrDefault();
        if (cut is not null)
            clause = sentence[(cut.Index + cut.Length)..];
        if (PersonSubject().IsMatch(clause) || OwnerCommits().IsMatch(clause))
            return false;
        if (soon && SoonToAfter().IsMatch(after))
            return true;
        if (cut is not null && RelativeWord().IsMatch(cut.Value) && RelativeEvent().IsMatch(clause))
            return true;
        return SubjectEvent().IsMatch(clause);
    }

    // The start of the sentence that ends <paramref name="before"/>: after the last ".", "!", "?", ";" or line break
    // (a "." between digits, "10.30", is no end).
    private static int SentenceStart(string before)
    {
        for (var i = before.Length - 1; i >= 0; i--)
            if (IsSentenceEnd(before, i))
                return i + 1;
        return 0;
    }

    private static bool IsSentenceEnd(string text, int i) => text[i] switch
    {
        '!' or '?' or ';' or '\n' => true,
        '.' => !(i > 0 && char.IsDigit(text[i - 1]) && i + 1 < text.Length && char.IsDigit(text[i + 1])),
        _ => false,
    };

    [GeneratedRegex(@"(?i)\b(?:the|a|an)\s+$")]
    private static partial Regex VagueDeterminerBefore();

    [GeneratedRegex(@"(?i)^\s*to\s+be\b")]
    private static partial Regex SoonToBeAfter();

    [GeneratedRegex(@"(?i)^\s*to\s+(?:launch|start|open|close|go\s+live|arrive|begin|change|expire|land)\b")]
    private static partial Regex SoonToAfter();

    [GeneratedRegex(@"(?ix)\b(?:which|who|whom|whose|when|whenever|once|because|if|unless|while|whether|though|although|but
        |that(?=\s+(?:the|a|an|it|it's|its|he|she|they|we|you|this|these|those|their|our|your|(?-i:[A-Z])))
        |(?<=\b(?:the|a|an|this|its|our|your|their)\s+[\p{L}-]+\s+)that
        |and\s+(?=(?:the|it|it's|its|he|she|they|this|their)\b))\b")]
    private static partial Regex ClauseBreak();

    [GeneratedRegex(@"(?ix)
        (?-i:\bI)(?:'ll|'d|\s+will|\s+would|\s+shall|\s+can|\s+could|\s+aim|\s+plan|\s+hope|\s+intend|\s+promise|\s+expect\s+to
            |(?:'m|\s+am)\s+(?:going|planning|on\s+it|happy|glad|aiming))\b
      | \bwe(?:'ll|'d|\s+will|\s+would|\s+shall|\s+can|\s+could|(?:'re|\s+are)\s+(?:going|planning|on\s+it|happy|glad))\b
      | \b(?:let\s+me|from\s+me|on\s+it|and\s+will|will\s+(?:do|send|reply|respond|get|come|follow|confirm|share|forward|review|look|check|update|call|be))\b
      | \b(?:back|it|them|this|these|those|that|something|everything|one|the\s+[\p{L}-]+(?:\s+[\p{L}-]+)?)\s+(?:over\s+)?to\s+you\b
      | ^\W*(?:(?:yes|sure|ok|okay|thanks|thank\s+you|of\s+course|certainly|absolutely|great|fine)\W+)*
          (?:will|happy\s+to|glad\s+to|coming|sending|getting|expect|speak|talk|reply|more|back)\b")]
    private static partial Regex OwnerCommits();

    private const string EventVerb =
        @"(?:launch(?:es|ing)?|go(?:es)?\s+live|starts?|begins?|opens?|closes?|ends?|arrives?|lands?|changes?|expires?
          |takes?\s+effect|happens?|rolls?\s+out|kicks?\s+off
          |(?:is|are)\s+(?:due|launching|starting|changing|opening|closing|ending|happening|planned|scheduled
            |set\s+to\s+\p{L}+|going\s+live|released|out))";

    // Any "I", "we" or "you" in the clause makes it the owner's or the reader's ("You'll have it soon").
    [GeneratedRegex(@"(?-i:\bI\b)|(?i:\b(?:we|we're|we'll|we've|you|you're|you'll|you've|yours?)\b)")]
    private static partial Regex PersonSubject();

    [GeneratedRegex(@"(?i)^\s*(?:which|who|that)\s*$")]
    private static partial Regex RelativeWord();

    // "which launches soon": the relative clause on a thing is the event itself.
    [GeneratedRegex(@"(?ix)^\s*(?:(?:also|now|probably|only|finally|then)\s+)?" + EventVerb + @"\s*$")]
    private static partial Regex RelativeEvent();

    // "the new portal launches soon": a determiner, one to three words and the event's verb, right before the word.
    [GeneratedRegex(@"(?ix)\b(?:the|a|an|this|these|those|its|their)\s+(?:[\p{L}'-]+\s+){1,3}?" + EventVerb + @"\s*$")]
    private static partial Regex SubjectEvent();

    // A dotted time ("11.30") counts only after one of these; "from 12.50 to 14.00" is an amount.
    [GeneratedRegex(@"(?i)\b(?:at|by|until|till|before|after|around)\s+$")]
    private static partial Regex ClockWordBefore();

    // Before "the 3rd", "18.12." or "the Friday": a word that makes it the owner's date.
    [GeneratedRegex(@"(?i)\b(?:on|by|until|till|before|from|after|since)\s+$")]
    private static partial Regex DateWordBefore();

    // Before a month's, quarter's or year's "'s": words that tie the owner to it ("by", "ready for", "be at", "join").
    // A bare "at" or "for" doesn't ("look at this month's figures", "the numbers for this month's report").
    [GeneratedRegex(@"(?i)\b(?:by|before|after|until|till|ahead\s+of|(?:ready|in\s+time)\s+for|(?:be|see\s+you)\s+at|join|joining|attend|attending)\s+(?:the\s+)?$")]
    private static partial Regex PeriodTimeBefore();

    [GeneratedRegex(@"(?i)\b(?:in|by|before|until|till|during|from|of|early|late|after)\s+$")]
    private static partial Regex QuarterTimeBefore();

    [GeneratedRegex(@"(?i)\b(?:we're|we\s+are|i'm|i\s+am|they're|is|are|it's|that's|was|were|stands?|currently|now)\s+at\s+$")]
    private static partial Regex StateBefore();

    [GeneratedRegex(@"^\s*(?:[.;!?)](?!\d)|,(?!\d)|$)")]
    private static partial Regex EndOfClause();

    [GeneratedRegex(@"(?i)^\s+(?:works?|suits?|would\s+work|is\s+(?:fine|good|ok|okay|perfect|better)|sounds\s+good)\b")]
    private static partial Regex TimeFollows();

    [GeneratedRegex(@"(?i)^\s+(?:of|at)\b")]
    private static partial Regex OfOrAt();

    [GeneratedRegex(@"(?i)^\s+(?:on|tomorrow|today|tonight|this|next|then|sharp|and|or|with|until|till|to|latest|at|if|so|as|please|works?|suits?)\b")]
    private static partial Regex BareHourFollows();

    [GeneratedRegex(@"(?i)^\s+(?:floor|draft|option|item|point|version|page|row|line|slot|one|round|place|attempt|file|copy|edition|level|step|question|quarter|half|part|choice|time|person|candidate|room|desk|batch)\b")]
    private static partial Regex NounAfter();

    [GeneratedRegex(@"(?i)^\s+(?:morning|afternoon|evening|night|after|before|at|then)\b")]
    private static partial Regex TimeWordAfter();

    [GeneratedRegex(@"^\s+[\p{L}]")]
    private static partial Regex WordAfter();

    [GeneratedRegex(@"^(?:in|within)\s+(?<n>a\s+couple\s+of|couple\s+of|a\s+few|[\w-]+)\s+(?:(?:business|working)\s+)?(?<u>\w+)$")]
    private static partial Regex InSpan();

    [GeneratedRegex(@"^(?<n>\w+)\s+(?<u>\w+)\s+from\s+(?:now|today)$")]
    private static partial Regex FromNow();

    [GeneratedRegex(@"[/.\-]")]
    private static partial Regex NumericDateParts();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"(?i)\btomorrow\s+(?<part>morning|afternoon|evening)\b")]
    private static partial Regex DayPart();
}
