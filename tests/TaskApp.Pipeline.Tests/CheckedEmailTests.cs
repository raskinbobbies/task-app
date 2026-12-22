using System.Text.Json;
using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

public sealed class CheckedEmailTests
{
    [Fact]
    public void Legacy_message_json_does_not_imply_already_read()
    {
        var json = JsonSerializer.SerializeToNode(Fx.Msg("legacy", Fx.Start))!.AsObject();
        Assert.True(json.Remove(nameof(SourceMessage.AlreadyRead)));
        Assert.False(json.Deserialize<SourceMessage>()!.AlreadyRead);
    }

    [Fact]
    public async Task Already_read_mail_still_produces_tasks_but_no_checked_rows()
    {
        await using var rig = new Rig();
        rig.Extractor.Handler = (m, _) => Task.FromResult(Fx.Completed(m, m.SourceId == "ask" ? 1 : 0));
        rig.Mail.Messages.Add(Fx.Msg("ask", Fx.Start) with { AlreadyRead = true });
        rig.Mail.Messages.Add(Fx.Msg("no-task", Fx.Start) with { AlreadyRead = true });
        rig.Mail.Messages.Add(Fx.Msg("filtered", Fx.Start, "newsletter") with { AlreadyRead = true });

        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();

        Assert.Equal(["ask", "no-task"], rig.Extractor.Calls.Order());
        Assert.Single(rig.TaskStore.All(TaskDirection.Owed));
        Assert.Equal(InboxState.FilteredOut, rig.Inbox.Get("filtered")!.State);
        Assert.False(rig.Tasks.HasAnyCheckedEmails());
        Assert.Equal(0, rig.Pipeline.CheckedEmailVersion);
    }

