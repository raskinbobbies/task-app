using TaskApp.Core;
using TaskApp.Extraction;

namespace TaskApp.Ui.Tests;

public sealed class MailPreviewTimeoutTests : IDisposable
{
    private static readonly string LongBody = new('a', MailPreviewViewModel.MinSummaryBodyChars + 40);
    private readonly Harness _h = new();
    private readonly FakeMailPreview _preview = new();
    public void Dispose() => _h.Dispose();

    private sealed class HangingColdLoad : IMailSummarizer
    {
        // Passive loads find nothing; the on-demand call is stuck in a cold model load that ignores the token.
        public Task<string?> SummarizeAsync(string subject, string sender, string body, CancellationToken ct, bool loadModelIfNeeded = false) =>
            loadModelIfNeeded ? new TaskCompletionSource<string?>().Task : Task.FromResult<string?>(null);
    }

    [Fact]
    public async Task On_demand_summary_that_never_returns_times_out_and_clears_the_spinner()
    {
        _preview.Answers["MAIL1"] = new MailPreview("Jordan Lee", Harness.Wed10am.AddHours(-1), [LongBody]);
        using var vm = new MailPreviewViewModel("test", _h.Clock);
        vm.UsePreview(_preview);
        vm.UseSummarizer(new HangingColdLoad());
        vm.OnDemandLimitOverride = TimeSpan.FromMilliseconds(150);

        vm.Load(Guid.NewGuid(), "MAIL1", "Q3 Budget");
        await Patience.UntilAsync(() => vm.HasPreview && !vm.IsSummarizing);
        await vm.SummarizeCommand.ExecuteAsync();
        Assert.True(vm.IsSummarizing);

        await Patience.UntilAsync(() => !vm.IsSummarizing);

        Assert.Equal(MailPreviewViewModel.SummaryTimedOutNote, vm.SummaryNote);
        Assert.False(vm.HasSummary);
        Assert.True(vm.ShowSummarizeButton);
    }
}
