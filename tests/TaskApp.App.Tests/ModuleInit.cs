using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;

namespace TaskApp.App.Tests;

internal static class ModuleInit
{
    /// <summary>The pack://application URIs (the window icon, <c>/Task;component/...</c> dictionaries) resolve against
    /// <c>Application.ResourceAssembly</c>, which must be Task.dll, not the test host. The public setter can't do it:
    /// touching <c>Application</c> runs its static constructor, which reads <c>ResourceAssembly</c> and so fixes it to the
    /// entry assembly (the test host) first, and the setter then throws. So (test code only) the private field is set
    /// directly. <c>ResourceLoadTests.Pack_uris_resolve_against_the_app_assembly</c> fails if this stops working.</summary>
    [ModuleInitializer]
    internal static void Init()
    {
        var assembly = typeof(App).Assembly;
        try { Application.ResourceAssembly = assembly; return; }
        catch (InvalidOperationException) { /* already fixed to the test host */ }
        var field = typeof(Application).GetField("_resourceAssembly", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("Application._resourceAssembly is gone; WPF changed.");
        field.SetValue(null, assembly);
    }
}
