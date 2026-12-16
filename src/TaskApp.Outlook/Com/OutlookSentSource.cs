using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Com;

/// <summary>
/// Mail the owner sent (Outlook's Sent Items, <c>GetDefaultFolder(5)</c> of the default store) after a watermark, as
/// <see cref="SourceKind.Sent"/> messages, oldest first, capped at <c>maxItems</c> per read. Unguarded members (Class,
/// EntryID, Subject, SentOn, ConversationID) always; sender, "on behalf of", To/CC recipients and body only through
/// <see cref="GuardedMailReader.ReadSent"/> and the connection's one <see cref="OutlookConnection.Guard"/>, the Inbox's
/// gate, so the cap of two unattended prompts holds across both folders. With the gate closed an item is its unguarded
/// members only, as before the guarded read (F6 works the same). <c>owner</c> says who the owner is, for F6 rule 4
/// (<see cref="SentItems.FromWhom"/>). Read like the Inbox: one restricted STA call (Restrict on the sent time,
/// sorted by SentOn, GetFirst/GetNext), every COM object released before anything is yielded, the same
/// <see cref="OutlookMailSource.ReadTimeout"/>, <see cref="OutlookConnection.Yield"/> between items, no writes.
/// A missing Sent Items folder reads as empty with a skip note (<see cref="OptionalRead"/>). See docs/SENT-ITEMS.md.
/// With <c>flagged</c> (waiting on others on), flagged sent mail the mail source's To-Do read found is returned too,
/// whatever its folder or age (<see cref="FlaggedSentMail.Add"/>).
/// </summary>
/// <exception cref="OutlookUnavailableException">When Outlook can't be read.</exception>
public sealed class OutlookSentSource : IMessageSource
{
    private const int OlFolderSentMail = 5;
    private readonly OutlookConnection _outlook;
    private readonly TimeZoneInfo? _zone;
    private readonly int _maxItems;
    private readonly TimeProvider? _clock;
    private readonly Func<OwnerKeys>? _owner;
    private readonly FlaggedSentMail? _flagged;
    private readonly ReadCursor _cursor = new();

    // STA-thread only: kept in fields so GC never drops the COM event sink or the Sent Items collection RCW.
    private object? _watchedItems;
    private IConnectionPoint? _connectionPoint;
    private SentItemsEventSink? _sink;
    private int _cookie;

    public OutlookSentSource(OutlookConnection outlook, TimeZoneInfo? zone = null, int maxItems = 200, TimeProvider? clock = null,
        Func<OwnerKeys>? owner = null, FlaggedSentMail? flagged = null)
    {
        _outlook = outlook;
        _zone = zone;
        _maxItems = maxItems;
        _clock = clock;
        _owner = owner;
        _flagged = flagged;
        _outlook.OnConnectionLifecycle(AttachItemAdd, DetachItemAdd);
    }

    /// <summary>Raised on Outlook's STA thread when Classic Outlook adds an item to Sent Items (<c>Items.ItemAdd</c>).</summary>
    public event Action? SentItemAdded;

    /// <summary>Why items were skipped in the last read (unreadable, or the folder couldn't be read), with the reason.</summary>
    public IReadOnlyList<string> Skipped { get; private set; } = [];

    /// <summary>The last read stopped early (time budget, cap, a skipped minute, or no folder): the rest comes in the next sync.</summary>
    public bool Partial { get; private set; }
    public string? PartialNote { get; private set; }

    /// <summary>The last read's proof horizon, as <see cref="OutlookMailSource.ReadHorizon"/>. Null: read through.</summary>
    public DateTimeOffset? ReadHorizon { get; private set; }

    /// <summary>The last read's count and time, for the diagnostics line (<see cref="OutlookDiagnostics.SentLine"/>). Null before the first read.</summary>
    public SentReadStats? LastRead { get; private set; }

