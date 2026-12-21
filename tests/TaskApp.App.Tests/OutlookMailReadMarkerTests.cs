using System.Runtime.InteropServices;
using TaskApp.Core;
using TaskApp.Outlook.Com;
using TaskApp.Outlook.Mapping;

namespace TaskApp.App.Tests;

public sealed class OutlookMailReadMarkerTests
{
    [Fact]
    public async Task Explicit_read_reports_only_saved_changes_and_undo_restores_only_those()
    {
        var unread = new FakeMailItem(true);
        var read = new FakeMailItem(false);
        var ns = new FakeNamespace(id => id == "a" ? unread : read);
        var marker = new OutlookMailReadMarker((work, ct, limit) =>
        {
            Assert.Equal(TimeSpan.FromSeconds(5), limit);
            return Task.FromResult(work(new FakeApp(ns), ct));
        });
        var result = await marker.MarkReadWithResultAsync(["a", "b", " a "]);
        Assert.Equal(MailReadStatus.Ok, result.Status);
        Assert.Equal(["a"], result.ChangedIds);
        Assert.False(unread.UnRead);
        Assert.Equal(MailReadStatus.Ok, (await marker.MarkUnreadAsync(result.ChangedIds)).Status);
        Assert.True(unread.UnRead);
        Assert.Equal(2, unread.SaveCount);
        Assert.False(read.UnRead);
        Assert.Equal(0, read.SaveCount);
    }

    [Fact]
    public async Task Explicit_changes_report_closed_Outlook_and_partial_failures()
    {
        var closed = new OutlookMailReadMarker((_, _, _) =>
            throw new OutlookUnavailableException(OutlookStatus.NotRunning, "closed"));
        Assert.Equal(MailReadStatus.NotRunning, (await closed.MarkReadWithResultAsync(["a"])).Status);
        Assert.Equal(MailReadStatus.NotRunning, (await closed.MarkUnreadAsync(["a"])).Status);
        var ns = new FakeNamespace(id => new FakeMailItem(true) { SaveError = id == "a" ? new COMException() : null });
        var marker = new OutlookMailReadMarker((work, ct, _) => Task.FromResult(work(new FakeApp(ns), ct)));
        var result = await marker.MarkReadWithResultAsync(["a", "b"]);
        Assert.Equal(MailReadStatus.Unavailable, result.Status);
        Assert.Equal(["b"], result.ChangedIds);
        Assert.Equal(["a"], result.FailedIds);
    }

    [Fact]
    public async Task Explicit_batches_are_urgent_and_separate_missing_from_unchanged()
    {
        var priorities = new List<bool>();
        var ns = new FakeNamespace(id => id switch
        {
            "0" => null,
            "1" => throw new COMException("", MapiNotFound),
            "2" => throw new COMException("", unchecked((int)0x80040107)),
            _ => new FakeMailItem(false)
        });
        var marker = new OutlookMailReadMarker((work, ct, _, urgent) =>
        {
            priorities.Add(urgent);
            return Task.FromResult(work(new FakeApp(ns), ct));
        });
        var result = await marker.MarkReadWithResultAsync(Enumerable.Range(0, 21).Select(i => i.ToString()).ToArray());
        Assert.Equal(["0", "1", "2"], result.MissingIds);
        Assert.Equal(18, result.AlreadyInStateIds.Count);
        Assert.Empty(result.FailedIds);
        await marker.MarkUnreadAsync(["3"]);
        await marker.MarkReadAsync(["3"]);
        Assert.Equal([true, true, true, false], priorities);
    }

    [Fact]
    public async Task Timeout_waits_for_a_save_already_in_progress()
    {
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var item = new FakeMailItem(true) { Saving = () => { saving.SetResult(); release.Wait(TimeSpan.FromSeconds(10)); } };
        var marker = new OutlookMailReadMarker(async (work, ct, limit) =>
        {
            _ = Task.Run(() => work(new FakeApp(new FakeNamespace(id => item)), ct));
            await saving.Task;
            throw new TimeoutException();
        });
        var pending = marker.MarkReadWithResultAsync(["a"]);
        await saving.Task.WaitAsync(TimeSpan.FromSeconds(5));
        release.Set();
        Assert.Equal(["a"], (await pending).ChangedIds);
    }

    private const int MapiNotFound = unchecked((int)0x8004010F);

    public sealed class FakeMailItem(bool unread)
    {
        public bool UnRead { get; set; } = unread;
        public int SaveCount { get; private set; }
        public Exception? SaveError { get; init; }
        public Action? Saving { get; init; }
        public void Save()
        {
            Saving?.Invoke();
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
