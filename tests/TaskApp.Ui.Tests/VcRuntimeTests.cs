using TaskApp.Ui;

namespace TaskApp.Ui.Tests;

public class VcRuntimeTests
{
    private static bool Present(string _) => true;
    private static bool Absent(string library) => library != "VCOMP140.dll";

    [Fact]
    public void An_error_naming_a_runtime_dll_means_missing() =>
        Assert.True(VcRuntime.IsMissing(new InvalidOperationException("load failed",
            new DllNotFoundException("The Microsoft Visual C++ runtime (MSVCP140.dll) is missing.")), Present));

    [Fact]
    public void A_native_load_failure_means_missing_only_when_a_runtime_dll_cannot_load()
    {
        var dll = new TypeInitializationException("LLama.Native.NativeApi", new DllNotFoundException("Unable to load DLL 'llama'"));
        var llama = new InvalidOperationException("The native library cannot be correctly loaded.");
        Assert.True(VcRuntime.IsMissing(dll, Absent));
        Assert.True(VcRuntime.IsMissing(llama, Absent));
        Assert.False(VcRuntime.IsMissing(dll, Present));
        Assert.False(VcRuntime.IsMissing(llama, Present));
    }

    [Fact]
    public void Other_errors_are_not_blamed_on_the_runtime() =>
        Assert.False(VcRuntime.IsMissing(new InvalidOperationException("bad weights"), Absent));
}
