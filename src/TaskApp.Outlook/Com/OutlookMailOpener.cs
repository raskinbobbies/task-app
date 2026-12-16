using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;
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
    private const string PrMessageFlags = "http://schemas.microsoft.com/mapi/proptag/0x0E070003";
    private const int MsgFlagUnsent = 0x08;
    private static readonly string[] ExtraTableColumns = ["ReceivedTime", "SentOn", "StoreID", PrDeliveryTime, PrMessageFlags];
    private static readonly string[] DateColumns = ["ReceivedTime", "SentOn", PrDeliveryTime, "CreationTime", "LastModificationTime"];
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
            var latest = FindLatestEntryId(item);
            var fellBack = false;
            if (!string.IsNullOrEmpty(latest.EntryId) && !string.Equals(latest.EntryId, entryId, StringComparison.OrdinalIgnoreCase))
            {
                latestItem = TryGetItem(ns!, latest.EntryId, latest.StoreId);
                if (latestItem is not null) target = latestItem;
                else fellBack = true;
            }
            else if (string.IsNullOrEmpty(latest.EntryId))
            {
                fellBack = true;
            }

            Log($"outlook open latest: rows={latest.RowCount} switched={target != item} fallback={fellBack}");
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

    private readonly record struct LatestMatch(string? EntryId, string? StoreId, int RowCount);

    private static object? TryGetItem(object ns, string entryId, string? storeId)
    {
        if (!string.IsNullOrWhiteSpace(storeId))
        {
            try
            {
                var withStore = ((dynamic)ns).GetItemFromID(entryId, storeId);
                if (withStore is not null) return withStore;
            }
            catch (Exception e) when (Com.IsLookupError(e) || e is RuntimeBinderException or MissingMemberException) { }
        }

        try { return ((dynamic)ns).GetItemFromID(entryId); }
        catch (Exception e) when (Com.IsLookupError(e)) { return null; }
    }

    private static LatestMatch FindLatestEntryId(object item)
    {
        object? conv = null, table = null, columns = null;
        var addedColumns = new List<object>(ExtraTableColumns.Length);
        try
        {
            try { conv = ((dynamic)item).GetConversation(); }
            catch (COMException e) when (!Com.IsFatal(e)) { return default; }
            if (conv is null) return default;

            try { table = ((dynamic)conv).GetTable(); }
            catch (COMException e) when (!Com.IsFatal(e)) { return default; }
            if (table is null) return default;

            try { columns = ((dynamic)table).Columns; }
            catch (COMException e) when (!Com.IsFatal(e)) { }
            if (columns is not null)
            {
                foreach (var colName in ExtraTableColumns)
                {
                    try
                    {
                        var col = ((dynamic)columns).Add(colName);
                        if (col is not null) addedColumns.Add(col);
                    }
                    catch (Exception e) when (e is (COMException or ArgumentException) && !Com.IsFatal(e)) { }
                }
            }

            string? bestId = null, bestStoreId = null;
            var bestTime = DateTime.MinValue;
            var rowCount = 0;
            try
            {
                while (!(bool)((dynamic)table).EndOfTable)
                {
                    object? row = null;
                    try
                    {
                        row = ((dynamic)table).GetNextRow();
                        if (row is null) break;
                        rowCount++;

                        var messageClass = RowString(row, "MessageClass");
                        if (!string.IsNullOrEmpty(messageClass)
                            && !messageClass.StartsWith("IPM.Note", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (RowInt(row, PrMessageFlags) is { } flags && (flags & MsgFlagUnsent) != 0)
                            continue;

                        var rowId = RowString(row, "EntryID");
                        if (string.IsNullOrWhiteSpace(rowId)) continue;

                        var time = RowTimestamp(row);
                        if (bestId is null || time > bestTime)
                        {
                            bestId = rowId;
                            bestStoreId = RowString(row, "StoreID");
                            bestTime = time;
                        }
                    }
                    finally { Com.Release(row); }
                }
            }
            catch (COMException e) when (!Com.IsFatal(e)) { }
            return new LatestMatch(bestId, bestStoreId, rowCount);
        }
        finally
        {
            foreach (var col in addedColumns) Com.Release(col);
            Com.Release(columns);
            Com.Release(table);
            Com.Release(conv);
        }
    }

    private static bool IsRowLookupError(Exception e) =>
        e is (COMException or ArgumentException or KeyNotFoundException or RuntimeBinderException or MissingMemberException)
        && !Com.IsFatal(e);

    private static object? RowValue(object row, string column)
    {
        try { return ((dynamic)row).Item(column); }
        catch (Exception e) when (e is RuntimeBinderException or MissingMemberException) { }
        catch (Exception e) when (IsRowLookupError(e)) { return null; }

        try { return ((dynamic)row)[column]; }
        catch (Exception e) when (IsRowLookupError(e)) { return null; }
    }

    private static string? RowString(object row, string column) => RowValue(row, column) as string;

    private static int? RowInt(object row, string column) => RowValue(row, column) switch
    {
        int i => i,
        long l => unchecked((int)l),
        uint u => unchecked((int)u),
        short s => s,
        _ => null,
    };

    private static DateTime? RowDate(object row, string column) => RowValue(row, column) switch
    {
        DateTime { Year: > 1601 and < 4501 } dt => dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : dt,
        DateTimeOffset { Year: > 1601 and < 4501 } dto => dto.UtcDateTime,
        _ => null,
    };

    private static DateTime RowTimestamp(object row)
    {
        DateTime? best = null;
        foreach (var col in DateColumns)
        {
            if (RowDate(row, col) is { } dt && (best is null || dt > best.Value))
                best = dt;
        }
        return best ?? DateTime.MinValue;
    }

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
