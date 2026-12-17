using TaskApp.Core;
using TaskApp.Ui.Rituals;

namespace TaskApp.Ui.Tests;

public sealed class FakeMailPreview : IMailPreview
{
    public List<string> Asked { get; } = [];
    public Dictionary<string, MailPreview?> Answers { get; } = [];
    public Dictionary<string, TaskCompletionSource<MailPreview?>> Gates { get; } = [];
    public bool Throws { get; set; }

    public async Task<MailPreview?> GetAsync(string entryId, CancellationToken cancellationToken)
    {
        lock (Asked) Asked.Add(entryId);
        if (Throws) throw new InvalidOperationException("Test: preview broke");
        if (Gates.TryGetValue(entryId, out var gate)) return await gate.Task;
        return Answers.GetValueOrDefault(entryId);
    }
}

public class TriagePreviewTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly FakeMailPreview _preview = new();

    private static MailPreview Mail(string from, params string[] lines) => new(from, Harness.Wed10am.AddHours(-3), lines);

    private TriageViewModel Vm(bool withPreview = true)
    {
        var vm = new TriageViewModel(_h.Core, _h.Clock);
        vm.UseMail(_ => null, new FakeMailOpener());
        if (withPreview) vm.UsePreview(_preview);
        return vm;
    }

    private static Task Until(Func<bool> condition) => Patience.UntilAsync(condition);

    [Fact]
    public async Task The_card_shows_the_sender_the_time_and_the_lines_of_its_mail()
    {
        _h.Add("Approve the invoice", TaskState.New, sourceId: "AAA1");
        _preview.Answers["AAA1"] = Mail("Jordan Lee", "Please approve by Friday.", "Thanks");
        var vm = Vm();

        await vm.StartAsync();
        await Until(() => vm.HasPreview);

        Assert.StartsWith("Jordan Lee · ", vm.PreviewHeader);
        Assert.Equal("Please approve by Friday.\nThanks", vm.PreviewText);
        Assert.False(vm.HasPreviewNote);
        Assert.Equal(["AAA1"], _preview.Asked);
    }

    [Fact]
    public async Task A_later_ask_of_the_same_mail_reads_it_by_its_bare_id()
    {
        _h.Add("Approve the invoice", TaskState.New, sourceId: "AAA1#2");
        _preview.Answers["AAA1"] = Mail("Jordan Lee", "Hello");
        var vm = Vm();

        await vm.StartAsync();
        await Until(() => vm.HasPreview);

        Assert.Equal(["AAA1"], _preview.Asked);
    }

    [Fact]
    public async Task When_Outlook_gives_nothing_the_card_shows_the_quiet_line()
    {
        _h.Add("Approve the invoice", TaskState.New, sourceId: "AAA1");
        var vm = Vm();

        await vm.StartAsync();
        await Until(() => vm.HasPreviewNote);

        Assert.Equal("Couldn't show this mail here", vm.PreviewNote);
        Assert.False(vm.HasPreview);
        Assert.True(vm.HasCurrent);
        Assert.True(vm.CanOpenInOutlook);
    }

    [Fact]
    public async Task A_preview_that_throws_is_the_quiet_line_and_the_card_keeps_working()
    {
        _h.Add("Approve the invoice", TaskState.New, sourceId: "AAA1");
        _preview.Throws = true;
        var vm = Vm();

        await vm.StartAsync();
        await Until(() => vm.HasPreviewNote);

        Assert.False(vm.HasPreview);
        await vm.KeepCommand.ExecuteAsync();
        Assert.True(vm.IsFinished);
    }

    [Fact]
    public async Task A_late_result_for_a_card_that_was_left_is_dropped()
    {
        _h.Add("First", TaskState.New, daysAgo: 2, sourceId: "AAA1");
        _h.Add("Second", TaskState.New, daysAgo: 1, sourceId: "BBB2");
        var slow = _preview.Gates["AAA1"] = new TaskCompletionSource<MailPreview?>();
        _preview.Answers["BBB2"] = Mail("Priya Nair", "About the second one");
        var vm = Vm();
        await vm.StartAsync();
        await Until(() => _preview.Asked.Contains("AAA1"));

        await vm.KeepCommand.ExecuteAsync(); // on to the second card while Outlook still answers the first
        await Until(() => vm.HasPreview);
        slow.SetResult(Mail("Jordan Lee", "Text of the first mail"));
        await Task.Delay(100);

        Assert.Equal("Second", vm.Summary);
        Assert.StartsWith("Priya Nair", vm.PreviewHeader);
        Assert.Equal("About the second one", vm.PreviewText);
    }

    [Fact]
    public async Task A_late_result_never_shows_on_a_card_without_mail()
    {
        _h.Add("First", TaskState.New, daysAgo: 2, sourceId: "AAA1");
        _h.Add("A call to make", TaskState.New, daysAgo: 1, kind: SourceKind.ManualCapture);
        var slow = _preview.Gates["AAA1"] = new TaskCompletionSource<MailPreview?>();
        var vm = Vm();
        await vm.StartAsync();
        await Until(() => _preview.Asked.Contains("AAA1"));

        await vm.KeepCommand.ExecuteAsync();
        slow.SetResult(Mail("Jordan Lee", "Text of the first mail"));
        await Task.Delay(100);

        Assert.Equal("A call to make", vm.Summary);
        Assert.False(vm.HasPreview);
        Assert.False(vm.HasPreviewNote);
        Assert.Equal("", vm.PreviewText);
    }

    [Fact]
    public async Task The_preview_is_cleared_when_the_card_is_decided_and_comes_back_on_undo()
    {
        _h.Add("First", TaskState.New, daysAgo: 2, sourceId: "AAA1");
        _h.Add("Second", TaskState.New, daysAgo: 1, sourceId: "BBB2");
        _preview.Answers["AAA1"] = Mail("Jordan Lee", "First text");
        _preview.Gates["BBB2"] = new TaskCompletionSource<MailPreview?>(); // never answers: the second card has none yet
        var vm = Vm();
        await vm.StartAsync();
        await Until(() => vm.HasPreview);

        await vm.SnoozeCommand.ExecuteAsync();

        Assert.Equal("Second", vm.Summary);
        Assert.False(vm.HasPreview);
        Assert.Equal("", vm.PreviewText);
        Assert.Equal("", vm.PreviewHeader);

        await vm.UndoCommand.ExecuteAsync();
        await Until(() => vm.HasPreview);
        Assert.Equal("First", vm.Summary);
        Assert.Equal("First text", vm.PreviewText);
        Assert.Equal(2, _preview.Asked.Count(id => id == "AAA1")); // read again, nothing was kept
    }

    [Fact]
    public async Task The_preview_is_gone_when_the_sitting_pauses_or_finishes()
    {
        _h.Add("Only", TaskState.New, sourceId: "AAA1");
        _preview.Answers["AAA1"] = Mail("Jordan Lee", "Text");
        var vm = Vm();
        await vm.StartAsync();
        await Until(() => vm.HasPreview);

        await vm.KeepCommand.ExecuteAsync();

        Assert.True(vm.IsFinished);
        Assert.False(vm.HasPreview);
        Assert.Equal("", vm.PreviewText);
        Assert.False(vm.HasPreviewNote);
    }

    [Fact]
    public async Task Refreshing_the_queue_does_not_read_the_same_mail_again()
    {
        _h.Add("First", TaskState.New, sourceId: "AAA1");
        _preview.Answers["AAA1"] = Mail("Jordan Lee", "Text");
        var vm = Vm();
        await vm.StartAsync();
        await Until(() => vm.HasPreview);

        await vm.RefreshAsync();
        await vm.RefreshAsync();

        Assert.Equal(["AAA1"], _preview.Asked);
        Assert.True(vm.HasPreview);
    }

    [Fact]
    public async Task Without_a_previewer_or_a_mail_nothing_is_asked_and_no_line_shows()
    {
        _h.Add("A call to make", TaskState.New, daysAgo: 2, kind: SourceKind.ManualCapture);
        _h.Add("Send the numbers", TaskState.New, daysAgo: 1, sourceId: "AAA1");
        var vm = Vm();
        await vm.StartAsync();
        Assert.False(vm.HasPreview);
        Assert.False(vm.HasPreviewNote);

        var none = Vm(withPreview: false);
        await none.StartAsync();
        await none.KeepCommand.ExecuteAsync();
        await Task.Delay(50);

        Assert.False(none.HasPreview);
        Assert.False(none.HasPreviewNote);
        Assert.Empty(_preview.Asked);
    }

    [Fact]
    public async Task RetryPreviewCommand_re_fetches_after_a_miss_on_the_current_card()
    {
        _h.Add("Approve the invoice", TaskState.New, sourceId: "AAA1");
        var vm = Vm();

        await vm.StartAsync();
        await Until(() => vm.HasPreviewNote);
        Assert.True(vm.RetryPreviewCommand.CanExecute(null));

        _preview.Answers["AAA1"] = Mail("Jordan Lee", "Please approve by Friday.");
        await vm.RetryPreviewCommand.ExecuteAsync();
        await Until(() => vm.HasPreview);

        Assert.False(vm.HasPreviewNote);
        Assert.Equal("Please approve by Friday.", vm.PreviewText);
        Assert.Equal(2, _preview.Asked.Count(id => id == "AAA1"));
    }

    public void Dispose() => _h.Dispose();
}
