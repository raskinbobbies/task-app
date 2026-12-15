using System.Globalization;
using System.Text.RegularExpressions;

namespace TaskApp.Extraction;

public enum NumericDateOrder
{
    /// <summary>"3/4" is 3 April.</summary>
    DayMonth,

    /// <summary>"3/4" is 4 March.</summary>
    MonthDay,
}

public sealed class DueDateOptions
{
    /// <summary>The owner's time zone. Due times are local to it, with its offset on that day (DST-aware).</summary>
    public TimeZoneInfo TimeZone { get; init; } = TimeZoneInfo.Local;

    /// <summary>What "EOD", "COB" and "end of day" mean.</summary>
    public TimeSpan EndOfDay { get; init; } = new(17, 30, 0);

    /// <summary>How to read an ambiguous numeric date like "3/4". An impossible reading ("3/14") falls back to the other.</summary>
    public NumericDateOrder NumericDateOrder { get; init; } = NumericDateOrder.DayMonth;
}

/// <summary>
/// Turns a deadline phrase the model copied out of a message ("by Friday", "EOD", "tomorrow", "March 18") into a
/// time, relative to when the message arrived. Done in code so dates never depend on the model doing arithmetic.
/// Convention (shared with Core): everything is in the owner's time zone with that zone's offset on the due day.
/// A date with no time is due at 23:59:59 local. An explicit time ("3pm Friday") is kept. "EOD" is
/// <see cref="DueDateOptions.EndOfDay"/> (17:30 by default).
/// Weeks run Monday to Sunday. "Friday" / "by Friday" is the next Friday on or after today. "next Friday",
/// "Friday next week" and "next week Friday" are the Friday of next week, even when said on a Wednesday.
/// "EOD", or a weekday naming today, received after <see cref="DueDateOptions.EndOfDay"/> rolls to the next
/// working day. "in N working days" skips Saturday and Sunday.
/// </summary>
public sealed partial class DueDateResolver(DueDateOptions options)
{
    public static readonly TimeSpan EndOfDate = new(23, 59, 59);
    private static readonly TimeSpan Noon = new(12, 0, 0);

    public DueDateResolver() : this(new DueDateOptions()) { }

    /// <summary>The due time for a phrase, or null when it has none or can't be read. Never throws: the phrase is
    /// model output copied from a stranger's message, so a date this code can't build is "no due date".</summary>
    public DateTimeOffset? Resolve(string? phrase, DateTimeOffset receivedAt)
    {
        try
        {
            return ResolveCore(phrase, receivedAt);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or InvalidOperationException)
        {
            return null;
        }
    }

    private DateTimeOffset? ResolveCore(string? phrase, DateTimeOffset receivedAt)
    {
        if (string.IsNullOrWhiteSpace(phrase))
            return null;

        var text = Clean(phrase);
        var receivedLocal = TimeZoneInfo.ConvertTime(receivedAt, options.TimeZone).DateTime;
        var today = receivedLocal.Date;

        // "by 15.12" is 15 December. Take it out before reading the time so it can't also be 15:12.
        // It is tied to a deadline word, so it wins over another date ("meeting Monday, due 15.12" → 15 Dec),
        // unless another date is tied to a deadline word too: "by 10.11 Friday" (same word), "due 15.12, by
        // Monday" (its own word). Then it is ambiguous: no due date.
        DateTime? dotDate = null;
        if (DotDate().Match(text) is { Success: true } dd && DotDayMonth(dd) is var (dotDay, dotMonth))
        {
            dotDate = NextOccurrence(dotMonth, dotDay, today);
            if (HasOtherDeadlineDate(text, dd, dotDate, today))
                return null;
            text = text.Remove(dd.Index, dd.Length).Insert(dd.Index, " ");
        }

        var rollsAfterEndOfDay = false;
        var date = dotDate ?? ResolveDate(text, today, out rollsAfterEndOfDay);
        var time = ResolveTime(text, out var explicitClock);

        if (date is null && time is null)
            return null;

        // A date was written but couldn't be read ("31/02 3pm"): never fall back to "today at 3pm".
        if (date is null && DateLike().IsMatch(text))
            return null;

        // "EOD" or "by Friday" sent on Friday evening, after the working day ended, means the next working day.
        if (date == today && rollsAfterEndOfDay && !explicitClock && receivedLocal.TimeOfDay >= options.EndOfDay)
            date = NextWorkingDay(today);

        // A bare time ("before my 4pm") means today, or tomorrow if that time has already passed.
        if (date is null)
        {
            date = today;
            if (today + time!.Value <= receivedLocal)
                date = today.AddDays(1);
        }

        return ToOwnerZone(date.Value + (time ?? EndOfDate));
    }

