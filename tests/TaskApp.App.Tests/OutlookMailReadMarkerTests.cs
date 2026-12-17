using System.Runtime.InteropServices;
using TaskApp.Outlook.Com;
using TaskApp.Outlook.Mapping;

namespace TaskApp.App.Tests;

public sealed class OutlookMailReadMarkerTests
{
    private const int MapiNotFound = unchecked((int)0x8004010F);

    public sealed class FakeMailItem(bool unread)
    {
        public bool UnRead { get; set; } = unread;
        public int SaveCount { get; private set; }
        public Exception? SaveError { get; init; }
        public void Save()
        {
            if (SaveError is not null) throw SaveError;
            SaveCount++;
        }
    }

    public sealed class FakeNamespace(Func<string, object?> lookup)
    {
        public object? GetItemFromID(string entryId) => lookup(entryId);
    }

    public sealed class FakeApp(FakeNamespace ns)
    {
        public object GetNamespace(string type) => ns;
    }

    [Fact]
    public async Task Marks_unread_item_read_and_calls_Save_with_default_timeout()
    {
        var item = new FakeMailItem(unread: true);
        TimeSpan? observedLimit = null;
        var ns = new FakeNamespace(id => id == "ENTRY-1" ? item : null);
        var marker = new OutlookMailReadMarker((work, ct, limit) =>
        {
            observedLimit = limit;
            return Task.FromResult(work(new FakeApp(ns), ct));
        });

        await marker.MarkReadAsync(["ENTRY-1"]);

        Assert.Equal(OutlookMailReadMarker.DefaultTimeout, observedLimit);
        Assert.False(item.UnRead);
        Assert.Equal(1, item.SaveCount);
    }

    [Fact]
    public async Task Skips_Save_when_item_is_already_read()
    {
        var item = new FakeMailItem(unread: false);
        var ns = new FakeNamespace(id => id == "ENTRY-2" ? item : null);
        var marker = new OutlookMailReadMarker((work, ct, _) => Task.FromResult(work(new FakeApp(ns), ct)));

        await marker.MarkReadAsync(["ENTRY-2"]);

        Assert.False(item.UnRead);
        Assert.Equal(0, item.SaveCount);
    }

    [Fact]
    public async Task Handles_lookup_error_and_continues_to_next_item_without_logging_mail_content()
    {
        var second = new FakeMailItem(unread: true);
        var log = new List<string>();
        var ns = new FakeNamespace(id => id == "MISSING"
            ? throw new COMException("Subject: confidential budget", MapiNotFound)
            : id == "ENTRY-3" ? second : null);
        var marker = new OutlookMailReadMarker((work, ct, _) => Task.FromResult(work(new FakeApp(ns), ct)), log: log.Add);

        await marker.MarkReadAsync(["MISSING", "ENTRY-3"]);

        Assert.False(second.UnRead);
        Assert.Equal(1, second.SaveCount);
        Assert.Single(log);
        Assert.Contains("0x8004010F", log[0]);
        Assert.DoesNotContain("confidential", log[0]);
    }

    [Fact]
    public async Task Handles_closed_Outlook_and_empty_ids_silently()
    {
        var invoked = false;
        var log = new List<string>();
        var marker = new OutlookMailReadMarker((_, _, _) =>
        {
            invoked = true;
            throw new OutlookUnavailableException(OutlookStatus.NotRunning, "Outlook is closed.");
        }, log: log.Add);

        await marker.MarkReadAsync([]);
        Assert.False(invoked);

        await marker.MarkReadAsync(["ENTRY-4"]);
        Assert.True(invoked);
        Assert.Empty(log);
    }
}
