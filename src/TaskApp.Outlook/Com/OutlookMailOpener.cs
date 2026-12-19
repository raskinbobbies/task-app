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
public sealed partial class OutlookMailOpener : IMailOpener
{
    /// <summary>A click must not leave the owner waiting: Outlook busy or on a dialog gives up after this.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long "open latest" may search the thread (conversation, then Inbox subfolders and Sent Items) before it gives
    /// up and opens the task's own mail, so a slow folder walk never uses up the whole open timeout.
    /// </summary>
    public static readonly TimeSpan DefaultLatestSearchBudget = TimeSpan.FromSeconds(3);

    private const int AsfwAny = -1;
    private const int OlFolderDeletedItems = 3;
    private const int OlFolderSentMail = 5;
    private const int OlFolderInbox = 6;
    private const int MaxFallbackItems = 500;
    private const string PrDeliveryTime = "http://schemas.microsoft.com/mapi/proptag/0x0E060040";
    private const string PrMessageFlags = "http://schemas.microsoft.com/mapi/proptag/0x0E070003";
    private const string PrParentEntryId = "http://schemas.microsoft.com/mapi/proptag/0x0E090102";
    private const int MsgFlagUnsent = 0x08;
    private static readonly string[] ExtraTableColumns = ["ReceivedTime", "SentOn", "StoreID", "SenderName", PrDeliveryTime, PrMessageFlags, PrParentEntryId];
    private static readonly string[] PrimaryDateColumns = ["ReceivedTime", PrDeliveryTime, "SentOn"];
    private static readonly string[] FallbackDateColumns = ["CreationTime", "LastModificationTime"];
    private readonly Func<Func<object, CancellationToken, MailOpenResult>, CancellationToken, TimeSpan, bool, Task<MailOpenResult>> _run;
    private readonly Action _allowForeground;
    private readonly TimeSpan _timeout;
    private readonly Action<string> _log; // the app log: HRESULTs and error types only, never mail data
    private readonly TimeZoneInfo _zone;

    public OutlookMailOpener(OutlookConnection outlook, TimeSpan? timeout = null, Action<string>? log = null, TimeZoneInfo? zone = null)
        : this((work, ct, limit, urgent) => outlook.InvokeAsync((app, token) => work((object)app, token), ct, limit, urgent), AllowForeground, timeout, log, zone)
    {
    }

    /// <summary>For tests: <paramref name="run"/> stands in for the Outlook thread (it gets the work, the token and the limit).</summary>
    public OutlookMailOpener(Func<Func<object, MailOpenResult>, CancellationToken, TimeSpan, Task<MailOpenResult>> run,
        Action? allowForeground = null, TimeSpan? timeout = null, Action<string>? log = null, TimeZoneInfo? zone = null)
        : this((work, ct, limit, _) => run(app => work(app, ct), ct, limit), allowForeground, timeout, log, zone)
    {
    }

    /// <summary>
    /// For tests: <paramref name="run"/> stands in for <see cref="OutlookConnection.InvokeAsync{T}(Func{dynamic, CancellationToken, T}, CancellationToken, TimeSpan?, bool)"/>:
    /// it gets the work, the caller's token, the limit and whether the call is urgent, and passes the work its own token
    /// (the connection's fires on timeout too).
    /// </summary>
    internal OutlookMailOpener(Func<Func<object, CancellationToken, MailOpenResult>, CancellationToken, TimeSpan, bool, Task<MailOpenResult>> run,
        Action? allowForeground, TimeSpan? timeout = null, Action<string>? log = null, TimeZoneInfo? zone = null)
    {
        _run = run;
        _allowForeground = allowForeground ?? (() => { });
        _timeout = timeout ?? DefaultTimeout;
        _log = log ?? (_ => { });
        _zone = zone ?? TimeZoneInfo.Local;
    }

    /// <summary>For tests: the search budget of <see cref="OpenLatestInThreadAsync"/> (see <see cref="DefaultLatestSearchBudget"/>).</summary>
    internal TimeSpan LatestSearchBudget { get; init; } = DefaultLatestSearchBudget;

