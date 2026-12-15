using System.Runtime.CompilerServices;
using TaskApp.Extraction;

namespace TaskApp.Speech.Tests;

/// <summary>The model tier (WINDOWS-TEST-PLAN T6) names the two model files in plain text, in
/// <c>tools\test-windows.ps1</c> and <c>tests\TaskApp.UiTests\ModelFiles.cs</c>, which can't reference the app. This fails when
/// either drifts from <see cref="ModelCatalog.Default"/> and <see cref="SpeechModelCatalog.Default"/> (a catalog bump): change all three.</summary>
public class ModelPinTests
{
    private static string Root([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    private static string Script => File.ReadAllText(Path.Combine(Root(), "tools", "test-windows.ps1"));

    private static string ModelFiles => File.ReadAllText(Path.Combine(Root(), "tests", "TaskApp.UiTests", "ModelFiles.cs"));

    public static TheoryData<string> Specs => new() { "extraction", "speech" };

    private static ModelSpec Spec(string which) => which == "extraction" ? ModelCatalog.Default : SpeechModelCatalog.Default;

    [Theory]
    [MemberData(nameof(Specs))]
    public void The_test_script_pins_the_catalog_file(string which)
    {
        var spec = Spec(which);
        var installed = Path.GetFileName(ModelInstaller.PathFor(spec, "x"));

        Assert.Contains($"'{spec.FileName}'", Script);
        Assert.Contains($"'{installed}'", Script);
        Assert.Contains($"Size = {spec.SizeBytes}", Script);
        Assert.Contains($"Sha = '{spec.Sha256}'", Script);
        Assert.Contains($"Url = '{spec.Url}'", Script);
    }

    [Theory]
    [MemberData(nameof(Specs))]
    public void The_UI_model_tests_install_the_file_under_the_name_the_app_looks_for(string which) =>
        Assert.Contains($"\"{Path.GetFileName(ModelInstaller.PathFor(Spec(which), "x"))}\"", ModelFiles);
}
