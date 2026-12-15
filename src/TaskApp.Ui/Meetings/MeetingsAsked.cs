using TaskApp.Core;
using System.Text.Json;

namespace TaskApp.Ui.Meetings;

/// <summary>
/// Meeting occurrences already asked about, kept in a small JSON file so a restart inside a meeting's window doesn't
/// ask again, whatever the answer was (Add, Nothing, or ignored). Each id is kept only until that meeting's window
/// ends, so the file stays a handful of entries. Never throws: a file that can't be read or written is logged and the
/// app falls back to memory (worst case, one repeat question after a restart).
/// </summary>
public sealed class MeetingsAsked(string path, TimeProvider clock)
{
    public static string DefaultPath { get; } = Path.Combine(AppPaths.DataDir, "meetings-asked.json");

    private Dictionary<string, DateTimeOffset>? _asked; // id → keep until

    public bool Contains(string meetingId)
    {
        var asked = Load();
        return asked.TryGetValue(meetingId, out var until) && until > clock.GetUtcNow();
    }

    /// <summary>Records <paramref name="meetingId"/> until <paramref name="keepUntil"/> and saves.</summary>
    public void Add(string meetingId, DateTimeOffset keepUntil)
    {
        var asked = Load();
        var now = clock.GetUtcNow();
        foreach (var old in asked.Where(a => a.Value <= now).Select(a => a.Key).ToList()) asked.Remove(old);
        asked[meetingId] = keepUntil;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(asked));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            UiLog.Error("Meetings asked: save", e);
        }
    }

    private Dictionary<string, DateTimeOffset> Load()
    {
        if (_asked is not null) return _asked;
        try
        {
            _asked = File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(path))
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            UiLog.Error("Meetings asked: load", e);
        }
        return _asked ??= new(StringComparer.Ordinal);
    }
}
