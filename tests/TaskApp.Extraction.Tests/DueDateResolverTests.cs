namespace TaskApp.Extraction.Tests;

public class DueDateResolverTests
{
    // The owner's zone: UTC+08, no DST.
    private static readonly TimeZoneInfo Singapore = TimeZoneInfo.FindSystemTimeZoneById("Asia/Singapore");
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
    private static readonly DueDateResolver Owner = new(new DueDateOptions { TimeZone = Singapore });

    // Wednesday 11 March 2026, 09:30 in Singapore (arrives as 01:30 UTC).
    private static readonly DateTimeOffset Received = new(2026, 3, 11, 1, 30, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("by Friday", "2026-03-13 23:59:59")]
    [InlineData("Fri", "2026-03-13 23:59:59")]
    [InlineData("by Wednesday", "2026-03-11 23:59:59")]
    [InlineData("next Wednesday", "2026-03-18 23:59:59")]
    [InlineData("on Monday", "2026-03-16 23:59:59")]
    [InlineData("today", "2026-03-11 23:59:59")]
    [InlineData("tonight", "2026-03-11 23:59:59")]
    [InlineData("EOD", "2026-03-11 17:30:00")]
    [InlineData("end of day", "2026-03-11 17:30:00")]
    [InlineData("COB today", "2026-03-11 17:30:00")]
    [InlineData("tomorrow", "2026-03-12 23:59:59")]
    [InlineData("EOD tomorrow", "2026-03-12 17:30:00")]
    [InlineData("tomorrow morning", "2026-03-12 12:00:00")]
    [InlineData("before tomorrow's review", "2026-03-12 23:59:59")]
    [InlineData("before my 4pm", "2026-03-11 16:00:00")]
    [InlineData("by 9am", "2026-03-12 09:00:00")]
    [InlineData("by 3pm Friday", "2026-03-13 15:00:00")]
    [InlineData("Thursday 2:30pm", "2026-03-12 14:30:00")]
    [InlineData("by end of week", "2026-03-13 23:59:59")]
    [InlineData("EOW", "2026-03-13 23:59:59")]
    [InlineData("sometime next week", "2026-03-20 23:59:59")]
    [InlineData("early next week", "2026-03-16 23:59:59")]
    [InlineData("in the next week", "2026-03-18 23:59:59")]
    [InlineData("in the next two days", "2026-03-13 23:59:59")]
    [InlineData("in 3 days", "2026-03-14 23:59:59")]
    [InlineData("in two weeks", "2026-03-25 23:59:59")]
    [InlineData("end of month", "2026-03-31 23:59:59")]
    [InlineData("March 18", "2026-03-18 23:59:59")]
    [InlineData("by 18th March", "2026-03-18 23:59:59")]
    [InlineData("Jan 5", "2027-01-05 23:59:59")]
    [InlineData("the 20th", "2026-03-20 23:59:59")]
    [InlineData("the 2nd", "2026-04-02 23:59:59")]
    [InlineData("2026-04-01", "2026-04-01 23:59:59")]
    [InlineData("by 3/4", "2026-04-03 23:59:59")]
    [InlineData("20/03", "2026-03-20 23:59:59")]
    [InlineData("3/14", "2026-03-14 23:59:59")]
    [InlineData("02/04/2026", "2026-04-02 23:59:59")]
    [InlineData("02.04.2026", "2026-04-02 23:59:59")]
    [InlineData("by 3pm on 20/3", "2026-03-20 15:00:00")]
    [InlineData("by 15/12", "2026-12-15 23:59:59")]
    [InlineData("by 15/12 3pm", "2026-12-15 15:00:00")]
    [InlineData("15 Dec", "2026-12-15 23:59:59")]
    [InlineData("Dec 15", "2026-12-15 23:59:59")]
    [InlineData("15th", "2026-03-15 23:59:59")]
    [InlineData("by the 15th", "2026-03-15 23:59:59")]
    [InlineData("by 10th", "2026-04-10 23:59:59")]
    [InlineData("Monday next week", "2026-03-16 23:59:59")]
    [InlineData("Wed next week", "2026-03-18 23:59:59")]
    [InlineData("Friday of next week", "2026-03-20 23:59:59")]
    [InlineData("next week Tuesday", "2026-03-17 23:59:59")]
    [InlineData("next Friday", "2026-03-20 23:59:59")]
    [InlineData("next Monday", "2026-03-16 23:59:59")]
    [InlineData("this coming Friday", "2026-03-13 23:59:59")]
    [InlineData("in 3 working days", "2026-03-16 23:59:59")]
    [InlineData("within 2 business days", "2026-03-13 23:59:59")]
    [InlineData("in 5 working days", "2026-03-18 23:59:59")]
    [InlineData("by 3.30pm Friday", "2026-03-13 15:30:00")]
    [InlineData("Friday 15:30", "2026-03-13 15:30:00")]
    [InlineData("4 p.m. tomorrow", "2026-03-12 16:00:00")]
    [InlineData("EOD Friday", "2026-03-13 17:30:00")]
    [InlineData("Dec 15, 2027", "2027-12-15 23:59:59")]
    [InlineData("15 Dec 2027", "2027-12-15 23:59:59")]
    [InlineData("15th of December 2027", "2027-12-15 23:59:59")]
    [InlineData("15/12/2027", "2027-12-15 23:59:59")]
    [InlineData("15/12/27", "2027-12-15 23:59:59")]
    [InlineData("by 15/12/2027 3pm", "2027-12-15 15:00:00")]
    [InlineData("29/02", "2028-02-29 23:59:59")]
    [InlineData("Feb 29", "2028-02-29 23:59:59")]
    [InlineData("by 15.30", "2026-03-11 15:30:00")]
    [InlineData("15.30 Friday", "2026-03-13 15:30:00")]
    [InlineData("Friday at 09.15", "2026-03-13 09:15:00")]
    [InlineData("by 15.12", "2026-12-15 23:59:59")]           // day.month after "by" is a date, not 15:12
    [InlineData("due 3.4", "2026-04-03 23:59:59")]
    [InlineData("pay 12.50 by Friday", "2026-03-13 23:59:59")] // an amount, not 12:50
    [InlineData("pay £13.50 by Friday", "2026-03-13 23:59:59")]
    [InlineData("v2.10 by Friday", "2026-03-13 23:59:59")]
    [InlineData("Friday, 2.30", "2026-03-13 23:59:59")]        // ambiguous: no time rather than 02:30
    [InlineData("Friday @ 9.15", "2026-03-13 09:15:00")]
    [InlineData("before 16.45 Friday", "2026-03-13 16:45:00")]
    [InlineData("by 2.30pm Friday", "2026-03-13 14:30:00")]
    [InlineData("15 Dec 27", "2027-12-15 23:59:59")]
    [InlineData("Dec 15, 27", "2027-12-15 23:59:59")]
    [InlineData("15 Dec 12:00", "2026-12-15 12:00:00")]        // a time after the date is not a year
    [InlineData("15 Dec 10 am", "2026-12-15 10:00:00")]        // not the year 2010
    [InlineData("Dec 15, 10 people", "2026-12-15 23:59:59")]
    [InlineData("by Dec 3, 15 copies", "2026-12-03 23:59:59")]
    [InlineData("15 Dec 2027 at 3pm", "2027-12-15 15:00:00")]
    [InlineData("crash on 2.10, please fix by Friday", "2026-03-13 23:59:59")] // "on 2.10" is not a deadline
    [InlineData("deadline 15.12", "2026-12-15 23:59:59")]
    [InlineData("before 3.4", "2026-04-03 23:59:59")]
    [InlineData("at 2.30", "2026-03-11 14:30:00")]               // no am/pm, 1–7: afternoon
    [InlineData("Friday at 3.45", "2026-03-13 15:45:00")]
    [InlineData("by 3:30", "2026-03-11 15:30:00")]
    [InlineData("by 07:30", "2026-03-12 07:30:00")]             // zero-padded 24h: as written (07:30 has passed → tomorrow)
    [InlineData("at 06:00 Friday", "2026-03-13 06:00:00")]
    [InlineData("Friday at 2.30", "2026-03-13 14:30:00")]
    [InlineData("Friday at 3pm", "2026-03-13 15:00:00")]
    [InlineData("meeting Monday, due 15.12", "2026-12-15 23:59:59")] // the deadline-word date wins
    [InlineData("by 15.12 EOD", "2026-12-15 17:30:00")]
    [InlineData("14.30", "2026-03-11 14:30:00")]
    [InlineData("version 14.20 by Friday", "2026-03-13 23:59:59")]
    [InlineData("room 14.30, Friday", "2026-03-13 23:59:59")]
    [InlineData("room 14.30 Friday", "2026-03-13 23:59:59")]
    [InlineData("by 3.10 pm", "2026-03-11 15:10:00")]            // a space before am/pm: still a time, not 3 October
    [InlineData("by 3.10 p.m. Friday", "2026-03-13 15:10:00")]
    [InlineData("before 9.05 AM tomorrow", "2026-03-12 09:05:00")]
    [InlineData("by 3.10, pm at the latest", "2026-10-03 23:59:59")]
    [InlineData("ASAP, by Friday at the latest", "2026-03-13 23:59:59")]  // a named day wins over ASAP
    [InlineData("asap, not later than Friday", "2026-03-13 23:59:59")]
    [InlineData("asap, if not by Friday", "2026-03-13 23:59:59")]
    [InlineData("ASAP (Friday)", "2026-03-13 23:59:59")]
    [InlineData("today asap please", "2026-03-11 23:59:59")]
    [InlineData("please send it today asap", "2026-03-11 23:59:59")]
    [InlineData("Friday 3pm, asap", "2026-03-13 15:00:00")]
    [InlineData("asap please, this Friday", "2026-03-13 23:59:59")]
    [InlineData("asap, on Friday", "2026-03-13 23:59:59")]
    [InlineData("asap, not today but by Friday", "2026-03-13 23:59:59")]
    [InlineData("asap, bis Friday", "2026-03-13 23:59:59")]
    [InlineData("urgent, tomorrow 3pm", "2026-03-12 15:00:00")]
    [InlineData("asap, within 2 days", "2026-03-13 23:59:59")]
    [InlineData("asap, by Tuesday next week", "2026-03-17 23:59:59")]
    [InlineData("asap, by next Friday", "2026-03-20 23:59:59")]
    [InlineData("asap, by the end of the week", "2026-03-13 23:59:59")]
    [InlineData("by 31.12 PM", "2026-12-31 23:59:59")]              // no such time: the date
    [InlineData("urgent, by tomorrow", "2026-03-12 23:59:59")]
    [InlineData("as soon as possible, EOD Friday", "2026-03-13 17:30:00")]
    [InlineData("asap, today", "2026-03-11 23:59:59")]
    [InlineData("Friday 14.30", "2026-03-13 23:59:59")]          // no deadline word: no time rather than a guess
    public void Resolves_in_owner_zone(string phrase, string expectedLocal)
    {
        var due = Owner.Resolve(phrase, Received);
        Assert.NotNull(due);
        Assert.Equal(expectedLocal, due.Value.ToString("yyyy-MM-dd HH:mm:ss"));
        Assert.Equal(TimeSpan.FromHours(8), due.Value.Offset);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ASAP")]
    [InlineData("as soon as possible please")]
    [InlineData("urgently, right away")]
    [InlineData("immediately")]
    [InlineData("urgent, was due last Friday")]    // next to ASAP, a day that isn't the deadline
    [InlineData("ASAP (sent Monday)")]
    [InlineData("asap but not today")]
    [InlineData("asap, we met Monday")]
    [InlineData("asap, received Monday")]
    [InlineData("received Monday, urgent")]
    [InlineData("asap, reminder from Friday")]
    [InlineData("ASAP, the client visits on Monday")]
    [InlineData("asap, 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 x")]
    [InlineData("asap, Friday 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 3 x")]
    [InlineData("urgent since Monday")]
    [InlineData("immediately after Friday's call")]
    [InlineData("when you get a chance")]
    [InlineData("soon")]
    [InlineData("13/13")]
    [InlineData("31/02 3pm")]
    [InlineData("by 32nd 3pm")]
    [InlineData("29/02/2027")]
    [InlineData("31 June 2027")]
    [InlineData("by 10.11 Friday")]       // two different deadline dates: ambiguous
    [InlineData("due 15.12, by Monday")]
    public void No_date(string? phrase) => Assert.Null(Owner.Resolve(phrase, Received));

    [Fact]
    public void Today_is_the_owners_day_not_the_senders()
    {
        // 23:00 UTC Tuesday is already 07:00 Wednesday in Singapore.
        var lateUtc = new DateTimeOffset(2026, 3, 10, 23, 0, 0, TimeSpan.Zero);
        Assert.Equal("2026-03-12", Owner.Resolve("tomorrow", lateUtc)!.Value.ToString("yyyy-MM-dd"));
        // The same instant sent with a New York offset resolves identically.
        Assert.Equal(Owner.Resolve("tomorrow", lateUtc), Owner.Resolve("tomorrow", lateUtc.ToOffset(TimeSpan.FromHours(-4))));
    }

    [Fact]
    public void Month_day_order_is_configurable()
    {
        var us = new DueDateResolver(new DueDateOptions { TimeZone = Singapore, NumericDateOrder = NumericDateOrder.MonthDay });
        Assert.Equal("2026-03-04", us.Resolve("3/4", Received)!.Value.ToString("yyyy-MM-dd"));
        Assert.Equal("2026-03-14", us.Resolve("14/3", Received)!.Value.ToString("yyyy-MM-dd"));
    }

    [Fact]
    public void End_of_day_is_configurable()
    {
        var r = new DueDateResolver(new DueDateOptions { TimeZone = Singapore, EndOfDay = new TimeSpan(18, 0, 0) });
        Assert.Equal(18, r.Resolve("EOD", Received)!.Value.Hour);
    }

    [Fact]
    public void Uses_the_dst_offset_of_the_due_day()
    {
        var r = new DueDateResolver(new DueDateOptions { TimeZone = London });
        // Friday 27 March 2026, GMT (+00). UK clocks go forward on Sunday 29 March.
        var friday = new DateTimeOffset(2026, 3, 27, 10, 0, 0, TimeSpan.Zero);

        var monday = r.Resolve("Monday", friday)!.Value;
        Assert.Equal("2026-03-30 23:59:59", monday.ToString("yyyy-MM-dd HH:mm:ss"));
        Assert.Equal(TimeSpan.FromHours(1), monday.Offset);

        var sameDay = r.Resolve("EOD", friday)!.Value;
        Assert.Equal(TimeSpan.Zero, sameDay.Offset);
        Assert.Equal(new DateTimeOffset(2026, 3, 27, 17, 30, 0, TimeSpan.Zero), sameDay);
    }

    [Fact]
    public void A_time_skipped_by_dst_moves_past_the_gap()
    {
        var r = new DueDateResolver(new DueDateOptions { TimeZone = London });
        var saturday = new DateTimeOffset(2026, 3, 28, 12, 0, 0, TimeSpan.Zero);
        // 01:30 on 29 March does not exist in London (01:00 → 02:00).
        var due = r.Resolve("Sunday 1:30am", saturday)!.Value;
        Assert.Equal("2026-03-29 02:00", due.ToString("yyyy-MM-dd HH:mm"));
        Assert.Equal(TimeSpan.FromHours(1), due.Offset);
    }

    [Fact]
    public void Weekday_named_on_that_day_means_today_unless_next()
    {
        Assert.Equal(11, Owner.Resolve("Wednesday", Received)!.Value.Day);
        Assert.Equal(18, Owner.Resolve("next Wed", Received)!.Value.Day);
    }

    [Theory]
    // Friday 13 March 2026 in Singapore. EOD is 17:30.
    [InlineData("EOD", 18, "2026-03-16 17:30:00")]          // after EOD → Monday's EOD
    [InlineData("EOD", 10, "2026-03-13 17:30:00")]
    [InlineData("by Friday", 18, "2026-03-16 23:59:59")]    // "by Friday" sent Friday evening → Monday
    [InlineData("by Friday", 10, "2026-03-13 23:59:59")]
    [InlineData("today", 18, "2026-03-13 23:59:59")]        // explicit "today" stays today
    [InlineData("COB today", 18, "2026-03-13 17:30:00")]
    [InlineData("tomorrow", 18, "2026-03-14 23:59:59")]
    public void End_of_day_phrases_sent_after_end_of_day_roll_to_next_working_day(string phrase, int localHour, string expected)
    {
        var received = new DateTimeOffset(2026, 3, 13, localHour, 0, 0, TimeSpan.FromHours(8));
        Assert.Equal(expected, Owner.Resolve(phrase, received)!.Value.ToString("yyyy-MM-dd HH:mm:ss"));
    }

    [Fact]
    public void Date_with_time_is_never_today_at_that_time()
    {
        // Received on 15 December itself, and on another day: always 15 December at 15:00.
        foreach (var received in new[] { Received, new DateTimeOffset(2026, 12, 15, 1, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.Zero) })
            Assert.Equal("2026-12-15 15:00", Owner.Resolve("by 15/12 3pm", received)!.Value.ToString("yyyy-MM-dd HH:mm"));
    }

    [Fact]
    public void Working_days_skip_the_weekend()
    {
        var friday = new DateTimeOffset(2026, 3, 13, 2, 0, 0, TimeSpan.Zero);
        Assert.Equal("2026-03-16", Owner.Resolve("in 1 working day", friday)!.Value.ToString("yyyy-MM-dd"));
        Assert.Equal("2026-03-17", Owner.Resolve("in two business days", friday)!.Value.ToString("yyyy-MM-dd"));
        Assert.Equal("2026-03-15", Owner.Resolve("in 2 days", friday)!.Value.ToString("yyyy-MM-dd"));
    }

    [Theory]
    [InlineData("15/01", "2027-01-15")]
    [InlineData("Jan 15", "2027-01-15")]
    [InlineData("15/01/2026", "2026-01-15")] // an explicit past year is kept, not rolled
    [InlineData("10/12", "2026-12-10")]
    [InlineData("1/11", "2026-11-01")]      // recent past stays this year
    public void Day_month_without_a_year_rolls_into_next_year_in_december(string phrase, string expected)
    {
        var december = new DateTimeOffset(2026, 12, 10, 2, 0, 0, TimeSpan.Zero);
        Assert.Equal(expected, Owner.Resolve(phrase, december)!.Value.ToString("yyyy-MM-dd"));
    }
}
