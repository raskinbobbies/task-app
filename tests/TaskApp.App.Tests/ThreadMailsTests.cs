using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.App.Now;
using TaskApp.Core;
using TaskApp.Outlook.Com;
using TaskApp.Outlook.Mapping;
using TaskApp.Ui;
using TaskApp.Ui.Now;
using static TaskApp.App.Tests.OpenLatestInThreadTests;

namespace TaskApp.App.Tests;

/// <summary>
/// <see cref="OutlookMailOpener.GetThreadEmailsAsync"/> and the Inbox-subfolder fallback of
/// <see cref="OutlookMailOpener.OpenLatestInThreadAsync"/>, on fake Outlook objects (no live Outlook).
/// </summary>
public class ThreadMailsComTests
{
    private const string PrParentEntryId = "http://schemas.microsoft.com/mapi/proptag/0x0E090102";
    private const string PrDeliveryTime = "http://schemas.microsoft.com/mapi/proptag/0x0E060040";
    private const int Deleted = 3, Sent = 5, Inbox = 6;
    private static readonly DateTime T1 = new(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T2 = new(2026, 12, 11, 14, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T3 = new(2026, 12, 12, 16, 0, 0, DateTimeKind.Utc);

    public sealed class FakeFolders(IReadOnlyList<object> folders)
    {
        public int Count => folders.Count;
        public object Item(int index) => folders[index - 1];
    }

    /// <summary>A folder with subfolders whose GetTable answers rows for a conversation filter.</summary>
    public sealed class TreeFolder(string entryId, string? storeId = null, IReadOnlyList<object>? rows = null, params TreeFolder[] children)
    {
        public string EntryID { get; } = entryId;
        public string? StoreID { get; } = storeId;
        public List<string> Filters { get; } = [];
        public FakeTable GetTable(string filter)
        {
            Filters.Add(filter);
            return new FakeTable(rows ?? []);
        }
        public FakeFolders Folders { get; } = new(children);
    }

    public sealed class TreeNamespace(Dictionary<string, FakeItem> items, Dictionary<int, TreeFolder> folders)
    {
        public object GetItemFromID(string id) => items.TryGetValue(id, out var item)
            ? item
            : throw System.Runtime.InteropServices.Marshal.GetExceptionForHR(unchecked((int)0x8004010F), new IntPtr(-1))!;
        public object GetItemFromID(string id, string storeId) => items.TryGetValue($"{storeId}:{id}", out var item) ? item : GetItemFromID(id);
        public TreeFolder GetDefaultFolder(int type) => folders.TryGetValue(type, out var f)
            ? f
            : throw new System.Runtime.InteropServices.COMException("No folder", unchecked((int)0x8004010F));
    }

    public sealed class TreeApp(TreeNamespace ns)
    {
        public TreeNamespace GetNamespace(string _) => ns;
    }

    private static OutlookMailOpener OpenerFor(object app) => new((work, _, _) => Task.FromResult(work(app)), () => { });

    private static FakeRow Row(string id, DateTime at, string sender, string subject, string? parent = null) => new(new()
    {
        ["EntryID"] = id, [PrDeliveryTime] = at, ["SenderName"] = sender, ["Subject"] = subject, ["MessageClass"] = "IPM.Note",
        [PrParentEntryId] = parent,
    });

    [Fact]
    public async Task Thread_mails_come_from_the_conversation_oldest_first_without_deleted_items_and_with_sent_marked()
    {
        var table = new FakeTable([
            Row("REPLY", T3, "Alex Rivera", "Re: Budget"),
            Row("ORIG", T1, "Priya Nair", "Budget"),
            Row("BIN", T2, "Sam Rivers", "Re: Budget", parent: "DELETED"),
            Row("MINE", T2, "Test Owner", "Re: Budget", parent: "SENT"),
            Row("ORIG", T1, "Priya Nair", "Budget"),
        ]);
        var orig = new FakeItem("ORIG", () => new FakeConversation(table));
        var ns = new TreeNamespace(new() { ["ORIG"] = orig }, new()
        {
            [Deleted] = new TreeFolder("DELETED"), [Sent] = new TreeFolder("SENT"), [Inbox] = new TreeFolder("INBOX"),
        });

        var emails = await OpenerFor(new TreeApp(ns)).GetThreadEmailsAsync("ORIG", CancellationToken.None);

        Assert.Equal(["ORIG", "MINE", "REPLY"], emails.Select(e => e.EntryId));
        Assert.Equal([false, true, false], emails.Select(e => e.IsSent));
        Assert.Equal(("Priya Nair", "Budget"), (emails[0].Sender, emails[0].Subject));
        Assert.Equal(new DateTimeOffset(T3), emails[2].ReceivedAt);
        Assert.Contains("SenderName", table.Columns.Added);
    }

    private static (TreeApp App, TreeFolder Inbox, TreeFolder Alpha, FakeItem Orig, FakeItem Reply) SubfolderThread()
    {
        var orig = new FakeItem("ORIG", () => null) { ConversationID = "conv-1", ReceivedTime = T1 };
        var reply = new FakeItem("REPLY");
        var alpha = new TreeFolder("ALPHA", "store-1", [Row("REPLY", T3, "Alex Rivera", "Re: Budget")]);
        var projects = new TreeFolder("PROJECTS", "store-1", null, alpha);
        var inbox = new TreeFolder("INBOX", "store-1", [Row("ORIG", T1, "Priya Nair", "Budget")], projects);
        var sent = new TreeFolder("SENT", "store-1", [Row("MINE", T2, "Test Owner", "Re: Budget")]);
        var ns = new TreeNamespace(new() { ["ORIG"] = orig, ["REPLY"] = reply, ["store-1:REPLY"] = reply },
            new() { [Inbox] = inbox, [Sent] = sent, [Deleted] = new TreeFolder("DELETED") });
        return (new TreeApp(ns), inbox, alpha, orig, reply);
    }

    [Fact]
    public async Task With_no_conversation_the_thread_is_found_in_Inbox_subfolders_and_Sent_Items()
    {
        var (app, inbox, alpha, _, _) = SubfolderThread();

        var emails = await OpenerFor(app).GetThreadEmailsAsync("ORIG", CancellationToken.None);

        Assert.Equal(["ORIG", "MINE", "REPLY"], emails.Select(e => e.EntryId));
        Assert.Equal([false, true, false], emails.Select(e => e.IsSent));
        Assert.Equal("store-1", emails[2].StoreId);
        Assert.Equal(["[ConversationID] = 'conv-1'"], alpha.Filters);
        Assert.Single(inbox.Filters);
    }

    [Fact]
    public async Task Latest_in_thread_opens_a_reply_filed_in_an_Inbox_subfolder()
    {
        var (app, _, _, orig, reply) = SubfolderThread();

        Assert.Equal(MailOpenResult.Opened, await OpenerFor(app).OpenLatestInThreadAsync("ORIG", CancellationToken.None));

        Assert.True(reply.Displayed);
        Assert.False(orig.Displayed);
    }

    [Fact]
    public async Task Outlook_closed_slow_or_missing_mail_gives_an_empty_thread()
    {
        var closed = new OutlookMailOpener((_, _, _) => throw new OutlookUnavailableException(OutlookStatus.NotRunning, "closed"), () => { });
        Assert.Empty(await closed.GetThreadEmailsAsync("ORIG", CancellationToken.None));

        var slow = new OutlookMailOpener((_, _, _) => throw new OutlookUnavailableException(OutlookStatus.Busy, "slow", new TimeoutException()), () => { });
        Assert.Empty(await slow.GetThreadEmailsAsync("ORIG", CancellationToken.None));

        var broken = new OutlookMailOpener((_, _, _) => throw new InvalidOperationException("boom"), () => { });
        Assert.Empty(await broken.GetThreadEmailsAsync("ORIG", CancellationToken.None));

        var (app, _, _, _, _) = SubfolderThread();
        Assert.Empty(await OpenerFor(app).GetThreadEmailsAsync("GONE", CancellationToken.None));
        Assert.Empty(await OpenerFor(app).GetThreadEmailsAsync("  ", CancellationToken.None));
    }

    [Fact]
    public async Task The_callers_cancellation_is_not_swallowed()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var opener = new OutlookMailOpener((_, ct, _) => Task.FromCanceled<MailOpenResult>(ct), () => { });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opener.GetThreadEmailsAsync("ORIG", cts.Token));
    }

