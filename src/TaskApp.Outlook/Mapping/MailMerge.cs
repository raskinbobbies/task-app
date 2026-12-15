using TaskApp.Core;

namespace TaskApp.Outlook.Mapping;

/// <summary>A time limit for reading one folder, checked between items so the items read so far are kept.</summary>
public sealed class ReadBudget
{
    private readonly TimeProvider _clock;
    private readonly long _start;
    private readonly TimeSpan _limit;

    public ReadBudget(TimeSpan limit, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _start = _clock.GetTimestamp();
        _limit = limit;
    }

    private TimeSpan _excluded;

    public bool Spent => _clock.GetElapsedTime(_start) - _excluded >= _limit;

    /// <summary>Runs other work (urgent calls let onto the thread between items) without charging its time to this read.</summary>
    public void Exclude(Action other)
    {
        var start = _clock.GetTimestamp();
        try { other(); }
        finally { _excluded += _clock.GetElapsedTime(start); }
    }
}

/// <summary>
/// The mail read from one folder; <see cref="Partial"/> when the read stopped early (time budget, examined-item cap,
/// or the read cap with more items left: then <see cref="Capped"/> too).
/// <see cref="ReadThrough"/> is the newest delivery time of any item examined, read or not (skipped, non-mail).
/// </summary>
public sealed record FolderRead(List<RawMail> Items, bool Partial, DateTimeOffset? ReadThrough = null, bool Capped = false);

/// <summary>The item loop of one folder read, COM-free so it is unit-tested on Mac.</summary>
public static class FolderScan
{
    /// <summary>
    /// Hard cap on items examined (read, skipped or non-mail) in one read, so a huge folder of meeting requests, reports
    /// or unreadable items can't hold the STA thread; larger than the read cap, which counts only mail actually read.
    /// </summary>
    public static int MaxExamined(int cap) => Math.Max(cap * 10, 1000);

    /// <summary>
    /// Examines <paramref name="items"/> in order until they run out, or (partial) <paramref name="cap"/> mail items
    /// are read with more items left, <paramref name="maxExamined"/> items are examined or <paramref name="budget"/> is
    /// spent. <paramref name="read"/> returns null for non-mail; its non-fatal errors skip the item. <paramref name="received"/>
    /// gives the time of an item that <paramref name="read"/> returned no mail for. Every item is
    /// released, read or not. <paramref name="betweenItems"/> runs before each item (the caller's chance to let other
    /// work onto the thread); its time doesn't count against <paramref name="budget"/>. With
    /// <paramref name="unreadable"/>, each skipped item's <paramref name="identify"/> result is added to it (null when
    /// even that fails), so a caller can tell the same unreadable item read after read.
    /// </summary>
    public static FolderRead Run<T>(IEnumerable<T> items, Func<T, RawMail?> read, Func<T, DateTimeOffset?> received, int cap,
        int maxExamined, ReadBudget budget, List<string> skipped, Func<Exception, bool> isFatal, Action<T> release,
        CancellationToken ct, Action? betweenItems = null, Func<T, UnreadableItem?>? identify = null,
        List<UnreadableItem?>? unreadable = null)
    {
        var result = new List<RawMail>();
        var (examined, partial, capped) = (0, false, false);
        DateTimeOffset? through = null;
        foreach (var item in items)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                if (betweenItems is not null) budget.Exclude(betweenItems);
                // An item is left after the cap: partial, so the caller's watermark can't pass mail that wasn't read.
                if (result.Count >= cap) { partial = capped = true; break; }
                if (budget.Spent || examined >= maxExamined) { partial = true; break; } // the rest comes next sync
                examined++;
                RawMail? mail = null;
                try { if ((mail = read(item)) is not null) result.Add(mail); }
                catch (Exception e) when (!isFatal(e))
                {
                    skipped.Add($"{e.GetType().Name}: {e.Message}"); // poison item
                    if (unreadable is not null)
                    {
                        try { unreadable.Add(identify?.Invoke(item)); }
                        catch (Exception i) when (!isFatal(i)) { unreadable.Add(null); }
                    }
                }
                // Skipped and non-mail items count too, so a partial read still moves past them.
                // A mail's time is already read; received is asked only about items that gave none.
                try { if ((mail is null ? received(item) : mail.EarliestAt ?? mail.ReceivedAt) is { } t && (through is null || t > through)) through = t; }
                catch (Exception e) when (!isFatal(e)) { }
            }
            finally { release(item); }
        }
        return new FolderRead(result, partial, through, capped);
    }
}

