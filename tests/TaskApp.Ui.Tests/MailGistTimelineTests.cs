using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

/// <summary>The sender and cached model gist on the "Created from mail" timeline line.</summary>
public sealed class MailGistTimelineTests : IDisposable
{
    private static readonly string LongBody = new('a', MailPreviewViewModel.MinSummaryBodyChars + 40);
    private readonly Harness _h = new();
    private readonly FakeMailPreview _preview = new();
    public void Dispose() => _h.Dispose();

    private static TaskItem Item(SourceKind kind = SourceKind.Email, string? requester = null, string? gist = null) => new()
    {
        Id = Guid.NewGuid(), Summary = "Send the deck", SourceKind = kind, SourceIds = ["m1"], Requester = requester,
        MailGist = gist, CreatedAt = Harness.Wed10am, AskedAt = Harness.Wed10am, LastTouchedAt = Harness.Wed10am,
    };

    private static TaskEvent Created() => new()
    {
        Seq = 1, TaskId = Guid.Empty, At = Harness.Wed10am, Kind = TaskEventKind.Created, Cause = TaskEventCause.Mail,
    };

    private TimelineLine Line(TaskItem task) => TaskTimeline.Build(task, [Created()], _h.Clock, false).Single();

    [Fact]
    public void Created_from_mail_names_the_sender_and_shows_the_gist_below()
    {
        var line = Line(Item(requester: " Jordan Lee ", gist: "Jordan needs the Q3 deck by Friday."));

        Assert.Equal("Created from mail · Jordan Lee", line.Text);
        Assert.Equal("Jordan needs the Q3 deck by Friday.", line.Detail);
        Assert.True(line.HasDetail);
        Assert.True(line.IsCreatedFromMail);
    }

    [Fact]
    public void Without_a_sender_or_gist_the_line_is_plain()
    {
        var line = Line(Item(requester: "  "));

        Assert.Equal("Created from mail", line.Text);
        Assert.Null(line.Detail);
        Assert.False(line.HasDetail);
    }

    [Fact]
    public void Only_a_mail_task_shows_a_sender_or_gist()
    {
        var line = Line(Item(SourceKind.TeamsDigest, requester: "Jordan Lee", gist: "A gist."));

        Assert.Equal("Created from Teams", line.Text);
        Assert.False(line.HasDetail);
    }

    [Fact]
    public async Task A_fresh_summary_of_the_original_mail_is_handed_on_a_later_mail_is_not()
    {
        var got = new List<(Guid, string)>();
        _preview.Answers["MAIL1"] = new MailPreview("Jordan Lee", Harness.Wed10am, [LongBody]);
        using var vm = new MailPreviewViewModel("test", _h.Clock, (id, s) => got.Add((id, s)));
        vm.UsePreview(_preview);
        vm.UseSummarizer(new Summarizer("  Approve the vendor quote. "));

        var first = Guid.NewGuid();
        vm.Load(first, "MAIL1", isLatest: false);
        await Patience.UntilAsync(() => vm.HasSummary);
        Assert.Equal([(first, "Approve the vendor quote.")], got);

        _preview.Answers["MAIL2"] = new MailPreview("Jordan Lee", Harness.Wed10am, [LongBody + "b"]);
        vm.Load(Guid.NewGuid(), "MAIL2", isLatest: true);
        await Patience.UntilAsync(() => vm.HasSummary);
        Assert.Single(got);
    }

    [Fact]
    public async Task Detail_keeps_the_gist_and_shows_it_under_Created_from_mail_at_once()
    {
        var task = _h.Add("Send the deck", sourceId: "AAA1");
        _preview.Answers["AAA1"] = new MailPreview("Sam Rivers", Harness.Wed10am, [LongBody]);
        var vm = new TaskDetailViewModel(_h.Core, _h.Clock);
        vm.UsePreview(_preview);
        vm.UseSummarizer(new Summarizer("Sam needs the deck\nbefore the board meeting."));

        await vm.OpenAsync(task.Id);
        Assert.Equal(["Created from mail · Sam Rivers"], vm.Lines.Select(l => l.Text));

        await Patience.UntilAsync(() => vm.Lines.Single().HasDetail);
        Assert.Equal("Sam needs the deck before the board meeting.", vm.Lines.Single().Detail);
        await Patience.UntilAsync(() => _h.Store.Get(task.Id)!.MailGist is not null);
        var stored = _h.Store.Get(task.Id)!;
        Assert.Equal("Sam needs the deck before the board meeting.", stored.MailGist);
        Assert.Equal(task.LastTouchedAt, stored.LastTouchedAt);
    }

    private sealed class Summarizer(string answer) : IMailSummarizer
    {
        public Task<string?> SummarizeAsync(string subject, string sender, string body, CancellationToken ct, bool loadModelIfNeeded = false) =>
            Task.FromResult<string?>(answer);
    }
}
