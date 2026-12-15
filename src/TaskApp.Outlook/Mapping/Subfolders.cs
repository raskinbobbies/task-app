namespace TaskApp.Outlook.Mapping;

/// <summary>
/// A mail folder under the Inbox. <see cref="EntryId"/> is its identity (stable when the folder is renamed or moved within
/// the mailbox); <see cref="StoreId"/> opens it; <see cref="Path"/> ("Projects/Alpha") is for display only.
/// <see cref="ParentId"/> is its nearest listed (mail) ancestor, null under the Inbox. Listed parents before children.
/// <see cref="Unlisted"/>: a stand-in for a child Outlook couldn't open or describe while listing (its id is made up,
/// its path names the parent): it and everything under it are unknown, so it is read as a folder that failed.
/// </summary>
public sealed record MailFolder(string EntryId, string StoreId, string Path, string? ParentId, bool Unlisted = false);

/// <summary>
/// Which Inbox subfolders the mail source reads. <see cref="Skip"/> holds folder entry ids; skipping a folder skips
/// its subfolders too.
/// </summary>
public sealed record MailFolderOptions(bool ReadSubfolders, IReadOnlySet<string> Skip)
{
    public static MailFolderOptions Default { get; } = new(true, new HashSet<string>(StringComparer.Ordinal));
}

/// <summary>
/// One subfolder's read. <see cref="Failed"/>: Outlook couldn't read it (noted in skipped), or couldn't list it
/// (<see cref="MailFolder.Unlisted"/>); nothing came from it.
/// </summary>
public sealed record SubfolderRead(MailFolder Folder, FolderRead Read, int Cap, bool GaveUp, bool Failed = false);

/// <summary>
/// One pass over the subfolders. <see cref="Reads"/> holds a failed folder (or a failed listing, as a pseudo-folder)
/// as a partial read with nothing read, so it holds the watermark at <c>since</c>, until it has failed
/// <see cref="SubfolderReader.HoldFailures"/> polls in a row (then it is let go: failed, not partial).
/// <see cref="Sweep"/>: the read reaches well behind the
/// newest <c>since</c> seen (a late-arrival sweep), which never moves the pipeline's watermark, so nothing need be
/// held back (see <see cref="MailMerge.Select(IReadOnlyList{FolderRead}, IEnumerable{RawMail}, DateTimeOffset, TimeZoneInfo, int, bool)"/>).
/// <see cref="Horizon"/>: the earliest folder horizon (<see cref="MailMerge.Horizon"/>; <see cref="Merged.Horizon"/>):
/// <c>since</c> itself when any folder failed (held or let go), couldn't be listed or the listing failed (held or let
/// go): its mail is still in Outlook, so a row's mail may be there. Null when every folder was read through (or none
/// is read). Also <c>since</c> when a folder is left out by a limit (past <see cref="SubfolderReader.MaxFolders"/>, or past
/// the listing's depth or size limit): it is never read, so a row's mail may be in it. What doesn't count: folders the
/// owner skips, and a new folder's mail below its floor (its horizon counts from the floor on).
/// </summary>
public sealed record SubfolderPass(IReadOnlyList<SubfolderRead> Reads, bool ListFailed, bool Sweep, bool ReadingBack, DateTimeOffset? Horizon);

/// <summary>How a failed subfolder call is taken.</summary>
public enum FolderFailure
{
    /// <summary>Outlook closed, guard refused, cancelled: the whole read fails, as for the Inbox.</summary>
    Fatal,
    /// <summary>This folder only (gone since the listing, a failing Restrict): the other folders are read.</summary>
    ThisFolder,
    /// <summary>
    /// Outlook didn't answer in time: the folders left are not asked this poll (each would wait as long). The folder is
    /// read last from then on, until it answers, so one that keeps timing out doesn't stop the folders after it.
    /// </summary>
    RestOfPoll,
}

