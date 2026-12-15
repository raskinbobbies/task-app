using System.Text.Json;

namespace TaskApp.Ui.Settings;

/// <summary>
/// A stand-in for the Run key that keeps its values in a file under the data folder. Used when <c>TASK_DATA_DIR</c>
/// is set (UI tests, test installs), so Settings there can never write the real sign-in entry, which would start
/// Task on the owner's real data at the next sign-in.
/// </summary>
public sealed class FileAutostart(string path) : IAutostartRegistry
{
    public string? Read(string valueName) => Load().GetValueOrDefault(valueName);

    public void Write(string valueName, string command)
    {
        var values = Load();
        values[valueName] = command;
        Save(values);
    }

    public void Delete(string valueName)
    {
        var values = Load();
        if (values.Remove(valueName)) Save(values);
    }

    public bool IsDisabledInStartupApps(string valueName) => false;

    public void EnableInStartupApps(string valueName) { }

    private Dictionary<string, string> Load()
    {
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? []; }
        catch (JsonException) { return []; }
    }

    private void Save(Dictionary<string, string> values)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(values));
    }
}
