using System.Text;
using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

public sealed class PurgeTests
{
    [Fact]
    public async Task Bodies_and_recipients_exist_on_disk_only_while_pending_or_retrying()
    {
        var dir = Directory.CreateTempSubdirectory("taskapp-purge-");
        var path = Path.Combine(dir.FullName, "pipeline.db");
        try
        {
            await using (var rig = new Rig(new PipelineOptions { MaxAttempts = 2 }, inboxPath: path))
            {
                rig.Mail.Messages.Add(Fx.Msg("ok", Fx.Start.AddMinutes(-5), body: "BODY-EXTRACTED", to: "to-extracted@example.test"));
                rig.Mail.Messages.Add(Fx.Msg("news", Fx.Start.AddMinutes(-4), "Weekly newsletter", body: "BODY-FILTERED", to: "to-filtered@example.test"));
                rig.Mail.Messages.Add(Fx.Msg("bad", Fx.Start.AddMinutes(-3), body: "BODY-FAILED", to: "to-failed@example.test"));
                rig.Mail.Messages.Add(Fx.Msg("capped", Fx.Start.AddMinutes(-2), body: "BODY-CAPPED", to: "to-capped@example.test"));
                rig.Mail.Messages.Add(Fx.Msg("later", Fx.Start.AddMinutes(-1), body: "BODY-RETRYING", to: "to-retrying@example.test"));
                rig.Extractor.Handler = (m, _) => Task.FromResult(m.SourceId switch
                {
                    "bad" => new ExtractionResult(m.SourceId, ExtractionStatus.Failed, [], "unreadable"),
                    "capped" => throw new InvalidOperationException("bug"),
                    "later" => new ExtractionResult(m.SourceId, ExtractionStatus.RetryLater, []),
                    _ => Fx.Completed(m, 1),
                });
                await rig.Pipeline.PollAsync("mail");
                await rig.DrainAsync(); // "capped" threw once; "later" is RetryLater and holds the queue
                rig.Clock.Advance(TimeSpan.FromMinutes(1));
                await rig.Pipeline.ProcessNextAsync(); // "capped" hits the cap -> Failed

                foreach (var id in new[] { "ok", "news", "bad", "capped" })
                {
                    var e = rig.Inbox.Get(id)!;
                    Assert.True(e.State is InboxState.Extracted or InboxState.FilteredOut or InboxState.Failed, id);
                    Assert.Null(e.Message);
                    Assert.Equal("Sam Rivers", e.From); // metadata kept
                }
                Assert.Equal(InboxState.RetryLater, rig.Inbox.Get("later")!.State);
                Assert.Equal("BODY-RETRYING", rig.Inbox.Get("later")!.Message!.Body);

                // While still open: neither the database nor its write-ahead log holds a purged body.
                var live = ReadShared(path) + ReadShared(path + "-wal");
                Assert.DoesNotContain("BODY-CAPPED", live);
                Assert.DoesNotContain("to-extracted@", live);
            }

            var file = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path));
            foreach (var gone in new[] { "BODY-EXTRACTED", "BODY-FILTERED", "BODY-FAILED", "BODY-CAPPED",
                         "to-extracted@", "to-filtered@", "to-failed@", "to-capped@" })
                Assert.DoesNotContain(gone, file);
            Assert.Contains("BODY-RETRYING", file); // proves the scan can see a body that is still needed
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private static string ReadShared(string path)
    {
        if (!File.Exists(path)) return "";
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        f.CopyTo(ms);
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}

public sealed class SentKindTests
{
    [Fact]
    public void Inbox_keeps_the_sent_kind_in_the_row_and_the_stored_message()
    {
        using var inbox = InboxStore.InMemory();
        var m = Fx.Msg("sent-1", Fx.Start, kind: SourceKind.Sent);
        Assert.True(inbox.Enqueue(m, "sent", flagged: null, Fx.Start));
        var entry = inbox.Get("sent-1")!;
        Assert.Equal(SourceKind.Sent, entry.Kind);
        Assert.Equal(SourceKind.Sent, entry.Message!.Kind);
    }
}

public sealed class DegradedSourceTests
{
    [Fact]
    public async Task Guarded_mail_with_no_body_is_listed_as_unreadable_without_calling_the_model()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("g1", Fx.Start.AddMinutes(-1), from: "Unknown sender", body: ""));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();

