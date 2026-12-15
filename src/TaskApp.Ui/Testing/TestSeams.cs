using System.Globalization;

namespace TaskApp.Ui.Testing;

/// <summary>
/// The switches that let UI tests run Task with no Outlook, no model, no microphone and a chosen time and theme:
/// <c>--fake-mail &lt;folder&gt;</c>, <c>--fake-model</c>, <c>--fake-voice &lt;wav&gt;</c>, <c>TASK_NOW</c> and
/// <c>TASK_THEME</c>. They only switch on when <c>TASK_DATA_DIR</c> is set too, so a normal start
/// (shortcut, sign-in, installer) can never use them. See docs/WINDOWS-TEST-PLAN.md.
/// </summary>
public sealed record TestSeams(string? FakeMailDir, bool FakeModel, TimeProvider Clock, IReadOnlyList<string> Notes,
    string? FakeVoiceWav = null, bool? DarkTheme = null)
{
    public const string FakeMailArgument = "--fake-mail";
    public const string FakeModelArgument = "--fake-model";
    public const string FakeVoiceArgument = "--fake-voice";
    public const string NowVariable = "TASK_NOW";
    public const string ThemeVariable = "TASK_THEME";

    public static TestSeams None { get; } = new(null, false, TimeProvider.System, []);

    public bool Any => FakeMailDir is not null || FakeModel || Clock != TimeProvider.System
        || FakeVoiceWav is not null || DarkTheme is not null;

    /// <param name="args">The command line.</param>
    /// <param name="dataDirOverridden">True when <c>TASK_DATA_DIR</c> chose the data folder.</param>
    /// <param name="now"><c>TASK_NOW</c>, ISO 8601 (a value with no offset is local time).</param>
    /// <param name="real">The real clock the fake one runs on from <paramref name="now"/>.</param>
    /// <param name="theme"><c>TASK_THEME</c>: <c>light</c> or <c>dark</c> instead of Windows' app mode.</param>
    public static TestSeams Parse(string[] args, bool dataDirOverridden, string? now, TimeProvider? real = null, string? theme = null)
    {
        var notes = new List<string>();
        string? mailDir = null, voiceWav = null;
        var fakeModel = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], FakeModelArgument, StringComparison.OrdinalIgnoreCase)) fakeModel = true;
            else if (string.Equals(args[i], FakeMailArgument, StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    mailDir = Path.GetFullPath(args[++i]);
                else notes.Add($"{FakeMailArgument} ignored: it needs a folder.");
            }
            else if (string.Equals(args[i], FakeVoiceArgument, StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    voiceWav = Path.GetFullPath(args[++i]);
                else notes.Add($"{FakeVoiceArgument} ignored: it needs a WAV file.");
            }
        }

        var hasNow = !string.IsNullOrWhiteSpace(now);
        var hasTheme = !string.IsNullOrWhiteSpace(theme);
        if (!dataDirOverridden)
        {
            if (mailDir is not null || fakeModel || hasNow || voiceWav is not null || hasTheme)
                notes.Add("Test switches ignored: they need TASK_DATA_DIR set.");
            return None with { Notes = notes };
        }

        TimeProvider clock = TimeProvider.System;
        if (hasNow)
        {
            if (TryParseNow(now!, out var start)) clock = new ShiftedClock(start, real ?? TimeProvider.System);
            else notes.Add($"{NowVariable} ignored, not an ISO 8601 time: {now}");
        }
        bool? dark = null;
        if (hasTheme)
        {
            if (string.Equals(theme!.Trim(), "dark", StringComparison.OrdinalIgnoreCase)) dark = true;
            else if (string.Equals(theme.Trim(), "light", StringComparison.OrdinalIgnoreCase)) dark = false;
            else notes.Add($"{ThemeVariable} ignored, not light or dark: {theme}");
        }
        if (mailDir is not null) notes.Add($"fake mail from {mailDir}");
        if (fakeModel) notes.Add("fake model");
        if (voiceWav is not null) notes.Add($"fake voice from {voiceWav}");
        if (clock != TimeProvider.System) notes.Add($"clock starts at {clock.GetUtcNow():O}");
        if (dark is { } d) notes.Add($"theme {(d ? "dark" : "light")}");
        return new(mailDir, fakeModel, clock, notes, voiceWav, dark);
    }

    public static bool TryParseNow(string value, out DateTimeOffset start) =>
        DateTimeOffset.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out start);
}

/// <summary>A clock that starts at a chosen time and then runs at real speed (timers still fire).</summary>
public sealed class ShiftedClock(DateTimeOffset start, TimeProvider real) : TimeProvider
{
    private readonly TimeSpan _shift = start - real.GetUtcNow();

    public override DateTimeOffset GetUtcNow() => real.GetUtcNow() + _shift;
    public override TimeZoneInfo LocalTimeZone => real.LocalTimeZone;
    public override long GetTimestamp() => real.GetTimestamp();
    public override long TimestampFrequency => real.TimestampFrequency;
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        real.CreateTimer(callback, state, dueTime, period);
}
