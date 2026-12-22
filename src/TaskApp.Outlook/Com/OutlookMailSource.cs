using System.Runtime.CompilerServices;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Com;

/// <summary>
/// Inbox mail received after a watermark, mail in the Inbox's subfolders (recursive, unless <c>folders</c> turns them
/// off or skips some; see <see cref="SubfolderReader"/>), plus every currently flagged mail (Outlook's To-Do search folder, so flags
/// in any folder and on old mail count; capped). Results are merged, deduped and returned oldest first, capped at
/// <c>maxItems</c>. Each folder is read in one STA call through Restrict + GetFirst/GetNext (never the whole Inbox)
/// and all COM objects are released before anything is yielded. When the Object Model Guard denies or prompts, mail
/// is still returned from unguarded members only (sender "Unknown sender", no recipients, empty body); see
/// <see cref="GuardGate"/> for the back-off and Mapping/Guard.cs for which members are guarded.
/// Mail a delegate sent "on behalf of" someone is mapped with that person as the sender (docs/CONTACTS-PROFILE.md);
/// <c>owner</c> says who the owner is, so mail a delegate sent for the owner keeps the delegate as the sender.
/// With <c>flaggedSent</c> (waiting on others on), flagged mail the owner sent (<see cref="FlaggedSentMail.Route{T}"/>) is read
/// as Sent Items reads it and handed to the sent source (<see cref="FlaggedSentMail"/>), not returned here.
/// </summary>
/// <exception cref="OutlookUnavailableException">When Outlook can't be read.</exception>
public sealed class OutlookMailSource(OutlookConnection outlook, TimeZoneInfo? zone = null, int maxItems = 500, int maxFlagged = 100,
    Func<OwnerKeys>? owner = null, Func<MailFolderOptions>? folders = null, TimeProvider? clock = null,
    FlaggedSentMail? flaggedSent = null, Func<IReadOnlyList<MailFolder>, bool, IReadOnlySet<string>?>? repoint = null)
    : IMessageSource
{
    private const int OlFolderInbox = 6, OlFolderDeletedItems = 3, OlFolderSentMail = 5, OlFolderToDo = 28, OlMailItem = 0, MaxDepth = 12, MaxListed = 1000, MaxChain = 64;
    private readonly ReadCursor _cursor = new();
    private readonly SubfolderReader _subfolders = new(clock: clock);
    /// <summary>Set for the calls under <see cref="ReadingBack"/> only, so a poll run between its pages isn't taken for it.</summary>
    /// Static: a reconnect during a read-back makes a new source, which must see the flag too.
    private static readonly AsyncLocal<bool> _readingBack = new();
    /// <summary>Per subfolder: they are many, so one slow folder mustn't hold a poll for the Inbox's five minutes.</summary>
    public static readonly TimeSpan SubfolderTimeout = TimeSpan.FromMinutes(1);
    private readonly UnreadableFlags _unreadableFlags = new();
    /// <summary>
    /// Per folder. Reads stop between items when it passes (COM objects released) and return what was read so far
    /// (<see cref="Partial"/>); at most maxItems are read.
    /// </summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromMinutes(5);
    /// <summary>Hard limit for one folder's STA call: only reached when a single item hangs (e.g. on a prompt).</summary>
    internal static readonly TimeSpan CallTimeout = ReadTimeout + TimeSpan.FromMinutes(1);

    /// <summary>Items skipped in the last read because Outlook couldn't read them (IRM, S/MIME, corrupt), with the reason.</summary>
    public IReadOnlyList<string> Skipped { get; private set; } = [];

    /// <summary>Mail in the last read that has only unguarded fields (guard refused, or IRM/labelled mail).</summary>
    public int DegradedCount { get; private set; }

    /// <summary>
    /// The last read stopped early (<see cref="ReadTimeout"/>, e.g. a slow online-mode mailbox, or more Inbox mail
    /// than <c>maxItems</c>). Only mail older than
    /// the last Inbox item read was returned, so a watermark set to the newest returned mail skips nothing; the rest
    /// comes in the next sync. Also true when one minute held more mail than the biggest cap and its rest was skipped
    /// for good. <see cref="PartialNote"/> says what was cut.
    /// </summary>
    public bool Partial { get; private set; }
    public string? PartialNote { get; private set; }

    /// <summary>The Inbox-subfolder part of <see cref="PartialNote"/> (folders cut short, failed or let go), for Settings; null when none.</summary>
    public string? SubfolderNote { get; private set; }

    /// <summary>
    /// The Inbox's mail folders as last listed, for the skip list in Settings (nothing before the first listing, or
    /// while subfolders are off). Each folder's <see cref="MailFolder.EntryId"/> is what the skip list stores.
    /// </summary>
    public IReadOnlyList<MailFolder>? KnownFolders => _subfolders.Listed?.Where(f => !f.Unlisted).ToList();

    /// <summary><see cref="KnownFolders"/> has every folder outside skipped subtrees (see <see cref="SubfolderReader.ListedComplete"/>).</summary>
    public bool ListingComplete => _subfolders.ListedComplete;

    /// <summary>Entry ids of the flagged mail (To-Do folder) in the last read, so the pipeline can mark them flagged.</summary>
    public IReadOnlySet<string> FlaggedIds { get; private set; } = new HashSet<string>();

    /// <summary>
    /// The last read's <see cref="FlaggedIds"/> is every flagged mail: the To-Do folder was read whole (not missing,
    /// failed, cut short or over the cap, and every item in it skipped as unreadable has been so for
    /// <see cref="UnreadableFlags.DefaultThreshold"/> reads in a row). Only then does "not in the set" mean "not flagged".
    /// </summary>
    public bool FlagsKnown { get; private set; }

    /// <summary>Flagged mail left out of <see cref="FlagsKnown"/> as known-unreadable: its flag state is unknown.</summary>
    public IReadOnlySet<string> UnreadableFlaggedIds => _unreadableFlags.Known;

    /// <summary>
    /// "Read older mail": until disposed, reads made from the calling async flow (and only those: polls and sweeps
    /// between its pages run in their own flow) reach new subfolders as far back as asked, and a folder let go doesn't
    /// make them partial. Call it from the async method that awaits the read-back, so the flag ends with it.
    /// </summary>
    public IDisposable ReadingBack()
    {
        _readingBack.Value = true;
        return new EndReadingBack(_readingBack);
    }

    private sealed class EndReadingBack(AsyncLocal<bool> flag) : IDisposable
    {
        public void Dispose() => flag.Value = false;
    }

    /// <summary>
    /// The last read's proof horizon (<see cref="Merged.Horizon"/>): mail after its <c>since</c> and before this that
    /// it didn't return is in none of the folders it reads. Null: every folder was read through.
    /// </summary>
    public DateTimeOffset? ReadHorizon { get; private set; }

    /// <summary>One by-id lookup is short: Outlook busy past this proves nothing, and the row waits for the next sweep.</summary>
    public static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The by-id gone proof for one mail a sweep didn't return (<see cref="GoneProof"/>): asks Outlook for
    /// <paramref name="entryId"/> in the Inbox's store (<c>Namespace.GetItemFromID</c>, one short STA call with
    /// <see cref="LookupTimeout"/>). True: not found, or under Deleted Items. False: still in some other folder of the
    /// store. Null: nothing proved (timeout, Outlook closed, the guard, any other error). Reads only the item's folder
    /// chain (unguarded) and no mail content.
    /// </summary>
    public async Task<bool?> ProveGoneAsync(string entryId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return null;
        try { return await outlook.InvokeAsync((app, _) => Lookup((object)app, entryId), cancellationToken, LookupTimeout).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; } // timeout, closed, guard: proves nothing
    }

    /// <summary>STA thread only. Guard and fatal errors go to the caller (nothing proved); see <see cref="ProveGoneAsync"/>.</summary>
    internal static bool? Lookup(object app, string entryId)
    {
        object? ns = null, inbox = null, deleted = null, item = null;
        try
        {
            ns = ((dynamic)app).GetNamespace("MAPI");
            inbox = ((dynamic)ns!).GetDefaultFolder(OlFolderInbox);
            var store = (string)((dynamic)inbox!).StoreID;
            try { item = ((dynamic)ns!).GetItemFromID(entryId, store); }
            catch (Exception e) when (Com.IsLookupError(e))
            {
                return GoneProof.Decide(GoneProof.IsNoSuchMail(e.HResult) ? ItemLookup.NotFound : ItemLookup.Unknown, null, null);
            }
            if (item is null) return GoneProof.Decide(ItemLookup.NotFound, null, null);
            string? deletedId = null;
            try
            {
                deleted = ((dynamic)ns!).GetDefaultFolder(OlFolderDeletedItems);
                deletedId = (string)((dynamic)deleted!).EntryID;
            }
            catch (System.Runtime.InteropServices.COMException e) when (!Com.IsFatal(e)) { } // no Deleted Items read: proves nothing
            return GoneProof.Decide(ItemLookup.Found, FolderChain(item), deletedId);
        }
        finally { Com.Release(item); Com.Release(deleted); Com.Release(inbox); Com.Release(ns); }
    }

    /// <summary>STA thread only. Entry ids of the item's folder and its ancestors, nearest first; null when unreadable.</summary>
    private static List<string>? FolderChain(object item)
    {
        var chain = new List<string>();
        object? current = null;
        try
        {
            current = ((dynamic)item).Parent;
            // Past the store's root, Parent is the Namespace (not a folder, olFolder = 2): the chain is whole there.
            for (var depth = 0; depth < MaxChain; depth++)
            {
                if (current is null) return chain;
                if (((dynamic)current).Class != 2) return chain;
                if (((dynamic)current).EntryID is not string id) return null;
                chain.Add(id);
                object? parent = ((dynamic)current).Parent;
                Com.Release(current);
                current = parent;
            }
            return null; // deeper than any real tree: where it is stays unknown
        }
        catch (System.Runtime.InteropServices.COMException e) when (!Com.IsFatal(e)) { return null; }
        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return null; }
        finally { Com.Release(current); }
    }

    /// <summary>The Inbox's mail subfolders, parents first, for Settings' skip list.</summary>
    public async Task<IReadOnlyList<MailFolder>> ListSubfoldersAsync(CancellationToken cancellationToken) =>
        (await outlook.InvokeAsync<IReadOnlyList<MailFolder>>((app, ct) => ListFolders((object)app, new HashSet<string>(), outlook, [], ct), cancellationToken, CallTimeout))
        .Where(f => !f.Unlisted).ToList();

    public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var tz = zone ?? TimeZoneInfo.Local;
        var culture = WindowsLocale.UserCulture();
        var skipped = new List<string>();
        // After a partial read that ended in skipped items, resume past them; Select still filters against since.
        var from = _cursor.FilterFrom(since);
        // More than maxItems mails in one minute: a capped read can't move the watermark, so it is read again with a bigger cap.
        var (inbox, cap, gaveUp) = await MailMerge.ReadAdvancingAsync(c => { skipped.Clear(); return outlook.InvokeAsync<FolderRead>((app, ct) =>
            ReadFolder(app, OlFolderInbox, MailMapper.ReceivedFilter(from, culture), false, c, tz, outlook, skipped, ct, ownerKeys: owner), cancellationToken, CallTimeout); }, since, tz, maxItems); // Clear: skip notes once per item, not per re-read
        _cursor.Update(since, inbox);
        if (gaveUp) _cursor.SkipPast(since, inbox); // reported below: Partial and PartialNote
        var pass = await ReadSubfoldersAsync(since, tz, culture, skipped, cancellationToken);
        var subs = pass.Reads;
        // The To-Do search folder is missing on some stores (IMAP/POP); then carry on with the Inbox alone.
        var noFlags = new FolderRead([], false);
        var unreadable = new List<UnreadableItem?>();
        var sentIds = flaggedSent is null ? null : new HashSet<string>(StringComparer.Ordinal);
        var flagged = await outlook.InvokeAsync((app, ct) => OptionalRead.Run<FolderRead>(
            () => ReadFolder(app, OlFolderToDo, MailMapper.FlaggedFilter, true, maxFlagged, tz, outlook, skipped, ct, unreadable, owner, sentIds),
            noFlags, Com.IsFatal, skipped, "Flagged mail (To-Do folder)"), cancellationToken, CallTimeout);
        // A flagged item Outlook couldn't read (IRM, corrupt) is flagged but not in the set, unless it has been
        // unreadable for several reads in a row: then it is left out, named once, so unflagging still works.
        var whole = !ReferenceEquals(flagged, noFlags) && !flagged.Partial && flagged.Items.Count < maxFlagged;
        var (allKnown, newlyKnown) = whole ? _unreadableFlags.Record(unreadable) : (false, (IReadOnlyList<UnreadableItem>)[]);
        FlagsKnown = whole && allKnown;
        foreach (var item in newlyKnown)
            skipped.Add($"Flagged mail \"{item.Name}\" couldn't be read {_unreadableFlags.Threshold} times in a row: " +
                        "Task no longer waits for it to tell which mail is flagged");
        Skipped = skipped;
        if (sentIds is not null)
        {
            (flagged, var sent) = FlaggedSentMail.Split(flagged, sentIds);
            flaggedSent!.Set(sent);
        }
        FlaggedIds = flagged.Items.Select(m => m.EntryId).ToHashSet(StringComparer.Ordinal);
        var subItems = subs.SelectMany(s => s.Read.Items);
        DegradedCount = inbox.Items.Concat(subItems).Concat(flagged.Items).DistinctBy(m => m.EntryId).Count(m => m.Degraded);

        // Giving up on a minute with more mail than the biggest cap is partial too: its rest was never read.
        var (messages, partial, horizon) = MailMerge.Merge(inbox, gaveUp, from, pass, flagged, since, tz);
        (Partial, ReadHorizon) = (partial, horizon);
        // The Inbox note counts Inbox and flagged mail only; subfolder mail has its own note.
        var mainIds = inbox.Items.Concat(flagged.Items).Select(m => m.EntryId).ToHashSet(StringComparer.Ordinal);
        var notes = new[] { MailMerge.PartialNote(inbox, flagged, gaveUp, cap, messages.Count(m => mainIds.Contains(m.SourceId)), ReadTimeout),
            MailMerge.SubfolderNote(subs),
            !pass.ListFailed ? null : pass.Reads.Count > 0 ? "Outlook read: the Inbox's subfolders couldn't be listed; they are read again next sync."
                : "Outlook read: the Inbox's subfolders couldn't be listed several syncs in a row; Task no longer waits for them and reads them again once they can be listed." };
        // The folders never read by design (cut listing, folder cap, depth) are named here too, so Settings says so.
        var caps = skipped.Where(SubfolderReader.IsCapNote).Distinct().ToList();
        var capNote = SubfolderReader.CapNoteFor(caps);
        SubfolderNote = string.Join(" ", notes.Skip(1).Append(capNote).OfType<string>()) is { Length: > 0 } sub ? sub : null;
        PartialNote = notes.Any(n => n is not null) ? string.Join(" ", notes.OfType<string>()) : null;
        if (PartialNote is not null) System.Diagnostics.Trace.TraceWarning(PartialNote); // local only
        foreach (var message in messages) yield return message;
    }

    /// <summary>Reads the Inbox's subfolders the options select (see <see cref="SubfolderReader"/>).</summary>
    private async Task<SubfolderPass> ReadSubfoldersAsync(DateTimeOffset since, TimeZoneInfo tz,
        System.Globalization.CultureInfo culture, List<string> skipped, CancellationToken cancellationToken)
    {
        MailFolderOptions options;
        try { options = folders?.Invoke() ?? MailFolderOptions.Default; }
        catch (Exception e) when (!Com.IsFatal(e)) { options = MailFolderOptions.Default; }
        return await _subfolders.ReadAsync(options,
            skip => outlook.InvokeAsync<IReadOnlyList<MailFolder>>((app, ct) => ListFolders((object)app, skip, outlook, skipped, ct), cancellationToken, CallTimeout),
            (folder, start, c) => outlook.InvokeAsync<FolderRead>((app, ct) => ReadFolder((object)app,
                ns => ((dynamic)ns).GetFolderFromID(folder.EntryId, folder.StoreId), MailMapper.ReceivedFilter(start, culture), false, c, tz,
                outlook, skipped, ct, ownerKeys: owner, timeout: SubfolderTimeout), cancellationToken, SubfolderTimeout + TimeSpan.FromMinutes(1)),
            FailureOf, since, tz, (clock ?? TimeProvider.System).GetUtcNow(), _readingBack.Value, skipped, cancellationToken,
            repoint is null ? null : (known, complete) =>
            {
                try { return repoint(known, complete); }
                catch (Exception e) when (!Com.IsFatal(e)) { skipped.Add($"Inbox subfolders: skip list not updated: {e.GetType().Name}: {e.Message}"); return null; }
            });
    }

    /// <summary>
    /// Every STA call error reaches here translated (<see cref="OutlookConnection"/>): an ordinary COM error as
    /// Failed, a timeout as Busy, Outlook closed as NotRunning. See <see cref="SubfolderReader.Classify"/>.
    /// </summary>
    private FolderFailure FailureOf(Exception e) =>
        SubfolderReader.Classify(e is OutlookUnavailableException u ? u.Status : null, Com.IsFatal(e), outlook.Guard.IsOpen);

    /// <summary>
    /// STA thread only. The Inbox's mail folders below it, depth first, parents before children. Skipped folders are
    /// listed but not walked into; non-mail folders are walked into but not listed. Lets urgent work run between folders.
    /// A folder Outlook can't open or describe is named in <paramref name="skipped"/> and listed as an
    /// <see cref="MailFolder.Unlisted"/> stand-in, so one bad folder doesn't fail the whole listing, yet its subtree
    /// still counts as unread (it holds like a failed folder, then is let go).
    /// </summary>
    private static IReadOnlyList<MailFolder> ListFolders(object app, IReadOnlySet<string> skip, OutlookConnection outlook, List<string> skipped, CancellationToken ct)
    {
        object? ns = null, inbox = null;
        var list = new List<MailFolder>();
        try
        {
            ns = ((dynamic)app).GetNamespace("MAPI");
            inbox = ((dynamic)ns!).GetDefaultFolder(OlFolderInbox);
            var store = (string)((dynamic)inbox!).StoreID;
            Walk(inbox!, null, "", 1);
            // A skipped folder isn't walked into, so one moved under another skipped folder isn't listed: ask for each
            // skipped id by itself. One that still opens under the Inbox is listed with its current path; one that
            // doesn't is gone (or moved out), which the skip list's owner takes it for.
            var inboxPath = (string)((dynamic)inbox!).FolderPath;
            var have = list.Select(f => f.EntryId).ToHashSet(StringComparer.Ordinal);
            foreach (var id in skip.Where(i => !have.Contains(i)))
            {
                ct.ThrowIfCancellationRequested();
                outlook.Yield();
                object? found = null;
                try
                {
                    found = ((dynamic)ns!).GetFolderFromID(id, store);
                    var path = SubfolderReader.RelativePath(inboxPath, (string)((dynamic)found!).FolderPath);
                    if (path is not null && (int)((dynamic)found!).DefaultItemType == OlMailItem) list.Add(new MailFolder(id, store, path, null));
                }
                catch (Exception e) when (!Com.IsFatal(e))
                {
                    // Only "no such folder" counts as gone; any other answer proves nothing, so the listing isn't complete.
                    if (!GoneProof.IsNoSuchMail(e.HResult) && !skipped.Contains(SubfolderReader.SkipLookupNote)) skipped.Add(SubfolderReader.SkipLookupNote);
                }
                finally { Com.Release(found); }
            }

            void Walk(object parent, string? parentId, string prefix, int depth)
            {
                object? children = null;
                try
                {
                    children = ((dynamic)parent).Folders;
                    var count = (int)((dynamic)children!).Count;
                    for (var i = 1; i <= count; i++)
                    {
                        if (list.Count >= MaxListed) // a folder is left: never read, so it doesn't hold anything (as past MaxFolders)
                        {
                            // The reader sees this note and floors no folder (see SubfolderReader.ListingCutNote).
                            if (!skipped.Contains(SubfolderReader.ListingCutNote)) skipped.Add(SubfolderReader.ListingCutNote);
                            break;
                        }
                        ct.ThrowIfCancellationRequested();
                        outlook.Yield();
                        object? child = null;
                        string? id = null;
                        try
                        {
                            child = ((dynamic)children!).Item(i);
                            var f = (dynamic)child!;
                            id = (string)f.EntryID;
                            var path = prefix + (string)f.Name;
                            // Calendar, contacts or notes kept under the Inbox aren't read, but mail folders under them are.
                            var mail = (int)f.DefaultItemType == OlMailItem;
                            if (mail) list.Add(new MailFolder(id, store, path, parentId));
                            if (skip.Contains(id)) continue;
                            if (depth < MaxDepth) Walk(child!, mail ? id : parentId, path + "/", depth + 1);
                            else if (HasFolders(child!)) // never read, so it doesn't hold anything (as past MaxFolders)
                                skipped.Add($"{SubfolderReader.DepthNoteStart}{MaxDepth} levels deep (under \"{path}\") aren't read.");
                        }
                        catch (Exception e) when (!Com.IsFatal(e))
                        {
                            var under = prefix.Length == 0 ? "Inbox" : prefix.TrimEnd('/');
                            skipped.Add($"Inbox subfolder {i} under \"{under}\" couldn't be listed: {e.GetType().Name}: {e.Message}");
                            // Keyed on its entry id when Outlook gave that, so a sibling added before it doesn't shift its failure count.
                            var key = id is { Length: > 0 } ? id : $"{under}/{i}";
                            list.Add(new MailFolder($"(unlisted)/{key}", store, $"{under}/(subfolder {i})", parentId, Unlisted: true));
                        }
                        finally { Com.Release(child); }
                    }
                }
                finally { Com.Release(children); }
            }
        }
        finally { Com.Release(inbox); Com.Release(ns); }
        return list;

        static bool HasFolders(object folder)
        {
            object? children = null;
            try { children = ((dynamic)folder).Folders; return (int)((dynamic)children!).Count > 0; }
            catch (Exception e) when (!Com.IsFatal(e)) { return false; }
            finally { Com.Release(children); }
        }
    }

    private const int OlMail = 43;
    private const string PrSenderSmtp = "http://schemas.microsoft.com/mapi/proptag/0x5D01001F";
    private const string PrDeliveryTime = "http://schemas.microsoft.com/mapi/proptag/0x0E060040";
    private const string PrSmtpAddress = "http://schemas.microsoft.com/mapi/proptag/0x39FE001F";
    private const string PrRepresentingSmtp = "http://schemas.microsoft.com/mapi/proptag/0x5D02001F";
    private const string PrRepresentingEmail = "http://schemas.microsoft.com/mapi/proptag/0x0065001F";

    /// <summary>
    /// STA thread only. Reads up to <paramref name="cap"/> mail items, releasing every COM object. Between items it
    /// lets waiting urgent work run (<see cref="OutlookConnection.Yield"/>); that time isn't charged to the read's
    /// budget. Remaining limit: nothing can run during Restrict/Sort or inside one item's read, so if either takes
    /// longer than <see cref="OutlookConnection.CheckTimeout"/> (20 s) a calendar poll in that window still reports Busy.
    /// </summary>
    /// <paramref name="sentIds"/> (the To-Do read with waiting on others on): mail the owner sent is read as Sent Items
    /// reads it, and its entry id added.
    private static FolderRead ReadFolder(dynamic app, int folderId, string filter, bool newestFirst, int cap, TimeZoneInfo tz, OutlookConnection outlook, List<string> skipped, CancellationToken ct,
        List<UnreadableItem?>? unreadable = null, Func<OwnerKeys>? ownerKeys = null, HashSet<string>? sentIds = null) =>
        ReadFolder((object)app, ns => ((dynamic)ns).GetDefaultFolder(folderId), filter, newestFirst, cap, tz, outlook, skipped, ct, unreadable, ownerKeys,
            sentIds: sentIds);

    /// <inheritdoc cref="ReadFolder(dynamic, int, string, bool, int, TimeZoneInfo, OutlookConnection, List{string}, CancellationToken, List{UnreadableItem?}?, Func{OwnerKeys}?, HashSet{string}?)"/>
    private static FolderRead ReadFolder(dynamic app, Func<object, object> open, string filter, bool newestFirst, int cap, TimeZoneInfo tz, OutlookConnection outlook, List<string> skipped, CancellationToken ct,
        List<UnreadableItem?>? unreadable = null, Func<OwnerKeys>? ownerKeys = null, TimeSpan? timeout = null, HashSet<string>? sentIds = null)
    {
        object? ns = null, folder = null, all = null, restricted = null;
        try
        {
            ns = app.GetNamespace("MAPI");
            folder = open(ns!);
            all = ((dynamic)folder!).Items;
            restricted = ((dynamic)all!).Restrict(filter);
            var items = (dynamic)restricted!;
            items.Sort("[ReceivedTime]", newestFirst);
            var guard = outlook.Guard;
            var keys = Owner(ownerKeys);
            Func<object, RawMail?> read = item => ReadMail(item, guard, tz, keys);
            if (sentIds is not null)
            {
                string? inboxId = DefaultFolderId(ns!, OlFolderInbox), sentItemsId = DefaultFolderId(ns!, OlFolderSentMail);
                read = FlaggedSentMail.Route(IsSent, item => FlaggedSentMail.PlaceOf(FolderChain(item), inboxId, sentItemsId),
                    item => ReadSentMail(item, guard, tz, keys), read, keys, sentIds);
            }
            return FolderScan.Run(Enumerate(restricted!), read, item => DeliveryTime.WithoutMail(new ComMailItem(item), tz), cap, FolderScan.MaxExamined(cap),
                new ReadBudget(timeout ?? ReadTimeout), skipped, Com.IsFatal, Com.Release, ct, outlook.Yield, Identify, unreadable);
        }
        finally
        {
            Com.Release(restricted); Com.Release(all); Com.Release(folder); Com.Release(ns);
        }
    }

    /// <summary>An unreadable item's entry id and subject (both unguarded), or null when either can't be read.</summary>
    private static UnreadableItem? Identify(object item)
    {
        var m = (dynamic)item;
        return (string?)m.EntryID is { Length: > 0 } id ? new UnreadableItem(id, (string?)m.Subject ?? "(no subject)") : null;
    }

    /// <summary>GetFirst/GetNext; the caller releases each item.</summary>
    internal static IEnumerable<object> Enumerate(object restricted)
    {
        var items = (dynamic)restricted;
        for (object? item = items.GetFirst(); item is not null; item = items.GetNext()) yield return item;
    }

    private static RawMail? ReadMail(object item, GuardGate guard, TimeZoneInfo tz, OwnerKeys owner) =>
        (int)((dynamic)item).Class == OlMail ? GuardedMailReader.Read(new ComMailItem(item), guard, tz, Com.IsFatal, owner) : null;

    /// <summary>
    /// MailItem.Sent: not a draft, so true for received mail as well as for mail the owner sent (not on the guard's
    /// protected list, docs/SENT-ITEMS.md). Mail only. <see cref="FlaggedSentMail.Route{T}"/> tells the two apart. A read
    /// that fails throws, so the scan skips the item as unreadable and tries it again at the next read.
    /// </summary>
    private static bool IsSent(object item) => (int)((dynamic)item).Class == OlMail && (bool)((dynamic)item).Sent;

    /// <summary>STA thread only. A default folder's entry id (unguarded), or null when the store has none.</summary>
    private static string? DefaultFolderId(object ns, int folderId)
    {
        object? folder = null;
        try
        {
            folder = ((dynamic)ns).GetDefaultFolder(folderId);
            return (string?)((dynamic)folder!).EntryID;
        }
        catch (Exception e) when (!Com.IsFatal(e)) { return null; }
        finally { Com.Release(folder); }
    }

    /// <summary>A flagged sent mail, read as Sent Items reads it (<see cref="OutlookSentSource"/>).</summary>
    private static RawMail? ReadSentMail(object item, GuardGate guard, TimeZoneInfo tz, OwnerKeys owner) =>
        SentItems.Read(new OutlookSentSource.ComSentItem(item), tz,
            raw => GuardedMailReader.ReadSent(new ComMailItem(item), guard, raw, Com.IsFatal, owner), owner);

    /// <summary>The owner's keys for this read; none when not given or unreadable (mail then maps as the sender wrote it).</summary>
    internal static OwnerKeys Owner(Func<OwnerKeys>? owner)
    {
        try { return owner?.Invoke() ?? OwnerKeys.None; }
        catch (Exception e) when (!Com.IsFatal(e)) { return OwnerKeys.None; }
    }

    /// <summary>An Outlook MailItem as <see cref="IMailItem"/>. STA thread only; does not own (release) the item. Sent
    /// Items reads its guarded members through it too (<see cref="GuardedMailReader.ReadSent"/>).</summary>
    internal sealed class ComMailItem(object item) : IMailItem
    {
        private readonly dynamic m = item;
        public string EntryId => (string)m.EntryID;
        public string? Subject => (string?)m.Subject;
        public DateTime ReceivedLocal => (DateTime)m.ReceivedTime;
        public bool? IsUnread
        {
            get
            {
                try { return (bool?)m.UnRead; }
                catch (Exception e) when (!Com.IsFatal(e)) { return null; }
            }
        }
        public object? DeliveryTimeProperty
        {
            get
            {
                object? accessor = null;
                try
                {
                    accessor = m.PropertyAccessor;
                    return ((dynamic)accessor!).GetProperty(PrDeliveryTime);
                }
                finally { Com.Release(accessor); }
            }
        }
        public string? ConversationId => (string?)m.ConversationID;
        public bool IsRestricted
        {
            get
            {
                // Unreadable Permission: treat as restricted (subject-only unless guarded reads are known to work)
                // rather than skipping the item.
                try { return GuardRules.IsRestrictedItem((int)m.Permission, (string?)m.MessageClass); }
                catch (Exception e) when (!Com.IsFatal(e)) { return true; }
            }
        }
        public bool IsRightsManaged
        {
            get
            {
                // Unreadable Permission: assume IRM, so a slow read of it never counts as the guard.
                try { return GuardRules.IsRightsManaged((int)m.Permission, (string?)m.MessageClass); }
                catch (Exception e) when (!Com.IsFatal(e)) { return true; }
            }
        }
        public string? SenderEmailAddress => (string?)m.SenderEmailAddress;
        public string? SentOnBehalfOfName => (string?)m.SentOnBehalfOfName;
        // PR_SENT_REPRESENTING_EMAIL_ADDRESS is an Exchange DN for internal people (not SMTP: then null, name only).
        public string? SentOnBehalfOfSmtp
        {
            get
            {
                string? smtp = Com.Prop(m, PrRepresentingSmtp);
                return SmtpResolver.Resolve(smtp, () => Com.Prop(m, PrRepresentingEmail));
            }
        }

        public int BodyFormat => (int)m.BodyFormat;

        public RawMail ReadRest(RawMail unguarded, string? senderAddress)
        {
            string? senderSmtp = SmtpResolver.Resolve(senderAddress,
                () => Com.Prop(m, PrSenderSmtp),
                () => Com.ExchangeSmtp((object?)m.Sender));
            // Teams digests are parsed from HTML; plain Body is the fallback when HTMLBody is empty.
            string? html = TeamsDigestParser.IsDigest(senderSmtp) ? (string?)m.HTMLBody : null;
            return unguarded with
            {
                Degraded = false,
                SenderName = (string?)m.SenderName ?? "",
                SenderSmtp = senderSmtp,
                Recipients = (List<RawRecipient>)Recipients(m),
                Body = string.IsNullOrEmpty(html) ? (string?)m.Body : null,
                HtmlBody = html,
            };
        }
    }

    private static List<RawRecipient> Recipients(dynamic m)
    {
        object? recipients = m.Recipients;
        try
        {
            var all = (dynamic)recipients!;
            return RecipientReader.Read((int)all.Count, i =>
            {
                object? recipient = all.Item(i);
                try
                {
                    var r = (dynamic)recipient!;
                    var type = (RecipientType)(int)r.Type;
                    string? smtp = SmtpResolver.Resolve((string?)r.Address,
                        () => Com.Prop(r, PrSmtpAddress),
                        () => Com.ExchangeSmtp((object?)r.AddressEntry));
                    return new RawRecipient((string?)r.Name ?? "", smtp, type);
                }
                finally { Com.Release(recipient); }
            });
        }
        finally { Com.Release(recipients); }
    }
}
