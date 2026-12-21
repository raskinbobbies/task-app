using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

public sealed class CheckedEmailTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task First_run_survives_a_failed_or_partial_poll(bool throws)
    {
        await using var rig = new Rig();
        rig.Mail.Throw = throws ? new InvalidOperationException() : null;
        rig.MailComplete = throws;
        await rig.Pipeline.PollAsync("mail");
        rig.Mail.Throw = null;
        rig.MailComplete = true;
        rig.Mail.Messages.Add(Fx.Msg("retry", Fx.Start, "newsletter"));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        Assert.True(Assert.Single(rig.Tasks.ListCheckedEmails()).IsFirstRun);
    }

    [Fact]
    public async Task Records_only_received_mail_and_keeps_the_original_poll_flag()
    {
        await using var rig = new Rig();
        rig.Tasks.Options = rig.Tasks.Options with { TrackWaiting = true, OwnerAddresses = ["me@example.test"] };
        rig.Extractor.Handler = (m, _) => Task.FromResult(Fx.Completed(m, 0));
        rig.Mail.Messages.Add(Fx.Msg("filtered", Fx.Start, "newsletter"));
        rig.Mail.Messages.Add(Fx.Msg("digest", Fx.Start, "newsletter", SourceKind.TeamsDigest));
        var sent = Fx.Msg("sent", Fx.Start, kind: SourceKind.Sent);
        Assert.NotNull(rig.Tasks.SentSkip(sent, false));
        rig.Mail.Messages.Add(sent);
        await rig.Pipeline.PollAsync("mail");
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Mail.Messages.Add(Fx.Msg("later", rig.Clock.GetUtcNow()));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();

        var rows = rig.Tasks.ListCheckedEmails();
        Assert.Equal(["later", "filtered"], rows.Select(r => r.MailId));
        Assert.Equal(CheckedEmailKind.NoTask, rows[0].Kind);
        Assert.False(rows[0].IsFirstRun);
        Assert.Equal(CheckedEmailKind.Filtered, rows[1].Kind);
        Assert.True(rows[1].IsFirstRun);
        Assert.Equal("sam@example.test", rows[1].SenderAddress);
    }
}
