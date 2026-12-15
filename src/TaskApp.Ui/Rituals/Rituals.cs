using TaskApp.Core;
using System.Text.Json;

namespace TaskApp.Ui.Rituals;

/// <summary>Owner settings for the daily rituals.</summary>
public sealed record RitualSettings
{
    /// <summary>Open triage instead of Now on the first open of the day, when there is something to triage.</summary>
    public bool OfferTriageOnFirstOpen { get; init; } = true;

    /// <summary>Triage isn't offered before this local time (a late-night open shouldn't start the morning).</summary>
    public TimeOnly TriageFrom { get; init; } = new(6, 0);

    /// <summary>Local time the end-of-day balloon appears.</summary>
    public TimeOnly EndOfDayAt { get; init; } = new(17, 30);

    /// <summary>False turns the end-of-day balloon off (the End of day screen is still there from the menu).</summary>
    public bool EndOfDayEnabled { get; init; } = true;

    /// <summary>Days the morning triage offer and the end-of-day balloon come on (Monday to Friday by default).</summary>
    public IReadOnlySet<DayOfWeek> Workdays { get; init; } = Workweek.Parse(Workweek.Default);

    /// <summary>Past this long after <see cref="EndOfDayAt"/> (e.g. the laptop was asleep) the balloon is skipped.</summary>
    public static readonly TimeSpan EndOfDayWindow = TimeSpan.FromHours(3);

    /// <summary>Parses a 24-hour local time such as "17:30" or "9:05" (as stored in settings.json).</summary>
    public static bool TryParseTime(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text?.Trim(), ["H:mm", "HH:mm"], System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out time);
}

/// <summary>The days of the week as settings.json stores them: "Mon" … "Sun", in this order.</summary>
public static class Workweek
{
    /// <summary>Monday first, as the Settings window lists them.</summary>
    public static readonly IReadOnlyList<DayOfWeek> Days =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];

    /// <summary>Monday to Friday: what an old settings.json without the list gets.</summary>
    public static readonly IReadOnlyList<string> Default = ["Mon", "Tue", "Wed", "Thu", "Fri"];

    public static string ShortName(DayOfWeek day) => day.ToString()[..3];

    /// <summary>The days named ("Mon", or "Monday" from a hand edit; any case). A name it doesn't know is ignored; null
    /// means the default week.</summary>
    public static IReadOnlySet<DayOfWeek> Parse(IEnumerable<string>? names)
    {
        if (names is null) return Parse(Default);
        var days = new HashSet<DayOfWeek>();
        foreach (var name in names)
            foreach (var day in Days)
                if (string.Equals(name?.Trim(), ShortName(day), StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name?.Trim(), day.ToString(), StringComparison.OrdinalIgnoreCase))
                    days.Add(day);
        return days;
    }

    /// <summary>The names to store, Monday first.</summary>
    public static IReadOnlyList<string> Names(IEnumerable<DayOfWeek> days)
    {
        var set = days.ToHashSet();
        return Days.Where(set.Contains).Select(ShortName).ToList();
    }

    /// <summary>The same days, whatever the order or spelling.</summary>
    public static bool Same(IEnumerable<string>? a, IEnumerable<string>? b) => Parse(a).SetEquals(Parse(b));
}

/// <summary>What has already happened today, so a ritual is offered once per day.</summary>
public sealed record RitualState
{
    public DateOnly? TriageOfferedOn { get; init; }
    public DateOnly? EndOfDayShownOn { get; init; }
}

/// <summary>
/// Reads and writes <see cref="RitualState"/> as JSON (by default %LOCALAPPDATA%\Task\state.json). Writes go to a
/// temp file first and are swapped in, so a crash never leaves half a file. A missing or unreadable file means
/// "nothing happened yet today" — at worst a ritual is offered twice.
/// </summary>
public sealed class RitualStateStore(string path)
{
    public static string DefaultPath { get; } = System.IO.Path.Combine(AppPaths.DataDir, "state.json");

    public string Path { get; } = path;

    public RitualState Load()
    {
        try
        {
            return File.Exists(Path) ? JsonSerializer.Deserialize<RitualState>(File.ReadAllText(Path)) ?? new() : new();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            UiLog.Error("state.json unreadable, starting fresh", ex);
            return new();
        }
    }

    public void Save(RitualState state)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var temp = $"{Path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state));
            File.Move(temp, Path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            UiLog.Error("state.json not saved", ex);
        }
    }
}

/// <summary>Decides when to offer triage and end of day. Each "Try" claims the ritual for today when it says yes.</summary>
public sealed class RitualSchedule(RitualStateStore store, RitualSettings settings, TimeProvider clock)
{
    private RitualState _state = store.Load();

    /// <summary>Changed live from the Settings window; the next check uses the new values.</summary>
    public RitualSettings Settings { get; set; } = settings;

    private DateTimeOffset LocalNow => TimeZoneInfo.ConvertTime(clock.GetUtcNow(), clock.LocalTimeZone);
    private DateOnly Today => DateOnly.FromDateTime(LocalNow.DateTime);

    /// <summary>True once a day (from <see cref="RitualSettings.TriageFrom"/>) when the setting is on and something
    /// waits in triage. The app offers it by switching a window the owner just opened, or by a tray balloon.</summary>
    public bool TryClaimTriageOffer(int triageCount)
    {
        if (!Settings.OfferTriageOnFirstOpen || triageCount == 0 || _state.TriageOfferedOn == Today) return false;
        if (!Settings.Workdays.Contains(Today.DayOfWeek)) return false;
        if (TimeOnly.FromDateTime(LocalNow.DateTime) < Settings.TriageFrom) return false;
        Save(_state with { TriageOfferedOn = Today });
        return true;
    }

    /// <summary>
    /// True once a day, from <see cref="RitualSettings.EndOfDayAt"/> until the window closes, when the reminder is on and
    /// the day is a workday. A window may run past midnight (e.g. 22:30 to 01:30); the part after midnight belongs to
    /// the day the window started on, and that day is the one that has to be a workday.
    /// </summary>
    public bool TryClaimEndOfDay()
    {
        if (!Settings.EndOfDayEnabled) return false;
        var local = LocalNow.DateTime;
        var since = local.TimeOfDay - Settings.EndOfDayAt.ToTimeSpan();
        if (since < TimeSpan.Zero) since += TimeSpan.FromDays(1);
        if (since > RitualSettings.EndOfDayWindow) return false;
        var day = DateOnly.FromDateTime(local - since);
        if (!Settings.Workdays.Contains(day.DayOfWeek) || _state.EndOfDayShownOn == day) return false;
        Save(_state with { EndOfDayShownOn = day });
        return true;
    }

    private void Save(RitualState state)
    {
        _state = state;
        store.Save(state);
    }
}
