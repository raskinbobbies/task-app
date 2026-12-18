using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Ui.Rituals;

namespace TaskApp.Ui.Settings;

/// <summary>
/// The model's options built from settings: who the owner is (name and aliases, for the prompt) and when their day
/// ends (what "EOD" means for a due date). <see cref="Update"/> swaps the settings in place and the extractor asks
/// for its options per message, so a change in the Settings window applies from the next message without reloading
/// the model.
/// </summary>
public sealed class ExtractorSettings(AppSettings settings)
{
    private volatile AppSettings _settings = settings;

    public void Update(AppSettings settings) => _settings = settings;

    public string OwnerName => (_settings.OwnerName ?? "").Trim();

    public ExtractorOptions OptionsFor(string modelPath) => OptionsFor(_settings, modelPath);

    /// <summary>An empty name keeps the prompt's default ("the owner"); an end-of-day time that doesn't parse keeps
    /// 17:30 (the app has already warned about it at start).</summary>
    public static ExtractorOptions OptionsFor(AppSettings settings, string modelPath)
    {
        var defaults = new ExtractorOptions { ModelPath = modelPath };
        // A hand-edited settings.json can hold "OwnerName": null or "OwnerAliases": null.
        var name = (settings.OwnerName ?? "").Trim();
        return new ExtractorOptions
        {
            ModelPath = modelPath,
            Logger = AppLogFile.Default,
            LoadMarkerPath = Path.Combine(AppPaths.DataDir, ModelLoadMarker.FileName),
            OwnerName = name.Length > 0 ? name : defaults.OwnerName,
            OwnerAliases = (settings.OwnerAliases ?? []).Select(a => (a ?? "").Trim()).Where(a => a.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            OwnerAddresses = (settings.OwnerAddresses ?? []).Select(a => (a ?? "").Trim()).Where(a => a.Length > 0).ToArray(),
            DueDates = RitualSettings.TryParseTime(settings.EndOfDayAt, out var endOfDay)
                ? new DueDateOptions { EndOfDay = endOfDay.ToTimeSpan() }
                : defaults.DueDates,
        };
    }
}