/// <summary>An item a folder read skipped: its entry id (stable across reads) and a name for the owner (its subject).</summary>
public sealed record UnreadableItem(string Id, string Name);

/// <summary>
/// Flagged mail Outlook can't read (IRM, corrupt) is flagged but never in the flagged set, so while one exists "not in
/// the set" can't mean "not flagged". One that is unreadable on <see cref="Threshold"/> whole flagged reads in a row is
/// taken as known-unreadable: it stops holding that back. Any read it reads fine, or isn't skipped in, starts it over.
/// </summary>
public sealed class UnreadableFlags(int threshold = UnreadableFlags.DefaultThreshold)
{
    public const int DefaultThreshold = 3;
    private Dictionary<string, int> _runs = new(StringComparer.Ordinal);

    public int Threshold { get; } = threshold;

    /// <summary>Entry ids of the flagged items now known-unreadable: still flagged, so never "not flagged".</summary>
    public IReadOnlySet<string> Known { get; private set; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Whether a mail is flagged, from the last flagged read: in the set, yes; known-unreadable, can't tell (it is
    /// flagged but couldn't be read, so "no" would look like an unflag and a later good read like a new flag);
    /// otherwise no when the flagged read was whole, else can't tell.
    /// </summary>
    public static bool? FlagState(string id, IReadOnlySet<string> flaggedIds, bool flagsKnown, IReadOnlySet<string> unreadable) =>
        flaggedIds.Contains(id) ? true : unreadable.Contains(id) || !flagsKnown ? null : false;

    /// <summary>
    /// Records the items one whole flagged read skipped (null: an item that couldn't even be named). Returns whether
    /// every one is known-unreadable, and those that became so with this read (to name once).
    /// </summary>
    public (bool AllKnown, IReadOnlyList<UnreadableItem> NewlyKnown) Record(IReadOnlyList<UnreadableItem?> items)
    {
        var next = new Dictionary<string, int>(StringComparer.Ordinal);
        var newly = new List<UnreadableItem>();
        foreach (var item in items.OfType<UnreadableItem>().DistinctBy(i => i.Id))
        {
            next[item.Id] = _runs.GetValueOrDefault(item.Id) + 1;
            if (next[item.Id] == Threshold) newly.Add(item);
        }
        _runs = next;
        Known = next.Where(r => r.Value >= Threshold).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        return (items.All(i => i is not null && next[i.Id] >= Threshold), newly);
    }
}

/// <summary>
/// Where the next Inbox read starts. The pipeline's watermark only moves with mail returned, so after a partial read
/// that ended in a stretch of skipped or non-mail items, the next poll asks for the same <c>since</c> again; this
/// resumes after the items already examined instead of stalling on the same stretch every poll. Only for that same
/// <c>since</c>; a late-arrival sweep (an older <c>since</c>) neither uses nor changes the point, and a completed read
/// or a newer <c>since</c> clears it, so mail delivered late below the point is read again by the next poll.
/// Known limit: more than <see cref="FolderScan.MaxExamined"/> items in one minute never get past that minute
/// (Restrict compares to the minute); up to there <see cref="MailMerge.ReadAdvancingAsync"/> raises the cap. In
/// memory, thread-safe.
/// </summary>
public sealed class ReadCursor
{
    /// <summary>Restrict compares to the minute, so a resumed read starts this much before the saved point.</summary>
    public static readonly TimeSpan Overlap = TimeSpan.FromMinutes(1);
    private readonly object _lock = new();
    private (DateTimeOffset Since, DateTimeOffset ThroughUtc)? _resume;

    /// <summary>The lower bound for the Inbox Restrict filter; <see cref="MailMerge.Select"/> still uses <c>since</c>.</summary>
    public DateTimeOffset FilterFrom(DateTimeOffset since)
    {
        lock (_lock) return _resume is { } r && r.Since == since && r.ThroughUtc - Overlap > since ? r.ThroughUtc - Overlap : since;
    }

    /// <summary>
    /// After a read that gave up on one minute (more mail in it than the biggest cap): the next read of the same
    /// <paramref name="since"/> starts at the minute after the last item examined.
    /// </summary>
    public void SkipPast(DateTimeOffset since, FolderRead inbox)
    {
        if (inbox.ReadThrough?.ToUniversalTime() is not { } through) return;
        var nextMinute = through.AddTicks(-(through.Ticks % TimeSpan.TicksPerMinute)) + TimeSpan.FromMinutes(1);
        lock (_lock)
        {
            if (_resume is { } r && since < r.Since) return; // a late-arrival sweep: leave the main read's point alone
            _resume = (since, nextMinute + Overlap);
        }
    }

