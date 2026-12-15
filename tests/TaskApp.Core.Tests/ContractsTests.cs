using TaskApp.Core;

namespace TaskApp.Core.Tests;

public class ContractsTests
{
    [Fact]
    public void ExtractedAsk_is_a_value()
    {
        var a = new ExtractedAsk("m1", true, "Send the deck", "Sam", null, Effort.Quick, 0.9);
        Assert.Equal(a, a with { });
    }

    [Fact]
    public void AskedOf_defaults_to_null()
    {
        var a = new ExtractedAsk("m1", true, "Send the deck", "Sam", null, Effort.Quick, 0.9);
        Assert.Null(a.AskedOf);
        Assert.NotEqual(a, a with { AskedOf = "Priya" });
    }

    [Fact]
    public void Stored_values_of_SourceKind_do_not_move()
    {
        // task.db and pipeline.db store the int, so new kinds are appended last.
        Assert.Equal(
            [0, 1, 2, 3, 4, 5],
            new[]
            {
                SourceKind.Email, SourceKind.TeamsDigest, SourceKind.Meeting, SourceKind.ManualCapture,
                SourceKind.Voice, SourceKind.ScreenCapture,
            }.Select(k => (int)k));
        Assert.Equal(6, (int)SourceKind.Sent);
        Assert.Equal(7, (int)SourceKind.Copilot);
        Assert.Equal(8, Enum.GetValues<SourceKind>().Length);
    }
}
