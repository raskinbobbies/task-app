using System.Runtime.InteropServices;

namespace TaskApp.UiTests;

/// <summary>What a model-tier test needs: a model file, or (Voice) a Windows speech voice to make its test WAV with.</summary>
public enum ModelKind { Extraction, Speech, Voice }

/// <summary>The model files the model tier needs: where to find them and how to put one in a test's data folder. The names
/// and hashes are those of <c>ModelCatalog.Default</c> and <c>SpeechModelCatalog.Default</c> (this project doesn't reference the
/// app); the app finds a model at <c>models\&lt;name&gt;.&lt;first 12 of the SHA-256&gt;&lt;ext&gt;</c> in its data folder.
/// <c>tools\test-windows.ps1 -Model</c> looks for the files and sets <c>TASK_MODEL_PATH</c> and <c>TASK_SPEECH_MODEL_PATH</c>.</summary>
public static class ModelFiles
{
    public const string ExtractionVariable = "TASK_MODEL_PATH", SpeechVariable = "TASK_SPEECH_MODEL_PATH";

    /// <summary>The file in the test's data folder, the Windows hard link or copy of the one found.</summary>
    public static string Install(string dataDir, ModelKind kind)
    {
        var source = Find(kind) ?? throw new FileNotFoundException(MissingReason(kind));
        var target = Path.Combine(dataDir, "models", kind == ModelKind.Extraction ? "Qwen3-4B-Instruct-2507-Q4_K_M.3605803b982c.gguf" : "ggml-small.en.c6138d6d58ec.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        // A hard link costs no disk and no copy time for 2.5 GB; a different drive can't link, so copy.
        if (!CreateHardLinkW(target, source, IntPtr.Zero)) File.Copy(source, target);
        return target;
    }

    public static string? Find(ModelKind kind) =>
        Environment.GetEnvironmentVariable(kind == ModelKind.Extraction ? ExtractionVariable : SpeechVariable) is { Length: > 0 } path && File.Exists(path) ? path : null;

    /// <summary>What to download, for a skip reason: the name, size and the URL the app downloads from.</summary>
    public static string MissingReason(ModelKind kind) => kind == ModelKind.Extraction
        ? $"{ModelMissing} Qwen3-4B-Instruct-2507-Q4_K_M.gguf (2.5 GB) not found: set {ExtractionVariable} to it, or download " +
          "https://huggingface.co/unsloth/Qwen3-4B-Instruct-2507-GGUF/resolve/a06e946bb6b655725eafa393f4a9745d460374c9/Qwen3-4B-Instruct-2507-Q4_K_M.gguf"
        : $"{ModelMissing} ggml-small.en.bin (488 MB) not found: set {SpeechVariable} to it, or download " +
          "https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-small.en.bin";

    /// <summary>Starts a skip reason when a model file is missing. tools\test-windows.ps1 matches it: a model test skipped with it
    /// proved nothing. Keep the two in step.</summary>
    public const string ModelMissing = "[model-missing]";

    /// <summary>Whether System.Speech has a voice to read a sentence into a WAV (asked once, through Windows PowerShell).</summary>
    public static bool HasWindowsVoice() => HasVoice.Value;

    private static readonly Lazy<bool> HasVoice = new(() =>
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
                "Add-Type -AssemblyName System.Speech; $s = New-Object System.Speech.Synthesis.SpeechSynthesizer; $s.GetInstalledVoices().Count; $s.Dispose()" })
                start.ArgumentList.Add(arg);
            using var powershell = System.Diagnostics.Process.Start(start)!;
            var count = powershell.StandardOutput.ReadToEnd().Trim();
            powershell.WaitForExit(30_000);
            return int.TryParse(count, out var voices) && voices > 0;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    });

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newFile, string existingFile, IntPtr securityAttributes);
}

/// <summary>A UI test of the model tier: skipped without a published build (like <see cref="UiFactAttribute"/>) or without the
/// model files it names, each with a reason that says what to get.</summary>
public sealed class SlowFactAttribute : FactAttribute
{
    public SlowFactAttribute(params ModelKind[] needs)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(UiFactAttribute.ExeVariable)))
            Skip = $"{UiFactAttribute.NoBuildMarker} {UiFactAttribute.ExeVariable} is not set (tools\\test-windows.ps1 sets it)";
        else if (needs.Where(kind => kind != ModelKind.Voice && ModelFiles.Find(kind) is null).Select(ModelFiles.MissingReason).FirstOrDefault() is { } reason)
            Skip = reason;
        else if (needs.Contains(ModelKind.Voice) && !ModelFiles.HasWindowsVoice())
            Skip = "No Windows speech voice is installed (Settings > Time & language > Speech), so the test can't make its WAV.";
    }
}
