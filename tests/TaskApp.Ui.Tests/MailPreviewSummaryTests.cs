using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

public sealed class MailPreviewSummaryTests : IDisposable
{
    private static readonly string LongBody = new('a', MailPreviewViewModel.MinSummaryBodyChars + 40);
    private readonly Harness _h = new();
    private readonly FakeMailPreview _preview = new();
    public void Dispose() => _h.Dispose();

    private static MailPreview Mail(string from, string body) => new(from, Harness.Wed10am.AddHours(-1), [body]);
    private static Task Until(Func<bool> condition) => Patience.UntilAsync(condition);

    [Fact]
    public async Task Live_preview_appears_immediately_while_summary_loads_asynchronously()
    {
        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var summarizer = new FakeSummarizer((_, _, _, _) => gate.Task);
        _preview.Answers["MAIL1"] = Mail("Jordan Lee", LongBody);

        using var vm = new MailPreviewViewModel("test", _h.Clock);
        vm.UsePreview(_preview);
        vm.UseSummarizer(summarizer, _ => "Q3 Budget");

        vm.Load(Guid.NewGuid(), "MAIL1");
        await Until(() => vm.HasPreview);

        Assert.Equal(LongBody, vm.PreviewText);
        Assert.False(vm.HasSummary);
        Assert.Equal(string.Empty, vm.SummaryText);

        gate.SetResult("Jordan needs sign-off on the Q3 budget by Friday.");
        await Until(() => vm.HasSummary);

        Assert.Equal("Jordan needs sign-off on the Q3 budget by Friday.", vm.SummaryText);
        Assert.Equal("Q3 Budget", summarizer.Calls.Single().Subject);
    }

    [Fact]
    public async Task In_memory_cache_avoids_duplicate_calls_and_clears_on_dispose()
    {
        var summarizer = new FakeSummarizer((_, _, _, _) => Task.FromResult<string?>("Approve the vendor quote."));
        _preview.Answers["MAIL1"] = Mail("Jordan Lee", LongBody);
        _preview.Answers["MAIL2"] = Mail("Sam Rivers", "Short note.");

        using var vm = new MailPreviewViewModel("test", _h.Clock);
        vm.UsePreview(_preview);
        vm.UseSummarizer(summarizer);

        var t1 = Guid.NewGuid();
        var t2 = Guid.NewGuid();
        vm.Load(t1, "MAIL1", "Vendor quote");
        await Until(() => vm.HasSummary);
        Assert.Single(summarizer.Calls);

        vm.Load(t2, "MAIL2");
        await Until(() => vm.HasPreview && vm.PreviewText == "Short note.");
        Assert.False(vm.HasSummary);

        vm.Load(t1, "MAIL1", "Vendor quote");
        await Until(() => vm.HasPreview && vm.HasSummary);
        Assert.Equal("Approve the vendor quote.", vm.SummaryText);
        Assert.Single(summarizer.Calls);

        vm.Dispose();
        Assert.False(vm.HasSummary);
        Assert.False(vm.IsShown);
    }

    [Fact]
    public async Task Stale_summary_after_switching_tasks_is_ignored_and_previous_token_is_cancelled()
    {
        var firstGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken firstToken = default;

        var summarizer = new FakeSummarizer((subj, _, _, ct) =>
        {
            if (subj == "First") { firstToken = ct; firstStarted.TrySetResult(); return firstGate.Task; }
            return Task.FromResult<string?>("Second email summary.");
        });

        _preview.Answers["M1"] = Mail("Jordan Lee", LongBody);
        _preview.Answers["M2"] = Mail("Priya Nair", LongBody);

        using var vm = new MailPreviewViewModel("test", _h.Clock);
        vm.UsePreview(_preview);
        vm.UseSummarizer(summarizer);

        vm.Load(Guid.NewGuid(), "M1", "First");
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        vm.Load(Guid.NewGuid(), "M2", "Second");
        await Until(() => vm.HasSummary && vm.SummaryText == "Second email summary.");

        Assert.True(firstToken.IsCancellationRequested);
        firstGate.SetResult("Stale first summary.");
        await Task.Delay(50);

        Assert.Equal("Second email summary.", vm.SummaryText);
    }

    [Fact]
    public async Task Short_emails_skip_summarization()
    {
        var summarizer = new FakeSummarizer((_, _, _, _) => Task.FromResult<string?>("Should not run."));
        _preview.Answers["SHORT1"] = Mail("Jordan Lee", "Please approve by Friday.");

        using var vm = new MailPreviewViewModel("test", _h.Clock);
        vm.UsePreview(_preview);
        vm.UseSummarizer(summarizer);

        vm.Load(Guid.NewGuid(), "SHORT1", "Invoice");
        await Until(() => vm.HasPreview);
        await Task.Delay(50);

        Assert.False(vm.HasSummary);
        Assert.Empty(summarizer.Calls);
    }

    [Fact]
    public async Task Null_or_throwing_summarizer_hides_summary_cleanly_while_keeping_preview()
    {
        _preview.Answers["M1"] = Mail("Jordan Lee", LongBody);
        _preview.Answers["M2"] = Mail("Priya Nair", LongBody);

        using var vm = new MailPreviewViewModel("test", _h.Clock);
        vm.UsePreview(_preview);
        vm.UseSummarizer(new FakeSummarizer((_, _, _, _) => Task.FromResult<string?>(null)));

        vm.Load(Guid.NewGuid(), "M1", "First");
        await Until(() => vm.HasPreview);
        await Task.Delay(50);
        Assert.False(vm.HasSummary);
        Assert.Equal(string.Empty, vm.SummaryText);

        vm.UseSummarizer(new FakeSummarizer((_, _, _, _) => throw new InvalidOperationException("model error")));
        vm.Load(Guid.NewGuid(), "M2", "Second");
        await Until(() => vm.HasPreview);
        await Task.Delay(50);
        Assert.True(vm.HasPreview);
        Assert.False(vm.HasSummary);
    }

    [Fact]
    public async Task TaskDetailViewModel_wires_summarizer_with_task_summary_fallback()
    {
        var task = _h.Add("Approve Q3 budget", sourceId: "MAIL1");
        _preview.Answers["MAIL1"] = Mail("Jordan Lee", LongBody);
        var summarizer = new FakeSummarizer((_, _, _, _) => Task.FromResult<string?>("Jordan asks for Q3 budget approval."));

        var detail = new TaskDetailViewModel(_h.Core, _h.Clock);
        detail.UsePreview(_preview);
        detail.UseSummarizer(summarizer);

        await detail.OpenAsync(task.Id);
        await Until(() => detail.Preview.HasSummary);

        Assert.Equal("Jordan asks for Q3 budget approval.", detail.Preview.SummaryText);
        Assert.Equal("Approve Q3 budget", summarizer.Calls.Single().Subject);
    }

    private sealed class FakeSummarizer(Func<string, string, string, CancellationToken, Task<string?>> handler) : IMailSummarizer
    {
        public List<(string Subject, string Sender, string Body)> Calls { get; } = [];
        public Task<string?> SummarizeAsync(string subject, string sender, string body, CancellationToken ct)
        {
            lock (Calls) Calls.Add((subject, sender, body));
            return handler(subject, sender, body, ct);
        }
    }
}
