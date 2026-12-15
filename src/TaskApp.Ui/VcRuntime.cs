using System.Runtime.InteropServices;

namespace TaskApp.Ui;

/// <summary>
/// The llama.cpp and whisper.cpp native DLLs need the Microsoft Visual C++ 2015-2022 x64 runtime, which the
/// self-contained publish doesn't carry. Tells that cause apart from other load failures so the owner gets the fix.
/// </summary>
public static class VcRuntime
{
    public const string MissingMessage = "The model needs Microsoft's Visual C++ Redistributable 2015–2022 (x64). Install it, then restart Task.";

    private static readonly string[] Libraries = ["MSVCP140", "VCRUNTIME140", "VCRUNTIME140_1", "VCOMP140"];

    /// <summary>
    /// True when <paramref name="error"/> (or an inner exception) names a VC++ runtime DLL, or is a native library
    /// load failure on a machine where one of those DLLs can't be loaded.
    /// </summary>
    /// <param name="canLoad">Whether a DLL loads here; the default asks Windows (always true elsewhere).</param>
    public static bool IsMissing(Exception error, Func<string, bool>? canLoad = null)
    {
        var nativeLoad = false;
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            if (Libraries.Any(l => e.Message.Contains(l, StringComparison.OrdinalIgnoreCase))) return true;
            // LLamaSharp reports a failed load as its own RuntimeError ("The native library cannot be correctly loaded").
            nativeLoad |= e is DllNotFoundException || e.Message.Contains("native library", StringComparison.OrdinalIgnoreCase);
        }
        return nativeLoad && !Libraries.All(l => (canLoad ?? CanLoad)(l + ".dll"));
    }

    private static bool CanLoad(string library)
    {
        if (!OperatingSystem.IsWindows()) return true;
        if (!NativeLibrary.TryLoad(library, out var handle)) return false;
        NativeLibrary.Free(handle);
        return true;
    }
}