    [Fact]
    public async Task A_thread_mail_opens_in_its_store_and_falls_back_to_the_bare_id()
    {
        var archived = new FakeItem("R1");
        var plain = new FakeItem("R2");
        var ns = new FakeNamespace(new() { ["archive:R1"] = archived, ["R2"] = plain });
        var opener = new OutlookMailOpener((work, _, _) => Task.FromResult(work(new FakeApp(ns))), () => { });

        Assert.Equal(MailOpenResult.Opened, await opener.OpenAsync("R1", "archive", CancellationToken.None));
        Assert.True(archived.Displayed);
        Assert.Contains(("R1", "archive"), ns.Lookups);

        Assert.Equal(MailOpenResult.Opened, await opener.OpenAsync("R2", "other-store", CancellationToken.None));
        Assert.True(plain.Displayed);

        Assert.Equal(MailOpenResult.NotFound, await opener.OpenAsync("GONE", "other-store", CancellationToken.None));
    }

    [Fact]
    public void AppSync_implements_the_thread_members_directly()
    {
        var map = typeof(TaskApp.App.Sync.AppSync).GetInterfaceMap(typeof(IMailOpener));
        foreach (var name in new[] { nameof(IMailOpener.GetThreadEmailsAsync) })
        {
            var idx = Array.FindIndex(map.InterfaceMethods, m => m.Name == name);
            Assert.True(map.TargetMethods[idx].DeclaringType == typeof(TaskApp.App.Sync.AppSync), name);
        }
        var withStore = Array.FindIndex(map.InterfaceMethods, m => m.Name == nameof(IMailOpener.OpenAsync) && m.GetParameters().Length == 3);
        Assert.True(map.TargetMethods[withStore].DeclaringType == typeof(TaskApp.App.Sync.AppSync));
    }
}

