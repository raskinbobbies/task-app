using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

/// <summary>The live mail preview on Now and the task page (All tasks and Waiting on). Fictional data only.</summary>
public class MailPreviewEverywhereTests : IDisposable
{
    private readonly Harness _h = new(new CoreOptions { TrackWaiting = true });
    private readonly FakeMailPreview _preview = new();
    public void Dispose() => _h.Dispose();

    private static MailPreview Mail(string from, params string[] lines) => new(from, Harness.Wed10am.AddHours(-3), lines);
    private static Task Until(Func<bool> condition) => Patience.UntilAsync(condition);

    private TaskItem Asked(string summary, string sentId)
    {
        var asked = Harness.Wed10am.AddDays(-4);
        var t = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = summary, Requester = "Pat Lee", SourceKind = SourceKind.Sent, SourceIds = [$"{sentId}#to-ab12"],
            Direction = TaskDirection.Waiting, State = TaskState.Active, CreatedAt = asked, AskedAt = asked, LastTouchedAt = asked,
            ChaseAt = Harness.Wed10am.AddDays(1),
        };
        _h.Store.Save(t);
        return t;
    }

    private TaskDetailViewModel Detail()
    {
        var vm = new TaskDetailViewModel(_h.Core, _h.Clock);
        vm.UsePreview(_preview);
        return vm;
    }

    [Fact]
    public void PreviewIdOf_is_the_owed_mail_or_the_sent_ask()
    {
        var owed = _h.Add("Approve the invoice", sourceId: "AAA1#2");
        var asked = Asked("Confirm the catering numbers", "SENT1");
        var capture = _h.Add("A call to make", kind: SourceKind.ManualCapture);

        Assert.Equal("AAA1", TaskMail.PreviewIdOf(owed));
        Assert.Equal("SENT1", TaskMail.PreviewIdOf(asked));
        Assert.Null(TaskMail.PreviewIdOf(capture));
    }

    [Fact]
    public async Task Now_shows_the_top_task_mail_and_clears_it_when_the_card_changes()
    {
        _h.Add("First", due: Harness.Wed10am.AddHours(2), sourceId: "AAA1");
        _h.Add("Second", daysAgo: 1, sourceId: "BBB2");
        _preview.Answers["AAA1"] = Mail("Jordan Lee", "Please approve by Friday.");
        _preview.Gates["BBB2"] = new TaskCompletionSource<MailPreview?>(); // the next card's read never answers
        var vm = new NowViewModel(_h.Core, _h.Clock);
        vm.UsePreview(_preview);

        await vm.RefreshAsync();
        await Until(() => vm.Preview.HasPreview);
        Assert.Equal("First", vm.Summary);
        Assert.StartsWith("Jordan Lee · ", vm.Preview.PreviewHeader);
        Assert.Equal("Please approve by Friday.", vm.Preview.PreviewText);
        Assert.True(vm.Preview.IsShown);

        await vm.DoneCommand.ExecuteAsync();
        await vm.RefreshAsync();

        Assert.Equal("Second", vm.Summary);
        Assert.False(vm.Preview.HasPreview);
        Assert.Equal("", vm.Preview.PreviewText);
        await Until(() => { lock (_preview.Asked) return _preview.Asked.Contains("BBB2"); });
        Assert.Contains("BBB2", _preview.Asked);
    }

    [Fact]
    public async Task Now_drops_the_preview_while_focusing_and_reads_it_again_after()
    {
        _h.Add("Only", sourceId: "AAA1");
        _preview.Answers["AAA1"] = Mail("Jordan Lee", "Text");
        var vm = new NowViewModel(_h.Core, _h.Clock);
        vm.UsePreview(_preview);
        await vm.RefreshAsync();
        await Until(() => vm.Preview.HasPreview);

        await vm.StartFocusCommand.ExecuteAsync();

        Assert.True(vm.IsRunning);
        Assert.False(vm.Preview.IsShown);
        Assert.Equal("", vm.Preview.PreviewText);

        await vm.StopFocusCommand.ExecuteAsync();
        await Until(() => vm.Preview.HasPreview);
        Assert.Equal(2, _preview.Asked.Count(id => id == "AAA1")); // nothing was kept while focusing
    }

    [Fact]
    public async Task The_task_page_shows_an_owed_task_mail()
    {
        var t = _h.Add("Approve the invoice", sourceId: "AAA1");
        _preview.Answers["AAA1"] = Mail("Jordan Lee", "Please approve by Friday.", "Thanks");
        var vm = Detail();

        await vm.OpenAsync(t.Id);
        await Until(() => vm.Preview.HasPreview);

        Assert.StartsWith("Jordan Lee · ", vm.Preview.PreviewHeader);
        Assert.Equal("Please approve by Friday.\nThanks", vm.Preview.PreviewText);
    }

    [Fact]
    public async Task The_task_page_shows_the_sent_ask_of_a_waiting_task_and_the_quiet_line_on_a_miss()
    {
        var asked = Asked("Confirm the catering numbers", "SENT1");
        var missed = Asked("Send the slides", "SENT2");
        _preview.Answers["SENT1"] = Mail("Me", "Could you confirm the numbers by Thursday?");
        var vm = Detail();

        await vm.OpenAsync(asked.Id);
        await Until(() => vm.Preview.HasPreview);
        Assert.Equal("Could you confirm the numbers by Thursday?", vm.Preview.PreviewText);
        Assert.Equal(["SENT1"], _preview.Asked);

        await vm.OpenAsync(missed.Id);
        await Until(() => vm.Preview.HasPreviewNote);
        Assert.False(vm.Preview.HasPreview);
        Assert.Equal("Couldn't show this mail here", vm.Preview.PreviewNote);
    }

    [Fact]
    public async Task The_task_page_ignores_a_late_answer_for_the_task_it_left_and_clears_on_Clear()
    {
        var first = _h.Add("First", sourceId: "AAA1");
        var second = _h.Add("Second", sourceId: "BBB2");
        var slow = _preview.Gates["AAA1"] = new TaskCompletionSource<MailPreview?>();
        _preview.Answers["BBB2"] = Mail("Priya Nair", "About the second one");
        var vm = Detail();

        await vm.OpenAsync(first.Id);
        await Until(() => _preview.Asked.Contains("AAA1"));
        await vm.OpenAsync(second.Id);
        await Until(() => vm.Preview.HasPreview);
        slow.SetResult(Mail("Jordan Lee", "Text of the first mail"));
        await Task.Delay(100);

        Assert.Equal("Second", vm.Summary);
        Assert.Equal("About the second one", vm.Preview.PreviewText);

        vm.Clear();
        Assert.False(vm.Preview.IsShown);
        Assert.Equal("", vm.Preview.PreviewText);
    }

    [Fact]
    public async Task Refreshing_the_task_page_does_not_read_the_mail_again_and_no_previewer_shows_nothing()
    {
        var t = _h.Add("Approve the invoice", sourceId: "AAA1");
        _preview.Answers["AAA1"] = Mail("Jordan Lee", "Text");
        var vm = Detail();
        await vm.OpenAsync(t.Id);
        await Until(() => vm.Preview.HasPreview);

        await vm.RefreshAsync();
        Assert.Equal(["AAA1"], _preview.Asked);

        var none = new TaskDetailViewModel(_h.Core, _h.Clock);
        await none.OpenAsync(t.Id);
        await Task.Delay(50);
        Assert.False(none.Preview.IsShown);
        Assert.Single(_preview.Asked);
    }
}
