using System.Runtime.InteropServices;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Com;

/// <summary>
/// Shows one mail in an Outlook window (<c>Namespace.GetItemFromID(entryId).Display()</c>, then the inspector's
/// <c>Activate()</c>) on the connection's STA thread. Reads no mail content and changes nothing. <c>GetItemFromID</c>
/// without a store id resolves only in the default store, and an EntryID changes when a mail moves to a PST or archive
/// or is filed in another store: a miss shows up as a COM error. Only the "no such mail" errors (<see cref="ForLookupError"/>) are
/// <see cref="MailOpenResult.NotFound"/>; any other lookup error is <see cref="MailOpenResult.Unavailable"/>, and its
/// HRESULT is written to the app log (no mail data) so a surprising one can be reported and added.
/// Uses the running Outlook only: the connection never starts it (see <see cref="OutlookConnection"/>).
/// Windows keeps a background process from raising its windows, and Outlook is one when the owner clicks in Task, so
/// Task first lets any process take the foreground (it has it at the click), then Outlook raises the window itself.
/// </summary>
public sealed class OutlookMailOpener : IMailOpener
{
    /// <summary>A click must not leave the owner waiting: Outlook busy or on a dialog gives up after this.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private const int AsfwAny = -1;
    private const string PrDeliveryTime = "http://schemas.microsoft.com/mapi/proptag/0x0E060040";
    private readonly Func<Func<object, MailOpenResult>, CancellationToken, TimeSpan, Task<MailOpenResult>> _run;
    private readonly Action _allowForeground;
    private readonly TimeSpan _timeout;
    private readonly Action<string> _log; // the app log: HRESULTs and error types only, never mail data

    public OutlookMailOpener(OutlookConnection outlook, TimeSpan? timeout = null, Action<string>? log = null)
        : this((work, ct, limit) => outlook.InvokeAsync(app => work((object)app), ct, limit, urgent: true), AllowForeground, timeout, log)
    {
    }

    /// <summary>For tests: <paramref name="run"/> stands in for the Outlook thread (it gets the work, the token and the limit).</summary>
    public OutlookMailOpener(Func<Func<object, MailOpenResult>, CancellationToken, TimeSpan, Task<MailOpenResult>> run,
        Action? allowForeground = null, TimeSpan? timeout = null, Action<string>? log = null)
    {
        _run = run;
        _allowForeground = allowForeground ?? (() => { });
        _timeout = timeout ?? DefaultTimeout;
        _log = log ?? (_ => { });
    }

    public Task<MailOpenResult> OpenAsync(string entryId, CancellationToken cancellationToken) =>
        RunOpenAsync(entryId, app => Display(app, entryId), "outlook open", cancellationToken);

    public Task<MailOpenResult> OpenLatestInThreadAsync(string entryId, CancellationToken cancellationToken) =>
        RunOpenAsync(entryId, app => DisplayLatest(app, entryId), "outlook open latest", cancellationToken);

    private async Task<MailOpenResult> RunOpenAsync(string entryId, Func<object, MailOpenResult> work, string label, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return MailOpenResult.NotFound;
        try
        {
            try { _allowForeground(); } // now, while the click still gives Task the foreground, not after the queue
            catch (Exception e) when (e is not OperationCanceledException) { } // only a raised window is lost
            // Urgent: runs between the items of a long mail read instead of behind it.
            return await _run(work, cancellationToken, _timeout).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OutlookUnavailableException e)
        {
            return e.Status == OutlookStatus.NotRunning ? MailOpenResult.NotRunning : MailOpenResult.Unavailable;
        }
        catch (Exception e)
        {
            Log($"{label}: failed ({e.GetType().Name}) -> {MailOpenResult.Unavailable}");
            return MailOpenResult.Unavailable;
        }
    }

    /// <summary>STA thread only.</summary>
    private MailOpenResult Display(dynamic app, string entryId)
    {
        object? ns = null, item = null;
        try
        {
            ns = app.GetNamespace("MAPI");
            try { item = ((dynamic)ns!).GetItemFromID(entryId); }
            // A lost Outlook (fatal) and a guard refusal go on to the caller; any other COM error is classified.
            catch (Exception e) when (Com.IsLookupError(e))
            {
                var result = ForLookupError(e.HResult);
                Log($"outlook open: lookup failed 0x{e.HResult:X8} -> {result}");
                return result;
            }
            if (item is null) return MailOpenResult.NotFound;
            return ShowItem(item);
        }
        finally { Com.Release(item); Com.Release(ns); }
    }

