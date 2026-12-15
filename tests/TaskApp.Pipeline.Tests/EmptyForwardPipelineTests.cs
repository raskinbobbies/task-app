using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

/// <summary>An empty forward (docs/EXTRACTION.md, "Empty forwards") goes to the model and its ask to triage.</summary>
public sealed class EmptyForwardPipelineTests
{
    private static readonly string Body = EmptyForward.Note(new DateTime(2025, 12, 9, 9, 0, 0)) + "\n\nCould you send the deck?";

    [Fact]
    public async Task An_empty_forward_is_read_and_its_ask_waits_in_triage()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("f1", Fx.Start.AddMinutes(-1), subject: "FW: Quarterly deck", body: Body));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();

        Assert.Equal(["f1"], rig.Extractor.Calls);
        var t = Assert.Single(rig.Tasks.TriageQueue());
        Assert.Equal(("Sam Rivers", TaskState.New), (t.Requester, t.State));
        Assert.Empty(rig.Pipeline.Failed);
    }

    [Fact]
    public async Task The_owner_s_own_empty_forward_is_withheld_as_before()
    {
        await using var rig = new Rig();
        rig.Tasks.Options = rig.Tasks.Options with { OwnerAddresses = ["sam@example.test"] };
        rig.Mail.Messages.Add(Fx.Msg("f1", Fx.Start.AddMinutes(-1), subject: "FW: Quarterly deck", body: Body));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();

        Assert.Equal(InboxState.Withheld, Assert.Single(rig.Pipeline.Failed).State);
        Assert.Empty(rig.Extractor.Calls);
    }
}