/// <summary>
/// Reads the Inbox's subfolders for one source read, COM-free so it is unit-tested on Mac.
/// <para>
/// Watermark: the pipeline keeps one watermark for the mail source, and every folder is read from the same
/// <c>since</c>. In a poll, a subfolder read cut short (or failed) holds back what <see cref="MailMerge"/> returns,
/// exactly as a cut-short Inbox read does, so the shared watermark never passes mail a folder hasn't been read
/// through. Mail a folder gets late (synced late, moved in, rule run late) has an older received time: like late
/// Inbox mail it is found by the poll's overlap or the late-arrival sweep, which reads every folder and is not held
/// back by a busy one. A sweep's read of a folder cut at its cap resumes where it stopped at the next sweep (each
/// sweep starts from a different <c>since</c>, so the poll's <see cref="ReadCursor"/> can't), and starts over once a
/// sweep reads it through, so a busy folder's late mail is found within a few sweeps.
/// </para>
/// <para>
/// Caps: each folder is read oldest first with its own <see cref="Cap"/> (raised while stuck, as the Inbox's is), so
/// a big folder costs at most one capped read per poll and the Inbox keeps its own cap. At most
/// <see cref="MaxFolders"/> folders are read, the first by path; the rest are named in skipped. The folder tree is
/// listed again every <see cref="RelistEvery"/> reads, after a folder failed, or when the options change. In a sweep,
/// a folder cut at its cap is read on from where it got, up to <see cref="SweepReads"/> reads, so one sweep covers it
/// through from <c>since</c> without a gap and can prove a Try-again row gone (<see cref="SubfolderPass.Horizon"/>);
/// only past that does the next sweep resume it.
/// </para>
/// <para>
/// New folders: a folder first seen after this reader's first read (created, or taken off the skip list) is read no
/// further back than <see cref="Lookback"/> before it was first seen, so turning one on never reaches further back
/// than a new install does. "Read older mail" (readingBack) has no floor. In memory: after a restart every folder
/// present is known. Mail below a floor is never read, so the floor bounds the folder's proof horizon; that is only
/// sound for a folder Task has never read, so a folder that merely dropped out of a listing (under a folder Outlook
/// couldn't describe, say) keeps its first-seen time when it comes back, and once any listing has had an
/// <see cref="MailFolder.Unlisted"/> stand-in no folder gets a floor (one appearing then may be one read before, even
/// before a restart). Only the owner's skip list (or turning subfolders off) makes a known folder new again: mail in
/// a skipped folder already doesn't count.
/// </para>
/// <para>
/// A sweep has one time budget (<see cref="SweepBudget"/>) for all its folders, as it holds the source's read lock;
/// folders it doesn't reach are partial (horizon <c>since</c>) and are read first by the next sweep.
/// </para>
/// </summary>
public sealed class SubfolderReader(TimeSpan? lookback = null, int cap = SubfolderReader.DefaultCap,
    int maxFolders = SubfolderReader.DefaultMaxFolders, int relistEvery = 6, int holdFailures = 3, int sweepReads = SubfolderReader.DefaultSweepReads,
    TimeSpan? sweepBudget = null, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    /// <summary>Reads of one folder in one sweep: at the default cap, 1,000 mails in the sweep window.</summary>
    public const int DefaultSweepReads = 10;
    public const int DefaultCap = 100, DefaultMaxFolders = 200;
    /// <summary>A read this far behind the newest since seen is a sweep (polls start 10 minutes behind the watermark).</summary>
    public static readonly TimeSpan SweepMargin = TimeSpan.FromHours(1);
    private static readonly MailFolder ListingFolder = new("(listing)", "", "(the folder list)", null);
    private readonly object _lock = new();
    private readonly Dictionary<string, ReadCursor> _cursors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _failures = new(StringComparer.Ordinal);
    /// <summary>Per folder, where the last sweep's capped read got to (see the class remarks).</summary>
    private readonly Dictionary<string, DateTimeOffset> _sweepFrom = new(StringComparer.Ordinal);
    /// <summary>
    /// Folders that timed out (Busy) and haven't answered since, with when each was last asked: read last, the one
    /// asked longest ago first, so with several timing out each gets its turn before it is let go.
    /// </summary>
    private readonly Dictionary<string, long> _timedOut = new(StringComparer.Ordinal);
    private long _asks;
    /// <summary>When each selected folder was first seen; MinValue for folders there at the first read. Null before it.</summary>
    private Dictionary<string, DateTimeOffset>? _seen;
    /// <summary>When each folder was first seen in this process: dropped only when the owner skips it (see the class remarks).</summary>
    private readonly Dictionary<string, DateTimeOffset> _known = new(StringComparer.Ordinal);
    /// <summary>
    /// A listing has had an unlisted stand-in, or was cut at <see cref="ListingCutNote"/>'s limit: a folder appearing
    /// later may be one read before (or before a restart), so none gets a floor.
    /// </summary>
    private bool _incomplete;
    /// <summary>Folders the last sweep's budget didn't reach: the next sweep reads them first.</summary>
    private readonly HashSet<string> _sweepLeft = new(StringComparer.Ordinal);
    private IReadOnlyList<MailFolder>? _tree;
    /// <summary>The cap notes the last listing gave, said again on the reads that reuse its tree.</summary>
    private List<string> _listNotes = [];
    private bool _listComplete;
    private MailFolderOptions? _treeFor;
    private int _readsSinceList, _listFailures;
    private DateTimeOffset? _mainSince;

    /// <summary>
    /// What the lister adds to <c>skipped</c> when it stopped at its size limit with folders left. Seeing it in a
    /// listing's notes marks the listing incomplete (no floors), like an unlisted stand-in.
    /// </summary>
    public const string ListingCutNote = "Inbox subfolders: only the first 1000 are listed (in Outlook's order); the rest aren't read.";

    /// <summary>Said when Outlook failed to look up a skipped folder by id for a reason other than "not found": the listing isn't complete.</summary>
    public const string SkipLookupNote = "Inbox subfolders: a skipped folder couldn't be looked up.";

    /// <summary>The start of the note for folders past <see cref="MaxFolders"/>, and of the one for folders too deep to be listed.</summary>
    public const string CapNoteStart = "Outlook read: the Inbox has ", DepthNoteStart = "Inbox subfolders more than ";

    /// <summary>Said once after the cap notes: mail whose read failed is retried for up to 14 days, and a folder left out can't be retried.</summary>
    public const string RetryWaitNote = "Mail waiting to retry can wait up to 14 days while folders are left out.";

    /// <summary>The cap notes (at most 3, then "And N more notes like it.") for Settings, with <see cref="RetryWaitNote"/>; null when none.</summary>
    public static string? CapNoteFor(IReadOnlyList<string> caps) => caps.Count == 0 ? null
        : string.Join(" ", caps.Take(3)) + (caps.Count > 3 ? $" And {caps.Count - 3} more notes like it." : "") + " " + RetryWaitNote;

    /// <summary>A note about folders Task never reads by design (the listing cut, the folder cap, the depth cut), which Settings names.</summary>
    public static bool IsCapNote(string note) =>
        note == ListingCutNote || note.StartsWith(CapNoteStart, StringComparison.Ordinal) || note.StartsWith(DepthNoteStart, StringComparison.Ordinal);

    /// <summary>The folders of the last listing (before the skip list is applied to reading); null before the first.</summary>
    public IReadOnlyList<MailFolder>? Listed { get { lock (_lock) return _tree; } }

    /// <summary>
    /// <see cref="Listed"/> has every folder (outside skipped subtrees): the listing wasn't cut at its size or depth
    /// limit, no folder was an unlisted stand-in, and the last attempt to list again didn't fail. Only then does a
    /// folder's absence mean it is gone.
    /// </summary>
    public bool ListedComplete { get { lock (_lock) return _tree is not null && _listComplete; } }

    public TimeSpan Lookback { get; } = lookback ?? TimeSpan.FromDays(2);
    public int Cap { get; } = cap;
    public int MaxFolders { get; } = maxFolders;
    public int RelistEvery { get; } = relistEvery;
    /// <summary>
    /// Polls in a row for which a failing folder (or listing) holds the watermark; after that it is named and let go.
    /// Only polls count: sweeps and "Read older mail" pages neither add to it nor reset it.
    /// </summary>
    public int HoldFailures { get; } = holdFailures;
    /// <summary>The most capped reads of one folder in one sweep (see the class remarks).</summary>
    public int SweepReads { get; } = sweepReads;
    /// <summary>The time one sweep spends on all subfolders together (see the class remarks).</summary>
    public TimeSpan SweepBudget { get; } = sweepBudget ?? TimeSpan.FromMinutes(3);

    /// <summary>"Projects/Alpha" for a folder at <c>\\Mailbox\Inbox\Projects\Alpha</c> under the Inbox at <c>\\Mailbox\Inbox</c>; null when it isn't below the Inbox.</summary>
    public static string? RelativePath(string inboxPath, string folderPath)
    {
        var prefix = inboxPath + "\\";
        return folderPath.Length > prefix.Length && folderPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? folderPath[prefix.Length..].Replace('\\', '/') : null;
    }

    /// <summary>The folders to read: none when off; a skipped folder and everything under it left out.</summary>
    public static IReadOnlyList<MailFolder> Selected(IReadOnlyList<MailFolder> all, MailFolderOptions options)
    {
        if (!options.ReadSubfolders) return [];
        var left = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<MailFolder>();
        foreach (var folder in all)
        {
            if (options.Skip.Contains(folder.EntryId) || (folder.ParentId is { } p && left.Contains(p))) left.Add(folder.EntryId);
            else result.Add(folder);
        }
        return result;
    }

    /// <summary>
    /// How a failed call is taken, from the error's Outlook status (null: not an Outlook status error) and whether
    /// it is fatal for the Inbox read. Every STA call error comes back as a status error (Failed for an ordinary COM
    /// error, Busy for a timeout), so those two stay with the folder; other statuses (closed, guard) fail the read.
    /// Outlook gives the guard's "access denied" for a folder the owner may not open too, so it counts as a guard refusal
    /// only with the gate closed (<paramref name="guardOpen"/> false: <see cref="GuardGate.IsOpen"/>): every guarded read
    /// goes through the gate, which closes when one is refused. With it open it is this folder's own problem.
    /// </summary>
    public static FolderFailure Classify(OutlookStatus? status, bool fatal, bool guardOpen) => status switch
    {
        OutlookStatus.Failed => FolderFailure.ThisFolder,
        OutlookStatus.GuardDenied when guardOpen => FolderFailure.ThisFolder,
        OutlookStatus.Busy => FolderFailure.RestOfPoll,
        not null => FolderFailure.Fatal,
        _ => fatal ? FolderFailure.Fatal : FolderFailure.ThisFolder,
    };

    /// <summary>
    /// Lists (or reuses the listed tree) and reads each selected folder after <paramref name="since"/> through
    /// <paramref name="read"/> (folder, lower bound, cap), which returns oldest first. <paramref name="list"/> gets the
    /// skip set so it needn't walk skipped subtrees.
    /// </summary>
    public async Task<SubfolderPass> ReadAsync(MailFolderOptions options, Func<IReadOnlySet<string>, Task<IReadOnlyList<MailFolder>>> list,
        Func<MailFolder, DateTimeOffset, int, Task<FolderRead>> read, Func<Exception, FolderFailure> classify,
        DateTimeOffset since, TimeZoneInfo tz, DateTimeOffset now, bool readingBack, List<string> skipped, CancellationToken ct,
        Func<IReadOnlyList<MailFolder>, bool, IReadOnlySet<string>?>? repoint = null)
    {
        bool sweep;
        lock (_lock)
        {
            sweep = !readingBack && _mainSince is { } main && since < main - SweepMargin;
            if (!readingBack && (_mainSince is null || since > _mainSince)) _mainSince = since;
        }
        var poll = !readingBack && !sweep;
        var results = new List<SubfolderRead>();
        if (!options.ReadSubfolders)
        {
            Seen([], null, now); // turning it back on makes every folder new
            lock (_lock) _tree = null;
            return new SubfolderPass([], false, sweep, readingBack, null);
        }

        var listing = await TreeAsync(options, list, classify, skipped, poll).ConfigureAwait(false);
        if (listing is not { } listed)
        {
            int failures;
            lock (_lock) failures = _listFailures;
            if (poll && failures == HoldFailures + 1)
                skipped.Add($"Inbox subfolders couldn't be listed {failures} syncs in a row; Task no longer waits for them.");
            // Held: in the reads as a failed pseudo-folder, so the read is partial. Let go (as a let-go folder): left out,
            // so a read-back isn't held by it. Either way nothing after since is proved: its folders' mail is still there.
            if (failures <= HoldFailures) results.Add(new SubfolderRead(ListingFolder, new FolderRead([], true), Cap, false, Failed: true));
            return new SubfolderPass(results, true, sweep, readingBack, since);
        }

        // Dead skip entries are re-pointed before folders are chosen, so a folder made again under a skipped name isn't read
        // once (with the first-read lookback) before the skip reaches it. The hook gets the listing and whether it is complete, from the one read (see <see cref="Listing"/>).
        var tree = listed.Tree;
        if (repoint is not null && repoint([.. tree.Where(f => !f.Unlisted)], listed.Complete) is { } moved)
            options = options with { Skip = moved };
        var selected = Selected(tree, options).OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
        if (selected.Count > MaxFolders)
            skipped.Add($"{CapNoteStart}{selected.Count} subfolders; only the first {MaxFolders} by name are read.");
        var seen = Seen(selected, tree, now);
        List<MailFolder> order;
        lock (_lock)
            order = selected.Take(MaxFolders).OrderBy(f => _timedOut.GetValueOrDefault(f.EntryId))
                .ThenBy(f => sweep && _sweepLeft.Contains(f.EntryId) ? 0 : 1).ToList(); // stable
        var budget = sweep ? new ReadBudget(SweepBudget, _clock) : null;
        var stop = false;
        DateTimeOffset? horizon = null;
        foreach (var folder in order)
        {
            ct.ThrowIfCancellationRequested();
            if (stop || folder.Unlisted) { results.Add(Failed(folder)); continue; }
            if (budget is not null)
            {
                lock (_lock)
                {
                    if (!budget.Spent) _sweepLeft.Remove(folder.EntryId);
                    else _sweepLeft.Add(folder.EntryId);
                }
                if (budget.Spent) // not reached this sweep: nothing after since is proved; the next sweep reads it first
                {
                    horizon = since;
                    results.Add(new SubfolderRead(folder, new FolderRead([], true), Cap, false));
                    continue;
                }
            }
            var floor = readingBack || seen[folder.EntryId] == DateTimeOffset.MinValue ? DateTimeOffset.MinValue : seen[folder.EntryId] - Lookback;
            var from = since < floor ? floor : since;
            var cursor = Cursor(folder.EntryId);
            var start = sweep ? SweepStart(folder.EntryId, from) : cursor.FilterFrom(from);
            try
            {
                var (got, used, gaveUp) = await MailMerge.ReadAdvancingAsync(c => read(folder, start, c), from, tz, Cap).ConfigureAwait(false);
                if (sweep) (got, used, gaveUp) = await ReadOnAsync(folder, got, used, gaveUp, read, tz, budget!).ConfigureAwait(false);
                if (sweep) SweepReached(folder.EntryId, start, got, gaveUp);
                else
                {
                    cursor.Update(from, got);
                    if (gaveUp) cursor.SkipPast(from, got);
                }
                lock (_lock) { if (poll) _failures.Remove(folder.EntryId); _timedOut.Remove(folder.EntryId); }
                results.Add(new SubfolderRead(folder, got, used, gaveUp));
                // From the floor on: a new folder's mail below it is never read, so it doesn't count.
                horizon = MailMerge.Earlier(horizon, MailMerge.Horizon(got, gaveUp, from, start, tz));
            }
            catch (Exception e) when (classify(e) is var kind && kind != FolderFailure.Fatal)
            {
                skipped.Add($"Inbox subfolder \"{folder.Path}\": {e.GetType().Name}: {e.Message}");
                lock (_lock)
                {
                    _readsSinceList = RelistEvery; // gone or renamed: list again next read
                    if (kind == FolderFailure.RestOfPoll) _timedOut[folder.EntryId] = ++_asks;
                }
                stop = kind == FolderFailure.RestOfPoll;
                results.Add(Failed(folder));
            }
        }
        // A folder past the folder cap, or one the listing never reached (size or depth cut), is never read, so a "Try again"
        // row may be in it: nothing after since is proved.
        bool capped;
        lock (_lock) capped = selected.Count > MaxFolders || _listNotes.Count > 0;
        if (capped) horizon = since;
        return new SubfolderPass(results, false, sweep, readingBack, horizon);

        SubfolderRead Failed(MailFolder folder)
        {
            int n;
            lock (_lock) n = poll ? _failures[folder.EntryId] = _failures.GetValueOrDefault(folder.EntryId) + 1 : _failures.GetValueOrDefault(folder.EntryId);
            horizon = since; // nothing read from it (held or let go): nothing after since is proved
            if (poll && n == HoldFailures + 1)
                skipped.Add($"Inbox subfolder \"{folder.Path}\" couldn't be {(folder.Unlisted ? "listed" : "read")} {n} syncs in a row; Task no longer waits for it.");
            return new SubfolderRead(folder, new FolderRead([], n <= HoldFailures), Cap, false, Failed: true);
        }
    }

    /// <summary>
    /// A sweep's read of a folder cut at its cap, read on from where it got (a minute early: Restrict compares to the
    /// minute) until it is read through, stops early (time, a minute given up on), makes no progress or has had
    /// <see cref="SweepReads"/> reads, or the sweep's budget is spent. The reads join without a gap, so the result is
    /// one read from the first start.
    /// </summary>
    private async Task<(FolderRead Read, int Cap, bool GaveUp)> ReadOnAsync(MailFolder folder, FolderRead got, int used, bool gaveUp,
        Func<MailFolder, DateTimeOffset, int, Task<FolderRead>> read, TimeZoneInfo tz, ReadBudget budget)
    {
        var items = new List<RawMail>(got.Items);
        var ids = items.Select(m => m.EntryId).ToHashSet(StringComparer.Ordinal);
        for (var n = 1; n < SweepReads && got.Capped && !gaveUp && !budget.Spent && got.ReadThrough is { } through; n++)
        {
            var at = through - ReadCursor.Overlap;
            var (next, c, g) = await MailMerge.ReadAdvancingAsync(cap => read(folder, at, cap), at, tz, Cap).ConfigureAwait(false);
            if (next.ReadThrough is not { } t || (t <= through && !g)) break; // no progress: the cut stays where it was
            items.AddRange(next.Items.Where(m => ids.Add(m.EntryId)));
            (got, used, gaveUp) = (next, c, g);
        }
        return (got with { Items = items }, used, gaveUp);
    }

    /// <summary>Where a sweep reads a folder from: past what the last sweep's capped read got to, if that is after <paramref name="from"/>.</summary>
    private DateTimeOffset SweepStart(string id, DateTimeOffset from)
    {
        lock (_lock) return _sweepFrom.TryGetValue(id, out var t) && t - ReadCursor.Overlap > from ? t - ReadCursor.Overlap : from;
    }

    /// <summary>Records where a sweep's read got to: kept while cut short (never moving back), dropped once read through.</summary>
    private void SweepReached(string id, DateTimeOffset start, FolderRead got, bool gaveUp)
    {
        var through = got.ReadThrough?.ToUniversalTime();
        lock (_lock)
        {
            if (gaveUp && through is { } t) // the minute after the one given up on (see ReadCursor.SkipPast)
                _sweepFrom[id] = t.AddTicks(-(t.Ticks % TimeSpan.TicksPerMinute)) + TimeSpan.FromMinutes(1) + ReadCursor.Overlap;
            else if (!got.Partial) _sweepFrom.Remove(id);
            else if (through > start) _sweepFrom[id] = through.Value;
        }
    }

    /// <summary>A listing and whether it is complete, taken together (see <see cref="ListedComplete"/>): one value, so they can't disagree.</summary>
    private readonly record struct Listing(IReadOnlyList<MailFolder> Tree, bool Complete);

    /// <summary>The cached tree, listed again when due; null when listing failed and there is no tree to fall back on.</summary>
    private async Task<Listing?> TreeAsync(MailFolderOptions options, Func<IReadOnlySet<string>, Task<IReadOnlyList<MailFolder>>> list,
        Func<Exception, FolderFailure> classify, List<string> skipped, bool poll)
    {
        IReadOnlyList<MailFolder>? cached;
        lock (_lock)
        {
            cached = _tree;
            if (cached is not null && _readsSinceList < RelistEvery && Equals(_treeFor?.ReadSubfolders, options.ReadSubfolders)
                && _treeFor!.Skip.SetEquals(options.Skip))
            {
                _readsSinceList++;
                foreach (var n in _listNotes) if (!skipped.Contains(n)) skipped.Add(n);
                return new Listing(cached, _listComplete);
            }
        }
        try
        {
            var before = skipped.Count;
            var tree = await list(options.Skip).ConfigureAwait(false);
            var notes = skipped.Skip(before).Where(n => IsCapNote(n) || n == SkipLookupNote).ToList();
            var complete = !tree.Any(f => f.Unlisted)
                && !notes.Any(n => n == ListingCutNote || n == SkipLookupNote || n.StartsWith(DepthNoteStart, StringComparison.Ordinal));
            lock (_lock) (_listNotes, _listComplete) = (notes, complete);
            if (skipped.Contains(ListingCutNote)) lock (_lock) _incomplete = true; // cut: a folder left may have been read before
            var copy = options with { Skip = new HashSet<string>(options.Skip, StringComparer.Ordinal) };
            lock (_lock) (_tree, _treeFor, _readsSinceList, _listFailures) = (tree, copy, 1, 0);
            return new Listing(tree, complete);
        }
        catch (Exception e) when (classify(e) != FolderFailure.Fatal)
        {
            skipped.Add($"Inbox subfolders: {e.GetType().Name}: {e.Message}");
            lock (_lock)
            {
                // Folders listed before are still read (a folder gone since fails on its own); only with none is it held.
                if (cached is not null && _treeFor!.Skip.SetEquals(options.Skip))
                {
                    (_listFailures, _listComplete) = (0, false); // the tree is the one listed before: it may have changed
                    foreach (var n in _listNotes) if (!skipped.Contains(n)) skipped.Add(n);
                    return new Listing(cached, false);
                }
                if (poll) _listFailures++;
                return null;
            }
        }
    }

    private Dictionary<string, DateTimeOffset> Seen(List<MailFolder> selected, IReadOnlyList<MailFolder>? tree, DateTimeOffset now)
    {
        lock (_lock)
        {
            var first = _seen is null;
            if (tree is null) _known.Clear(); // subfolders turned off: every folder is new when turned back on
            else
            {
                if (tree.Any(f => f.Unlisted)) _incomplete = true;
                // Listed but not selected: the owner skips it (or a folder above it), so it is new when taken off the
                // list. A folder not listed at all keeps its time (see the class remarks).
                var picked = selected.Select(f => f.EntryId).ToHashSet(StringComparer.Ordinal);
                foreach (var f in tree) if (!picked.Contains(f.EntryId)) _known.Remove(f.EntryId);
            }
            // Folders past MaxFolders keep their time too: all the selected are here, read this time or not.
            var next = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            foreach (var f in selected)
            {
                if (!_known.TryGetValue(f.EntryId, out var at))
                    _known[f.EntryId] = at = first || _incomplete ? DateTimeOffset.MinValue : now;
                next[f.EntryId] = at;
            }
            _seen = next;
            foreach (var gone in _cursors.Keys.Where(k => !next.ContainsKey(k)).ToList()) _cursors.Remove(gone);
            foreach (var gone in _failures.Keys.Where(k => !next.ContainsKey(k)).ToList()) _failures.Remove(gone);
            foreach (var gone in _sweepFrom.Keys.Where(k => !next.ContainsKey(k)).ToList()) _sweepFrom.Remove(gone);
            foreach (var gone in _timedOut.Keys.Where(k => !next.ContainsKey(k)).ToList()) _timedOut.Remove(gone);
            return next;
        }
    }

    private ReadCursor Cursor(string id)
    {
        lock (_lock)
        {
            if (!_cursors.TryGetValue(id, out var cursor)) _cursors[id] = cursor = new ReadCursor();
            return cursor;
        }
    }
}
