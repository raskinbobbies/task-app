using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

public class SourceLabelTests
{
    [Theory]
    [InlineData(SourceKind.Email, "Outlook")]
    [InlineData(SourceKind.Sent, "Outlook")]
    [InlineData(SourceKind.TeamsDigest, "Teams")]
    [InlineData(SourceKind.Meeting, "Meeting")]
    [InlineData(SourceKind.ManualCapture, "Note")]
    [InlineData(SourceKind.Voice, "Voice")]
    [InlineData(SourceKind.ScreenCapture, "Screen")]
    [InlineData(SourceKind.Copilot, "Copilot")]
    public void Each_source_has_a_plain_label(SourceKind kind, string label) => Assert.Equal(label, TaskText.SourceLabel(kind));

    [Fact]
    public void Every_source_kind_has_a_non_empty_label() =>
        Assert.All(Enum.GetValues<SourceKind>(), k => Assert.NotEmpty(TaskText.SourceLabel(k)));

    [Theory]
    [InlineData("Outlook", "Due today · Sam Patel", "Outlook · Due today · Sam Patel")]
    [InlineData("Teams", "Priya", "Teams · Priya")]
    [InlineData("Teams", "", "Teams")]
    [InlineData("Teams", "Teams · Priya", "Teams · Priya")]
    [InlineData(null, "Due today", "Due today")]
    public void The_meta_line_starts_with_the_source_once(string? label, string meta, string expected) =>
        Assert.Equal(expected, TaskText.WithSource(label, meta));

    [Fact]
    public void A_row_reads_source_first_and_keeps_its_explanation()
    {
        var row = new TaskRow(Guid.NewGuid(), "Send the deck", "Due today · Sam Patel") { SourceLabel = "Outlook" };
        Assert.Equal("Outlook · Due today · Sam Patel", row.Meta);
        Assert.Equal("Due today · Sam Patel", row.Explanation);
    }
}