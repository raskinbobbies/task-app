using LLama.Native;

namespace TaskApp.Extraction.Tests;

/// <summary>
/// Loads the llama.cpp native library without a model, so CI proves the native build for this OS loads
/// (llama.dll on Windows, with the Vulkan-or-CPU fallback).
/// </summary>
public class NativeBackendTests
{
    [Fact]
    public void Native_backend_loads_and_answers_a_native_call()
    {
        var info = LlamaBackend.Load(LlamaBackendPreference.Auto);

        Assert.True(NativeLibraryConfig.LLama.LibraryHasLoaded);
        Assert.Contains(info.Name, new[] { "Vulkan", "Metal", "CPU" });
        Assert.Same(info, LlamaBackend.Info);
        Assert.True(NativeApi.llama_max_devices() > 0);
        Console.WriteLine($"llama.cpp backend: {info}");
    }
}