    public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var tz = _zone ?? TimeZoneInfo.Local;
        var culture = WindowsLocale.UserCulture();
        var skipped = new List<string>();
        var time = (_clock ?? TimeProvider.System).GetTimestamp();
        var from = _cursor.FilterFrom(since);
        var none = new FolderRead([], true); // the stand-in for a folder that couldn't be read
        // More than maxItems in one minute: a capped read can't move the watermark, so it is read again with a bigger cap.
        var (read, cap, gaveUp) = await MailMerge.ReadAdvancingAsync(c =>
        {
            skipped.Clear(); // skip notes once per item, not per re-read
            var filter = SentItems.SentFilter(from, culture);
            // The filter (a date, no mail data) goes in the skip note, so a Restrict that fails in some locale can be seen.
            return _outlook.InvokeAsync<FolderRead>((app, ct) => OptionalRead.Run(
                () => ReadFolder(app, filter, c, tz, _outlook, OutlookMailSource.Owner(_owner), skipped, ct),
                none, Com.IsFatal, skipped, $"{SentItems.UnavailableNote} (filter {filter})"),
                cancellationToken, OutlookMailSource.CallTimeout);
        }, since, tz, _maxItems);
        var unavailable = ReferenceEquals(read, none);
        var done = SentItems.Finish(read, unavailable, gaveUp, cap, since, from, tz, _cursor, OutlookMailSource.ReadTimeout);
        Skipped = skipped;
        (Partial, ReadHorizon, PartialNote) = (done.Partial, done.Horizon, done.Note);
        if (PartialNote is not null) Trace.TraceWarning(PartialNote); // local only
        LastRead = new SentReadStats(read.Items.Count, (_clock ?? TimeProvider.System).GetElapsedTime(time), Partial, skipped.Count, unavailable);
        var messages = _flagged is null ? done.Messages
            : FlaggedSentMail.Add(done.Messages, _flagged.Items, done.Partial, done.Horizon, since, tz);
        foreach (var message in messages) yield return message;
    }

    /// <summary>STA thread only. Subscribes to <c>olFolderSentMail.Items.ItemAdd</c> via COM <see cref="IConnectionPoint"/>.</summary>
    private void AttachItemAdd(dynamic app)
    {
        DetachItemAdd();
        object? ns = null, folder = null, items = null;
        IConnectionPoint? cp = null;
        var cookie = 0;
        try
        {
            ns = app.GetNamespace("MAPI");
            folder = ((dynamic)ns!).GetDefaultFolder(OlFolderSentMail);
            items = ((dynamic)folder!).Items;
            if (items is not IConnectionPointContainer cpc) return;
            var iid = typeof(IOutlookItemsEvents).GUID;
            cpc.FindConnectionPoint(ref iid, out cp);
            if (cp is null) return;
            var sink = new SentItemsEventSink(() => SentItemAdded?.Invoke());
            cp.Advise(sink, out cookie);
            _watchedItems = items;
            _connectionPoint = cp;
            _sink = sink;
            _cookie = cookie;
            items = null;
            cp = null;
        }
        catch (Exception e)
        {
            Trace.TraceWarning($"Sent Items ItemAdd hook failed: {e.Message}");
        }
        finally
        {
            if (cp is not null)
            {
                if (cookie != 0) try { cp.Unadvise(cookie); } catch { }
                Com.Release(cp);
            }
            Com.Release(items);
            Com.Release(folder);
            Com.Release(ns);
        }
    }

    /// <summary>STA thread only. Detaches the <c>ItemAdd</c> sink and releases the watched COM objects.</summary>
    private void DetachItemAdd()
    {
        var cp = _connectionPoint;
        var cookie = _cookie;
        var items = _watchedItems;
        _connectionPoint = null;
        _cookie = 0;
        _watchedItems = null;
        _sink = null;
        if (cp is not null)
        {
            if (cookie != 0) try { cp.Unadvise(cookie); } catch { }
            Com.Release(cp);
        }
        Com.Release(items);
    }

    /// <summary>STA thread only. Reads up to <paramref name="cap"/> sent mail items, releasing every COM object.</summary>
    private FolderRead ReadFolder(dynamic app, string filter, int cap, TimeZoneInfo tz, OutlookConnection outlook, OwnerKeys keys,
        List<string> skipped, CancellationToken ct)
    {
        if (_watchedItems is null) AttachItemAdd(app);
        object? ns = null, folder = null, all = null, restricted = null;
        try
        {
            ns = app.GetNamespace("MAPI");
            folder = ((dynamic)ns!).GetDefaultFolder(OlFolderSentMail);
            all = ((dynamic)folder!).Items;
            restricted = ((dynamic)all!).Restrict(filter);
            ((dynamic)restricted!).Sort("[SentOn]", false);
            var guard = outlook.Guard; // the Inbox's gate: one guard state for every folder
            return FolderScan.Run(OutlookMailSource.Enumerate(restricted!),
                item => SentItems.Read(new ComSentItem(item), tz,
                    raw => GuardedMailReader.ReadSent(new OutlookMailSource.ComMailItem(item), guard, raw, Com.IsFatal, keys), keys),
                item => SentItems.ReadThrough(new ComSentItem(item), tz), cap, FolderScan.MaxExamined(cap),
                new ReadBudget(OutlookMailSource.ReadTimeout), skipped, Com.IsFatal, Com.Release, ct, outlook.Yield);
        }
        finally
        {
            Com.Release(restricted); Com.Release(all); Com.Release(folder); Com.Release(ns);
        }
    }

    /// <summary>An Outlook MailItem in Sent Items as <see cref="ISentItem"/>. STA thread only; does not own (release) the item.</summary>
    internal sealed class ComSentItem(object item) : ISentItem
    {
        private readonly dynamic m = item;
        public int Class => (int)m.Class;
        public string EntryId => (string)m.EntryID;
        public string? Subject => (string?)m.Subject;
        public DateTime SentLocal => (DateTime)m.SentOn;
        public string? ConversationId => (string?)m.ConversationID;
    }

    /// <summary>Outlook <c>ItemsEvents</c> dispinterface (<c>IID_ItemsEvents</c>) for late-bound Sent Items notifications without an Office PIA.</summary>
    [ComImport]
    [Guid("00063077-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    internal interface IOutlookItemsEvents
    {
        [DispId(0x0000F001)]
        void ItemAdd([MarshalAs(UnmanagedType.IDispatch)] object item);
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    internal sealed class SentItemsEventSink(Action onItemAdded) : IOutlookItemsEvents
    {
        public void ItemAdd(object item)
        {
            try { Com.Release(item); }
            catch { }
            try { onItemAdded(); }
            catch { }
        }
    }
}
