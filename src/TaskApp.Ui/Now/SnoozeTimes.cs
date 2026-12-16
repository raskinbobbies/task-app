namespace TaskApp.Ui.Now;

/// <summary>The times the Snooze menu offers, in the owner's local time.</summary>
public static class SnoozeTimes
{
    public static readonly TimeSpan LaterTodayGap = TimeSpan.FromHours(3);

    /// <summary>Three hours from now, rounded up to the next half hour; null when that would be tomorrow
    /// (late in the evening "later today" makes no sense).</summary>
    public static DateTimeOffset? LaterToday(DateTimeOffset utcNow, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(utcNow, zone);
        var target = local + LaterTodayGap;
        var extra = (30 - target.Minute % 30) % 30;
        target = new DateTimeOffset(target.Year, target.Month, target.Day, target.Hour, target.Minute, 0, target.Offset)
            .AddMinutes(extra);
        if (target.Date != local.Date) return null;
        return TimeZoneInfo.ConvertTime(target, zone);
    }

    /// <summary><paramref name="hour"/> o'clock local on <paramref name="day"/>, with that day's offset.</summary>
    public static DateTimeOffset MorningOf(DateOnly day, int hour, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(new TimeOnly(hour, 0));
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    /// <summary>Next workday (Mon–Fri) at <paramref name="morningHour"/>:00 local time.</summary>
    public static DateTimeOffset NextWorkdayMorning(DateTimeOffset utcNow, int morningHour, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(utcNow, zone);
        var day = DateOnly.FromDateTime(local.Date).AddDays(1);
        while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) day = day.AddDays(1);
        return MorningOf(day, morningHour, zone);
    }

    /// <summary>Next Monday at <paramref name="morningHour"/>:00 local time.</summary>
    public static DateTimeOffset NextWeekMorning(DateTimeOffset utcNow, int morningHour, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(utcNow, zone);
        var day = DateOnly.FromDateTime(local.Date);
        var daysUntilMonday = ((int)DayOfWeek.Monday - (int)day.DayOfWeek + 7) % 7;
        if (daysUntilMonday == 0) daysUntilMonday = 7;
        return MorningOf(day.AddDays(daysUntilMonday), morningHour, zone);
    }
}
