namespace TaskApp.App.Tests;

/// <summary>Task is always wide (owner decision 2026-12-16): a test of the narrow layout below 900 units, or of crossing
/// the breakpoint, has nothing left to test. Skipped rather than deleted so the always-wide change stays small; the
/// follow-up that deletes the narrow XAML deletes these tests with it.</summary>
internal static class NarrowGone
{
    public const string Reason = "Always wide (2026-12-16): no narrow layout or breakpoint left; deleted with the narrow XAML.";
}
