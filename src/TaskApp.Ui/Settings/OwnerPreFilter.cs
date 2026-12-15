using TaskApp.Core;
using TaskApp.Extraction.Filtering;
using TaskApp.Pipeline;
using TaskApp.Ui.Sync;

namespace TaskApp.Ui.Settings;

/// <summary>
/// The rule pre-filter built from the owner's name and addresses in settings. <see cref="Update"/> swaps the rules
/// in place, so a change in the Settings window applies from the next mail check without restarting sync.
/// </summary>
public sealed class OwnerPreFilter : IPreFilter
{
    public const int MinNameLength = 3;

    /// <summary>The note on a name chip that is saved but left out of the CC rule (see <see cref="IsTooShort"/>).</summary>
    public const string TooShortNote = "Too short to spot in mail; Task's model still knows it.";

    /// <summary>A name under <see cref="MinNameLength"/> characters: "Al" or "AR" would match inside ordinary words, so
    /// the CC rule leaves it out. The model still gets it (<c>AppSync</c> passes every alias on).</summary>
    public static bool IsTooShort(string name) => name.Trim().Length < MinNameLength;

    private volatile RulePreFilter _rules;

    public OwnerPreFilter(AppSettings settings) => _rules = Build(settings);

    public void Update(AppSettings settings) => _rules = Build(settings);

    public PreFilterDecision Evaluate(SourceMessage message) => _rules.Evaluate(message);

    /// <summary>Owner names are the full name, its first word ("Hi Alex") and the aliases. The first word and aliases
    /// need <see cref="MinNameLength"/> characters: a short one ("Al", "AR") would match inside ordinary words.</summary>
    public static FilterOptions OptionsFor(AppSettings settings)
    {
        var names = new List<string>();
        var full = settings.OwnerName.Trim();
        if (full.Length > 0)
        {
            names.Add(full);
            var first = full.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            if (!IsTooShort(first)) names.Add(first);
        }
        names.AddRange(settings.OwnerAliases.Select(a => a.Trim()).Where(a => !IsTooShort(a)));
        return new FilterOptions
        {
            OwnerAddresses = settings.OwnerAddresses.Select(a => a.Trim()).Where(a => a.Length > 0).ToArray(),
            OwnerNames = names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
        };
    }

    private static RulePreFilter Build(AppSettings settings) =>
        new(new RuleMessageFilter(OptionsFor(settings)));
}
