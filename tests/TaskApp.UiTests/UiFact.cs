// These tests share one desktop, one mouse and Task's one-per-session mutex.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace TaskApp.UiTests;

/// <summary>A fact that is skipped unless <c>TASK_UI_EXE</c> names a published Task.exe, so a plain
/// <c>dotnet test TaskApp.sln</c> passes without one.</summary>
public sealed class UiFactAttribute : FactAttribute
{
    public const string ExeVariable = "TASK_UI_EXE";

    /// <summary>Starts the skip reason when there is no build. tools\test-windows.ps1 matches it: a UI test skipped with
    /// it proved nothing, while one skipped on purpose ([UiFact(Skip = "...")]) is only counted. Keep the two in step.</summary>
    public const string NoBuildMarker = "[ui-exe-missing]";

    public UiFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ExeVariable)))
            Skip = $"{NoBuildMarker} {ExeVariable} is not set (tools\\test-windows.ps1 sets it)";
    }
}
