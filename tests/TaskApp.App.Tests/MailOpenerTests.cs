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
    private static readonly DateTime T1 = new(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T2 = new(2026, 12, 11, 14, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T3 = new(2026, 12, 12, 16, 0, 0, DateTimeKind.Utc);

    public sealed class FakeInspector
    {
        public bool Activated { get; private set; }
        public void Activate() => Activated = true;
    }

    public sealed class FakeRow(Dictionary<string, object?> values)
    {
        public object? this[string name] => values.GetValueOrDefault(name);
    }

    public sealed class FakeColumns
    {
        public List<string> Added { get; } = [];
        public object? Add(string name) { Added.Add(name); return new object(); }
    }

    public sealed class FakeTable(IReadOnlyList<FakeRow> rows)
    {
        private int _index;
        public FakeColumns Columns { get; } = new();
        public bool EndOfTable => _index >= rows.Count;
        public FakeRow GetNextRow() => rows[_index++];
    }

    public sealed class FakeConversation(FakeTable? table)
    {
        public FakeTable? GetTable() => table;
    }

    public sealed class FakeItem(string id, Func<object?>? getConversation = null)
    {
        public string Id { get; } = id;
        public bool Displayed { get; private set; }
        public FakeInspector GetInspector { get; } = new();
        public void Display(bool modal) => Displayed = true;
        public object? GetConversation() => getConversation?.Invoke();
    }

    public sealed class FakeNamespace(Dictionary<string, FakeItem> items, Dictionary<string, Exception>? errors = null)
    {
        public object GetItemFromID(string id)
        {
            if (errors is not null && errors.TryGetValue(id, out var ex)) throw ex;
            if (items.TryGetValue(id, out var item)) return item;
            throw System.Runtime.InteropServices.Marshal.GetExceptionForHR(unchecked((int)0x8004010F), new IntPtr(-1))!;
        }
    }

    public sealed class FakeApp(FakeNamespace ns)
    {
        public FakeNamespace GetNamespace(string _) => ns;
    }

    private static OutlookMailOpener OpenerFor(FakeApp app) =>
        new((work, _, _) => Task.FromResult(work(app)), () => { });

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
}