    [Fact]
    public async Task Read_back_does_not_restore_finished_mail_now_read_in_Outlook()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Finish(rig, "checked", InboxState.Extracted) with { AlreadyRead = true });
        rig.Mail.Messages.Add(Finish(rig, "filtered", InboxState.FilteredOut) with { AlreadyRead = true });

        await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7));

        Assert.False(rig.Tasks.HasAnyCheckedEmails());
        Assert.Equal(0, rig.Pipeline.CheckedEmailVersion);
    }

    private static SourceMessage Finish(Rig rig, string id, InboxState state, int days = 5,
        SourceKind kind = SourceKind.Email, string? detail = null)
    {
        var m = Fx.Msg(id, Fx.Start.AddDays(-days), kind: kind);
        Assert.True(rig.Inbox.Enqueue(m, "mail", false, Fx.Start));
        Assert.True(rig.Inbox.Finish(id, state, detail, 1, Fx.Start, false));
        return m;
    }

    [Fact]
    public async Task Startup_restores_only_recent_received_mail_without_tasks()
    {
        await using var rig = new Rig();
        Finish(rig, "checked", InboxState.Extracted);
        Finish(rig, "filtered", InboxState.FilteredOut, 7);
        Finish(rig, "expired", InboxState.Extracted, 8);
        Finish(rig, "sent", InboxState.Extracted, kind: SourceKind.Sent);
        Finish(rig, "delegate", InboxState.FilteredOut, detail: TaskService.NotOwnerReason);
        Finish(rig, "forward", InboxState.FilteredOut, detail: TaskService.NoOwnTextReason);
        Finish(rig, "failed", InboxState.Failed);
        var task = Finish(rig, "task", InboxState.Extracted);
        rig.Tasks.Ingest(task, Fx.Completed(task, 1));

        rig.Pipeline.Start();

        Assert.True(SpinWait.SpinUntil(() => rig.Pipeline.CheckedEmailVersion > 0, TimeSpan.FromSeconds(5)));
        var rows = rig.Tasks.ListCheckedEmails();
        Assert.Equal(["checked", "filtered"], rows.Select(r => r.MailId));
        Assert.Equal([CheckedEmailKind.NoTask, CheckedEmailKind.Filtered], rows.Select(r => r.Kind));
        Assert.All(rows, row =>
        {
            Assert.True(row.IsFirstRun);
            Assert.Null(row.SenderAddress);
        });
    }

    [Fact]
    public async Task Startup_fills_partial_history_once_and_preserves_read_state_and_metadata()
    {
        await using var rig = new Rig();
        Finish(rig, "legacy", InboxState.Extracted);
        Finish(rig, "recent", InboxState.Extracted, 1);
        rig.Tasks.RecordCheckedEmail("recent", "Sam", "sam@example.test", "News", Fx.Start, CheckedEmailKind.Filtered, false);
        rig.Tasks.MarkCheckedEmailsRead(["recent"]);

        rig.Pipeline.Start();

        Assert.True(SpinWait.SpinUntil(() => rig.Pipeline.CheckedEmailVersion > 0, TimeSpan.FromSeconds(5)));
        Assert.Equal("legacy", Assert.Single(rig.Tasks.ListCheckedEmails()).MailId);
        rig.Tasks.RestoreCheckedEmailsUnread(["recent"]);
        var recent = rig.Tasks.ListCheckedEmails().Single(r => r.MailId == "recent");
        Assert.False(recent.IsFirstRun);
        Assert.Equal(CheckedEmailKind.Filtered, recent.Kind);
        Assert.Equal("sam@example.test", recent.SenderAddress);
        Assert.True(rig.Tasks.CheckedBackfillComplete);
        Assert.False(rig.Tasks.BackfillCheckedEmails([recent with { MailId = "later" }]));
        Assert.Equal(2, rig.Tasks.ListCheckedEmails().Count);
    }

    [Fact]
    public async Task Startup_skips_chases_before_applying_the_cap()
    {
        await using var rig = new Rig();
        for (var i = 0; i < TaskStore.MaxCheckedEmails; i++)
            Finish(rig, $"chase{i}", InboxState.Extracted, 1, detail: i % 2 == 0 ? "Updated" : "AlreadySeen");
        Finish(rig, "legacy", InboxState.Extracted);

        rig.Pipeline.Start();

        Assert.True(SpinWait.SpinUntil(() => rig.Tasks.CheckedBackfillComplete, TimeSpan.FromSeconds(5)));
        Assert.Equal("legacy", Assert.Single(rig.Tasks.ListCheckedEmails()).MailId);
    }

    [Fact]
    public async Task Read_back_excludes_task_outcomes_and_disabled_sources_without_refreshing()
    {
        await using var rig = new Rig();
        foreach (var detail in new[] { "Created", "Updated", "Reopened", "AlreadySeen" })
            rig.Mail.Messages.Add(Finish(rig, detail, InboxState.Extracted, detail: $"No asks, {detail}"));
        rig.Mail.Messages.Add(Finish(rig, "disabled", InboxState.FilteredOut, detail: IngestPipeline.NotExtracted));
        var task = Finish(rig, "task", InboxState.Extracted);
        rig.Tasks.Ingest(task, Fx.Completed(task, 1));
        rig.Mail.Messages.Add(task);

        await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7));

        Assert.False(rig.Tasks.HasAnyCheckedEmails());
        Assert.Equal(0, rig.Pipeline.CheckedEmailVersion);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_back_promotes_existing_pending_or_withheld_mail(bool withheld)
    {
        await using var rig = new Rig();
        rig.Extractor.Handler = (m, _) => Task.FromResult(Fx.Completed(m, 0));
        var mail = Fx.Msg("queued", Fx.Start.AddDays(-4));
        Assert.True(rig.Inbox.Enqueue(mail, "mail", false, Fx.Start));
        if (withheld) rig.Inbox.Withhold(mail.SourceId, "Guarded", Fx.Start);
        rig.Mail.Messages.Add(mail);

        await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7));
        await rig.DrainAsync();

        Assert.True(Assert.Single(rig.Tasks.ListCheckedEmails()).IsFirstRun);
    }

    [Fact]
    public async Task Read_back_promotes_mail_during_extraction()
    {
        await using var rig = new Rig();
        var mail = Fx.Msg("in-flight", Fx.Start.AddDays(-5));
        Assert.True(rig.Inbox.Enqueue(mail, "mail", false, Fx.Start));
        rig.Mail.Messages.Add(mail);
        rig.Extractor.Handler = async (m, ct) =>
        {
            await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7), cancellationToken: ct);
            return Fx.Completed(m, 0);
        };

        await rig.Pipeline.ProcessNextAsync();

        Assert.True(Assert.Single(rig.Tasks.ListCheckedEmails()).IsFirstRun);
    }

    [Fact]
    public async Task Read_back_older_than_a_week_does_not_refresh_checked_mail()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("old", Fx.Start.AddDays(-8), "newsletter"));
        Assert.Equal(1, (await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(14))).Added);
        await rig.DrainAsync();
        Assert.Equal(0, rig.Pipeline.CheckedEmailVersion);
        Assert.False(rig.Tasks.HasAnyCheckedEmails());
    }

    [Fact]
    public async Task Read_back_gives_newly_queued_mail_the_week_window()
    {
        await using var rig = new Rig();
        rig.Extractor.Handler = (m, _) => Task.FromResult(Fx.Completed(m, 0));
        rig.Mail.Messages.Add(Fx.Msg("checked", Fx.Start.AddDays(-4)));
        rig.Mail.Messages.Add(Fx.Msg("filtered", Fx.Start.AddDays(-6), "newsletter"));

        Assert.Equal(2, (await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7))).Added);
        await rig.DrainAsync();

        var rows = rig.Tasks.ListCheckedEmails();
        Assert.Equal([CheckedEmailKind.NoTask, CheckedEmailKind.Filtered], rows.Select(r => r.Kind));
        Assert.All(rows, row => Assert.True(row.IsFirstRun));
    }

    [Fact]
    public async Task Read_back_restores_finished_mail_and_notifies_without_queueing_anything()
    {
        await using var rig = new Rig();
        rig.Tasks.Options = rig.Tasks.Options with { TrackWaiting = true, OwnerAddresses = ["me@example.test"] };
        rig.Mail.Messages.Add(Finish(rig, "checked", InboxState.Extracted));
        rig.Mail.Messages.Add(Finish(rig, "filtered", InboxState.FilteredOut, 6));
        var sent = Finish(rig, "sent", InboxState.FilteredOut, kind: SourceKind.Sent);
        Assert.NotNull(rig.Tasks.SentSkip(sent, false));
        rig.Mail.Messages.Add(sent);
        rig.Tasks.RecordCheckedEmail("checked", "Sam", null, "News", Fx.Start.AddDays(-5), CheckedEmailKind.NoTask, false);
        Assert.Empty(rig.Tasks.ListCheckedEmails());
        var notified = false;
        rig.Pipeline.Changed += (_, _) => notified = rig.Pipeline.CheckedEmailVersion > 0;

        Assert.Equal(0, (await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7))).Added);

        Assert.True(notified);
        Assert.Empty(rig.Extractor.Calls);
        var rows = rig.Tasks.ListCheckedEmails();
        Assert.Equal(["checked", "filtered"], rows.Select(r => r.MailId));
        Assert.Equal([CheckedEmailKind.NoTask, CheckedEmailKind.Filtered], rows.Select(r => r.Kind));
        Assert.All(rows, row =>
        {
            Assert.True(row.IsFirstRun);
            Assert.Equal("sam@example.test", row.SenderAddress);
        });
    }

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