    /// <summary>Records where a read of <paramref name="since"/> got to.</summary>
    /// <remarks>
    /// No progress: a partial read that examined nothing (<see cref="FolderRead.ReadThrough"/> null, e.g. the
    /// budget was spent before the first item) or examined nothing newer than <paramref name="since"/> or the saved
    /// point. For the same <c>since</c> a saved point is kept (it never moves back), so the next poll resumes from it
    /// again; otherwise (a newer <c>since</c>, or no point yet) there is no point and the next poll reads from
    /// <c>since</c>, i.e. the same stretch is examined again.
    /// </remarks>
    public void Update(DateTimeOffset since, FolderRead inbox)
    {
        lock (_lock)
        {
            if (_resume is { } r && since < r.Since) return; // a late-arrival sweep: leave the main read's point alone
            if (!inbox.Partial) { _resume = null; return; }
            var through = inbox.ReadThrough?.ToUniversalTime();
            if (through > since && (_resume is not { } p || p.Since != since || through > p.ThroughUtc)) _resume = (since, through.Value);
            else if (_resume?.Since != since) _resume = null; // no progress on the same since keeps the point
        }
    }
}

/// <summary>A merged source read.</summary>
/// <param name="Horizon">
/// The proof horizon: mail received after the read's <c>since</c> and before this was in a stretch every folder read
/// examined without a gap, so mail there that the read didn't return isn't in any folder read. Null: every folder was
/// read through. Flagged mail (the To-Do folder, newest first) is left out, as it never counted as newer mail.
/// </param>
public sealed record Merged(List<SourceMessage> Messages, bool Partial, DateTimeOffset? Horizon);

public static class MailMerge
{
    /// <summary>
    /// Whether the source's read was incomplete (the pipeline's ReadComplete is the opposite). An Inbox read that hit
    /// its cap with mail left is partial: "no longer in the Inbox" may only be concluded from a complete read. The
    /// flagged read is newest first and capped by design, so only an early stop (time) makes it partial.
    /// <paramref name="gaveUp"/> (<see cref="ReadAdvancingAsync"/> skipped the rest of a minute) is partial too: mail
    /// in that minute was never read, so a miss in this read proves nothing.
    /// </summary>
    public static bool IsPartial(FolderRead inbox, FolderRead flagged, bool gaveUp = false) =>
        gaveUp || inbox.Partial || (flagged.Partial && !flagged.Capped);

    /// <summary>What a partial read cut, for the owner (counts only); null when the read was complete.</summary>
    public static string? PartialNote(FolderRead inbox, FolderRead flagged, bool gaveUp, int cap, int returned, TimeSpan timeout)
    {
        var gaveUpNote = gaveUp ? $"Outlook read: over {cap} mails arrived in one minute; {inbox.Items.Count} were read and the rest of that minute is skipped." : null;
        if (!IsPartial(inbox, flagged)) return gaveUpNote;
        // Both can happen in one read (the Inbox gave up, then the flagged read ran out of time): say both.
        return (gaveUpNote is null ? "" : gaveUpNote + " ") + $"Outlook read stopped {(inbox.Capped ? $"at {cap} items" : $"after {timeout.TotalMinutes:0} minutes")} ({(inbox.Partial ? "Inbox" : "flagged mail")}): "
            + $"returned {returned} of {inbox.Items.Count} Inbox and {flagged.Items.Count} flagged items read; the rest comes in the next sync.";
    }

    /// <summary>
    /// True when a capped Inbox read gives the caller's watermark nothing to move to: every mail it read is at or
    /// before <paramref name="since"/> (Restrict compares to the minute, so that minute is read again) or shares the
    /// time of the last one read (which waits, because more mail may share it).
    /// </summary>
    public static bool Stuck(FolderRead inbox, DateTimeOffset since, TimeZoneInfo tz) =>
        inbox.Capped && Select(inbox, [], since, tz, int.MaxValue).Count == 0;

