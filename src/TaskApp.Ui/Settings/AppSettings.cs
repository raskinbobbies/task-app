using TaskApp.Core;
using TaskApp.Ui.Rituals;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TaskApp.Ui.Settings;

/// <summary>App color theme choice saved in settings.json.</summary>
public enum ThemeMode { System, Light, Dark }

/// <summary>
/// User settings, changed in the Settings window and saved to settings.json. Hand edits still work: fields this
/// version doesn't know are kept in <see cref="Extra"/> and written back. Comments in the file are not kept.
/// </summary>
public sealed record AppSettings
{
    /// <summary>Match Windows, Light, or Dark. Windows high contrast always wins.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ThemeMode Theme { get; init; } = ThemeMode.System;

    public string QuickCaptureHotkey { get; init; } = "Ctrl+Alt+Space";
    public string ClipboardCaptureHotkey { get; init; } = "Ctrl+Alt+V";
    // Win+Shift+A: no AltGr clash (Ctrl+Alt is AltGr on many layouts) and not a compose shortcut in Office.
    public string ScreenCaptureHotkey { get; init; } = "Win+Shift+A";

    /// <summary>Open morning triage on the first open of the day when something is waiting.</summary>
    public bool OfferTriageOnFirstOpen { get; init; } = true;

    /// <summary>Local time ("HH:mm") the gentle end-of-day balloon appears.</summary>
    public string EndOfDayAt { get; init; } = "17:30";

    /// <summary>Show the end-of-day balloon at <see cref="EndOfDayAt"/>. The time still decides what "by EOD" in a mail means.</summary>
    public bool EndOfDayEnabled { get; init; } = true;

    /// <summary>Days ("Mon" … "Sun") morning triage and the end-of-day balloon come on; neither is offered on the others.</summary>
    public IReadOnlyList<string> Workdays { get; init; } = Workweek.Default;

    /// <summary>Ask "Any actions from …?" shortly after a calendar meeting ends.</summary>
    public bool MeetingPrompt { get; init; } = true;

    /// <summary>Ask Focus on this PC (over a local user-only named pipe) to open the task's view when Start is pressed. Off by default.</summary>
    public bool OpenFocusOnStart { get; init; }

    /// <summary>The owner's name as people write it ("Alex Rivera"). Mail where the owner is only on CC is dropped
    /// unless it addresses them by this name (or the first word of it, or an alias).</summary>
    public string OwnerName { get; init; } = "";

    /// <summary>Other names the owner goes by ("AR", "Lex").</summary>
    public IReadOnlyList<string> OwnerAliases { get; init; } = [];

    /// <summary>The owner's mail addresses. The "only on CC" rule needs at least one; empty turns it off.</summary>
    public IReadOnlyList<string> OwnerAddresses { get; init; } = [];

    /// <summary>Opt-in: let the work memory learn recurring work topics and effort estimates from finished tasks
    /// in the background (the reflect pass). Off by default; toggled on Settings → You. Pausing is <c>memory_state.paused</c>.</summary>
    public bool LearnFromTasks { get; init; }

    /// <summary>
    /// "Pause reading mail": no Outlook reads and no model runs until this time; null when not paused.
    /// <see cref="DateTimeOffset.MaxValue"/> is "Until I resume". Written by the tray and status-line pause, so it
    /// survives a restart; an end time in the past is cleared when Task starts or the time comes.
    /// </summary>
    public DateTimeOffset? ReadingPausedUntil { get; init; }

    /// <summary>
    /// Offer Done on a task the owner has replied to (docs/SENT-ITEMS.md, F6). Off by default: it reads the owner's Sent
    /// Items (subjects, times and threads only), so it starts when the owner switches it on, from that moment.
    /// </summary>
    public bool OfferDoneOnReply { get; init; }

    /// <summary>
    /// When <see cref="OfferDoneOnReply"/> was last switched on; null when off. On with none (a hand edit, or on from
    /// before this was kept) is set to when Task loads the file (<see cref="CoreSettings.WithReplySwitchTime"/>). Waiting on others reads Sent Items whatever the switch says, so this is what keeps a reply sent
    /// while the switch was off from offering Done.
    /// </summary>
    public DateTimeOffset? OfferDoneOnReplySince { get; init; }

