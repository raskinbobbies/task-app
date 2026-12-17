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
    private const int OlFolderDeletedItems = 3;
    private const int OlFolderSentMail = 5;
    private const int OlFolderInbox = 6;
    private const int MaxFallbackItems = 500;
    private const string PrDeliveryTime = "http://schemas.microsoft.com/mapi/proptag/0x0E060040";
    private const string PrMessageFlags = "http://schemas.microsoft.com/mapi/proptag/0x0E070003";
    private const string PrParentEntryId = "http://schemas.microsoft.com/mapi/proptag/0x0E090102";
    private const int MsgFlagUnsent = 0x08;
    private static readonly string[] ExtraTableColumns = ["ReceivedTime", "SentOn", "StoreID", PrDeliveryTime, PrMessageFlags, PrParentEntryId];
    private static readonly string[] PrimaryDateColumns = ["ReceivedTime", PrDeliveryTime, "SentOn"];
    private static readonly string[] FallbackDateColumns = ["CreationTime", "LastModificationTime"];
    private readonly Func<Func<object, CancellationToken, MailOpenResult>, CancellationToken, TimeSpan, Task<MailOpenResult>> _run;
    private readonly Action _allowForeground;
    private readonly TimeSpan _timeout;
    private readonly Action<string> _log; // the app log: HRESULTs and error types only, never mail data
    private readonly TimeZoneInfo _zone;

    public OutlookMailOpener(OutlookConnection outlook, TimeSpan? timeout = null, Action<string>? log = null, TimeZoneInfo? zone = null)
        : this((work, ct, limit) => outlook.InvokeAsync((app, token) => work((object)app, token), ct, limit, urgent: true), AllowForeground, timeout, log, zone)
    {
    }

    /// <summary>For tests: <paramref name="run"/> stands in for the Outlook thread (it gets the work, the token and the limit).</summary>
    public OutlookMailOpener(Func<Func<object, MailOpenResult>, CancellationToken, TimeSpan, Task<MailOpenResult>> run,
        Action? allowForeground = null, TimeSpan? timeout = null, Action<string>? log = null, TimeZoneInfo? zone = null)
        : this((work, ct, limit) => run(app => work(app, ct), ct, limit), allowForeground, timeout, log, zone)
    {
    }

    private OutlookMailOpener(Func<Func<object, CancellationToken, MailOpenResult>, CancellationToken, TimeSpan, Task<MailOpenResult>> run,
        Action? allowForeground, TimeSpan? timeout, Action<string>? log, TimeZoneInfo? zone)
    {
        _run = run;
        _allowForeground = allowForeground ?? (() => { });
        _timeout = timeout ?? DefaultTimeout;
        _log = log ?? (_ => { });
        _zone = zone ?? TimeZoneInfo.Local;
    }

    public Task<MailOpenResult> OpenAsync(string entryId, CancellationToken cancellationToken) =>
        RunOpenAsync(entryId, (app, _) => Display(app, entryId), "outlook open", cancellationToken);

    public Task<MailOpenResult> OpenLatestInThreadAsync(string entryId, CancellationToken cancellationToken) =>
        RunOpenAsync(entryId, (app, ct) => DisplayLatest(app, entryId, ct), "outlook open latest", cancellationToken);

    private async Task<MailOpenResult> RunOpenAsync(string entryId, Func<object, CancellationToken, MailOpenResult> work, string label, CancellationToken cancellationToken)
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
    private MailOpenResult DisplayLatest(dynamic app, string entryId, CancellationToken cancellationToken)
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
            var latest = FindLatestEntryId(ns!, item, cancellationToken);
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

    private readonly record struct LatestMatch(string? EntryId, string? StoreId, DateTime Timestamp, int RowCount);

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

    private LatestMatch FindLatestEntryId(object ns, object item, CancellationToken cancellationToken)
    {
        var deletedItemsEntryId = TryGetDeletedItemsEntryId(ns);
        var convMatch = FindLatestFromConversation(item, deletedItemsEntryId, cancellationToken);
        if (convMatch.RowCount > 1) return convMatch;

        var conversationId = TryGetMember(() => ((dynamic)item).ConversationID) as string;
        if (string.IsNullOrWhiteSpace(conversationId)) return convMatch;

        var folderMatch = FindLatestByConversationId(ns, conversationId, deletedItemsEntryId, cancellationToken);
        if (folderMatch.RowCount == 0) return convMatch;

        var totalRows = convMatch.RowCount + folderMatch.RowCount;
        if (string.IsNullOrEmpty(folderMatch.EntryId))
            return convMatch with { RowCount = totalRows };

        if (!string.IsNullOrEmpty(convMatch.EntryId))
        {
            return folderMatch.Timestamp > convMatch.Timestamp
                ? folderMatch with { RowCount = totalRows }
                : convMatch with { RowCount = totalRows };
        }

        var origTime = ItemTimestamp(item);
        return origTime == DateTime.MinValue || folderMatch.Timestamp > origTime
            ? folderMatch with { RowCount = totalRows }
            : new LatestMatch(null, null, DateTime.MinValue, totalRows);
    }

    private LatestMatch FindLatestFromConversation(object item, string? deletedItemsEntryId, CancellationToken cancellationToken)
    {
        object? conv = null, table = null;
        try
        {
            try { conv = ((dynamic)item).GetConversation(); }
            catch (COMException e) when (!Com.IsFatal(e)) { return default; }
            if (conv is null) return default;

            try { table = ((dynamic)conv).GetTable(); }
            catch (COMException e) when (!Com.IsFatal(e)) { return default; }
            if (table is null) return default;

            return ReadLatestFromTable(table, deletedItemsEntryId, defaultStoreId: null, cancellationToken);
        }
        finally
        {
            Com.Release(table);
            Com.Release(conv);
        }
    }

    private LatestMatch FindLatestByConversationId(object ns, string conversationId, string? deletedItemsEntryId, CancellationToken cancellationToken)
    {
        var filter = BuildConversationFilter(conversationId);
        var inbox = FindLatestFromFolder(ns, OlFolderInbox, filter, deletedItemsEntryId, cancellationToken);
        var sent = FindLatestFromFolder(ns, OlFolderSentMail, filter, deletedItemsEntryId, cancellationToken);
        var totalRows = inbox.RowCount + sent.RowCount;

        if (string.IsNullOrEmpty(inbox.EntryId))
            return sent with { RowCount = totalRows };
        if (string.IsNullOrEmpty(sent.EntryId))
            return inbox with { RowCount = totalRows };

        return sent.Timestamp > inbox.Timestamp
            ? sent with { RowCount = totalRows }
            : inbox with { RowCount = totalRows };
    }

    private LatestMatch FindLatestFromFolder(object ns, int folderType, string filter, string? deletedItemsEntryId, CancellationToken cancellationToken)
    {
        object? folder = null, table = null;
        try
        {
            try { folder = ((dynamic)ns).GetDefaultFolder(folderType); }
            catch (Exception e) when (IsRowLookupError(e)) { return default; }
            if (folder is null) return default;

            var folderStoreId = TryGetMember(() => ((dynamic)folder).StoreID) as string;
            try { table = ((dynamic)folder).GetTable(filter); }
            catch (Exception e) when (IsRowLookupError(e)) { table = null; }

            if (table is not null)
                return ReadLatestFromTable(table, deletedItemsEntryId, folderStoreId, cancellationToken);

            return ReadLatestFromRestrictedItems(folder, filter, folderStoreId, cancellationToken);
        }
        finally
        {
            Com.Release(table);
            Com.Release(folder);
        }
    }

    private LatestMatch ReadLatestFromTable(object table, string? deletedItemsEntryId, string? defaultStoreId, CancellationToken cancellationToken)
    {
        object? columns = null;
        var addedColumns = new List<object>(ExtraTableColumns.Length);
        try
        {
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
                while (rowCount < MaxFallbackItems && !(bool)((dynamic)table).EndOfTable)
                {
                    cancellationToken.ThrowIfCancellationRequested();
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

                        if (!string.IsNullOrEmpty(deletedItemsEntryId)
                            && RowEntryId(row, PrParentEntryId, "ParentEntryID") is { } parentId
                            && string.Equals(parentId, deletedItemsEntryId, StringComparison.OrdinalIgnoreCase))
                            continue;

                        var rowId = RowString(row, "EntryID");
                        if (string.IsNullOrWhiteSpace(rowId)) continue;

                        var time = RowTimestamp(row);
                        if (bestId is null || time > bestTime)
                        {
                            bestId = rowId;
                            bestStoreId = RowString(row, "StoreID") ?? defaultStoreId;
                            bestTime = time;
                        }
                    }
                    finally { Com.Release(row); }
                }
            }
            catch (COMException e) when (!Com.IsFatal(e)) { }
            return new LatestMatch(bestId, bestStoreId, bestTime, rowCount);
        }
        finally
        {
            foreach (var col in addedColumns) Com.Release(col);
            Com.Release(columns);
        }
    }

    private LatestMatch ReadLatestFromRestrictedItems(object folder, string filter, string? defaultStoreId, CancellationToken cancellationToken)
    {
        object? items = null, restricted = null, cur = null;
        try
        {
            try
            {
                items = ((dynamic)folder).Items;
                if (items is null) return default;
                restricted = ((dynamic)items).Restrict(filter);
                if (restricted is null) return default;
                cur = ((dynamic)restricted).GetFirst();
            }
            catch (Exception e) when (IsRowLookupError(e)) { return default; }

            string? bestId = null, bestStoreId = null;
            var bestTime = DateTime.MinValue;
            var rowCount = 0;

            while (cur is not null && rowCount < MaxFallbackItems)
            {
                cancellationToken.ThrowIfCancellationRequested();
                rowCount++;
                var messageClass = TryGetMember(() => ((dynamic)cur).MessageClass) as string;
                var isMail = string.IsNullOrEmpty(messageClass)
                    || messageClass.StartsWith("IPM.Note", StringComparison.OrdinalIgnoreCase);

                if (isMail && !IsDraftItem(cur))
                {
                    var rowId = TryGetMember(() => ((dynamic)cur).EntryID) as string;
                    if (!string.IsNullOrWhiteSpace(rowId))
                    {
                        var time = ItemTimestamp(cur);
                        if (bestId is null || time > bestTime)
                        {
                            bestId = rowId;
                            bestStoreId = TryGetMember(() => ((dynamic)cur).StoreID) as string ?? defaultStoreId;
                            bestTime = time;
                        }
                    }
                }

                object? next = null;
                try { next = ((dynamic)restricted).GetNext(); }
                catch (Exception e) when (IsRowLookupError(e)) { next = null; }
                Com.Release(cur);
                cur = next;
            }

            return new LatestMatch(bestId, bestStoreId, bestTime, rowCount);
        }
        finally
        {
            Com.Release(cur);
            Com.Release(restricted);
            Com.Release(items);
        }
    }

    private static string BuildConversationFilter(string conversationId) =>
        $"[ConversationID] = '{conversationId.Replace("'", "''")}'";

    private static string? TryGetDeletedItemsEntryId(object ns)
    {
        object? folder = null;
        try
        {
            folder = ((dynamic)ns).GetDefaultFolder(OlFolderDeletedItems);
            return folder is null ? null : TryGetMember(() => ((dynamic)folder).EntryID) as string;
        }
        catch (Exception e) when (IsRowLookupError(e)) { return null; }
        finally { Com.Release(folder); }
    }

    private static bool IsDraftItem(object item)
    {
        if (TryGetMember(() => ((dynamic)item).Sent) is bool sent)
            return !sent;

        object? accessor = null;
        try
        {
            accessor = ((dynamic)item).PropertyAccessor;
            if (accessor is null) return false;
            var flags = AsInt(((dynamic)accessor).GetProperty(PrMessageFlags));
            return flags is { } f && (f & MsgFlagUnsent) != 0;
        }
        catch (Exception e) when (IsRowLookupError(e)) { return false; }
        finally { Com.Release(accessor); }
    }

    private static bool IsRowLookupError(Exception e) =>
        e is (COMException or ArgumentException or KeyNotFoundException or RuntimeBinderException or MissingMemberException)
        && !Com.IsFatal(e);

    private static object? TryGetMember(Func<object?> read)
    {
        try { return read(); }
        catch (Exception e) when (IsRowLookupError(e)) { return null; }
    }

    private static object? RowValue(object row, string column)
    {
        try { return ((dynamic)row).Item(column); }
        catch (Exception e) when (e is RuntimeBinderException or MissingMemberException) { }
        catch (Exception e) when (IsRowLookupError(e)) { return null; }

        try { return ((dynamic)row)[column]; }
        catch (Exception e) when (IsRowLookupError(e)) { return null; }
    }

    private static string? RowString(object row, string column) => RowValue(row, column) as string;

    private static string? RowEntryId(object row, string primaryColumn, string fallbackColumn) =>
        AsEntryId(RowValue(row, primaryColumn)) ?? AsEntryId(RowValue(row, fallbackColumn));

    private static string? AsEntryId(object? value) => value switch
    {
        string s when !string.IsNullOrWhiteSpace(s) => s,
        byte[] { Length: > 0 } bytes => Convert.ToHexString(bytes),
        _ => null,
    };

    private static int? RowInt(object row, string column) => AsInt(RowValue(row, column));

    private static int? AsInt(object? value) => value switch
    {
        int i => i,
        long l => unchecked((int)l),
        uint u => unchecked((int)u),
        short s => s,
        _ => null,
    };

    private DateTime? RowDate(object row, string column) =>
        NormalizeDate(RowValue(row, column), isUtcColumn: string.Equals(column, PrDeliveryTime, StringComparison.OrdinalIgnoreCase));

    private DateTime? NormalizeDate(object? value, bool isUtcColumn) => value switch
    {
        DateTime { Year: > 1601 and < 4501 } dt => dt.Kind switch
        {
            DateTimeKind.Utc => dt,
            DateTimeKind.Local => dt.ToUniversalTime(),
            _ => isUtcColumn
                ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
                : DeliveryTime.FromLocal(dt, _zone).UtcDateTime,
        },
        DateTimeOffset { Year: > 1601 and < 4501 } dto => dto.UtcDateTime,
        _ => null,
    };

    private DateTime RowTimestamp(object row)
    {
        DateTime? best = null;
        foreach (var col in PrimaryDateColumns)
        {
            if (RowDate(row, col) is { } dt && (best is null || dt > best.Value))
                best = dt;
        }
        if (best is not null) return best.Value;

        foreach (var col in FallbackDateColumns)
        {
            if (RowDate(row, col) is { } dt)
                return dt;
        }
        return DateTime.MinValue;
    }

    private DateTime ItemTimestamp(object item)
    {
        DateTime? best = null;
        if (NormalizeDate(TryGetMember(() => ((dynamic)item).ReceivedTime), isUtcColumn: false) is { } received && (best is null || received > best.Value))
            best = received;
        if (NormalizeDate(TryGetMember(() => ((dynamic)item).SentOn), isUtcColumn: false) is { } sent && (best is null || sent > best.Value))
            best = sent;
        if (best is not null) return best.Value;

        if (NormalizeDate(TryGetMember(() => ((dynamic)item).CreationTime), isUtcColumn: false) is { } created)
            return created;
        if (NormalizeDate(TryGetMember(() => ((dynamic)item).LastModificationTime), isUtcColumn: false) is { } modified)
            return modified;
        return DateTime.MinValue;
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