    /// <summary>
    /// Reads the Inbox with <paramref name="cap"/>; while the read is <see cref="Stuck"/> (hundreds of mails in one
    /// minute), reads again with twice the cap, up to <see cref="FolderScan.MaxExamined"/> of the first cap (5,000
    /// for 500), so the same stretch isn't read forever. Returns the read and the cap it used, which is also the
    /// limit to give <see cref="Select"/>. GaveUp: still stuck at the biggest cap; the caller skips that minute
    /// (<see cref="ReadCursor.SkipPast"/>) and reports the source's read as partial with a count
    /// (<see cref="IsPartial"/>, <see cref="PartialNote"/>).
    /// </summary>
    public static async Task<(FolderRead Inbox, int Cap, bool GaveUp)> ReadAdvancingAsync(Func<int, Task<FolderRead>> read, DateTimeOffset since, TimeZoneInfo tz, int cap)
    {
        var max = FolderScan.MaxExamined(cap);
        while (true)
        {
            var inbox = await read(cap).ConfigureAwait(false);
            if (!Stuck(inbox, since, tz)) return (inbox, cap, false);
            // Even the biggest cap is stuck: give the folder read back uncut, so Select returns all of it and the
            // watermark moves past this minute (its unread rest is skipped) instead of the same thousands of items
            // being read on every poll. GaveUp still makes the source's read partial (IsPartial).
            if (cap >= max) return (inbox with { Partial = false, Capped = false }, cap, true);
            cap = Math.Min(cap * 2, max);
        }
    }

    /// <summary>
    /// Inbox mail after <paramref name="since"/> plus flagged mail, deduped, oldest first, capped at
    /// <paramref name="maxItems"/>. The caller advances its watermark to the newest ReceivedAt returned, so this never
    /// returns anything newer than Inbox mail it hasn't read: when the Inbox read was partial (read oldest first and
    /// stopped early), only mail strictly older than the last Inbox item read is returned (mail at that same time may
    /// still be unread), and the rest comes in the next sync.
    /// </summary>
    /// <remarks>
    /// No progress: a partial Inbox read that read and examined nothing after <paramref name="since"/>
    /// reads through <c>since</c> itself: no Inbox mail is returned, and of the flagged mail only what was received
    /// before <c>since</c>. Nothing returned is newer than <c>since</c>, so the caller's watermark stays put;
    /// <see cref="ReadCursor"/> decides where the next read starts.
    /// </remarks>
    public static List<SourceMessage> Select(FolderRead inbox, IEnumerable<RawMail> flagged, DateTimeOffset since, TimeZoneInfo tz, int maxItems) =>
        Select([inbox], flagged, since, tz, maxItems);

    /// <summary>
    /// As above for several folders read oldest first after the same <paramref name="since"/> (the Inbox and its
    /// subfolders): when any read was partial, only mail strictly older than the least-read partial folder got to
    /// is returned, so the shared watermark can't pass mail one folder hasn't been read through.
    /// </summary>
    /// <remarks>
    /// <paramref name="holdBack"/> false (a late-arrival sweep, which never moves the watermark): nothing is held back,
    /// so one busy folder can't hide another folder's late mail from the sweep.
    /// </remarks>
    public static List<SourceMessage> Select(IReadOnlyList<FolderRead> reads, IEnumerable<RawMail> flagged, DateTimeOffset since, TimeZoneInfo tz, int maxItems,
        bool holdBack = true)
    {
        var mapped = reads.Select(r => r.Items.Select(m => MailMapper.Map(m, tz)).ToList()).ToList();
        var all = mapped.SelectMany(f => f.Where(m => m.ReceivedAt > since)).Concat(flagged.Select(m => MailMapper.Map(m, tz)));
        DateTimeOffset? clamp = null;
        for (var i = 0; i < reads.Count; i++)
        {
            if (!reads[i].Partial) continue;
            var readThrough = ReadThrough(reads[i], mapped[i], since);
            if (clamp is null || readThrough < clamp) clamp = readThrough;
        }
        if (holdBack && clamp is { } c) all = all.Where(m => m.ReceivedAt < c);
        return all.DistinctBy(m => m.SourceId).OrderBy(m => m.ReceivedAt).Take(maxItems).ToList();
    }

    /// <summary>How far a partial read got: every item before this was examined (mail strictly older is all read).</summary>
    private static DateTimeOffset ReadThrough(FolderRead read, List<SourceMessage> mapped, DateTimeOffset since)
    {
        var through = mapped.Count > 0 ? mapped.Max(m => m.ReceivedAt) : since;
        // Skipped and non-mail items were examined through here too.
        return read.ReadThrough is { } examined && examined > through ? examined : through;
    }