    /// <summary>
    /// "Track what I ask others" (docs/SENT-ITEMS.md, F7): sent mail with an ask becomes a waiting task. On by default
    /// (released 2026-12-13), but it works only with <see cref="OwnerAddresses"/> and takes effect the next time Task
    /// starts (the sources are wired then). A <c>false</c> in a file written before the release is the old default, not a
    /// choice: see <see cref="WaitingDefaultApplied"/>.
    /// </summary>
    public bool TrackWaiting { get; init; } = true;

    /// <summary>
    /// Set once the on-by-default of <see cref="TrackWaiting"/> has been applied to this file (<see cref="CoreSettings.WithWaitingDefault"/>).
    /// A file without it was written while the switch was hidden, so its <c>TrackWaiting</c> can only be the old default
    /// and is turned on once; after that the file's value is the owner's choice, however it was set. A file without the marker
    /// that turns up later (an old backup, a copy from another PC) turns tracking on again, once.
    /// </summary>
    public bool WaitingDefaultApplied { get; init; }

    /// <summary>
    /// Sent Items has been started over to "now" for waiting on others (<see cref="CoreSettings.WaitingNeedsStart"/>). Tracking
    /// reads Sent mail on from the last poll, which for a file from before the release (or one that had no address yet) can be
    /// weeks back; the first start with tracking really on starts over once and sets this. Written by Task, not the owner.
    /// </summary>
    public bool WaitingStartedOver { get; init; }

    /// <summary>Read the mail folders under the Inbox as well as the Inbox. On when the field is missing (an older settings.json).</summary>
    public bool ReadSubfolders { get; init; } = true;

    /// <summary>Inbox subfolders the owner chose not to read (and the folders under them), by Outlook entry id.</summary>
    public IReadOnlyList<SkippedFolder> SkippedFolders { get; init; } = [];

    /// <summary>
    /// Opt-in: mark the source Outlook email as Read when the owner triages or acts on a task (Keep, Tomorrow/snooze,
    /// Done, Dismiss, Not for me). Off by default so Task stays read-only unless enabled.
    /// </summary>
    public bool MarkOutlookReadOnTriage { get; init; }

    /// <summary>
    /// The SharePoint hosts the owner said are their company's (<c>acme.sharepoint.com</c>, <c>acme-my.sharepoint.com</c>):
    /// links from a Copilot answer to these may be opened (<c>docs/COPILOT.md</c>, F11). Only a Yes on the From Copilot page
    /// adds one, and the Settings row removes them; the tenant is never guessed.
    /// </summary>
    public IReadOnlyList<string> CopilotTenantHosts { get; init; } = [];

    /// <summary>The day of the last paste from Copilot (local date): the From Copilot page's default "Since" (at most 14 days back).</summary>
    public DateOnly? CopilotLastImportOn { get; init; }

    /// <summary>Show a quiet once-a-day banner on Now to copy the daily Copilot prompt while Outlook scans.</summary>
    public bool MorningCopilotCheckIn { get; init; } = true;

    /// <summary>Local date ("yyyy-MM-dd") the Morning Copilot check-in banner was last dismissed; null if never dismissed.</summary>
    public string? MorningCopilotDismissedOn { get; init; }

    /// <summary>The main window's size and place, saved when the owner moves, resizes, maximises or restores it; null
    /// until then, and when the saved value is damaged (it opens as on a first start).</summary>
    public WindowPlace? MainWindow { get; init; }

    /// <summary>Whether the first-run onboarding guide has been completed or skipped. Defaults to <c>false</c> for
    /// brand-new installs; existing settings files written before this field existed are treated as <c>true</c>.</summary>
    public bool OnboardingCompleted { get; init; }

    /// <summary>How many days back the initial Outlook mail scan reaches on a fresh install (3, 7, 14, or 30; default 7).</summary>
    public int InitialLookbackDays { get; init; } = 7;

    public bool LocalAiBridgeEnabled { get; init; } = true;

    /// <summary>Quietly check GitHub Releases for newer versions of Task after startup.</summary>
    public bool CheckForUpdates { get; init; } = true;