    public Task<MailOpenResult> OpenAsync(string entryId, CancellationToken cancellationToken) =>
        RunOpenAsync(entryId, (app, ct) => Display(app, entryId, ct), "outlook open", cancellationToken);

    public Task<MailOpenResult> OpenLatestInThreadAsync(string entryId, CancellationToken cancellationToken) =>
        RunOpenAsync(entryId, (app, ct) => DisplayLatest(app, entryId, ct), "outlook open latest", cancellationToken);

    /// <summary>Opens a thread mail in the store it was read from (it may be filed in another store or folder).</summary>
    public Task<MailOpenResult> OpenAsync(string entryId, string? storeId, CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(storeId)
            ? OpenAsync(entryId, cancellationToken)
            : RunOpenAsync(entryId, (app, ct) => DisplayIn(app, entryId, storeId, ct), "outlook open in store", cancellationToken);

    /// <summary>
    /// The mails of <paramref name="entryId"/>'s conversation, oldest first: sender, subject, time and where it is, never
    /// a body. When Outlook's conversation knows no other mail, the Inbox (with its subfolders, bounded) and Sent Items
    /// are searched by conversation id. Empty when Outlook is closed, slow or the thread can't be read; throws only for
    /// the caller's own cancellation. Queued as normal (not urgent) work: a walk over several folders must never run
    /// inside a long mail read's <see cref="OutlookConnection.Yield"/>, where it would starve that read and could reset
    /// the connection under it. Only the owner's click to open a mail is urgent.
    /// </summary>
    public async Task<IReadOnlyList<ThreadEmail>> GetThreadEmailsAsync(string entryId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return [];
        IReadOnlyList<ThreadEmail> found = [];
        try
        {
            await _run((app, ct) =>
            {
                found = ReadThread(app, entryId, ct);
                return MailOpenResult.Opened;
            }, cancellationToken, _timeout, false).ConfigureAwait(false);
            return found;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OutlookUnavailableException) { return []; }
        catch (Exception e)
        {
            Log($"outlook thread mails: failed ({e.GetType().Name})");
            return [];
        }
    }

    private async Task<MailOpenResult> RunOpenAsync(string entryId, Func<object, CancellationToken, MailOpenResult> work, string label, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return MailOpenResult.NotFound;
        try
        {
            try { _allowForeground(); } // now, while the click still gives Task the foreground, not after the queue
            catch (Exception e) when (e is not OperationCanceledException) { } // only a raised window is lost
            // Urgent: runs between the items of a long mail read instead of behind it.
            return await _run(work, cancellationToken, _timeout, true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OutlookUnavailableException e)
        {
            Log($"{label}: unavailable (status={e.Status}, inner={e.InnerException?.GetType().Name ?? "none"}, hr=0x{(e.InnerException?.HResult ?? e.HResult):X8})");
            return e.Status == OutlookStatus.NotRunning ? MailOpenResult.NotRunning : MailOpenResult.Unavailable;
        }
        catch (Exception e)
        {
            Log($"{label}: failed ({e.GetType().Name}) -> {MailOpenResult.Unavailable}");
            return MailOpenResult.Unavailable;
        }
    }

    /// <summary>STA thread only.</summary>
    private MailOpenResult Display(dynamic app, string entryId, CancellationToken cancellationToken)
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
            return ShowItem(item, cancellationToken);
        }
        finally { Com.Release(item); Com.Release(ns); }
    }

    /// <summary>STA thread only: the store's copy first, then the bare id (classified as <see cref="Display"/> does).</summary>
    private MailOpenResult DisplayIn(dynamic app, string entryId, string storeId, CancellationToken cancellationToken)
    {
        object? ns = null, item = null;
        try
        {
            ns = app.GetNamespace("MAPI");
            try { item = ((dynamic)ns!).GetItemFromID(entryId, storeId); }
            catch (Exception e) when (Com.IsLookupError(e) || e is RuntimeBinderException or MissingMemberException) { item = null; }
            if (item is not null) return ShowItem(item, cancellationToken);
        }
        finally { Com.Release(item); Com.Release(ns); }
        return Display(app, entryId, cancellationToken);
    }