    /// <summary>STA thread only: opens the newest mail in <paramref name="entryId"/>'s conversation, falling back to the item itself.</summary>
    private MailOpenResult DisplayLatest(dynamic app, string entryId)
    {
        object? ns = null, item = null, latestItem = null;
        try
        {
            ns = app.GetNamespace("MAPI");
            try { item = ((dynamic)ns!).GetItemFromID(entryId); }
            catch (Exception e) when (Com.IsLookupError(e))
            {
                var result = ForLookupError(e.HResult);
                Log($"outlook open latest: lookup failed 0x{e.HResult:X8} -> {result}");
                return result;
            }
            if (item is null) return MailOpenResult.NotFound;

            var target = item;
            var latestId = FindLatestEntryId(item);
            if (!string.IsNullOrEmpty(latestId) && !string.Equals(latestId, entryId, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    latestItem = ((dynamic)ns!).GetItemFromID(latestId);
                    if (latestItem is not null) target = latestItem;
                }
                catch (Exception e) when (Com.IsLookupError(e)) { } // fall back to the original item
            }

            return ShowItem(target);
        }
        finally { Com.Release(latestItem); Com.Release(item); Com.Release(ns); }
    }

    private static MailOpenResult ShowItem(object item)
    {
        object? inspector = null;
        try
        {
            ((dynamic)item).Display(false); // modeless: returns at once
            try
            {
                inspector = ((dynamic)item).GetInspector;
                ((dynamic)inspector!).Activate();
            }
            catch (COMException e) when (!Com.IsFatal(e)) { } // shown, only not raised: still opened
            return MailOpenResult.Opened;
        }
        finally { Com.Release(inspector); }
    }

    private static string? FindLatestEntryId(object item)
    {
        object? conv = null, table = null, columns = null, addedColumn = null;
        try
        {
            try { conv = ((dynamic)item).GetConversation(); }
            catch (COMException e) when (!Com.IsFatal(e)) { return null; }
            if (conv is null) return null;

            try { table = ((dynamic)conv).GetTable(); }
            catch (COMException e) when (!Com.IsFatal(e)) { return null; }
            if (table is null) return null;

            var hasDeliveryTime = false;
            try
            {
                columns = ((dynamic)table).Columns;
                if (columns is not null)
                {
                    addedColumn = ((dynamic)columns).Add(PrDeliveryTime);
                    hasDeliveryTime = true;
                }
            }
            catch (COMException e) when (!Com.IsFatal(e)) { }

            string? bestId = null;
            DateTime bestTime = DateTime.MinValue;
            try
            {
                while (!(bool)((dynamic)table).EndOfTable)
                {
                    object? row = null;
                    try
                    {
                        row = ((dynamic)table).GetNextRow();
                        if (row is null) break;

                        var messageClass = RowString(row, "MessageClass");
                        if (!string.IsNullOrEmpty(messageClass)
                            && !messageClass.StartsWith("IPM.Note", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var rowId = RowString(row, "EntryID");
                        if (string.IsNullOrWhiteSpace(rowId)) continue;

                        var time = (hasDeliveryTime ? RowDate(row, PrDeliveryTime) : null)
                            ?? RowDate(row, "CreationTime")
                            ?? RowDate(row, "LastModificationTime")
                            ?? DateTime.MinValue;

                        if (bestId is null || time > bestTime)
                        {
                            bestId = rowId;
                            bestTime = time;
                        }
                    }
                    finally { Com.Release(row); }
                }
            }
            catch (COMException e) when (!Com.IsFatal(e)) { }
            return bestId;
        }
        finally { Com.Release(addedColumn); Com.Release(columns); Com.Release(table); Com.Release(conv); }
    }

    private static object? RowValue(object row, string column)
    {
        try { return ((dynamic)row)[column]; }
        catch (Exception e) when (e is (COMException or ArgumentException or KeyNotFoundException) && !Com.IsFatal(e)) { return null; }
    }

    private static string? RowString(object row, string column) => RowValue(row, column) as string;

    private static DateTime? RowDate(object row, string column) => RowValue(row, column) switch
    {
        DateTime dt => dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : dt,
        DateTimeOffset dto => dto.UtcDateTime,
        _ => null,
    };

    private void Log(string line)
    {
        try { _log(line); }
        catch (Exception) { } // logging never decides the outcome
    }

    /// <summary>What a COM error from <c>GetItemFromID</c> means: only "no such mail" errors are NotFound (the hint
    /// says moved or deleted); anything else (a store that is offline, access denied, ...) is just Unavailable.</summary>
    public static MailOpenResult ForLookupError(int hresult) =>
        GoneProof.IsNoSuchMail(hresult) ? MailOpenResult.NotFound : MailOpenResult.Unavailable;

    /// <summary>Lets any process set the foreground window (the click gave Task the right to).</summary>
    private static void AllowForeground()
    {
        try { AllowSetForegroundWindow(AsfwAny); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
