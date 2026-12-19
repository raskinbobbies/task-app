using TaskApp.Core;
using TaskApp.Extraction;

namespace TaskApp.Ui.Tests;

/// <summary>MailPreviewViewModel reads and writes summaries through IMailSummaryCache, so each mail is summarized once.</summary>
public sealed class MailSummaryCacheTests : IDisposable
{
    private static readonly string LongBody = new('a', MailPreviewViewModel.MinSummaryBodyChars + 40);
    private readonly Harness _h = new();
    private readonly FakeMailPreview _preview = new();
    public void Dispose() => _h.Dispose();

    private static MailPreview Mail(string body) => new("Jordan Lee", Harness.Wed10am.AddHours(-1), [body]);
    private static Task Until(Func<bool> condition) => Patience.UntilAsync(condition);

    [Fact]
    public async Task A_kept_summary_shows_without_asking_the_model()
    {
        var cache = new FakeCache { ["MAIL1"] = "Kept summary." };
        var summarizer = new CountingSummarizer("Fresh summary.");
        _preview.Answers["MAIL1"] = Mail(LongBody);
        var gists = new List<(Guid, string)>();
        using var vm = new MailPreviewViewModel("test", _h.Clock, (id, s) => gists.Add((id, s)), cache);
        vm.UsePreview(_preview);
        vm.UseSummarizer(summarizer);

        var task = Guid.NewGuid();
        vm.Load(task, "MAIL1", isLatest: false);
        await Until(() => vm.HasPreview && vm.HasSummary);

        Assert.Equal("Kept summary.", vm.SummaryText);
        Assert.Equal(0, summarizer.Calls);
        Assert.False(vm.IsSummarizing);
        Assert.Equal([(task, "Kept summary.")], gists);
        Assert.Empty(cache.Sets);
    }

    [Fact]
    public async Task A_fresh_summary_is_kept_once()
    {
        var cache = new FakeCache();
        var summarizer = new CountingSummarizer("Fresh summary.");
        _preview.Answers["MAIL1"] = Mail(LongBody);
        using (var vm = new MailPreviewViewModel("test", _h.Clock, summaryCache: cache))
        {
            vm.UsePreview(_preview);
            vm.UseSummarizer(summarizer);
            vm.Load(Guid.NewGuid(), "MAIL1");
            await Until(() => vm.HasSummary);
            await Until(() => cache.Sets.Count == 1);
        }
        Assert.Equal([("MAIL1", "Fresh summary.")], cache.Sets);

        // A new view model (a restart, an evicted in-memory cache) gets it from the store.
        using var again = new MailPreviewViewModel("test", _h.Clock, summaryCache: cache);
        again.UsePreview(_preview);
        again.UseSummarizer(summarizer);
        again.Load(Guid.NewGuid(), "MAIL1");
        await Until(() => again.HasSummary);
        Assert.Equal("Fresh summary.", again.SummaryText);
        Assert.Equal(1, summarizer.Calls);
        Assert.Single(cache.Sets);
    }

    [Fact]
    public async Task A_kept_summary_shows_when_Outlook_misses()
    {
        var cache = new FakeCache { ["MAIL1"] = "Kept summary." };
        var summarizer = new CountingSummarizer("Fresh summary.");
        using var vm = new MailPreviewViewModel("test", _h.Clock, summaryCache: cache);
        vm.UsePreview(_preview); // no answer: Outlook closed or the mail moved
        vm.UseSummarizer(summarizer);

        vm.Load(Guid.NewGuid(), "MAIL1");
        await Until(() => vm.HasPreviewNote);

        Assert.False(vm.HasPreview);
        Assert.Equal("Kept summary.", vm.SummaryText);
        Assert.Equal(0, summarizer.Calls);
    }

    [Fact]
    public async Task A_broken_store_never_breaks_the_preview_or_the_summary()
    {
        var cache = new FakeCache { ThrowOnGet = true, ThrowOnSet = true };
        var summarizer = new CountingSummarizer("Fresh summary.");
        _preview.Answers["MAIL1"] = Mail(LongBody);
        using var vm = new MailPreviewViewModel("test", _h.Clock, summaryCache: cache);
        vm.UsePreview(_preview);
        vm.UseSummarizer(summarizer);

        vm.Load(Guid.NewGuid(), "MAIL1");
        await Until(() => vm.HasPreview && vm.HasSummary);

        Assert.Equal(LongBody, vm.PreviewText);
        Assert.Equal("Fresh summary.", vm.SummaryText);
        Assert.Equal(1, summarizer.Calls);
    }

    [Fact]
    public async Task The_core_cache_round_trips_through_SQLite()
    {
        var cache = new CoreMailSummaryCache(_h.Core);
        Assert.Null(await cache.GetAsync("MAIL1", CancellationToken.None));
        await cache.SetAsync("MAIL1", "  Kept\nsummary. ");
        Assert.Equal("Kept summary.", await cache.GetAsync("MAIL1", CancellationToken.None));
        Assert.Equal("Kept summary.", _h.Store.GetMailSummary("MAIL1"));
    }

    private sealed class FakeCache : IMailSummaryCache
    {
        private readonly Dictionary<string, string> _kept = [];
        public List<(string MailId, string Summary)> Sets { get; } = [];
        public bool ThrowOnGet { get; init; }
        public bool ThrowOnSet { get; init; }

        public string this[string mailId] { set => _kept[mailId] = value; }

        public Task<string?> GetAsync(string mailId, CancellationToken cancellationToken)
        {
            if (ThrowOnGet) throw new InvalidOperationException("Test: store broke");
            lock (_kept) return Task.FromResult(_kept.GetValueOrDefault(mailId));
        }

        public Task SetAsync(string mailId, string summary)
        {
            if (ThrowOnSet) return Task.FromException(new InvalidOperationException("Test: store broke"));
            lock (_kept) { _kept[mailId] = summary; Sets.Add((mailId, summary)); }
            return Task.CompletedTask;
        }
    }

    private sealed class CountingSummarizer(string answer) : IMailSummarizer
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task<string?> SummarizeAsync(string subject, string sender, string body, CancellationToken ct, bool loadModelIfNeeded = false)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult<string?>(answer);
        }
    }
}