    /// <summary>STA thread only: the thread's mails (see <see cref="GetThreadEmailsAsync"/>).</summary>
    private IReadOnlyList<ThreadEmail> ReadThread(dynamic app, string entryId, CancellationToken cancellationToken)
    {
        object? ns = null, item = null;
        try
        {
            ns = app.GetNamespace("MAPI");
            try { item = ((dynamic)ns!).GetItemFromID(entryId); }
            catch (Exception e) when (Com.IsLookupError(e)) { return []; }
            if (item is null) return [];

            var deletedItemsEntryId = TryGetDefaultFolderEntryId(ns!, OlFolderDeletedItems);
            var sentItemsEntryId = TryGetDefaultFolderEntryId(ns!, OlFolderSentMail);
            var conv = ReadConversation(item, cancellationToken);
            var all = new List<ThreadCandidate>(conv.Rows);
            if (conv.RowCount <= 1 && TryGetMember(() => ((dynamic)item).ConversationID) is string conversationId
                && !string.IsNullOrWhiteSpace(conversationId))
                all.AddRange(ReadByConversationId(ns!, conversationId, cancellationToken).Rows);

            var emails = ThreadSelection.Emails(all, deletedItemsEntryId, sentItemsEntryId);
            Log($"outlook thread mails: rows={conv.RowCount} mails={emails.Count}");
            return emails;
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

            var target = ResolveLatest(ns!, item, entryId, "outlook open latest", cancellationToken, out latestItem);
            return ShowItem(target, cancellationToken);
        }
        finally { Com.Release(latestItem); Com.Release(item); Com.Release(ns); }
    }

    /// <summary>
    /// STA thread only: the newest mail of <paramref name="item"/>'s thread, or <paramref name="item"/> itself when the
    /// search finds none, fails (any non-fatal error) or runs past <see cref="LatestSearchBudget"/>. A newer item found is handed back in
    /// <paramref name="latestItem"/> for the caller to release. The caller's own timeout or cancel goes on to the caller.
    /// </summary>
    private object ResolveLatest(object ns, object item, string entryId, string label, CancellationToken cancellationToken, out object? latestItem)
    {
        latestItem = null;
        try
        {
            LatestMatch latest;
            using (var searchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                searchCts.CancelAfter(LatestSearchBudget);
                try
                {
                    latest = FindLatestEntryId(ns, item, searchCts.Token);
                    // The last COM call may have outlasted the budget and returned empty without a checkpoint.
                    if (!cancellationToken.IsCancellationRequested) searchCts.Token.ThrowIfCancellationRequested();
                }
                // Only the search ran out: use the task's own mail.
                catch (OperationCanceledException) when (searchCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    Log($"{label}: search over budget fallback=True");
                    return item;
                }
            }
            var target = item;
            var fellBack = false;
            if (!string.IsNullOrEmpty(latest.EntryId) && !string.Equals(latest.EntryId, entryId, StringComparison.OrdinalIgnoreCase))
            {
                latestItem = TryGetItem(ns, latest.EntryId, latest.StoreId);
                if (latestItem is not null) target = latestItem;
                else fellBack = true;
            }
            else if (string.IsNullOrEmpty(latest.EntryId))
            {
                fellBack = true;
            }

            Log($"{label}: rows={latest.RowCount} switched={target != item} fallback={fellBack}");
            return target;
        }
        // The task's own mail is the one "Open in Outlook" already shows.
        catch (Exception e) when (!Com.IsFatal(e) && e is not OperationCanceledException)
        {
            Log($"{label}: resolve latest failed ({e.GetType().Name} 0x{e.HResult:X8}), falling back to task mail");
            return item;
        }
    }

