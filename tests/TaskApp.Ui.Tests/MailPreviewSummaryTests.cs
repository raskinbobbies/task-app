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
        Assert.True(vm.IsSummarizing);
        Assert.False(vm.HasSummary);
        Assert.Equal(string.Empty, vm.SummaryText);

        gate.SetResult("Jordan needs sign-off on the Q3 budget by Friday.");
        await Until(() => vm.HasSummary);

        Assert.False(vm.IsSummarizing);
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
    public async Task A_cached_summary_is_kept_as_the_gist_of_a_second_task_from_the_same_mail()
    {
        var summarizer = new FakeSummarizer((_, _, _, _) => Task.FromResult<string?>("Approve the vendor quote."));
        _preview.Answers["MAIL1"] = Mail("Jordan Lee", LongBody);
        var kept = new List<(Guid, string)>();

        using var vm = new MailPreviewViewModel("test", _h.Clock, (id, summary) => kept.Add((id, summary)));
        vm.UsePreview(_preview);
        vm.UseSummarizer(summarizer);

        var t1 = Guid.NewGuid();
        var t2 = Guid.NewGuid();
        vm.Load(t1, "MAIL1", "Vendor quote", isLatest: false);
        await Until(() => vm.HasSummary);
        vm.Load(t2, "MAIL1", "Vendor quote", isLatest: false);
        await Until(() => vm.HasSummary);

        Assert.Single(summarizer.Calls);
        Assert.Equal([(t1, "Approve the vendor quote."), (t2, "Approve the vendor quote.")], kept);
    }

    [Fact]
    public async Task A_sent_ask_never_keeps_a_gist()
    {
        var summarizer = new FakeSummarizer((_, _, _, _) => Task.FromResult<string?>("Asked for the vendor quote."));
        _preview.Answers["MAIL1"] = Mail("Alex Rivera", LongBody);
        var kept = new List<Guid>();

        using var vm = new MailPreviewViewModel("test", _h.Clock, (id, _) => kept.Add(id));
        vm.UsePreview(_preview);
        vm.UseSummarizer(summarizer);

        vm.Load(Guid.NewGuid(), "MAIL1", "Vendor quote", isLatest: false, isSent: true);
        await Until(() => vm.HasSummary);
        vm.Load(Guid.NewGuid(), "MAIL1", "Vendor quote", isLatest: false, isSent: true);
        await Until(() => vm.HasSummary);

        Assert.Empty(kept);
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

    [Fact]
    public async Task IsSummarizing_clears_on_Clear_Dispose_and_failure_and_stays_false_on_cache_hit_and_short_body()
    {
        var gate1 = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate2 = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var summarizer = new FakeSummarizer((subj, _, _, _) => subj switch
        {
            "ClearMe" => gate1.Task,
            "DisposeMe" => gate2.Task,
            "Cached" => Task.FromResult<string?>("Cached summary."),
            "Fail" => throw new InvalidOperationException("model error"),
            _ => Task.FromResult<string?>(null),
        });

        _preview.Answers["M1"] = Mail("Jordan Lee", LongBody);
        _preview.Answers["M2"] = Mail("Priya Nair", LongBody);
        _preview.Answers["M3"] = Mail("Sam Rivers", LongBody);
        _preview.Answers["M4"] = Mail("Alex Chen", LongBody);
        _preview.Answers["SHORT"] = Mail("Morgan West", "Short note.");

        var events = new List<bool>();
        using var vm = new MailPreviewViewModel("test", _h.Clock);
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MailPreviewViewModel.IsSummarizing)) events.Add(vm.IsSummarizing); };
        vm.UsePreview(_preview);
        vm.UseSummarizer(summarizer);

        // Short body never sets IsSummarizing.
        vm.Load(Guid.NewGuid(), "SHORT", "Short");
        await Until(() => vm.HasPreview);
        await Task.Delay(50);
        Assert.False(vm.IsSummarizing);
        Assert.DoesNotContain(true, events);

        // Clear() flips IsSummarizing to false while in flight.
        vm.Load(Guid.NewGuid(), "M1", "ClearMe");
        await Until(() => vm.IsSummarizing);
        vm.Clear();
        Assert.False(vm.IsSummarizing);
        gate1.SetResult("Late result");
        await Task.Delay(50);
        Assert.False(vm.IsSummarizing);

        // Cache hit keeps IsSummarizing false.
        var cachedTask = Guid.NewGuid();
        vm.Load(cachedTask, "M3", "Cached");
        await Until(() => vm.HasSummary && !vm.IsSummarizing);
        events.Clear();
        vm.Load(Guid.NewGuid(), "SHORT", "Short");
        await Until(() => vm.HasPreview && !vm.HasSummary);
        vm.Load(cachedTask, "M3", "Cached");
        await Until(() => vm.HasSummary);
        Assert.False(vm.IsSummarizing);
        Assert.DoesNotContain(true, events);

        // Throwing summarizer flips IsSummarizing back to false.
        vm.Load(Guid.NewGuid(), "M4", "Fail");
        await Until(() => vm.HasPreview && summarizer.Calls.Any(c => c.Subject == "Fail"));
        await Until(() => !vm.IsSummarizing);
        Assert.False(vm.HasSummary);

        // Dispose() flips IsSummarizing to false while in flight.
        vm.Load(Guid.NewGuid(), "M2", "DisposeMe");
        await Until(() => vm.IsSummarizing);
        vm.Dispose();
        Assert.False(vm.IsSummarizing);
        gate2.SetResult("Late result after dispose");
    }

    [Fact]
    public async Task Stale_cancelled_summary_never_clears_a_newer_active_summarys_IsSummarizing()
    {
        var firstGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var summarizer = new FakeSummarizer((subj, _, _, _) =>
        {
            if (subj == "First") { firstStarted.TrySetResult(); return firstGate.Task; }
            secondStarted.TrySetResult();
            return secondGate.Task;
        });

        _preview.Answers["M1"] = Mail("Jordan Lee", LongBody);
        _preview.Answers["M2"] = Mail("Priya Nair", LongBody);

        using var vm = new MailPreviewViewModel("test", _h.Clock);
        vm.UsePreview(_preview);
        vm.UseSummarizer(summarizer);

        vm.Load(Guid.NewGuid(), "M1", "First");
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(vm.IsSummarizing);

        // Switch to M2, whose summary stays in flight.
        vm.Load(Guid.NewGuid(), "M2", "Second");
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(vm.IsSummarizing);

        // Now complete/cancel the stale M1 summary — it must NOT clear M2's IsSummarizing!
        firstGate.SetCanceled();
        await Task.Delay(50);
        Assert.True(vm.IsSummarizing);
        Assert.False(vm.HasSummary);

        // Completing M2 flips IsSummarizing to false and shows M2's summary.
        secondGate.SetResult("Second summary.");
        await Until(() => vm.HasSummary && !vm.IsSummarizing);
        Assert.Equal("Second summary.", vm.SummaryText);
    }

    [Fact]
    public async Task Passive_load_calls_without_cold_load_and_shows_Summarize_button_when_unloaded()
    {
        var summarizer = new FakeSummarizer((_, _, _, _, loadIfNeeded) =>
            Task.FromResult<string?>(loadIfNeeded ? "Loaded on demand summary." : null));
        _preview.Answers["MAIL1"] = Mail("Jordan Lee", LongBody);

        using var vm = new MailPreviewViewModel("test", _h.Clock);
        vm.UsePreview(_preview);
        vm.UseSummarizer(summarizer);

        var taskId = Guid.NewGuid();
        vm.Load(taskId, "MAIL1", "Q3 Budget");
        await Until(() => vm.HasPreview && summarizer.Calls.Count == 1 && !vm.IsSummarizing);

        Assert.False(summarizer.Calls.Single().LoadModelIfNeeded);
        Assert.False(vm.HasSummary);
        Assert.False(vm.HasSummaryNote);
        Assert.True(vm.CanSummarizeOnDemand);
        Assert.True(vm.ShowSummarizeButton);
        Assert.True(vm.SummarizeCommand.CanExecute(null));

        // Clicking Summarize calls SummarizeAsync(..., loadModelIfNeeded: true), caches, hides button, shows summary.
        await vm.SummarizeCommand.ExecuteAsync();
        await Until(() => vm.HasSummary && !vm.IsSummarizing);

        Assert.Equal(2, summarizer.Calls.Count);
        Assert.True(summarizer.Calls[1].LoadModelIfNeeded);
        Assert.Equal("Loaded on demand summary.", vm.SummaryText);
        Assert.False(vm.ShowSummarizeButton);
        Assert.False(vm.HasSummaryNote);

        // Reloading the same mail hits the in-memory cache without another model call.
        vm.Clear();
        vm.Load(taskId, "MAIL1", "Q3 Budget");
        await Until(() => vm.HasPreview && vm.HasSummary);
        Assert.Equal("Loaded on demand summary.", vm.SummaryText);
        Assert.Equal(2, summarizer.Calls.Count);
        Assert.False(vm.ShowSummarizeButton);
    }

    [Fact]
    public async Task On_demand_summarize_when_model_unavailable_shows_quiet_SummaryNote_without_crashing()
    {
        var summarizer = new FakeSummarizer((_, _, _, _, _) => Task.FromResult<string?>(null));
        _preview.Answers["MAIL1"] = Mail("Jordan Lee", LongBody);

        using var vm = new MailPreviewViewModel("test", _h.Clock);
        vm.UsePreview(_preview);
        vm.UseSummarizer(summarizer);

        vm.Load(Guid.NewGuid(), "MAIL1", "Q3 Budget");
        await Until(() => vm.HasPreview && summarizer.Calls.Count == 1 && !vm.IsSummarizing);

        Assert.True(vm.ShowSummarizeButton);
        Assert.False(vm.HasSummaryNote);

        await vm.SummarizeCommand.ExecuteAsync();
        await Until(() => summarizer.Calls.Count == 2 && !vm.IsSummarizing);

        Assert.True(summarizer.Calls[1].LoadModelIfNeeded);
        Assert.False(vm.HasSummary);
        Assert.True(vm.HasSummaryNote);
        Assert.Equal(MailPreviewViewModel.SummaryUnavailableNote, vm.SummaryNote);
        Assert.True(vm.ShowSummarizeButton);
    }

    [Fact]
    public async Task Medium_length_mail_offers_Summarize_button_while_very_short_mail_hides_it()
    {
        var mediumBody = new string('m', MailPreviewViewModel.MinOnDemandSummaryBodyChars + 10);
        var shortBody = new string('s', MailPreviewViewModel.MinOnDemandSummaryBodyChars - 10);
        var summarizer = new FakeSummarizer((_, _, _, _, _) => Task.FromResult<string?>("Medium summary."));
        _preview.Answers["MED"] = Mail("Jordan Lee", mediumBody);
        _preview.Answers["SHORT"] = Mail("Sam Rivers", shortBody);

        using var vm = new MailPreviewViewModel("test", _h.Clock);
        vm.UsePreview(_preview);
        vm.UseSummarizer(summarizer);

        vm.Load(Guid.NewGuid(), "SHORT", "Short");
        await Until(() => vm.HasPreview);
        Assert.False(vm.ShowSummarizeButton);
        Assert.Empty(summarizer.Calls);

        vm.Load(Guid.NewGuid(), "MED", "Medium");
        await Until(() => vm.HasPreview && vm.PreviewText == mediumBody);
        Assert.Empty(summarizer.Calls);
        Assert.True(vm.ShowSummarizeButton);

        await vm.SummarizeCommand.ExecuteAsync();
        await Until(() => vm.HasSummary && !vm.IsSummarizing);
        Assert.Single(summarizer.Calls);
        Assert.True(summarizer.Calls[0].LoadModelIfNeeded);
        Assert.Equal("Medium summary.", vm.SummaryText);
        Assert.False(vm.ShowSummarizeButton);
    }

    private sealed class FakeSummarizer : IMailSummarizer
    {
        private readonly Func<string, string, string, CancellationToken, bool, Task<string?>> _handler;

        public FakeSummarizer(Func<string, string, string, CancellationToken, Task<string?>> handler)
            : this((s, f, b, ct, _) => handler(s, f, b, ct)) { }

        public FakeSummarizer(Func<string, string, string, CancellationToken, bool, Task<string?>> handler) =>
            _handler = handler;

        public List<(string Subject, string Sender, string Body, bool LoadModelIfNeeded)> Calls { get; } = [];
        public Task<string?> SummarizeAsync(string subject, string sender, string body, CancellationToken ct, bool loadModelIfNeeded = false)
        {
            lock (Calls) Calls.Add((subject, sender, body, loadModelIfNeeded));
            return _handler(subject, sender, body, ct, loadModelIfNeeded);
        }
    }
}