    /// <summary>
    /// One folder's proof horizon (see <see cref="Merged.Horizon"/>): the time before which the read examined every item
    /// after <paramref name="since"/> without a gap; null when it read everything. A read that started later than
    /// <paramref name="since"/> (resumed, or a new folder's floor) proves nothing; one that gave up on a minute proves
    /// up to that minute; one cut short, up to where it got.
    /// </summary>
    public static DateTimeOffset? Horizon(FolderRead read, bool gaveUp, DateTimeOffset since, DateTimeOffset start, TimeZoneInfo tz)
    {
        if (start > since) return since;
        if (gaveUp) return read.ReadThrough is { } t ? t.AddTicks(-(t.UtcTicks % TimeSpan.TicksPerMinute)) : since;
        return read.Partial ? ReadThrough(read, read.Items.Select(m => MailMapper.Map(m, tz)).ToList(), since) : null;
    }

    /// <summary>The earlier of two horizons; null is "everything".</summary>
    public static DateTimeOffset? Earlier(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a < b ? a : b;

    /// <summary>
    /// One source read put together: the Inbox (read from <paramref name="inboxStart"/>, which the Inbox cursor may put
    /// after <paramref name="since"/>), its subfolders and flagged mail. COM-free, so the tests merge exactly as the
    /// source does.
    /// </summary>
    public static Merged Merge(FolderRead inbox, bool gaveUp, DateTimeOffset inboxStart, SubfolderPass pass, FolderRead flagged,
        DateTimeOffset since, TimeZoneInfo tz)
    {
        // No item limit beyond the folder caps: everything read is returned (a cut would pass unread mail silently).
        var messages = Select([inbox, .. pass.Reads.Select(s => s.Read)], flagged.Items, since, tz, int.MaxValue, holdBack: !pass.Sweep);
        // The flagged read is newest first and capped by design; only an early stop (time) makes it partial.
        // Reading back, a let-go folder (or listing) doesn't make the read partial: pressing again can't get it (it is
        // named instead). A held listing is in the reads as a failed pseudo-folder, so it counts either way.
        var partial = IsPartial(inbox, flagged, gaveUp) || IsPartial(pass.Reads, pass.ReadingBack) || (pass.ListFailed && !pass.ReadingBack);
        return new Merged(messages, partial, Earlier(Horizon(inbox, gaveUp, since, inboxStart, tz), pass.Horizon));
    }

    /// <summary>
    /// Whether the subfolder reads leave the source's read incomplete: one was cut short, gave up on a minute, or
    /// couldn't be read at all (its mail is still there; the late-arrival sweep reads it again). While reading back
    /// ("Read older mail"), a folder that has been let go (<see cref="SubfolderReader.HoldFailures"/>) doesn't count:
    /// asking again can't get it, so the read-back ends done and names it (<see cref="SubfolderNote"/>).
    /// </summary>
    public static bool IsPartial(IEnumerable<SubfolderRead> subfolders, bool readingBack = false) =>
        subfolders.Any(s => s.Read.Partial || s.GaveUp || (s.Failed && !readingBack));

    /// <summary>What the subfolder reads cut, for the owner; null when nothing was.</summary>
    public static string? SubfolderNote(IReadOnlyList<SubfolderRead> subfolders)
    {
        var cut = subfolders.Where(s => (s.Read.Partial || s.GaveUp) && !s.Failed).Select(s => $"\"{s.Folder.Path}\"").ToList();
        var failed = subfolders.Count(s => s.Failed && s.Read.Partial && !s.Folder.Unlisted);
        var unlisted = subfolders.Where(s => s.Failed && s.Read.Partial && s.Folder.Unlisted).Select(s => $"\"{s.Folder.Path}\"").ToList();
        var letGo = subfolders.Where(s => s.Failed && !s.Read.Partial).Select(s => $"\"{s.Folder.Path}\"").ToList();
        if (cut.Count == 0 && failed == 0 && unlisted.Count == 0 && letGo.Count == 0) return null;
        var parts = new List<string>();
        if (cut.Count > 0) parts.Add($"stopped early in {List(cut)}; the rest comes in the next sync");
        if (failed > 0) parts.Add($"couldn't read {failed} subfolder{(failed == 1 ? "" : "s")}");
        if (unlisted.Count > 0) parts.Add($"couldn't list {List(unlisted)} or the folders under {(unlisted.Count == 1 ? "it" : "them")}");
        if (letGo.Count > 0) parts.Add($"{List(letGo)} can't be read and {(letGo.Count == 1 ? "is" : "are")} no longer waited for");
        return "Outlook read of Inbox subfolders: " + string.Join("; ", parts) + ".";

        static string List(List<string> names) => string.Join(", ", names.Take(3)) + (names.Count > 3 ? $" and {names.Count - 3} more" : "");
    }
}
