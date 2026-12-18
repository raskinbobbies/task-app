using TaskApp.Core;
using TaskApp.Outlook.Com;
using static TaskApp.App.Tests.OpenLatestInThreadTests;

namespace TaskApp.App.Tests;

// Windows-only (the opener and connection live in the net10.0-windows Outlook project); no Outlook is needed.

/// <summary>Which calls jump the Outlook queue, and an open that timed out showing no window afterwards.</summary>
public class OutlookOpenerQueueTests
{
    private static (OutlookMailOpener Opener, List<bool> Urgent) Recording()
    {
        var urgent = new List<bool>();
        var opener = new OutlookMailOpener((_, _, _, u) => { urgent.Add(u); return Task.FromResult(MailOpenResult.Opened); }, () => { });
        return (opener, urgent);
    }

    [Fact]
    public async Task Thread_mails_are_queued_as_normal_work_not_urgent()
    {
        var (opener, urgent) = Recording();

        await opener.GetThreadEmailsAsync("AAA1", CancellationToken.None);

        Assert.Equal([false], urgent);
    }

    [Fact]
    public async Task Only_the_owners_open_clicks_are_urgent()
    {
        var (opener, urgent) = Recording();

        await opener.OpenAsync("AAA1", CancellationToken.None);
        await opener.OpenAsync("AAA1", "store-1", CancellationToken.None);
        await opener.OpenLatestInThreadAsync("AAA1", CancellationToken.None);

        Assert.Equal([true, true, true], urgent);
    }

    public static TheoryData<string> Opens => ["open", "open in store", "open latest"];

    [Theory]
    [MemberData(nameof(Opens))]
    public async Task An_open_that_timed_out_before_Display_shows_no_window(string kind)
    {
        var item = new FakeItem("AAA1") { StoreID = "store-1" };
        var app = new FakeApp(new FakeNamespace(new() { ["AAA1"] = item, ["store-1:AAA1"] = item }));
        // The connection's work token fires on timeout while the caller's own token stays live.
        var opener = new OutlookMailOpener((work, _, _, _) => Task.FromResult(work(app, new CancellationToken(canceled: true))), () => { });

        var result = kind switch
        {
            "open" => await opener.OpenAsync("AAA1", CancellationToken.None),
            "open in store" => await opener.OpenAsync("AAA1", "store-1", CancellationToken.None),
            _ => await opener.OpenLatestInThreadAsync("AAA1", CancellationToken.None),
        };

        Assert.Equal(MailOpenResult.Unavailable, result);
        Assert.False(item.Displayed);
    }

    [Fact]
    public async Task A_live_token_still_displays()
    {
        var item = new FakeItem("AAA1");
        var app = new FakeApp(new FakeNamespace(new() { ["AAA1"] = item }));
        var opener = new OutlookMailOpener((work, ct, _, _) => Task.FromResult(work(app, ct)), () => { });

        Assert.Equal(MailOpenResult.Opened, await opener.OpenAsync("AAA1", CancellationToken.None));
        Assert.True(item.Displayed);
    }
}

/// <summary>Detecting that the attached Outlook exited or restarted, with process listing cached.</summary>
public class OutlookProcessTrackerTests
{
    private sealed class FakeClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private int[] _running = [];
    private int _listings;
    private readonly FakeClock _clock = new();

    private OutlookProcessTracker Tracker() => new(() => { _listings++; return _running; }, _clock);

    [Fact]
    public void A_restarted_Outlook_under_another_id_is_not_the_attached_one()
    {
        _running = [100];
        var tracker = Tracker();
        tracker.Attached();
        Assert.True(tracker.StillAttached());

        _running = [200];
        _clock.Advance(OutlookProcessTracker.CacheFor);
        Assert.False(tracker.StillAttached());
    }

    [Fact]
    public void An_exited_Outlook_is_not_attached()
    {
        _running = [100];
        var tracker = Tracker();
        tracker.Attached();

        _running = [];
        _clock.Advance(OutlookProcessTracker.CacheFor);
        Assert.False(tracker.StillAttached());
    }

    [Fact]
    public void Processes_are_listed_at_most_once_per_cache_period()
    {
        _running = [100];
        var tracker = Tracker();
        tracker.Attached();
        var afterAttach = _listings;

        for (var i = 0; i < 50; i++) Assert.True(tracker.StillAttached());
        Assert.Equal(afterAttach, _listings);

        _clock.Advance(OutlookProcessTracker.CacheFor);
        tracker.StillAttached();
        Assert.Equal(afterAttach + 1, _listings);
    }

    [Fact]
    public void Attaching_and_detaching_list_afresh()
    {
        _running = [100];
        var tracker = Tracker();
        tracker.StillAttached();
        _running = [200];
        tracker.Attached(); // within the cache period, but a fresh list
        Assert.True(tracker.StillAttached());

        tracker.Detached();
        _running = [];
        Assert.False(tracker.StillAttached());
    }

    [Fact]
    public void With_no_id_known_at_attach_any_running_Outlook_counts()
    {
        var tracker = Tracker();
        tracker.Attached();
        Assert.False(tracker.StillAttached());

        _running = [300];
        _clock.Advance(OutlookProcessTracker.CacheFor);
        Assert.True(tracker.StillAttached());
    }
}
