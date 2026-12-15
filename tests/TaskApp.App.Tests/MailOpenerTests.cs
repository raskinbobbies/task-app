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
