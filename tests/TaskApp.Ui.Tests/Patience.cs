using System.Diagnostics;

namespace TaskApp.Ui.Tests;

/// <summary>
/// Waits for tests. The limit is a hang guard, never what a test measures: a slow PC (other builds and tests running)
/// must not fail a test, only a real hang may. Wait on a real signal (a <see cref="TaskCompletionSource"/>) where the
/// code under test gives one; use <see cref="UntilAsync"/> only where the only signal is state that changes.
/// </summary>
internal static class Patience
{
    public static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    /// <summary>Polls until <paramref name="condition"/> holds; fails only after <see cref="HangGuard"/>.</summary>
    public static async Task UntilAsync(Func<bool> condition, string what = "the condition")
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < HangGuard, $"Still waiting for {what} after {HangGuard.TotalSeconds:0} s: it hangs.");
            await Task.Delay(5);
        }
    }
}
