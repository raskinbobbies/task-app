using TaskApp.Core;
using TaskApp.Outlook.Com;
using TaskApp.Outlook.Mapping;

namespace TaskApp.App.Tests;

// Windows-only (the opener lives in the net10.0-windows Outlook project); no Outlook or window is needed.

public class MailOpenerTests
{
    private static OutlookMailOpener Opener(
        Func<Func<object, MailOpenResult>, CancellationToken, TimeSpan, Task<MailOpenResult>> run, Action? foreground = null) =>
        new(run, foreground ?? (() => { }));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_id_is_not_found_and_never_calls_Outlook(string id)
    {
        var called = false;
        var opener = Opener((_, _, _) => { called = true; return Task.FromResult(MailOpenResult.Opened); });

        Assert.Equal(MailOpenResult.NotFound, await opener.OpenAsync(id, CancellationToken.None));
        Assert.False(called);
    }

    [Fact]
    public async Task Foreground_is_granted_before_the_call_is_queued_and_the_limit_is_short()
    {
        var log = new List<string>();
        TimeSpan? limit = null;
        var opener = Opener((_, _, l) => { log.Add("call"); limit = l; return Task.FromResult(MailOpenResult.Opened); }, () => log.Add("foreground"));

        Assert.Equal(MailOpenResult.Opened, await opener.OpenAsync("AAA1", CancellationToken.None));
        Assert.Equal(["foreground", "call"], log);
        Assert.Equal(OutlookMailOpener.DefaultTimeout, limit);
        Assert.True(limit <= TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Outlook_not_running_and_other_unavailable_states_are_told_apart()
    {
        MailOpenResult Result(OutlookStatus status) => Opener((_, _, _) => throw new OutlookUnavailableException(status, "x"))
            .OpenAsync("AAA1", CancellationToken.None).GetAwaiter().GetResult();

        Assert.Equal(MailOpenResult.NotRunning, Result(OutlookStatus.NotRunning));
        Assert.Equal(MailOpenResult.Unavailable, Result(OutlookStatus.Busy));
        Assert.Equal(MailOpenResult.Unavailable, Result(OutlookStatus.Failed));
        Assert.Equal(MailOpenResult.Unavailable, Result(OutlookStatus.NewOutlookActive));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Any_other_exception_is_unavailable_not_a_crash()
    {
        var opener = Opener((_, _, _) => throw new InvalidOperationException("Test: broke"));

        Assert.Equal(MailOpenResult.Unavailable, await opener.OpenAsync("AAA1", CancellationToken.None));
    }

    [Fact]
    public async Task The_callers_cancellation_is_rethrown_but_a_timeout_is_just_unavailable()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var cancelled = Opener((_, ct, _) => Task.FromCanceled<MailOpenResult>(ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.OpenAsync("AAA1", cts.Token));

        var timedOut = Opener((_, _, _) => throw new OutlookUnavailableException(OutlookStatus.Busy, "slow", new TimeoutException()));
        Assert.Equal(MailOpenResult.Unavailable, await timedOut.OpenAsync("AAA1", CancellationToken.None));
    }

    [Fact]
    public async Task A_failing_foreground_grant_does_not_stop_the_open()
    {
        var opener = Opener((_, _, _) => Task.FromResult(MailOpenResult.Opened), () => throw new InvalidOperationException("Test"));

        Assert.Equal(MailOpenResult.Opened, await opener.OpenAsync("AAA1", CancellationToken.None));
    }

    [Theory]
    [InlineData(unchecked((int)0x8004010F), MailOpenResult.NotFound)]    // MAPI_E_NOT_FOUND
    [InlineData(unchecked((int)0x80040107), MailOpenResult.NotFound)]    // MAPI_E_INVALID_ENTRYID
    [InlineData(unchecked((int)0x80070057), MailOpenResult.NotFound)]    // E_INVALIDARG
    [InlineData(unchecked((int)0x80040115), MailOpenResult.Unavailable)] // MAPI_E_NETWORK_ERROR: a store that is offline
    [InlineData(unchecked((int)0x80070005), MailOpenResult.Unavailable)] // E_ACCESSDENIED
    [InlineData(unchecked((int)0x80004005), MailOpenResult.Unavailable)] // E_FAIL
    public void Only_no_such_mail_errors_from_the_lookup_are_not_found(int hresult, MailOpenResult expected) =>
        Assert.Equal(expected, OutlookMailOpener.ForLookupError(hresult));

    [Fact]
    public async Task Failures_are_written_to_the_log_without_mail_data_and_a_broken_log_changes_nothing()
    {
        var lines = new List<string>();
        var opener = new OutlookMailOpener((_, _, _) => throw new InvalidOperationException("Subject: secret plans"), () => { }, null, lines.Add);

        Assert.Equal(MailOpenResult.Unavailable, await opener.OpenAsync("AAA1", CancellationToken.None));
        Assert.Equal(["outlook open: failed (InvalidOperationException) -> Unavailable"], lines);
        Assert.DoesNotContain("secret", lines[0]);

        var broken = new OutlookMailOpener((_, _, _) => throw new InvalidOperationException("x"), () => { }, null, _ => throw new System.IO.IOException("disk full"));
        Assert.Equal(MailOpenResult.Unavailable, await broken.OpenAsync("AAA1", CancellationToken.None));
    }
}

/// <summary>Outlook's answer to a lookup by id, as late binding raises it: E_INVALIDARG comes as an ArgumentException.</summary>
public class StaleMailIdTests
{
    // Public: the dynamic calls in the Outlook project must be able to see them.
    public sealed class FakeApp(Exception lookup) { public FakeNamespace GetNamespace(string _) => new(lookup); }
    public sealed class FakeNamespace(Exception lookup)
    {
        public FakeFolder GetDefaultFolder(int _) => new();
        public object GetItemFromID(string _) => throw lookup;
        public object GetItemFromID(string _, string __) => throw lookup;
    }
    public sealed class FakeFolder { public string StoreID => "store-1"; }

    private static Exception Raised(int hresult) => System.Runtime.InteropServices.Marshal.GetExceptionForHR(hresult, new IntPtr(-1))!;
    private const int InvalidArg = unchecked((int)0x80070057), AccessDenied = unchecked((int)0x80070005);

    [Fact]
    public async Task A_malformed_id_is_no_such_mail_to_the_opener()
    {
        Assert.IsType<ArgumentException>(Raised(InvalidArg));
        var log = new List<string>();
        var opener = new OutlookMailOpener((work, _, _) => Task.FromResult(work(new FakeApp(Raised(InvalidArg)))), () => { }, null, log.Add);

        Assert.Equal(MailOpenResult.NotFound, await opener.OpenAsync("bad", CancellationToken.None));
        Assert.Equal("outlook open: lookup failed 0x80070057 -> NotFound", Assert.Single(log));
    }

    [Fact]
    public async Task A_malformed_id_is_a_failed_lookup_to_the_preview()
    {
        var log = new List<string>();
        var preview = new OutlookMailPreview((work, _, _) => Task.FromResult(work(new FakeApp(Raised(InvalidArg)))), log: log.Add);

        Assert.Null(await preview.GetAsync("bad", CancellationToken.None));
        Assert.Equal("outlook preview: lookup failed 0x80070057", Assert.Single(log));
    }

    [Fact]
    public void A_malformed_id_is_gone_to_the_gone_proof_but_access_denied_proves_nothing()
    {
        Assert.True(OutlookMailSource.Lookup(new FakeApp(Raised(InvalidArg)), "bad"));
        Assert.Throws<UnauthorizedAccessException>(() => OutlookMailSource.Lookup(new FakeApp(Raised(AccessDenied)), "AAA1"));
    }
}

public class OpenLatestInThreadTests
{
    private const string PrDeliveryTime = "http://schemas.microsoft.com/mapi/proptag/0x0E060040";
    private const string PrMessageFlags = "http://schemas.microsoft.com/mapi/proptag/0x0E070003";
    private const string PrParentEntryId = "http://schemas.microsoft.com/mapi/proptag/0x0E090102";
    private static readonly DateTime T1 = new(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T2 = new(2026, 12, 11, 14, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T3 = new(2026, 12, 12, 16, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T4 = new(2026, 12, 13, 18, 0, 0, DateTimeKind.Utc);

    public sealed class FakeInspector
    {
        public bool Activated { get; private set; }
        public void Activate() => Activated = true;
    }

    public sealed class FakeRow(Dictionary<string, object?> values)
    {
        public object? this[string name] => values.GetValueOrDefault(name);
    }

    /// <summary>Models Classic Outlook COM <c>Outlook.Row</c>: exposes <c>Item(string)</c> only, no C# indexer.</summary>
    public sealed class ComStyleRow(Dictionary<string, object?> values)
    {
        public object? Item(string name) => values.TryGetValue(name, out var v)
            ? v
            : throw new System.Runtime.InteropServices.COMException($"Unknown column {name}", unchecked((int)0x80070057));
    }

    public sealed class FakeColumns(HashSet<string>? reject = null)
    {
        public List<string> Added { get; } = [];
        public object? Add(string name)
        {
            if (reject is not null && reject.Contains(name))
                throw new System.Runtime.InteropServices.COMException($"Unsupported column {name}", unchecked((int)0x8004010F));
            Added.Add(name);
            return new object();
        }
    }

    public sealed class FakeTable(IReadOnlyList<object> rows, HashSet<string>? rejectColumns = null)
    {
        private int _index;
        public FakeColumns Columns { get; } = new(rejectColumns);
        public bool EndOfTable => _index >= rows.Count;
        public object GetNextRow() => rows[_index++];
    }

    public sealed class FakeConversation(FakeTable? table)
    {
        public FakeTable? GetTable() => table;
    }

    public sealed class FakePropertyAccessor(Dictionary<string, object?> props)
    {
        public object? GetProperty(string tag) => props.TryGetValue(tag, out var v)
            ? v
            : throw new System.Runtime.InteropServices.COMException($"Missing {tag}", unchecked((int)0x8004010F));
    }

    public sealed class FakeItem(string id, Func<object?>? getConversation = null)
    {
        public string Id { get; } = id;
        public string EntryID => Id;
        public string? StoreID { get; init; }
        public string? ConversationID { get; init; }
        public string MessageClass { get; init; } = "IPM.Note";
        public bool? Sent { get; init; } = true;
        public DateTime? ReceivedTime { get; init; }
        public DateTime? SentOn { get; init; }
        public DateTime? CreationTime { get; init; }
        public DateTime? LastModificationTime { get; init; }
        private FakePropertyAccessor? _propertyAccessor;
        public int PropertyAccessorReads { get; private set; }
        public FakePropertyAccessor? PropertyAccessor
        {
            get { PropertyAccessorReads++; return _propertyAccessor; }
            init => _propertyAccessor = value;
        }
        public bool Displayed { get; private set; }
        public FakeInspector GetInspector { get; } = new();
        public void Display(bool modal) => Displayed = true;
        public object? GetConversation() => getConversation?.Invoke();
    }

    public sealed class FakeItemsCollection(IReadOnlyList<FakeItem> items, Action<string>? onRestrict = null)
    {
        private int _index;
        public FakeItemsCollection Restrict(string filter)
        {
            onRestrict?.Invoke(filter);
            return new FakeItemsCollection(items);
        }
        public object? GetFirst()
        {
            _index = 0;
            return _index < items.Count ? items[_index++] : null;
        }
        public object? GetNext() => _index < items.Count ? items[_index++] : null;
    }

    public sealed class FakeFolder(string? entryId = null, string? storeId = null, Func<string, FakeTable?>? getTable = null, FakeItemsCollection? items = null)
    {
        public string? EntryID { get; } = entryId;
        public string? StoreID { get; } = storeId;
        public List<string> TableFilters { get; } = [];
        public FakeTable? GetTable(string filter)
        {
            TableFilters.Add(filter);
            if (getTable is null)
                throw new System.Runtime.InteropServices.COMException("GetTable unsupported", unchecked((int)0x80004005));
            return getTable(filter);
        }
        public FakeItemsCollection? Items { get; } = items;
    }

    public sealed class FakeNamespace(
        Dictionary<string, FakeItem> items,
        Dictionary<string, Exception>? errors = null,
        Dictionary<int, FakeFolder>? folders = null,
        Dictionary<int, Exception>? folderErrors = null)
    {
        public List<(string Id, string? StoreId)> Lookups { get; } = [];

        public object GetItemFromID(string id) => Lookup(id, null);

        public object GetItemFromID(string id, string storeId) => Lookup(id, storeId);

        public FakeFolder GetDefaultFolder(int folderType)
        {
            if (folderErrors is not null && folderErrors.TryGetValue(folderType, out var ex)) throw ex;
            if (folders is not null && folders.TryGetValue(folderType, out var folder)) return folder;
            throw new System.Runtime.InteropServices.COMException($"No folder {folderType}", unchecked((int)0x8004010F));
        }

        private object Lookup(string id, string? storeId)
        {
            Lookups.Add((id, storeId));
            var storeKey = storeId is not null ? $"{storeId}:{id}" : null;
            if (errors is not null && ((storeKey is not null && errors.TryGetValue(storeKey, out var ex)) || errors.TryGetValue(id, out ex))) throw ex;
            if (storeKey is not null && items.TryGetValue(storeKey, out var storeItem)) return storeItem;
            if (items.TryGetValue(id, out var item)) return item;
            throw System.Runtime.InteropServices.Marshal.GetExceptionForHR(unchecked((int)0x8004010F), new IntPtr(-1))!;
        }
    }

    public sealed class FakeApp(FakeNamespace ns)
    {
        public FakeNamespace GetNamespace(string _) => ns;
    }

    private static OutlookMailOpener OpenerFor(FakeApp app, Action<string>? log = null) =>
        new((work, _, _) => Task.FromResult(work(app)), () => { }, null, log);

    [Fact]
    public async Task Picks_newest_mail_in_conversation_and_skips_non_mail_classes()
    {
        var table = new FakeTable([
            new FakeRow(new() { ["EntryID"] = "OLD", ["CreationTime"] = T1, ["MessageClass"] = "IPM.Note" }),
            new FakeRow(new() { ["EntryID"] = "MEETING", [PrDeliveryTime] = T3, ["MessageClass"] = "IPM.Schedule.Meeting.Request" }),
            new FakeRow(new() { ["EntryID"] = "NEWEST", [PrDeliveryTime] = T2, ["CreationTime"] = T1, ["MessageClass"] = "IPM.Note.SMIME" }),
        ]);
        var oldItem = new FakeItem("OLD", () => new FakeConversation(table));
        var newestItem = new FakeItem("NEWEST");
        var opener = OpenerFor(new FakeApp(new FakeNamespace(new() { ["OLD"] = oldItem, ["NEWEST"] = newestItem })));

        Assert.Equal(MailOpenResult.Opened, await opener.OpenLatestInThreadAsync("OLD", CancellationToken.None));
        Assert.False(oldItem.Displayed);
        Assert.True(newestItem.Displayed);
        Assert.True(newestItem.GetInspector.Activated);
        Assert.Contains(PrDeliveryTime, table.Columns.Added);
    }

    [Fact]
    public async Task Falls_back_to_original_item_when_conversation_is_null_throws_or_table_is_empty()
    {
        var nullConv = new FakeItem("A1", () => null);
        var throwingConv = new FakeItem("A2", () => throw new System.Runtime.InteropServices.COMException("unsupported", unchecked((int)0x80004005)));
        var emptyTable = new FakeItem("A3", () => new FakeConversation(new FakeTable([])));
        var opener = OpenerFor(new FakeApp(new FakeNamespace(new() { ["A1"] = nullConv, ["A2"] = throwingConv, ["A3"] = emptyTable })));

        Assert.Equal(MailOpenResult.Opened, await opener.OpenLatestInThreadAsync("A1", CancellationToken.None));
        Assert.Equal(MailOpenResult.Opened, await opener.OpenLatestInThreadAsync("A2", CancellationToken.None));
        Assert.Equal(MailOpenResult.Opened, await opener.OpenLatestInThreadAsync("A3", CancellationToken.None));
        Assert.True(nullConv.Displayed);
        Assert.True(throwingConv.Displayed);
        Assert.True(emptyTable.Displayed);
    }

    [Fact]
    public async Task Falls_back_to_the_tasks_own_mail_when_the_latest_search_throws_a_non_fatal_COM_error()
    {
        // E_ACCESSDENIED from GetConversation escapes the search's own COMException catch.
        var orig = new FakeItem("ORIG", () => throw System.Runtime.InteropServices.Marshal.GetExceptionForHR(unchecked((int)0x80070005), new IntPtr(-1))!);
        var log = new List<string>();
        var opener = OpenerFor(new FakeApp(new FakeNamespace(new() { ["ORIG"] = orig })), log.Add);

        Assert.Equal(MailOpenResult.Opened, await opener.OpenLatestInThreadAsync("ORIG", CancellationToken.None));
        Assert.True(orig.Displayed);
        Assert.Equal(["outlook open latest: resolve latest failed (UnauthorizedAccessException 0x80070005), falling back to task mail"], log);
    }

    [Fact]
    public async Task Falls_back_to_original_item_when_winning_entry_id_cannot_be_resolved()
    {
        var table = new FakeTable([
            new FakeRow(new() { ["EntryID"] = "GONE", ["CreationTime"] = T2, ["MessageClass"] = "IPM.Note" }),
        ]);
        var orig = new FakeItem("ORIG", () => new FakeConversation(table));
        var opener = OpenerFor(new FakeApp(new FakeNamespace(new() { ["ORIG"] = orig })));

        Assert.Equal(MailOpenResult.Opened, await opener.OpenLatestInThreadAsync("ORIG", CancellationToken.None));
        Assert.True(orig.Displayed);
    }

    public sealed class ThrowingTable(bool throwOnEndOfTable)
    {
        public FakeColumns Columns { get; } = new();
        public bool EndOfTable => throwOnEndOfTable
            ? throw new System.Runtime.InteropServices.COMException("table error", unchecked((int)0x80004005))
            : false;
        public object GetNextRow() => throw new System.Runtime.InteropServices.COMException("row error", unchecked((int)0x80004005));
    }

    public sealed class ThrowingTableConversation(bool throwOnEndOfTable)
    {
        public ThrowingTable GetTable() => new(throwOnEndOfTable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Falls_back_to_original_item_without_hanging_when_table_iteration_throws(bool throwOnEndOfTable)
    {
        var orig = new FakeItem("ORIG", () => new ThrowingTableConversation(throwOnEndOfTable));
        var opener = OpenerFor(new FakeApp(new FakeNamespace(new() { ["ORIG"] = orig })));

        Assert.Equal(MailOpenResult.Opened, await opener.OpenLatestInThreadAsync("ORIG", CancellationToken.None));
        Assert.True(orig.Displayed);
    }

    [Fact]
    public async Task Returns_not_found_not_running_and_unavailable_on_errors()
    {
        var notFoundOpener = OpenerFor(new FakeApp(new FakeNamespace([])));
        Assert.Equal(MailOpenResult.NotFound, await notFoundOpener.OpenLatestInThreadAsync("MISSING", CancellationToken.None));
        Assert.Equal(MailOpenResult.NotFound, await notFoundOpener.OpenLatestInThreadAsync("   ", CancellationToken.None));

        var notRunning = new OutlookMailOpener((_, _, _) => throw new OutlookUnavailableException(OutlookStatus.NotRunning, "closed"), () => { });
        Assert.Equal(MailOpenResult.NotRunning, await notRunning.OpenLatestInThreadAsync("AAA1", CancellationToken.None));

        var unavailable = new OutlookMailOpener((_, _, _) => throw new InvalidOperationException("boom"), () => { });
        Assert.Equal(MailOpenResult.Unavailable, await unavailable.OpenLatestInThreadAsync("AAA1", CancellationToken.None));
    }

    [Fact]
    public async Task Reads_com_style_item_method_rows_and_survives_unsupported_columns()
    {
        var table = new FakeTable([
            new ComStyleRow(new() { ["EntryID"] = "OLD", ["ReceivedTime"] = T1, ["MessageClass"] = "IPM.Note" }),
            new ComStyleRow(new() { ["EntryID"] = "NEWEST", ["ReceivedTime"] = T3, ["MessageClass"] = "IPM.Note" }),
        ], rejectColumns: [PrDeliveryTime]);
        FakeItem oldItem = new("OLD", () => new FakeConversation(table)), newestItem = new("NEWEST");
        var log = new List<string>();
        var opener = OpenerFor(new FakeApp(new FakeNamespace(new() { ["OLD"] = oldItem, ["NEWEST"] = newestItem })), log.Add);

        Assert.Equal(MailOpenResult.Opened, await opener.OpenLatestInThreadAsync("OLD", CancellationToken.None));
        Assert.False(oldItem.Displayed);
        Assert.True(newestItem.Displayed);
        Assert.Subset(table.Columns.Added.ToHashSet(), new HashSet<string> { "ReceivedTime", "SentOn", "StoreID", PrMessageFlags });
        Assert.Contains("rows=2 switched=True fallback=False", Assert.Single(log));
    }

    [Fact]
    public async Task Sent_item_with_newer_SentOn_and_null_delivery_time_beats_older_received_mail()
    {
        var table = new FakeTable([
            new ComStyleRow(new() { ["EntryID"] = "RECV", ["ReceivedTime"] = T1, [PrDeliveryTime] = T1, ["MessageClass"] = "IPM.Note" }),
            new ComStyleRow(new() { ["EntryID"] = "SENT", ["ReceivedTime"] = new DateTime(4501, 1, 1), ["SentOn"] = T2, ["MessageClass"] = "IPM.Note" }),
        ]);
        FakeItem recv = new("RECV", () => new FakeConversation(table)), sent = new("SENT");
        var opener = OpenerFor(new FakeApp(new FakeNamespace(new() { ["RECV"] = recv, ["SENT"] = sent })));

        Assert.Equal(MailOpenResult.Opened, await opener.OpenLatestInThreadAsync("RECV", CancellationToken.None));
        Assert.False(recv.Displayed);
        Assert.True(sent.Displayed);
    }

    [Fact]
    public async Task Skips_unsaved_drafts_flagged_with_msgflag_unsent()
    {
        var table = new FakeTable([
            new ComStyleRow(new() { ["EntryID"] = "OLD", ["ReceivedTime"] = T1, [PrMessageFlags] = 0x01, ["MessageClass"] = "IPM.Note" }),
            new ComStyleRow(new() { ["EntryID"] = "SENT", ["SentOn"] = T2, [PrMessageFlags] = 0x01, ["MessageClass"] = "IPM.Note" }),
            new ComStyleRow(new() { ["EntryID"] = "DRAFT", ["LastModificationTime"] = T3, [PrMessageFlags] = 0x09, ["MessageClass"] = "IPM.Note" }),
        ]);
        FakeItem oldItem = new("OLD", () => new FakeConversation(table)), sentItem = new("SENT"), draftItem = new("DRAFT");
        var opener = OpenerFor(new FakeApp(new FakeNamespace(new() { ["OLD"] = oldItem, ["SENT"] = sentItem, ["DRAFT"] = draftItem })));

        Assert.Equal(MailOpenResult.Opened, await opener.OpenLatestInThreadAsync("OLD", CancellationToken.None));
        Assert.True(sentItem.Displayed);
        Assert.False(draftItem.Displayed);
    }

    [Fact]
    public async Task Passes_StoreID_to_GetItemFromID_when_present_and_falls_back_if_two_arg_lookup_fails()
    {
        var table = new FakeTable([
            new ComStyleRow(new() { ["EntryID"] = "OLD", ["ReceivedTime"] = T1, ["MessageClass"] = "IPM.Note" }),
            new ComStyleRow(new() { ["EntryID"] = "ARCHIVE", ["StoreID"] = "STORE-2", ["ReceivedTime"] = T2, ["MessageClass"] = "IPM.Note" }),
        ]);
        FakeItem oldItem = new("OLD", () => new FakeConversation(table)), archiveItem = new("ARCHIVE");
        var ns = new FakeNamespace(new() { ["OLD"] = oldItem, ["STORE-2:ARCHIVE"] = archiveItem });
        Assert.Equal(MailOpenResult.Opened, await OpenerFor(new FakeApp(ns)).OpenLatestInThreadAsync("OLD", CancellationToken.None));
        Assert.True(archiveItem.Displayed);
        Assert.Contains(("ARCHIVE", "STORE-2"), ns.Lookups);

        var table2 = new FakeTable([
            new ComStyleRow(new() { ["EntryID"] = "OLD2", ["ReceivedTime"] = T1, ["MessageClass"] = "IPM.Note" }),
            new ComStyleRow(new() { ["EntryID"] = "NEW2", ["StoreID"] = "BAD-STORE", ["ReceivedTime"] = T2, ["MessageClass"] = "IPM.Note" }),
        ]);
        FakeItem old2 = new("OLD2", () => new FakeConversation(table2)), new2 = new("NEW2");
        var notFound = System.Runtime.InteropServices.Marshal.GetExceptionForHR(unchecked((int)0x8004010F), new IntPtr(-1))!;
        var ns2 = new FakeNamespace(new() { ["OLD2"] = old2, ["NEW2"] = new2 }, new() { ["BAD-STORE:NEW2"] = notFound });
        Assert.Equal(MailOpenResult.Opened, await OpenerFor(new FakeApp(ns2)).OpenLatestInThreadAsync("OLD2", CancellationToken.None));
        Assert.True(new2.Displayed);
        Assert.Contains(("NEW2", "BAD-STORE"), ns2.Lookups);
        Assert.Contains(("NEW2", null), ns2.Lookups);
    }

    [Fact]
    public async Task Older_mail_with_newer_LastModificationTime_does_not_beat_newer_reply_ReceivedTime()
    {
        var table = new FakeTable([
            new ComStyleRow(new() { ["EntryID"] = "OLD", ["ReceivedTime"] = T1, ["LastModificationTime"] = T4, ["MessageClass"] = "IPM.Note" }),
            new ComStyleRow(new() { ["EntryID"] = "REPLY", ["ReceivedTime"] = T2, ["LastModificationTime"] = T2, ["MessageClass"] = "IPM.Note" }),
        ]);
        FakeItem oldItem = new("OLD", () => new FakeConversation(table)), replyItem = new("REPLY");
        var opener = OpenerFor(new FakeApp(new FakeNamespace(new() { ["OLD"] = oldItem, ["REPLY"] = replyItem })));

        Assert.Equal(MailOpenResult.Opened, await opener.OpenLatestInThreadAsync("OLD", CancellationToken.None));
        Assert.False(oldItem.Displayed);
        Assert.True(replyItem.Displayed);
    }

    [Fact]
    public async Task Falls_back_to_CreationTime_before_LastModificationTime_only_when_no_send_or_receive_time_exists()
    {
        var table = new FakeTable([
            new ComStyleRow(new() { ["EntryID"] = "OLD", ["CreationTime"] = T1, ["LastModificationTime"] = T4, ["MessageClass"] = "IPM.Note" }),
            new ComStyleRow(new() { ["EntryID"] = "NEW", ["CreationTime"] = T2, ["MessageClass"] = "IPM.Note" }),
        ]);
        FakeItem oldItem = new("OLD", () => new FakeConversation(table)), newItem = new("NEW");
        var opener = OpenerFor(new FakeApp(new FakeNamespace(new() { ["OLD"] = oldItem, ["NEW"] = newItem })));

        Assert.Equal(MailOpenResult.Opened, await opener.OpenLatestInThreadAsync("OLD", CancellationToken.None));
        Assert.False(oldItem.Displayed);
        Assert.True(newItem.Displayed);
    }

    [Fact]
    public async Task Skips_deleted_items_matching_default_deleted_items_folder_for_both_string_and_binary_parent_ids()
    {
        var deletedBytes = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        var deletedHex = Convert.ToHexString(deletedBytes);
        var table = new FakeTable([
            new ComStyleRow(new() { ["EntryID"] = "OLD", ["ReceivedTime"] = T1, [PrParentEntryId] = "INBOX-ID", ["MessageClass"] = "IPM.Note" }),
            new ComStyleRow(new() { ["EntryID"] = "LIVE", ["ReceivedTime"] = T2, [PrParentEntryId] = "INBOX-ID", ["MessageClass"] = "IPM.Note" }),
            new ComStyleRow(new() { ["EntryID"] = "DEL_STR", ["ReceivedTime"] = T3, [PrParentEntryId] = deletedHex.ToLowerInvariant(), ["MessageClass"] = "IPM.Note" }),
            new ComStyleRow(new() { ["EntryID"] = "DEL_BIN", ["ReceivedTime"] = T4, [PrParentEntryId] = deletedBytes, ["MessageClass"] = "IPM.Note" }),
        ]);
        FakeItem oldItem = new("OLD", () => new FakeConversation(table)),
            liveItem = new("LIVE"), delStr = new("DEL_STR"), delBin = new("DEL_BIN");
        var ns = new FakeNamespace(
            new() { ["OLD"] = oldItem, ["LIVE"] = liveItem, ["DEL_STR"] = delStr, ["DEL_BIN"] = delBin },
            folders: new() { [3] = new FakeFolder(entryId: deletedHex) });

        Assert.Equal(MailOpenResult.Opened, await OpenerFor(new FakeApp(ns)).OpenLatestInThreadAsync("OLD", CancellationToken.None));
        Assert.True(liveItem.Displayed);
        Assert.False(delStr.Displayed);
        Assert.False(delBin.Displayed);
    }

    [Fact]
    public async Task Fallback_searches_inbox_and_sent_by_ConversationID_when_GetConversation_returns_null()
    {
        var inboxTable = new FakeTable([
            new ComStyleRow(new() { ["EntryID"] = "ASK", ["ReceivedTime"] = T1, ["LastModificationTime"] = T4, ["MessageClass"] = "IPM.Note" }),
        ]);
        var sentTable = new FakeTable([
            new ComStyleRow(new() { ["EntryID"] = "REPLY", ["SentOn"] = T2, ["MessageClass"] = "IPM.Note" }),
            new ComStyleRow(new() { ["EntryID"] = "DRAFT", ["LastModificationTime"] = T3, [PrMessageFlags] = 0x08, ["MessageClass"] = "IPM.Note" }),
        ]);
        var inboxFolder = new FakeFolder(storeId: "STORE-1", getTable: _ => inboxTable);
        var sentFolder = new FakeFolder(storeId: "STORE-1", getTable: _ => sentTable);
        var ask = new FakeItem("ASK", () => null) { ConversationID = "CONV'42", ReceivedTime = T1 };
        var reply = new FakeItem("REPLY");
        var ns = new FakeNamespace(
            new() { ["ASK"] = ask, ["STORE-1:REPLY"] = reply },
            folders: new() { [6] = inboxFolder, [5] = sentFolder });

        Assert.Equal(MailOpenResult.Opened, await OpenerFor(new FakeApp(ns)).OpenLatestInThreadAsync("ASK", CancellationToken.None));
        Assert.False(ask.Displayed);
        Assert.True(reply.Displayed);
        Assert.Equal(["[ConversationID] = 'CONV''42'"], inboxFolder.TableFilters);
        Assert.Equal(["[ConversationID] = 'CONV''42'"], sentFolder.TableFilters);
    }

    [Fact]
    public async Task Fallback_triggers_when_GetConversation_returns_only_one_row_and_finds_newer_sent_mail()
    {
        var singleRowTable = new FakeTable([
            new ComStyleRow(new() { ["EntryID"] = "ASK", ["ReceivedTime"] = T1, ["MessageClass"] = "IPM.Note" }),
        ]);
        var sentTable = new FakeTable([
            new ComStyleRow(new() { ["EntryID"] = "SENT_NEW", ["SentOn"] = T3, ["MessageClass"] = "IPM.Note" }),
        ]);
        var ask = new FakeItem("ASK", () => new FakeConversation(singleRowTable)) { ConversationID = "CONV-1", ReceivedTime = T1 };
        var sentNew = new FakeItem("SENT_NEW");
        var ns = new FakeNamespace(
            new() { ["ASK"] = ask, ["SENT_NEW"] = sentNew },
            folders: new()
            {
                [6] = new FakeFolder(getTable: _ => new FakeTable([])),
                [5] = new FakeFolder(getTable: _ => sentTable),
            });

        Assert.Equal(MailOpenResult.Opened, await OpenerFor(new FakeApp(ns)).OpenLatestInThreadAsync("ASK", CancellationToken.None));
        Assert.False(ask.Displayed);
        Assert.True(sentNew.Displayed);
    }

    [Fact]
    public async Task Fallback_uses_Items_Restrict_when_folder_GetTable_throws_and_skips_drafts_and_non_mail()
    {
        var restrictFilters = new List<string>();
        var inboxItems = new FakeItemsCollection([
            new FakeItem("ASK") { ReceivedTime = T1, LastModificationTime = T4 },
            new FakeItem("MEETING") { ReceivedTime = T4, MessageClass = "IPM.Schedule.Meeting.Request" },
            new FakeItem("DRAFT_SENT_FALSE") { ReceivedTime = T4, Sent = false },
            new FakeItem("DRAFT_FLAGS") { ReceivedTime = T4, Sent = null, PropertyAccessor = new FakePropertyAccessor(new() { [PrMessageFlags] = 0x08 }) },
            new FakeItem("NEWER_INBOX") { ReceivedTime = T2 },
        ], restrictFilters.Add);
        var sentItems = new FakeItemsCollection([
            new FakeItem("NEWEST_SENT") { SentOn = T3 },
        ], restrictFilters.Add);

        var ask = new FakeItem("ASK", () => throw new System.Runtime.InteropServices.COMException("fail", unchecked((int)0x80004005)))
        {
            ConversationID = "CONV-99",
            ReceivedTime = T1,
        };
        var newestSent = new FakeItem("NEWEST_SENT");
        var ns = new FakeNamespace(
            new() { ["ASK"] = ask, ["NEWEST_SENT"] = newestSent },
            folders: new()
            {
                [6] = new FakeFolder(getTable: null, items: inboxItems),
                [5] = new FakeFolder(getTable: null, items: sentItems),
            });

        Assert.Equal(MailOpenResult.Opened, await OpenerFor(new FakeApp(ns)).OpenLatestInThreadAsync("ASK", CancellationToken.None));
        Assert.False(ask.Displayed);
        Assert.True(newestSent.Displayed);
        Assert.Equal(["[ConversationID] = 'CONV-99'", "[ConversationID] = 'CONV-99'"], restrictFilters);
    }

    [Fact]
    public async Task Fallback_does_not_switch_backwards_when_original_item_is_newer_than_inbox_and_sent_matches()
    {
        var inboxTable = new FakeTable([
            new ComStyleRow(new() { ["EntryID"] = "OLD_ASK", ["ReceivedTime"] = T1, ["MessageClass"] = "IPM.Note" }),
        ]);
        var origInSubfolder = new FakeItem("SUB_NEW", () => null) { ConversationID = "CONV-7", ReceivedTime = T3 };
        var oldAsk = new FakeItem("OLD_ASK");
        var ns = new FakeNamespace(
            new() { ["SUB_NEW"] = origInSubfolder, ["OLD_ASK"] = oldAsk },
            folders: new()
            {
                [6] = new FakeFolder(getTable: _ => inboxTable),
                [5] = new FakeFolder(getTable: _ => new FakeTable([])),
            });

        Assert.Equal(MailOpenResult.Opened, await OpenerFor(new FakeApp(ns)).OpenLatestInThreadAsync("SUB_NEW", CancellationToken.None));
        Assert.True(origInSubfolder.Displayed);
        Assert.False(oldAsk.Displayed);
    }

    [Fact]
    public async Task PrDeliveryTime_utc_and_ReceivedTime_local_unspecified_compare_in_utc()
    {
        // Machine in UTC+8:
        // - OLD has ReceivedTime = 10:00 local (Unspecified from COM) = 02:00 UTC.
        // - NEW has PrDeliveryTime = 05:00 UTC (Unspecified from COM) = 13:00 local (3h newer than OLD).
        // Naive comparison without per-column normalization would wrongly think 10:00 > 05:00.
        var plus8 = TimeZoneInfo.CreateCustomTimeZone("Test+8", TimeSpan.FromHours(8), "Test+8", "Test+8");
        var table = new FakeTable([
            new ComStyleRow(new() { ["EntryID"] = "OLD", ["ReceivedTime"] = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Unspecified), ["MessageClass"] = "IPM.Note" }),
            new ComStyleRow(new() { ["EntryID"] = "NEW", [PrDeliveryTime] = new DateTime(2026, 12, 10, 5, 0, 0, DateTimeKind.Unspecified), ["MessageClass"] = "IPM.Note" }),
        ]);
        var oldItem = new FakeItem("OLD", () => new FakeConversation(table));
        var newItem = new FakeItem("NEW");
        var ns = new FakeNamespace(new() { ["OLD"] = oldItem, ["NEW"] = newItem });
        var opener = new OutlookMailOpener((work, _, _) => Task.FromResult(work(new FakeApp(ns))), () => { }, zone: plus8);

        Assert.Equal(MailOpenResult.Opened, await opener.OpenLatestInThreadAsync("OLD", CancellationToken.None));
        Assert.False(oldItem.Displayed);
        Assert.True(newItem.Displayed);
    }

    [Fact]
    public async Task ReadLatestFromTable_caps_at_500_rows_and_honors_cancellation()
    {
        var rows = Enumerable.Range(0, 600)
            .Select(i => (object)new ComStyleRow(new()
            {
                ["EntryID"] = $"ROW_{i}",
                ["ReceivedTime"] = T1.AddMinutes(i),
                ["MessageClass"] = "IPM.Note",
            }))
            .ToList();
        var table = new FakeTable(rows);
        var ask = new FakeItem("ROW_0", () => new FakeConversation(table));
        var row499 = new FakeItem("ROW_499");
        var row599 = new FakeItem("ROW_599");
        var ns = new FakeNamespace(new() { ["ROW_0"] = ask, ["ROW_499"] = row499, ["ROW_599"] = row599 });
        var log = new List<string>();
        var opener = new OutlookMailOpener((work, _, _) => Task.FromResult(work(new FakeApp(ns))), () => { }, log: log.Add);

        Assert.Equal(MailOpenResult.Opened, await opener.OpenLatestInThreadAsync("ROW_0", CancellationToken.None));
        Assert.True(row499.Displayed);
        Assert.False(row599.Displayed);
        Assert.Contains("rows=500", Assert.Single(log));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelTable = new FakeTable(rows);
        var cancelAsk = new FakeItem("ROW_0", () => new FakeConversation(cancelTable));
        var cancelNs = new FakeNamespace(new() { ["ROW_0"] = cancelAsk });
        var cancelOpener = new OutlookMailOpener((work, _, _) => Task.FromResult(work(new FakeApp(cancelNs))), () => { });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelOpener.OpenLatestInThreadAsync("ROW_0", cts.Token));
        Assert.False(cancelAsk.Displayed);
    }

    [Fact]
    public async Task IsDraftItem_returns_false_immediately_when_Sent_is_true_without_reading_PropertyAccessor()
    {
        var sentItem = new FakeItem("SENT_ITEM") { Sent = true, ReceivedTime = T3 };
        var inboxItems = new FakeItemsCollection([sentItem]);
        var ask = new FakeItem("ASK", () => null) { ConversationID = "CONV-SENT", ReceivedTime = T1 };
        var ns = new FakeNamespace(
            new() { ["ASK"] = ask, ["SENT_ITEM"] = sentItem },
            folders: new()
            {
                [6] = new FakeFolder(getTable: null, items: inboxItems),
                [5] = new FakeFolder(getTable: _ => new FakeTable([])),
            });

        Assert.Equal(MailOpenResult.Opened, await OpenerFor(new FakeApp(ns)).OpenLatestInThreadAsync("ASK", CancellationToken.None));
        Assert.True(sentItem.Displayed);
        Assert.Equal(0, sentItem.PropertyAccessorReads);
    }

    [Fact]
    public void AppSync_implements_IMailOpener_OpenLatestInThreadAsync_directly()
    {
        var map = typeof(TaskApp.App.Sync.AppSync).GetInterfaceMap(typeof(IMailOpener));
        var idx = Array.FindIndex(map.InterfaceMethods, m => m.Name == nameof(IMailOpener.OpenLatestInThreadAsync));
        Assert.True(idx >= 0, "OpenLatestInThreadAsync not found in IMailOpener interface map");
        Assert.Equal(typeof(TaskApp.App.Sync.AppSync), map.TargetMethods[idx].DeclaringType);
    }
}
