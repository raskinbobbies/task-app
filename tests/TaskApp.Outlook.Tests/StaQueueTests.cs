using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

public class StaQueueTests
{
    [Fact]
    public void Urgent_work_runs_between_the_items_of_a_long_read()
    {
        var queue = new StaQueue();
        var log = new List<string>();
        var items = Enumerable.Range(1, 3).Select(m => RawMail.Unguarded($"m{m}", $"m{m}", new DateTimeOffset(2026, 12, 10, 8, m, 0, TimeSpan.Zero), null)).ToList();
        // A long mail read; a calendar poll arrives while item 1 is being read and must not wait for the whole read.
        queue.TryAdd(() => FolderScan.Run(items, m =>
        {
            log.Add(m.EntryId);
            if (m.EntryId == "m1") Assert.True(queue.TryAdd(() => log.Add("calendar"), urgent: true));
            return m;
        }, m => m.ReceivedAt, 10, 100, new ReadBudget(TimeSpan.FromMinutes(5)), [], _ => false, _ => { }, CancellationToken.None, queue.RunUrgent));
        queue.TryAdd(() => { log.Add("later"); queue.CompleteAdding(); });
        queue.Run();
        Assert.Equal(["m1", "calendar", "m2", "m3", "later"], log);
    }

    [Fact]
    public void Urgent_work_goes_before_waiting_work_and_everything_runs_once()
    {
        var queue = new StaQueue();
        var log = new List<string>();
        queue.TryAdd(() => log.Add("mail"));
        queue.TryAdd(() => log.Add("check"), urgent: true);
        queue.TryAdd(() => log.Add("calendar"), urgent: true);
        queue.CompleteAdding();
        Assert.False(queue.TryAdd(() => log.Add("closed")));
        Assert.False(queue.TryAdd(() => log.Add("closed"), urgent: true));
        queue.Run();
        Assert.Equal(["check", "calendar", "mail"], log);
    }

    [Fact]
    public async Task Work_refused_while_closing_never_runs()
    {
        // Callers dispose their state when TryAdd says no, so refused work must never run, urgent or not.
        for (var round = 0; round < 200; round++)
        {
            var queue = new StaQueue();
            int accepted = 0, ran = 0;
            var adders = Enumerable.Range(0, 4).Select(i => Task.Run(() =>
            {
                for (var n = 0; n < 50; n++) if (queue.TryAdd(() => Interlocked.Increment(ref ran), urgent: n % 2 == i % 2)) Interlocked.Increment(ref accepted);
            })).ToArray();
            var runner = Task.Run(queue.Run);
            queue.CompleteAdding();
            await Task.WhenAll(adders);
            await runner;
            Assert.Equal(accepted, ran);
        }
    }
}