    /// <summary>
    /// STA thread only. Checks the token last thing before <c>Display</c>: an open that already timed out (and told the
    /// owner so) must not pop up a window afterwards.
    /// </summary>
    private static MailOpenResult ShowItem(object item, CancellationToken cancellationToken)
    {
        object? inspector = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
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
        var deletedItemsEntryId = TryGetDefaultFolderEntryId(ns, OlFolderDeletedItems);
        var convMatch = Pick(ReadConversation(item, cancellationToken), deletedItemsEntryId);
        if (convMatch.RowCount > 1) return convMatch;

        var conversationId = TryGetMember(() => ((dynamic)item).ConversationID) as string;
        if (string.IsNullOrWhiteSpace(conversationId)) return convMatch;

        var folderMatch = Pick(ReadByConversationId(ns, conversationId, cancellationToken), deletedItemsEntryId);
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

    private static LatestMatch Pick(ThreadRead read, string? deletedItemsEntryId) =>
        ThreadSelection.Latest(read.Rows, deletedItemsEntryId) is { } best
            ? new LatestMatch(best.EntryId, best.StoreId, best.Timestamp, read.RowCount)
            : new LatestMatch(null, null, DateTime.MinValue, read.RowCount);

    /// <summary>What one or more tables gave: the rows kept and how many were read (skipped ones too).</summary>
    private sealed record ThreadRead(List<ThreadCandidate> Rows, int RowCount)
    {
        public static ThreadRead Empty => new([], 0);
    }

    private ThreadRead ReadConversation(object item, CancellationToken cancellationToken)
    {
        object? conv = null, table = null;
        try
        {
            try { conv = ((dynamic)item).GetConversation(); }
            catch (COMException e) when (!Com.IsFatal(e)) { return ThreadRead.Empty; }
            if (conv is null) return ThreadRead.Empty;

            try { table = ((dynamic)conv).GetTable(); }
            catch (COMException e) when (!Com.IsFatal(e)) { return ThreadRead.Empty; }
            if (table is null) return ThreadRead.Empty;

            return ReadTable(table, defaultStoreId: null, fromSent: false, cancellationToken);
        }
        finally
        {
            Com.Release(table);
            Com.Release(conv);
        }
    }

    /// <summary>
    /// The conversation's mails by <c>[ConversationID]</c>: the Inbox, then its subfolders (breadth first, bounded by
    /// <see cref="ThreadSelection.MaxSubfolderDepth"/> and <see cref="ThreadSelection.MaxSubfolders"/>), then Sent Items.
    /// </summary>
    private ThreadRead ReadByConversationId(object ns, string conversationId, CancellationToken cancellationToken)
    {
        var filter = BuildConversationFilter(conversationId);
        var rows = new List<ThreadCandidate>();
        var count = 0;
        void Add(ThreadRead read)
        {
            rows.AddRange(read.Rows);
            count += read.RowCount;
        }

        object? inbox = null;
        try
        {
            inbox = TryGetDefaultFolder(ns, OlFolderInbox);
            if (inbox is not null)
            {
                Add(ReadFolder(inbox, filter, fromSent: false, cancellationToken));
                cancellationToken.ThrowIfCancellationRequested();
                ThreadSelection.Walk(inbox, ListSubfolders, folder => Add(ReadFolder(folder, filter, fromSent: false, cancellationToken)),
                    Com.Release, ThreadSelection.MaxSubfolderDepth, ThreadSelection.MaxSubfolders, cancellationToken);
            }
        }
        finally { Com.Release(inbox); }

        cancellationToken.ThrowIfCancellationRequested();
        object? sent = null;
        try
        {
            sent = TryGetDefaultFolder(ns, OlFolderSentMail);
            if (sent is not null) Add(ReadFolder(sent, filter, fromSent: true, cancellationToken));
        }
        finally { Com.Release(sent); }

        return new ThreadRead(rows, count);
    }

    private static object? TryGetDefaultFolder(object ns, int folderType)
    {
        try { return ((dynamic)ns).GetDefaultFolder(folderType); }
        catch (Exception e) when (IsRowLookupError(e)) { return null; }
    }

    /// <summary>A folder's direct subfolders (at most <see cref="ThreadSelection.MaxSubfolders"/>); empty when they can't be read.</summary>
    private static IReadOnlyList<object> ListSubfolders(object folder)
    {
        var list = new List<object>();
        object? children = null;
        try
        {
            children = ((dynamic)folder).Folders;
            if (children is null) return list;
            var count = AsInt(TryGetMember(() => ((dynamic)children).Count)) ?? 0;
            for (var i = 1; i <= count && list.Count < ThreadSelection.MaxSubfolders; i++)
            {
                object? child = null;
                try { child = ((dynamic)children).Item(i); }
                catch (Exception e) when (IsRowLookupError(e)) { child = null; }
                if (child is not null) list.Add(child);
            }
        }
        catch (Exception e) when (IsRowLookupError(e)) { }
        finally { Com.Release(children); }
        return list;
    }

    private ThreadRead ReadFolder(object folder, string filter, bool fromSent, CancellationToken cancellationToken)
    {
        object? table = null;
        try
        {
            var folderStoreId = TryGetMember(() => ((dynamic)folder).StoreID) as string;
            try { table = ((dynamic)folder).GetTable(filter); }
            catch (Exception e) when (IsRowLookupError(e)) { table = null; }

            if (table is not null)
                return ReadTable(table, folderStoreId, fromSent, cancellationToken);

            return ReadRestrictedItems(folder, filter, folderStoreId, fromSent, cancellationToken);
        }
        finally { Com.Release(table); }
    }

    private ThreadRead ReadTable(object table, string? defaultStoreId, bool fromSent, CancellationToken cancellationToken)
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

            var rows = new List<ThreadCandidate>();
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
                        // Cheap checks first: a meeting or a draft never needs its other columns read.
                        if (!string.IsNullOrEmpty(messageClass)
                            && !messageClass.StartsWith("IPM.Note", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (RowInt(row, PrMessageFlags) is { } flags && (flags & MsgFlagUnsent) != 0)
                            continue;

                        var rowId = RowString(row, "EntryID");
                        if (string.IsNullOrWhiteSpace(rowId)) continue;

                        rows.Add(new ThreadCandidate(rowId, RowString(row, "StoreID") ?? defaultStoreId, RowTimestamp(row), messageClass,
                            Unsent: false, ParentEntryId: RowEntryId(row, PrParentEntryId, "ParentEntryID"),
                            Sender: RowString(row, "SenderName"), Subject: RowString(row, "Subject"), FromSentFolder: fromSent));
                    }
                    finally { Com.Release(row); }
                }
            }
            catch (COMException e) when (!Com.IsFatal(e)) { }
            return new ThreadRead(rows, rowCount);
        }
        finally
        {
            foreach (var col in addedColumns) Com.Release(col);
            Com.Release(columns);
        }
    }

    private ThreadRead ReadRestrictedItems(object folder, string filter, string? defaultStoreId, bool fromSent, CancellationToken cancellationToken)
    {
        object? items = null, restricted = null, cur = null;
        try
        {
            try
            {
                items = ((dynamic)folder).Items;
                if (items is null) return ThreadRead.Empty;
                restricted = ((dynamic)items).Restrict(filter);
                if (restricted is null) return ThreadRead.Empty;
                cur = ((dynamic)restricted).GetFirst();
            }
            catch (Exception e) when (IsRowLookupError(e)) { return ThreadRead.Empty; }

            var rows = new List<ThreadCandidate>();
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
                        rows.Add(new ThreadCandidate(rowId, TryGetMember(() => ((dynamic)cur).StoreID) as string ?? defaultStoreId,
                            ItemTimestamp(cur), messageClass,
                            Sender: TryGetMember(() => ((dynamic)cur).SenderName) as string,
                            Subject: TryGetMember(() => ((dynamic)cur).Subject) as string, FromSentFolder: fromSent));
                    }
                }

                object? next = null;
                try { next = ((dynamic)restricted).GetNext(); }
                catch (Exception e) when (IsRowLookupError(e)) { next = null; }
                Com.Release(cur);
                cur = next;
            }

            return new ThreadRead(rows, rowCount);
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

    private static string? TryGetDefaultFolderEntryId(object ns, int folderType)
    {
        object? folder = null;
        try
        {
            folder = ((dynamic)ns).GetDefaultFolder(folderType);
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
    internal static void AllowForeground()
    {
        try { AllowSetForegroundWindow(AsfwAny); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
