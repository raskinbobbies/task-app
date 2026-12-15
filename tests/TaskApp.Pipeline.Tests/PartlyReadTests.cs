using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

/// <summary>A Teams digest the model read only in part (audit M4): its asks count, and the owner is told the rest wasn't read.</summary>
public sealed class PartlyReadTests
{
    private const string Note = "chat 2 of 3: timed out after 60 s";

    private static SourceMessage Digest() =>
        Fx.Msg("dig", Fx.Start.AddMinutes(-5), "You have missed activity", SourceKind.TeamsDigest, from: "Microsoft Teams");

    /// <summary>What the extractor returns for a digest: one ask per chat that had one, and the note on unread chats.</summary>
    private static Func<SourceMessage, CancellationToken, Task<ExtractionResult>> Read(string? note, params int[] chats) =>
        (m, _) => Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.Completed,
            chats.Select(c => new ExtractedAsk($"{m.SourceId}#{c}", true, $"Ask of chat {c}", "Sam Rivers", null, Effort.Quick, 0.9)).ToList(), note));

    private static async Task<Rig> ReadOnceAsync(string? note, bool flagged, params int[] chats)
    {
        var rig = new Rig();
        rig.Mail.Messages.Add(Digest());
        if (flagged) rig.Flagged.Add("dig");
        rig.Extractor.Handler = Read(note, chats);
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        return rig;
    }

    private static async Task TryAgainAsync(Rig rig)
    {
        Assert.Equal(1, rig.Pipeline.RetryFailed());
        Assert.Equal(1, await rig.Pipeline.PollAsync("mail"));
        await rig.DrainAsync();
    }

    private static IReadOnlyList<TaskItem> Tasks(Rig rig) => rig.TaskStore.All(TaskDirection.Owed);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_partly_read_digest_is_listed_logged_and_its_asks_are_tasks(bool flagged)
    {
        await using var rig = await ReadOnceAsync(Note, flagged, 1);

        Assert.Equal("Ask of chat 1", Assert.Single(Tasks(rig)).Summary);
        var listed = Assert.Single(rig.Pipeline.Status.Skipped!);
        Assert.Equal(($"Partly read: {Note}", true, true), (listed.Detail, listed.CanRetry, listed.PartlyRead));
        Assert.Null(rig.Inbox.Get("dig")!.Message); // the body is purged as ever
        Assert.Contains($"ingest: teams partly read: {Note}", rig.Infos);
        Assert.Equal(0, await rig.Pipeline.PollAsync("mail")); // not read again by itself
    }

    [Fact]
    public async Task A_digest_with_no_asks_in_the_chats_read_is_listed_too()
    {
        await using var rig = await ReadOnceAsync(Note, flagged: false);
        Assert.Empty(Tasks(rig));
        Assert.Equal(1, rig.Pipeline.Status.FailedCount);
    }

    [Fact]
    public async Task A_digest_read_whole_is_not_listed()
    {
        await using var rig = await ReadOnceAsync(null, flagged: false, 1);
        Assert.Equal(InboxState.Extracted, rig.Inbox.Get("dig")!.State);
        Assert.Equal(0, rig.Pipeline.Status.FailedCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Trying_again_adds_only_the_asks_of_the_chats_not_read_before(bool flagged)
    {
        await using var rig = await ReadOnceAsync(Note, flagged, 1, 3);
        var done = Tasks(rig).Single(t => t.Summary == "Ask of chat 1");
        rig.Tasks.Done(done.Id);

        rig.Extractor.Handler = Read(Note, 1, 3);
        await TryAgainAsync(rig); // partly again: still listed, nothing twice
        Assert.Equal(1, rig.Pipeline.Status.FailedCount);
        Assert.Equal(2, Tasks(rig).Count);

        rig.Extractor.Handler = Read(null, 1, 2, 3);
        await TryAgainAsync(rig);
        Assert.Equal(["Ask of chat 1", "Ask of chat 2", "Ask of chat 3"], Tasks(rig).Select(t => t.Summary).Order());
        Assert.Equal(TaskState.Done, rig.TaskStore.Get(done.Id)!.State); // the same flag doesn't reopen it
        Assert.Equal(0, rig.Pipeline.Status.FailedCount);
    }

    [Theory]
    [InlineData(ExtractionStatus.Completed)] // the chat with the ask is the one not read this time
    [InlineData(ExtractionStatus.Failed)]
    public async Task Trying_a_flagged_digest_again_adds_no_task_from_the_subject_when_it_has_one(ExtractionStatus status)
    {
        await using var rig = await ReadOnceAsync(Note, flagged: true, 1);
        rig.Extractor.Handler = (m, _) => Task.FromResult(new ExtractionResult(m.SourceId, status, [], "chat 1 of 3: timed out after 60 s"));
        await TryAgainAsync(rig);
        Assert.Equal("Ask of chat 1", Assert.Single(Tasks(rig)).Summary);
        Assert.Equal(1, rig.Pipeline.Status.FailedCount); // still not read: still listed
    }

    [Fact]
    public async Task A_new_flag_on_a_partly_read_digest_reads_it_again_and_reopens_its_done_task()
    {
        await using var rig = await ReadOnceAsync(Note, flagged: false, 1);
        var done = Assert.Single(Tasks(rig));
        rig.Tasks.Done(done.Id);

        rig.Flagged.Add("dig");
        Assert.Equal(1, await rig.Pipeline.PollAsync("mail"));
        await rig.DrainAsync();
        Assert.True(rig.TaskStore.Get(done.Id)!.IsOpen);
        Assert.Single(Tasks(rig));
    }
}