        var e = Assert.Single(rig.Pipeline.Failed);
        Assert.Equal("Unknown sender", e.From);
        Assert.Equal(InboxState.Withheld, e.State);
        Assert.Contains("body couldn't be read", e.Detail);
        Assert.Equal((0, 1), (rig.Pipeline.Status.FailedCount, rig.Pipeline.Status.WithheldCount));
        Assert.Empty(rig.Extractor.Calls);
        Assert.Empty(rig.TaskStore.All(TaskDirection.Owed));
    }

    [Fact]
    public async Task A_meeting_with_no_body_still_goes_to_the_model()
    {
        await using var rig = new Rig();
        rig.Calendar.Messages.Add(Fx.Msg("mtg", Fx.Start.AddMinutes(-1), "Budget review", SourceKind.Meeting, body: ""));
        await rig.Pipeline.PollAsync("calendar");
        await rig.DrainAsync();
        Assert.Equal(["mtg"], rig.Extractor.Calls);
    }

    [Fact]
    public async Task Null_fields_from_a_source_do_not_crash_and_messages_without_an_id_are_skipped()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("n1", Fx.Start.AddMinutes(-2)) with { From = null!, Subject = null!, Body = null!, To = null!, Cc = null! });
        rig.Mail.Messages.Add(Fx.Msg("", Fx.Start.AddMinutes(-1)));

        Assert.Equal(1, await rig.Pipeline.PollAsync("mail"));
        Assert.Equal(SourceState.Ok, rig.Pipeline.Status.Sources.Single(s => s.Name == "mail").State);
        await rig.DrainAsync();
        Assert.Equal(InboxState.Withheld, rig.Inbox.Get("n1")!.State); // no body -> unreadable for now
    }

    [Fact]
    public async Task Degraded_reads_surface_an_open_set_state_with_an_owner_message()
    {
        await using var rig = new Rig();
        var guardPrompting = new SourceState("GuardPrompting", Healthy: false);
        rig.MailReport = () => new SourceReport(guardPrompting, "Outlook is asking whether Task may read mail");
        await rig.Pipeline.PollAsync("mail");

        var mail = rig.Pipeline.Status.Sources.Single(s => s.Name == "mail");
        Assert.Equal(guardPrompting, mail.State);
        Assert.False(mail.State.Healthy);
        Assert.Equal("Outlook is asking whether Task may read mail", mail.Message);

        rig.MailReport = () => throw new InvalidOperationException("report broke");
        await rig.Pipeline.PollAsync("mail");
        mail = rig.Pipeline.Status.Sources.Single(s => s.Name == "mail");
        Assert.Equal((SourceState.Error, "report broke"), (mail.State, mail.Message));

        rig.MailReport = () => null;
        await rig.Pipeline.PollAsync("mail");
        Assert.Equal(SourceState.Ok, rig.Pipeline.Status.Sources.Single(s => s.Name == "mail").State);
    }
}

public sealed class PathTests
{
    [Theory]
    [InlineData("/users/x/OneDrive - Contoso/TaskApp/pipeline.db", true)]
    [InlineData("/users/x/OneDrive - Contoso", true)]
    [InlineData("/users/x/OneDrive - Contoso Backup/pipeline.db", false)]
    [InlineData("/users/x/AppData/Local/TaskApp/pipeline.db", false)]
    public void Detects_paths_inside_a_synced_root(string path, bool synced) =>
        Assert.Equal(synced, PipelinePaths.IsUnderSyncedFolder(path, ["/users/x/OneDrive - Contoso/"]));

    [Fact]
    public void Open_refuses_a_path_inside_the_OneDrive_folder()
    {
        var root = Directory.CreateTempSubdirectory("taskapp-onedrive-");
        var before = Environment.GetEnvironmentVariable("OneDriveCommercial");
        try
        {
            Environment.SetEnvironmentVariable("OneDriveCommercial", root.FullName);
            Assert.Throws<ArgumentException>(() => InboxStore.Open(Path.Combine(root.FullName, "TaskApp", "pipeline.db")));
            Assert.False(File.Exists(Path.Combine(root.FullName, "TaskApp", "pipeline.db")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("OneDriveCommercial", before);
            root.Delete(recursive: true);
        }
    }
}