/// <summary>The detail timeline's thread mail rows: sender, subject and an Open button that opens that mail.</summary>
public sealed class DetailThreadEmailViewTests
{
    private static readonly DateTimeOffset Wed10am = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class ThreadOpener(IReadOnlyList<ThreadEmail> thread) : IMailOpener
    {
        public List<(string EntryId, string? StoreId)> Opened { get; } = [];
        public Task<MailOpenResult> OpenAsync(string entryId, CancellationToken ct) => OpenAsync(entryId, null, ct);
        public Task<MailOpenResult> OpenAsync(string entryId, string? storeId, CancellationToken ct)
        {
            Opened.Add((entryId, storeId));
            return Task.FromResult(MailOpenResult.Opened);
        }
        public Task<IReadOnlyList<ThreadEmail>> GetThreadEmailsAsync(string entryId, CancellationToken ct) => Task.FromResult(thread);
    }

    private static void RunAsync(Func<Task> test) => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var frame = new DispatcherFrame();
        Exception? failed = null;
        Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
        {
            try { await test(); }
            catch (Exception e) { failed = e; }
            finally { frame.Continue = false; }
        });
        Dispatcher.PushFrame(frame);
        if (failed is not null) ExceptionDispatchInfo.Throw(failed);
        return 0;
    });

    private static IEnumerable<T> All<T>(DependencyObject root, string id) where T : FrameworkElement
    {
        if (root is T match && AutomationProperties.GetAutomationId(match) == id) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var found in All<T>(VisualTreeHelper.GetChild(root, i), id)) yield return found;
    }

    private static bool IsShown(FrameworkElement element, FrameworkElement root)
    {
        for (DependencyObject? at = element; at is not null && at != root; at = VisualTreeHelper.GetParent(at))
            if (at is UIElement { Visibility: not Visibility.Visible }) return false;
        return true;
    }

    private static void Measure(FrameworkElement view)
    {
        view.Measure(new Size(680, 1400));
        view.Arrange(new Rect(0, 0, 680, 1400));
        view.UpdateLayout();
    }

    private static (TaskDetailViewModel Vm, TaskItem Task) Make(IMailOpener opener)
    {
        var clock = new FixedClock(Wed10am);
        var store = TaskStore.InMemory();
        var core = new CoreGateway(new TaskService(store, new CoreOptions(), clock));
        var at = Wed10am.AddDays(-2);
        var item = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Send the budget", Requester = "Priya Nair", SourceKind = SourceKind.Email,
            SourceIds = ["m-orig"], Direction = TaskDirection.Owed, State = TaskState.Active, CreatedAt = at, AskedAt = at, LastTouchedAt = at,
        };
        store.Save(item, TaskEventCause.Owner, at);
        var vm = new TaskDetailViewModel(core, clock);
        vm.UseMailOpener(opener);
        return (vm, item);
    }

    [Fact]
    public void Detail_thread_mail_rows_show_sender_and_subject_and_open_that_mail() => RunAsync(async () =>
    {
        var opener = new ThreadOpener(
        [
            new ThreadEmail("r-1", "store-1", "Alex Rivera", "Re: Budget", Wed10am.AddDays(-1), false),
            new ThreadEmail("r-2", "store-2", "Test Owner", "Re: Re: Budget", Wed10am.AddHours(-2), true),
        ]);
        var (vm, item) = Make(opener);
        var view = new TaskDetailView { DataContext = vm };
        await vm.OpenAsync(item.Id);
        await vm.ThreadMailsTask;
        Measure(view);

        var buttons = All<Button>(view, "Detail.Timeline.OpenEmail").Where(b => IsShown(b, view)).ToList();
        Assert.Equal(2, buttons.Count);
        Assert.All(buttons, b => Assert.Equal("Open this email in Outlook", b.ToolTip));
        var newest = Assert.IsType<TimelineLine>(buttons[0].DataContext);
        Assert.Equal(("r-2", TaskTimeline.SentByYou), (newest.EntryId, newest.EmailSender));
        Assert.Contains("You (Sent)", AutomationProperties.GetName(buttons[0]));

        buttons[1].Command.Execute(buttons[1].CommandParameter);
        await Task.Yield();
        Assert.Equal([("r-1", (string?)"store-1")], opener.Opened);

        // System lines keep their own look: the mail row's button never shows on them.
        var systemOpen = All<Button>(view, "Detail.OpenInOutlook").Where(b => IsShown(b, view)).ToList();
        Assert.All(systemOpen, b => Assert.False(((TimelineLine)b.DataContext).IsEmail));
    });

    [Fact]
    public void Detail_with_no_thread_shows_no_mail_rows() => RunAsync(async () =>
    {
        var (vm, item) = Make(new ThreadOpener([]));
        var view = new TaskDetailView { DataContext = vm };
        await vm.OpenAsync(item.Id);
        await vm.ThreadMailsTask;
        Measure(view);

        Assert.DoesNotContain(All<Button>(view, "Detail.Timeline.OpenEmail"), b => IsShown(b, view));
    });
}