    private bool HasOtherDeadlineDate(string text, Match dotted, DateTime? dotDate, DateTime today)
    {
        DateTime? Other(string t) => ResolveDate(EndOfDayWords().Replace(t, " "), today, out _);

        // Right after the dotted date, up to the next comma: shares its deadline word ("by 10.11 Friday").
        var after = text[(dotted.Index + dotted.Length)..];
        var cut = after.IndexOfAny([',', ';']);
        var adjacent = cut >= 0 ? after[..cut] : after;
        if (Other(adjacent) is { } a && a != dotDate)
            return true;

        // Anywhere else, only when it has a deadline word of its own ("due 15.12, by Monday").
        var before = DeadlineWordAtEnd().Replace(text[..dotted.Index], " ");
        var rest = before + " " + (cut >= 0 ? after[cut..] : "");
        return DeadlineWord().IsMatch(rest) && Other(rest) is { } b && b != dotDate;
    }

    private DateTimeOffset ToOwnerZone(DateTime local)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        // A time skipped by a DST jump (02:30 on spring-forward day) moves forward past the gap.
        while (options.TimeZone.IsInvalidTime(local))
            local = local.AddMinutes(30);
        return new DateTimeOffset(local, options.TimeZone.GetUtcOffset(local));
    }

    private DateTime? ResolveDate(string t, DateTime today, out bool rollsAfterEndOfDay)
    {
        rollsAfterEndOfDay = false;
        if (Iso().Match(t) is { Success: true } iso &&
            DateTime.TryParseExact(iso.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var isoDate))
            return isoDate;

        // Day-first before month-first, so "15 Dec 27" isn't read as "Dec 27".
        if (DayMonth().Match(t) is { Success: true } dm)
            return FromMonthDay(dm.Groups["month"].Value, dm.Groups["day"].Value, dm.Groups["y"], today);
        if (MonthDay().Match(t) is { Success: true } md)
            return FromMonthDay(md.Groups["month"].Value, md.Groups["day"].Value, md.Groups["y"], today);

        if (Numeric().Match(t) is { Success: true } num)
            return FromNumeric(num, today);

        if (Ordinal().Match(t) is { Success: true } ord && int.TryParse(ord.Groups["day"].Value, out var dayOnly))
            return NextDayOfMonth(dayOnly, today);

        // "ASAP", "urgent" and the like give no date, unless a deadline day is named next to them: "ASAP, by Friday at
        // the latest". Only that day is read on, so "asap, not today but by Friday" is Friday.
        if (Asap().IsMatch(t))
        {
            if (DayNextToAsap(t) is not { } named)
                return null;
            t = named;
        }

        if (Regex.IsMatch(t, @"\b(day after tomorrow)\b"))
            return today.AddDays(2);

        if (Regex.IsMatch(t, @"\b(tomorrow|tmrw|tmr)\b"))
            return today.AddDays(1);

        if (Regex.IsMatch(t, @"\b(today|tonight|this (morning|afternoon|evening))\b"))
            return today;

        // Bare "EOD" / "COB" is today; "EOD Friday" falls through to the weekday below.
        if (EndOfDayWords().IsMatch(t) && !Weekday().IsMatch(t) && !Regex.IsMatch(t, @"\bweek\b"))
        {
            rollsAfterEndOfDay = true;
            return today;
        }

        if (InN().Match(t) is { Success: true } inN)
        {
            var n = ParseNumber(inN.Groups["n"].Value);
            if (n is not null)
            {
                var unit = inN.Groups["unit"].Value;
                return unit.StartsWith("week", StringComparison.Ordinal) ? today.AddDays(7 * n.Value)
                    : unit.StartsWith("month", StringComparison.Ordinal) ? today.AddMonths(n.Value)
                    : unit.StartsWith("working", StringComparison.Ordinal) || unit.StartsWith("business", StringComparison.Ordinal)
                        ? AddWorkingDays(today, n.Value)
                    : today.AddDays(n.Value);
            }
        }

        if (Regex.IsMatch(t, @"\b(in|within) (the next|a) week\b"))
            return today.AddDays(7);

        if (Regex.IsMatch(t, @"\b(end of (the )?month|eom|month end)\b"))
            return new DateTime(today.Year, today.Month, DateTime.DaysInMonth(today.Year, today.Month));

        if (WeekdayOfNextWeek().Match(t) is { Success: true } wnw)
            return NextWeekStart(today).AddDays(DaysFromMonday(ParseWeekday(wnw.Groups["day"].Value)));

        if (Regex.IsMatch(t, @"\b(early|start of|beginning of) next week\b"))
            return NextWeekStart(today);

        if (Regex.IsMatch(t, @"\bnext week\b"))
            return NextWeekStart(today).AddDays(4); // Friday of next week

        if (Regex.IsMatch(t, @"\b(end of (the )?week|eow|this week|by the weekend)\b"))
            return OnOrAfter(today, DayOfWeek.Friday);

        if (Weekday().Match(t) is { Success: true } wd)
        {
            var day = ParseWeekday(wd.Groups["day"].Value);
            // "next Friday" is Friday of next week (Mon–Sun weeks), whatever today is.
            if (wd.Groups["next"].Success)
                return NextWeekStart(today).AddDays(DaysFromMonday(day));
            var target = OnOrAfter(today, day);
            if (wd.Groups["coming"].Success && target == today)
                return target.AddDays(7);
            rollsAfterEndOfDay = target == today;
            return target;
        }

        return null;
    }

    /// <summary>The first day in a phrase with "ASAP" that is its deadline: after a deadline word ("by Friday"), or right
    /// next to the ASAP with nothing else after it ("ASAP, tomorrow please", "today asap"). Never any other day ("asap, we met
    /// Monday"), nor one whose clause says otherwise: "was due last Friday", "sent Monday",
    /// "not today", "after Friday's call".</summary>
    private static string? DayNextToAsap(string t)
    {
        t = NoLaterThan().Replace(t, "by");
        foreach (Match day in NamedDay().Matches(t))
        {
            var clause = t[(t.LastIndexOfAny([',', ';', '(', '.', ':'], Math.Max(day.Index - 1, 0)) + 1)..day.Index];
            if (clause.Length > 0 && Regex.Match(clause, @"\bbut\b(.*)$") is { Success: true } but)
                clause = but.Groups[1].Value;
            if (NotTheDeadline().IsMatch(clause))
                continue;
            if (DeadlineBeforeDay().IsMatch(clause) || day.Value.StartsWith("within", StringComparison.Ordinal)
                || (AsapBeforeDay().IsMatch(t[..day.Index]) || AsapAfterDay().IsMatch(t[(day.Index + day.Length)..])) && PhraseEnd().IsMatch(t[(day.Index + day.Length)..]))
                return day.Value;
        }
        return null;
    }

    private TimeSpan? ResolveTime(string t, out bool explicitClock)
    {
        explicitClock = false;
        if (EndOfDayWords().IsMatch(t))
            return options.EndOfDay;

        if (ClockTime().Match(t) is { Success: true } m)
        {
            var hour = int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture);
            var minute = m.Groups["m"].Success ? int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
            var ampm = m.Groups["ampm"].Value;
            if (ampm == "pm" && hour < 12) hour += 12;
            if (ampm == "am" && hour == 12) hour = 0;
            // No am/pm and a one-digit hour 1–7: working hours, so the afternoon ("at 2.30" → 14:30). A
            // zero-padded 24h time ("07:30", "06:00") is taken as written.
            if (ampm.Length == 0 && m.Groups["h"].Value.Length == 1 && hour is >= 1 and <= 7) hour += 12;
            if (hour is >= 0 and < 24 && minute is >= 0 and < 60)
            {
                explicitClock = true;
                return new TimeSpan(hour, minute, 0);
            }
        }

        if (Regex.IsMatch(t, @"\b(noon|midday|lunch(time)?)\b")) return Noon;
        if (Regex.IsMatch(t, @"\bmorning\b")) return Noon; // "by tomorrow morning": done before lunch
        return null;
    }

    private static DateTime? FromMonthDay(string monthName, string dayText, Group yearGroup, DateTime today)
    {
        var month = ParseMonth(monthName);
        if (month is null || !int.TryParse(dayText, out var day))
            return null;
        // A 4-digit year is kept. A 2-digit one only when it is this year or next ("Dec 15, 27" in 2026);
        // otherwise it is probably a count ("Dec 3, 15 copies") and is ignored.
        if (yearGroup.Success)
        {
            var year = ParseYear(yearGroup.Value);
            if (yearGroup.Value.Length == 4 || year == today.Year || year == today.Year + 1)
                return InYear(year, month.Value, day);
        }
        return NextOccurrence(month.Value, day, today);
    }

    /// <summary>"15.12" as (day, month) in the configured order, or null when that isn't a real day and month.</summary>
    private (int Day, int Month)? DotDayMonth(Match m)
    {
        var a = int.Parse(m.Groups["a"].Value, CultureInfo.InvariantCulture);
        var b = int.Parse(m.Groups["b"].Value, CultureInfo.InvariantCulture);
        var (day, month) = options.NumericDateOrder == NumericDateOrder.DayMonth ? (a, b) : (b, a);
        return month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(2028, month) ? (day, month) : null;
    }

    private static int ParseYear(string y)
    {
        var year = int.Parse(y, CultureInfo.InvariantCulture);
        return year < 100 ? year + 2000 : year;
    }

    private static DateTime? InYear(int year, int month, int day) =>
        year is >= 2000 and <= 2100 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month)
            ? new DateTime(year, month, day) : null;

    /// <summary>
    /// A day and month with no year: this year, unless that is well in the past ("15/01" written in December
    /// means next January). 29/02 moves to the next leap year.
    /// </summary>
    private static DateTime? NextOccurrence(int month, int day, DateTime today)
    {
        if (month is < 1 or > 12 || day is < 1 or > 31)
            return null;
        for (var year = today.Year; year <= today.Year + 8; year++)
        {
            if (InYear(year, month, day) is { } candidate && candidate >= today.AddDays(-60))
                return candidate;
        }
        return null;
    }

    private DateTime? FromNumeric(Match m, DateTime today)
    {
        var a = int.Parse(m.Groups["a"].Value, CultureInfo.InvariantCulture);
        var b = int.Parse(m.Groups["b"].Value, CultureInfo.InvariantCulture);
        var (day, month) = options.NumericDateOrder == NumericDateOrder.DayMonth ? (a, b) : (b, a);
        if (month > 12 && day <= 12)
            (day, month) = (month, day);
        if (month is < 1 or > 12 || day < 1)
            return null;

        return m.Groups["y"].Success ? InYear(ParseYear(m.Groups["y"].Value), month, day) : NextOccurrence(month, day, today);
    }

    private static DateTime? NextDayOfMonth(int day, DateTime today)
    {
        if (day is < 1 or > 31)
            return null; // "0th", "32nd"
        for (var i = 0; i < 3; i++)
        {
            var month = today.AddMonths(i);
            if (day <= DateTime.DaysInMonth(month.Year, month.Month))
            {
                var candidate = new DateTime(month.Year, month.Month, day);
                if (candidate >= today)
                    return candidate;
            }
        }
        return null;
    }

    private static DateTime AddWorkingDays(DateTime from, int n)
    {
        var d = from;
        while (n > 0)
        {
            d = d.AddDays(1);
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                n--;
        }
        return d;
    }

    private static DateTime NextWorkingDay(DateTime from) => AddWorkingDays(from, 1);

    private static int DaysFromMonday(DayOfWeek day) => ((int)day + 6) % 7;

    private static DateTime OnOrAfter(DateTime today, DayOfWeek day) =>
        today.AddDays(((int)day - (int)today.DayOfWeek + 7) % 7);

    private static DateTime NextWeekStart(DateTime today) =>
        today.AddDays(((int)DayOfWeek.Monday - (int)today.DayOfWeek + 7) % 7 is var d && d == 0 ? 7 : d);

    private static string Clean(string phrase)
    {
        var t = Regex.Replace(phrase.ToLowerInvariant().Replace('’', '\''), @"\s+", " ").Trim();
        return Regex.Replace(t, @"\b([ap])\.m\.?", "$1m"); // "3 p.m." → "3 pm"
    }

    private static int? ParseNumber(string s) => s switch
    {
        "a" or "an" or "one" => 1,
        "two" or "couple of" or "a couple of" => 2,
        "three" or "few" or "a few" => 3,
        "four" => 4,
        "five" => 5,
        _ => int.TryParse(s, out var n) && n is > 0 and < 400 ? n : null,
    };

    private static DayOfWeek ParseWeekday(string s) => s[..3] switch
    {
        "mon" => DayOfWeek.Monday,
        "tue" => DayOfWeek.Tuesday,
        "wed" => DayOfWeek.Wednesday,
        "thu" => DayOfWeek.Thursday,
        "fri" => DayOfWeek.Friday,
        "sat" => DayOfWeek.Saturday,
        _ => DayOfWeek.Sunday,
    };

    private static int? ParseMonth(string s) => s.Length < 3 ? null : s[..3] switch
    {
        "jan" => 1, "feb" => 2, "mar" => 3, "apr" => 4, "may" => 5, "jun" => 6,
        "jul" => 7, "aug" => 8, "sep" => 9, "oct" => 10, "nov" => 11, "dec" => 12,
        _ => null,
    };

    private const string MonthPattern =
        "jan(uary)?|feb(ruary)?|mar(ch)?|apr(il)?|may|june?|july?|aug(ust)?|sep(t(ember)?)?|oct(ober)?|nov(ember)?|dec(ember)?";

    [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2}\b")]
    private static partial Regex Iso();

    // "Dec 15", "Dec 15th, 2027".
    [GeneratedRegex(@"\b(?<month>" + MonthPattern + @")\.? (?<day>\d{1,2})(st|nd|rd|th)?\b(,? (?<y>\d{4}\b|\d{2}\b(?![:.]\d)(?! ?[a-z%])))?")]
    private static partial Regex MonthDay();

    // "15 Dec", "15th of December 2027".
    [GeneratedRegex(@"\b(?<day>\d{1,2})(st|nd|rd|th)?( of)? (?<month>" + MonthPattern + @")\b(,? (?<y>\d{4}\b|\d{2}\b(?![:.]\d)(?! ?[a-z%])))?")]
    private static partial Regex DayMonth();

    // "14/3", "14/03/2026", "14.03.2026" (dots only with a year, so "2.30" stays a time).
    [GeneratedRegex(@"\b(?<a>\d{1,2})/(?<b>\d{1,2})(/(?<y>\d{4}|\d{2}))?\b|\b(?<a>\d{1,2})\.(?<b>\d{1,2})\.(?<y>\d{4})\b")]
    private static partial Regex Numeric();

    // "the 15th", "by 15th" (a month name after it is handled by DayMonth first).
    [GeneratedRegex(@"\b(?<day>\d{1,2})(st|nd|rd|th)\b")]
    private static partial Regex Ordinal();

    [GeneratedRegex(@"\b(in|within|next) (?<n>\d+|an?|one|two|three|four|five|(a )?couple of|(a )?few) (?<unit>(working |business )?days?|weeks?|months?)\b")]
    private static partial Regex InN();

    private const string DayPattern =
        "mon(day)?|tue(s(day)?)?|wed(nesday)?|thu(r(s(day)?)?)?|fri(day)?|sat(urday)?|sun(day)?";

    [GeneratedRegex(@"\b((?<next>next )|(?<coming>this coming |coming ))?(?<day>" + DayPattern + @")\b")]
    private static partial Regex Weekday();

    // "Monday next week", "Wed of next week", "next week Friday", "next week's Tuesday".
    [GeneratedRegex(@"\b(?<day>" + DayPattern + @")( of)? next week\b|\bnext week('s)? (on )?(?<day>" + DayPattern + @")\b")]
    private static partial Regex WeekdayOfNextWeek();

    [GeneratedRegex(@"\b(eod|cob|end of (the )?(day|business)|close of business)\b")]
    private static partial Regex EndOfDayWords();

    [GeneratedRegex(@"\b(asap|as soon as possible|urgent(ly)?|right away|immediately)\b")]
    private static partial Regex Asap();

    [GeneratedRegex(@"\b(not|no) later than\b")]
    private static partial Regex NoLaterThan();

    [GeneratedRegex(@"\b((eod|cob|end of (the )?(day|business)|close of business),? ?(on |of )?)?(day after tomorrow|tomorrow|tmrw|tmr|today|tonight|this (morning|afternoon|evening)" +
        @"|(" + DayPattern + @")( of)? next week|next week('s)? (on )?(" + DayPattern + @")|(next |this coming |coming )?(" + DayPattern + @"))\b" +
        @"|\b(eod|cob|eow|eom|month end|end of (the )?(day|business|week|month)|close of business|((early|start of|beginning of) )?next week|this week|the weekend" +
        @"|(in|within) (the next )?(\d+|an?|one|two|three|four|five|(a )?couple of|(a )?few) ((working |business )?days?|weeks?|months?))\b")]
    private static partial Regex NamedDay();

    [GeneratedRegex(@"\b(last|sent|was|were|(?<!\bif )not|since|after|nach|seit)\b")]
    private static partial Regex NotTheDeadline();

    [GeneratedRegex(@"\b(by|before|until|till|due|latest|bis|spätestens|deadline)( (on|at|the))? ?$")]
    private static partial Regex DeadlineBeforeDay();

    // Nothing but punctuation and "please", "on" or "this" between the ASAP, or the start of the phrase, and the day.
    [GeneratedRegex(@"(^|\b(asap|as soon as possible|urgent(ly)?|right away|immediately)\b)([\s,.;:!()/–—-]|\b(please|pls|on|this)\b)*$")]
    private static partial Regex AsapBeforeDay();

    [GeneratedRegex(@"^ (asap|as soon as possible|urgent(ly)?|right away|immediately)\b")]
    private static partial Regex AsapAfterDay();

    // Nothing but a time, "please", "at the latest" or the ASAP itself after the day.
    [GeneratedRegex(@"^(?>[\s,.;!()@-]|\b(at|by|the|latest|please|pls|thanks|if possible|asap|as soon as possible|urgent(ly)?|morning|afternoon|evening|noon|midday|lunch(time)?|eod|cob|end of (the )?day|\d{1,2}([:.]\d{2})? ?([ap]m)?)\b)*$")]
    private static partial Regex PhraseEnd();

    // Something that looks like a date even if it didn't parse ("31/02", "32nd").
    [GeneratedRegex(@"\b\d{1,2}/\d{1,2}\b|\b\d{1,2}(st|nd|rd|th)\b|\b\d{4}-\d{2}-\d{2}\b")]
    private static partial Regex DateLike();

    // "by 15.12", "due 3.4", "deadline 15.12": a day.month after a deadline word (only when it is a real date).
    // Not after "on" ("crash on 2.10" is not a deadline), and not a clock time before am/pm ("by 3.10 pm",
    // but "by 31.12 PM" is a date).
    [GeneratedRegex(@"(?<=\b(by|due|before|until|till|deadline:?) )(?<a>\d{1,2})\.(?<b>\d{1,2})\b(?![.:]?\d)(?!(?<=\b(0?[1-9]|1[0-2])\.[0-5]\d) ?[ap]m\b)")]
    private static partial Regex DotDate();

    [GeneratedRegex(@"\b(by|due|before|until|till|deadline)\b")]
    private static partial Regex DeadlineWord();

    [GeneratedRegex(@"\b(by|due|before|until|till|deadline:?)\s*$")]
    private static partial Regex DeadlineWordAtEnd();

    // "3pm", "3:30pm", "3.30pm", "15:30". A dotted time without am/pm needs "at/by/before/until/@" right
    // before it, or (for 13–23) to start the phrase ("15.30 Friday"). So "pay 12.50",
    // "v2.10", "Friday, 2.30", "room 14.30" and "version 14.20" are not times. Never after a currency sign,
    // "v" or another digit/dot.
    [GeneratedRegex(
        @"(?<![\w.$£€¥])(?<h>\d{1,2})([:.](?<m>[0-5]\d))? ?(?<ampm>am|pm)\b" +
        @"|(?<![\w.$£€¥])(?<h>[01]?\d|2[0-3]):(?<m>[0-5]\d)\b(?![.:]?\d)" +
        @"|(?<=(\b(at|by|before|until|til|till)|@) ?)(?<h>[01]?\d|2[0-3])\.(?<m>[0-5]\d)\b(?![.:]?\d)" +
        @"|^(?<h>1[3-9]|2[0-3])\.(?<m>[0-5]\d)\b(?![.:]?\d)")]
    private static partial Regex ClockTime();
}
