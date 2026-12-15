using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using LLama.Native;

namespace TaskApp.Extraction;

public enum LlamaBackendPreference
{
    /// <summary>Vulkan GPU on Windows when a Vulkan driver is present, else CPU. Metal on Apple Silicon.</summary>
    Auto,

    /// <summary>CPU only (still uses Metal on Apple Silicon, where it is part of the CPU package).</summary>
    Cpu,
}

/// <summary>Which llama.cpp build loaded, for the local log and the About screen.</summary>
/// <param name="Name">"Vulkan", "Metal" or "CPU".</param>
/// <param name="Detail">Library variant, e.g. "CPU (AVX2)" or "Vulkan (GPU offload)".</param>
public sealed record LlamaBackendInfo(string Name, string Detail)
{
    public override string ToString() => Detail;
}

/// <summary>
/// Picks and loads the llama.cpp native library. Must run before anything touches LLamaSharp, and only once per
/// process. Packages: LLamaSharp.Backend.Cpu (win/linux/mac, AVX variants, Metal on osx-arm64) and
/// LLamaSharp.Backend.Vulkan.Windows (win-x64 Vulkan build). With auto-fallback, a machine without a working Vulkan
/// driver loads the best CPU build instead.
/// </summary>
public static partial class LlamaBackend
{
    private static readonly object Gate = new();
    private static bool _configured;
    private static LlamaBackendInfo? _info;

    /// <summary>The loaded backend, or null before <see cref="Load"/> (or the first model load) has run.</summary>
    public static LlamaBackendInfo? Info
    {
        get { lock (Gate) return _info; }
    }

    private static volatile bool _cpuAfterCrash;

    /// <summary>True once this process chose the CPU because the last model load didn't finish. It stays so: the
    /// native library loads only once per process.</summary>
    public static bool CpuAfterUnfinishedLoad => _cpuAfterCrash;

    public static void NoteCpuAfterUnfinishedLoad() => _cpuAfterCrash = true;

    private static string? _offloaded;

    /// <summary>"33/33": the layers llama.cpp said it put on the GPU for the last model load, or null when it didn't.</summary>
    public static string? OffloadedLayers => Volatile.Read(ref _offloaded);

    /// <summary>Forgets the last load's count, so a load that offloads nothing doesn't repeat it.</summary>
    public static void BeginModelLoad() => Volatile.Write(ref _offloaded, null);

    /// <summary>Takes <see cref="OffloadedLayers"/> from a llama.cpp log message that has it.</summary>
    public static void ReadNativeLog(string message)
    {
        if (OffloadedLine().Match(message) is { Success: true } match)
            Volatile.Write(ref _offloaded, match.Groups[1].Value);
    }

    /// <summary>The line the local log gets when a model has loaded.</summary>
    public static string LoadedLine(LlamaBackendInfo backend, string? offloaded, TimeSpan loadTime, string? modelFile = null) =>
        string.Create(CultureInfo.InvariantCulture,
            $"Model loaded: {(modelFile is { Length: > 0 } ? $"file {modelFile}, " : "")}backend {backend.Detail}, GPU layers offloaded {offloaded ?? (backend.Name == "CPU" ? "0" : "unknown")}, load time {loadTime.TotalSeconds:F1} s");

    [GeneratedRegex(@"offloaded (\d+/\d+) layers to GPU")]
    private static partial Regex OffloadedLine();

    public static void Configure(LlamaBackendPreference preference)
    {
        lock (Gate)
        {
            if (_configured || NativeLibraryConfig.LLama.LibraryHasLoaded)
                return;
            NativeLibraryConfig.All
                .WithCuda(false)
                .WithVulkan(preference == LlamaBackendPreference.Auto)
                .WithAutoFallback(true)
                .WithLogCallback((level, message) =>
                {
                    ReadNativeLog(message);
                    if (level >= LLamaLogLevel.Error)
                        System.Diagnostics.Debug.Write(message);
                });
            _configured = true;
        }
    }

    /// <summary>
    /// Loads the native library without a model (cheap) and reports which build it is. Throws if no build loads,
    /// e.g. a missing llama.dll or missing VC++ runtime.
    /// </summary>
    public static LlamaBackendInfo Load(LlamaBackendPreference preference)
    {
        Configure(preference);
        lock (Gate)
        {
            if (_info is not null)
                return _info;

            // Any native call forces the load; this one has no side effects.
            var gpu = NativeApi.llama_supports_gpu_offload();
            var meta = NativeApi.GetLoadedNativeLibrary(NativeLibraryName.LLama)?.Metadata;
            var appleSilicon = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
            _info = meta?.UseVulkan == true ? new LlamaBackendInfo("Vulkan", $"Vulkan ({(gpu ? "GPU offload" : "no GPU offload")})")
                : appleSilicon && gpu ? new LlamaBackendInfo("Metal", "Metal (Apple Silicon)")
                : new LlamaBackendInfo("CPU", meta is null ? "CPU" : $"CPU ({meta.AvxLevel})");
            return _info;
        }
    }
}