    /// <summary>
    /// The settings as read from a file that may be hand-edited: a null where a value belongs is the default, and a null in
    /// a list is dropped. In the skip list, entries with no id (which
    /// match no folder) are dropped, as are repeats of an id; an entry with no name gets a stand-in. A tenant host that
    /// isn't a plain <c>*.sharepoint.com</c> name is dropped (a hand edit can't allow another site).
    /// </summary>
    public AppSettings Cleaned() => this with
    {
        Theme = Enum.IsDefined(Theme) ? Theme : Defaults.Theme,
        QuickCaptureHotkey = QuickCaptureHotkey ?? Defaults.QuickCaptureHotkey,
        ClipboardCaptureHotkey = ClipboardCaptureHotkey ?? Defaults.ClipboardCaptureHotkey,
        ScreenCaptureHotkey = ScreenCaptureHotkey ?? Defaults.ScreenCaptureHotkey,
        EndOfDayAt = EndOfDayAt ?? Defaults.EndOfDayAt,
        Workdays = WithoutNulls(Workdays, Defaults.Workdays),
        OwnerName = OwnerName ?? Defaults.OwnerName,
        OwnerAliases = WithoutNulls(OwnerAliases, Defaults.OwnerAliases),
        OwnerAddresses = WithoutNulls(OwnerAddresses, Defaults.OwnerAddresses),
        CopilotTenantHosts = (CopilotTenantHosts ?? []).Select(h => h?.Trim().ToLowerInvariant() ?? "")
            .Where(CopilotHosts.IsSharePointHost).Distinct().ToList(),
        SkippedFolders = (SkippedFolders ?? [])
            .Where(f => f is { Id.Length: > 0 }).DistinctBy(f => f.Id)
            .Select(f => string.IsNullOrWhiteSpace(f.Path) ? f with { Path = "(unnamed folder)" } : f).ToList(),
        InitialLookbackDays = InitialLookbackDays <= 0 ? Defaults.InitialLookbackDays : Math.Clamp(InitialLookbackDays, 1, 30),
    };

    private static readonly AppSettings Defaults = new();

    private static IReadOnlyList<string> WithoutNulls(IReadOnlyList<string>? list, IReadOnlyList<string> fallback) =>
        list is null ? fallback : list.Contains(null!) ? list.Where(s => s is not null).ToList() : list;

    /// <summary>Fields this version doesn't know (hand edits, newer versions); written back unchanged.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }
}

/// <summary>The one rule for what may be stored as the owner's SharePoint host.</summary>
public static class CopilotHosts
{
    /// <summary>A plain ASCII <c>name.sharepoint.com</c> host: letters, digits and hyphens in the name, no dots before it.</summary>
    public static bool IsSharePointHost(string host) =>
        host.EndsWith(".sharepoint.com", StringComparison.Ordinal) && host.Length > ".sharepoint.com".Length &&
        host[..^".sharepoint.com".Length].All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') &&
        !host.StartsWith('-');
}

/// <summary>A folder on the skip list: <paramref name="Id"/> is its Outlook entry id (what the source matches),
/// <paramref name="Path"/> ("Projects/Alpha") is the name shown, kept so the list shows with Outlook closed.</summary>
public sealed record SkippedFolder(string Id, string Path);

/// <summary>Settings plus, when the file couldn't be used, a short reason to show the owner.</summary>
public sealed record SettingsLoadResult(AppSettings Settings, string? Problem);

/// <summary>Reads and writes <see cref="AppSettings"/> as JSON, by default in %LOCALAPPDATA%\Task\settings.json.</summary>
public sealed class SettingsStore(string path)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static string DefaultPath { get; } = System.IO.Path.Combine(AppPaths.DataDir, "settings.json");

    public string Path { get; } = path;

    /// <summary>Loads settings and never throws. A missing file is created with defaults. A file that can't be read
    /// or parsed gives defaults plus a <see cref="SettingsLoadResult.Problem"/>, and is left untouched so the owner
    /// can fix it.</summary>
    public SettingsLoadResult Load()
    {
        var defaults = new AppSettings();
        try
        {
            if (!File.Exists(Path))
            {
                Save(defaults);
                return new(defaults, null);
            }

            var text = File.ReadAllText(Path);
            var settings = JsonSerializer.Deserialize<AppSettings>(text, Json);
            if (settings is null)
                return new(defaults, "settings.json is empty (null). Using defaults.");
            // Existing users upgrading from a build before OnboardingCompleted existed skip straight to Now.
            if (!HasProperty(text, nameof(AppSettings.OnboardingCompleted)))
                settings = settings with { OnboardingCompleted = true };
            return new(settings.Cleaned(), null);
        }
        catch (JsonException ex)
        {
            return new(defaults, $"settings.json is not valid JSON (line {ex.LineNumber + 1}). Using defaults.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(defaults, $"settings.json could not be read or created ({ex.GetType().Name}). Using defaults.");
        }
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var temp = Path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, Json));
        File.Move(temp, Path, overwrite: true);
    }

    private static bool HasProperty(string json, string name)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out _);
    }
}
