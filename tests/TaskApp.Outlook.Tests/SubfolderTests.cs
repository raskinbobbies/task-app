using System.Diagnostics;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;
using Xunit.Abstractions;

namespace TaskApp.Outlook.Tests;

/// <summary>
/// A fake Inbox folder tree read the way OutlookMailSource reads Outlook: the Inbox with its own cursor and cap, then
/// each subfolder through <see cref="SubfolderReader"/>, merged by <see cref="MailMerge.Select(IReadOnlyList{FolderRead}, IEnumerable{RawMail}, DateTimeOffset, TimeZoneInfo, int)"/>.
/// </summary>
public class SubfolderTests(ITestOutputHelper output)
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private const string Store = "store-1";

    private static readonly MailFolder Projects = new("f-projects", Store, "Projects", null);
    private static readonly MailFolder Alpha = new("f-alpha", Store, "Projects/Alpha", "f-projects");
    private static readonly MailFolder News = new("f-news", Store, "Newsletters", null);

    /// <summary>Folder contents by entry id ("inbox" for the Inbox).</summary>
    private readonly Dictionary<string, List<RawMail>> _mail = new() { ["inbox"] = [] };
    private readonly List<MailFolder> _tree = [Projects, Alpha, News];
    /// <summary>Folders whose read throws, with the Outlook status OutlookConnection would translate the error to.</summary>
    private readonly Dictionary<string, OutlookStatus> _broken = [];
    private OutlookStatus? _listBroken;
    private int _lists;
    /// <summary>The listing stops at its size limit with folders left (adds the note the real lister adds).</summary>
    private bool _listCut;
    private List<string>? _readSkipped;
    private int _folderReads;
    private readonly Dictionary<string, int> _asked = [];
    /// <summary>Runs on each subfolder read (e.g. to move a fake clock).</summary>
    private Action<string>? _onRead;

    private void Put(string folder, string id, DateTimeOffset at) =>
        (_mail.TryGetValue(folder, out var l) ? l : _mail[folder] = []).Add(RawMail.Unguarded(id, $"Subject {id}", at, $"conv-{id}"));

    /// <summary>Restrict(ReceivedTime >= start, to the minute), oldest first, then the real item loop.</summary>
    private FolderRead Read(string folder, DateTimeOffset start, int cap)
    {
        _folderReads++;
        _asked[folder] = _asked.GetValueOrDefault(folder) + 1;
        if (folder != "inbox") _onRead?.Invoke(folder);
        if (_broken.TryGetValue(folder, out var status)) throw new StatusException(status);
        var minute = start.AddTicks(-(start.Ticks % TimeSpan.TicksPerMinute));
        var items = _mail.GetValueOrDefault(folder, []).Where(m => m.ReceivedAt >= minute).OrderBy(m => m.ReceivedAt).ToList();
        return FolderScan.Run(items, m => m, m => m.ReceivedAt, cap, FolderScan.MaxExamined(cap), new ReadBudget(TimeSpan.FromMinutes(5)),
            [], _ => false, _ => { }, CancellationToken.None);
    }

    /// <summary>
    /// What reaches the reader in production: OutlookConnection translates every STA-call error to an
    /// OutlookUnavailableException with a status, which Com.IsFatal calls fatal. This stands in for it (COM-free).
    /// </summary>
    private sealed class StatusException(OutlookStatus status) : Exception($"Reading Outlook failed ({status}).")
    {
        public OutlookStatus Status { get; } = status;
    }

    private FolderFailure Classify(Exception e) =>
        SubfolderReader.Classify(e is StatusException s ? s.Status : null, e is OperationCanceledException or StatusException, _guardOpen);

    /// <summary>The guard gate (<see cref="GuardGate.IsOpen"/>): closed once a guarded read was refused.</summary>
    private bool _guardOpen = true;

    private Task<IReadOnlyList<MailFolder>> List(IReadOnlySet<string> skip)
    {
        _lists++;
        if (_listCut) _readSkipped!.Add(SubfolderReader.ListingCutNote); // as OutlookMailSource.ListFolders does at 1000 folders
        if (_listBroken is { } status) throw new StatusException(status);
        return Task.FromResult<IReadOnlyList<MailFolder>>(_tree.ToList());
    }

    private SubfolderReader _reader = new(TimeSpan.FromDays(2), cap: 100);
    private readonly ReadCursor _inboxCursor = new();
    private MailFolderOptions _options = MailFolderOptions.Default;
    /// <summary>The owner of the skip list's hook (see <see cref="SubfolderReader.ReadAsync"/>); null: none.</summary>
    private Func<IReadOnlyList<MailFolder>, bool, IReadOnlySet<string>?>? _repoint;

    /// <summary>One source read, as OutlookMailSource.ReadSinceAsync does it (no flagged mail).</summary>
    private async Task<(List<SourceMessage> Messages, bool Partial, List<string> Skipped)> ReadSince(DateTimeOffset since, DateTimeOffset? now = null,
        bool readingBack = false, int inboxCap = 500)
    {
        var from = _inboxCursor.FilterFrom(since);
        var (inbox, cap, gaveUp) = await MailMerge.ReadAdvancingAsync(c => Task.FromResult(Read("inbox", from, c)), since, Utc, inboxCap);
        _inboxCursor.Update(since, inbox);
        var skipped = _readSkipped = new List<string>();
        var pass = await _reader.ReadAsync(_options, List, (f, start, c) => Task.FromResult(Read(f.EntryId, start, c)), Classify,
            since, Utc, now ?? Now, readingBack, skipped, CancellationToken.None, _repoint);
        var merged = MailMerge.Merge(inbox, gaveUp, from, pass, new FolderRead([], false), since, Utc); // as OutlookMailSource
        _horizon = merged.Horizon;
        return (merged.Messages, merged.Partial, skipped);
    }

    /// <summary>The last <see cref="ReadSince"/>'s proof horizon (null: everything read through).</summary>
    private DateTimeOffset? _horizon;

    /// <summary>The pipeline's gone rule (IngestPipeline.ResolveRetrying) for a row at <paramref name="at"/> the read didn't return.</summary>
    private bool ProvedGone(List<SourceMessage> got, DateTimeOffset at) =>
        TaskApp.Pipeline.IngestPipeline.ReadPast(at, got.Count > 0 ? got.Max(m => m.ReceivedAt) : null, _horizon);

    /// <summary>Polls like the pipeline (watermark to the newest returned, 10-minute overlap) until nothing new comes.</summary>
    private async Task<HashSet<string>> PollUntilQuiet(DateTimeOffset watermark, int maxPolls = 20)
    {
        var seen = new HashSet<string>();
        for (var i = 0; i < maxPolls; i++)
        {
            var (got, _, _) = await ReadSince(watermark - TimeSpan.FromMinutes(10));
            var fresh = got.Where(m => seen.Add(m.SourceId)).ToList();
            if (got.Count > 0 && got.Max(m => m.ReceivedAt) > watermark) watermark = got.Max(m => m.ReceivedAt);
            if (fresh.Count == 0) return seen;
        }
        throw new InvalidOperationException("Never went quiet.");
    }

    [Fact]
    public async Task A_folder_made_again_under_a_skipped_name_is_not_read_in_the_pass_that_re_points_the_skip()
    {
        _options = _options with { Skip = new HashSet<string> { "f-news" } };
        _tree.Remove(News);
        _tree.Add(new MailFolder("f-news-2", Store, "Newsletters", null)); // Newsletters deleted and made again
        Put("f-news-2", "n-1", Now.AddMinutes(1));
        _repoint = (listed, complete) => complete && listed.Any(f => f.EntryId == "f-news-2") ? new HashSet<string> { "f-news-2" } : null;

        await ReadSince(Now - TimeSpan.FromDays(1), Now.AddMinutes(2));

        Assert.False(_asked.ContainsKey("f-news-2")); // skipped in the pass that found it
    }

    [Fact]
    public async Task Without_the_hook_the_made_again_folder_is_read_in_that_pass()
    {
        _options = _options with { Skip = new HashSet<string> { "f-news" } };
        _tree.Remove(News);
        _tree.Add(new MailFolder("f-news-2", Store, "Newsletters", null));
        Put("f-news-2", "n-1", Now.AddMinutes(1));

        await ReadSince(Now - TimeSpan.FromDays(1), Now.AddMinutes(2));

        Assert.True(_asked.ContainsKey("f-news-2")); // what the hook prevents
    }

    [Fact]
    public async Task A_listing_with_a_skipped_folder_that_couldnt_be_looked_up_is_not_complete()
    {
        _readSkipped = [];
        await ReadSince(Now - TimeSpan.FromDays(1));
        Assert.True(_reader.ListedComplete);
        _reader = new SubfolderReader(TimeSpan.FromDays(2), cap: 100);
        Task<IReadOnlyList<MailFolder>> Noted(IReadOnlySet<string> skip) { _readSkipped!.Add(SubfolderReader.SkipLookupNote); return List(skip); }
        var skipped = _readSkipped = [];
        await _reader.ReadAsync(_options, Noted, (f, start, c) => Task.FromResult(Read(f.EntryId, start, c)), Classify,
            Now - TimeSpan.FromDays(1), Utc, Now, false, skipped, CancellationToken.None);

        Assert.False(_reader.ListedComplete);
    }

    [Theory]
    [InlineData(@"\\me@x.test\Inbox", @"\\me@x.test\Inbox\Projects\Alpha", "Projects/Alpha")]
    [InlineData(@"\\me@x.test\Inbox", @"\\ME@x.test\inbox\Archive", "Archive")]
    [InlineData(@"\\me@x.test\Inbox", @"\\me@x.test\Deleted Items\Alpha", null)] // moved out of the Inbox
    [InlineData(@"\\me@x.test\Inbox", @"\\me@x.test\Inbox", null)] // the Inbox itself
    [InlineData(@"\\me@x.test\Inbox", @"\\me@x.test\Inbox2\Alpha", null)] // a sibling with the same start
    public void A_skipped_folder_resolved_by_id_gets_its_path_under_the_Inbox(string inbox, string folder, string? expected) =>
        Assert.Equal(expected, SubfolderReader.RelativePath(inbox, folder));

    [Fact]
    public async Task New_mail_in_a_subfolder_and_its_subfolder_is_read_with_the_Inbox()
    {
        var since = Now.AddHours(-1);
        Put("inbox", "in-1", Now.AddMinutes(-30));
        Put("f-projects", "proj-1", Now.AddMinutes(-20)); // filed by a rule
        Put("f-alpha", "alpha-1", Now.AddMinutes(-10));   // two levels down
        Put("f-alpha", "alpha-old", Now.AddHours(-3));    // before the watermark: not this read's

        var (got, partial, _) = await ReadSince(since);

        Assert.Equal(["in-1", "proj-1", "alpha-1"], got.Select(m => m.SourceId)); // oldest first, one stream
        Assert.False(partial);
    }

    [Fact]
    public async Task Skipped_folders_and_everything_under_them_are_not_read()
    {
        Put("f-projects", "proj-1", Now.AddMinutes(-20));
        Put("f-alpha", "alpha-1", Now.AddMinutes(-10));
        Put("f-news", "news-1", Now.AddMinutes(-5));
        _options = new MailFolderOptions(true, new HashSet<string> { "f-projects" });

        var (got, _, _) = await ReadSince(Now.AddHours(-1));
        Assert.Equal(["news-1"], got.Select(m => m.SourceId));

        _options = new MailFolderOptions(false, new HashSet<string>());
        _folderReads = 0;
        Assert.Empty((await ReadSince(Now.AddHours(-1))).Messages);
        Assert.Equal(1, _folderReads); // the Inbox only
    }

    [Fact]
    public async Task A_late_arrival_in_a_subfolder_is_found_by_the_late_sweep_not_the_poll()
    {
        var watermark = Now.AddMinutes(-5);
        // Synced late: its received time is an hour behind the watermark.
        Put("f-projects", "late-1", Now.AddHours(-1));

        Assert.Empty((await ReadSince(watermark - TimeSpan.FromMinutes(10))).Messages); // the poll's overlap doesn't reach it
        var sweep = await ReadSince(watermark - TimeSpan.FromDays(3));
        Assert.Equal(["late-1"], sweep.Messages.Select(m => m.SourceId));
    }

    [Fact]
    public async Task A_big_subfolder_is_read_a_cap_at_a_time_without_losing_or_starving_mail()
    {
        var watermark = Now.AddHours(-5);
        for (var i = 0; i < 250; i++) Put("f-news", $"news-{i}", watermark.AddMinutes(1 + i)); // a burst over four hours
        Put("inbox", "in-early", watermark.AddMinutes(30));
        Put("inbox", "in-late", Now.AddMinutes(-1));

        var first = await ReadSince(watermark - TimeSpan.FromMinutes(10));
        Assert.True(first.Partial);
        Assert.Contains("in-early", first.Messages.Select(m => m.SourceId));
        // Held back, not lost: newer than the big folder's 100th mail, so the watermark can't pass that folder's rest.
        Assert.DoesNotContain("in-late", first.Messages.Select(m => m.SourceId));
        Assert.True(first.Messages.Count <= 101);

        var all = await PollUntilQuiet(first.Messages.Max(m => m.ReceivedAt));
        all.UnionWith(first.Messages.Select(m => m.SourceId));
        Assert.Equal(252, all.Count); // every mail, in a few polls
    }

    [Fact]
    public async Task More_mail_in_one_minute_than_the_folder_cap_still_moves_on()
    {
        var minute = Now.AddMinutes(-30);
        for (var i = 0; i < 150; i++) Put("f-projects", $"burst-{i}", minute);
        Put("inbox", "in-after", Now.AddMinutes(-1));

        var (got, _, _) = await ReadSince(Now.AddHours(-1));
        Assert.Equal(151, got.Count); // the folder's cap was raised for that minute, as the Inbox's is
    }

    [Fact]
    public async Task A_newly_enabled_folder_is_read_no_further_back_than_the_initial_lookback()
    {
        _options = new MailFolderOptions(true, new HashSet<string> { "f-news" });
        await ReadSince(Now.AddHours(-1)); // first read: News skipped
        Put("f-news", "news-5d", Now.AddDays(-5));
        Put("f-news", "news-1d", Now.AddDays(-1));
        Put("f-projects", "proj-2.5d", Now.AddDays(-2.5));

        _options = MailFolderOptions.Default; // News taken off the skip list
        var sweep = await ReadSince(Now.AddDays(-3)); // a late sweep reaches three days back
        // Projects was always read: the whole sweep. News is new: two days before it was turned on.
        Assert.Equal(["proj-2.5d", "news-1d"], sweep.Messages.Select(m => m.SourceId));

        var back = await ReadSince(Now.AddDays(-14), readingBack: true); // "Read older mail" has no floor
        Assert.Contains("news-5d", back.Messages.Select(m => m.SourceId));
    }

    [Fact]
    public async Task Folders_there_at_the_first_read_have_no_floor_but_a_new_one_does()
    {
        _reader = new SubfolderReader(TimeSpan.FromDays(2), relistEvery: 1); // a new folder is found at the next listing
        Put("f-projects", "proj-2.5d", Now.AddDays(-2.5));
        Assert.Single((await ReadSince(Now.AddDays(-3))).Messages);

        var created = new MailFolder("f-new", Store, "Created later", null);
        _tree.Add(created);
        Put("f-new", "new-2.5d", Now.AddDays(-2.5));
        Put("f-new", "new-1d", Now.AddDays(-1));
        var later = Now.AddHours(1);
        var got = await ReadSince(later.AddDays(-3), now: later);
        Assert.Equal(["new-1d"], got.Messages.Select(m => m.SourceId).Where(id => id.StartsWith("new-")));
    }

    [Fact]
    public async Task A_folder_Outlook_cant_read_holds_the_watermark_then_is_let_go_and_the_others_are_still_read()
    {
        _broken["f-projects"] = OutlookStatus.Failed; // what OutlookConnection makes of a COM error: fatal to Com.IsFatal
        Put("f-news", "news-1", Now.AddMinutes(-5));
        Put("inbox", "in-1", Now.AddMinutes(-4));
        var since = Now.AddHours(-1);
        for (var poll = 1; poll <= 3; poll++)
        {
            var (held, partial, skipped) = await ReadSince(since);
            Assert.Empty(held); // read, but held at since: the watermark mustn't pass the unread folder's mail
            Assert.True(partial);
            Assert.Contains(skipped, s => s.Contains("\"Projects\""));
        }
        var (got, stillPartial, notes) = await ReadSince(since);
        Assert.Equal(["news-1", "in-1"], got.Select(m => m.SourceId)); // let go after three polls, and named
        Assert.True(stillPartial); // still no "no longer in the Inbox" from this read
        Assert.Contains(notes, n => n.Contains("no longer waits"));

        _broken.Clear();
        Put("f-projects", "proj-1", Now.AddMinutes(-30));
        Assert.Contains("proj-1", (await ReadSince(since)).Messages.Select(m => m.SourceId)); // back, and read again
    }

    [Fact]
    public async Task Outlook_not_answering_skips_the_folders_left_this_poll_and_closed_Outlook_fails_the_read()
    {
        _broken["f-news"] = OutlookStatus.Busy; // sorted by path: Newsletters, Projects, Projects/Alpha
        _folderReads = 0;
        await ReadSince(Now.AddHours(-1));
        Assert.Equal(2, _folderReads); // the Inbox and Newsletters; each folder left would wait as long

        _broken["f-news"] = OutlookStatus.NotRunning;
        await Assert.ThrowsAsync<StatusException>(() => ReadSince(Now.AddHours(-1)));
    }

    [Fact]
    public async Task A_folder_that_denies_access_stays_its_own_problem_unless_the_guard_refused()
    {
        Put("inbox", "in-1", Now.AddMinutes(-6));
        Put("f-projects", "proj-1", Now.AddMinutes(-7));
        _broken["f-news"] = OutlookStatus.GuardDenied; // what OutlookConnection makes of any "access denied"
        var since = Now.AddHours(-1);
        for (var i = 0; i < _reader.HoldFailures; i++) await ReadSince(since); // holds as any failing folder, then is let go
        var (got, _, skipped) = await ReadSince(since);
        Assert.Equal(["in-1", "proj-1"], got.Select(m => m.SourceId).Order());
        Assert.Contains(skipped, s => s.Contains("Newsletters"));

        _guardOpen = false;
        await Assert.ThrowsAsync<StatusException>(() => ReadSince(since));
    }

    [Fact]
    public async Task A_failed_folder_list_holds_only_when_there_is_no_earlier_list()
    {
        Put("inbox", "in-1", Now.AddMinutes(-4));
        Put("f-news", "news-1", Now.AddMinutes(-5));
        _listBroken = OutlookStatus.Failed;
        var (held, partial, _) = await ReadSince(Now.AddHours(-1));
        Assert.Empty(held);
        Assert.True(partial);

        _listBroken = null;
        await ReadSince(Now.AddHours(-1));
        _reader = new SubfolderReader(TimeSpan.FromDays(2), relistEvery: 1); // list every read
        await ReadSince(Now.AddHours(-1));
        _listBroken = OutlookStatus.Failed;
        var (got, _, _) = await ReadSince(Now.AddHours(-1));
        Assert.Equal(["news-1", "in-1"], got.Select(m => m.SourceId)); // the earlier list is read
    }

    [Fact]
    public async Task The_folder_tree_is_listed_again_only_every_few_reads_or_when_the_skip_list_changes()
    {
        for (var i = 0; i < 6; i++) await ReadSince(Now.AddHours(-1));
        Assert.Equal(1, _lists);
        await ReadSince(Now.AddHours(-1));
        Assert.Equal(2, _lists);
        _options = new MailFolderOptions(true, new HashSet<string> { "f-news" });
        await ReadSince(Now.AddHours(-1));
        Assert.Equal(3, _lists);
    }

    [Fact]
    public async Task A_sweep_isnt_held_back_by_a_busy_folder()
    {
        _reader = new(TimeSpan.FromDays(2), cap: 100, sweepReads: 1); // one read per folder per sweep: a busy folder is cut
        var watermark = Now.AddMinutes(-5);
        await ReadSince(watermark - TimeSpan.FromMinutes(10)); // a poll first: the sweep is told apart from it
        for (var i = 0; i < 150; i++) Put("f-news", $"news-{i}", Now.AddDays(-3).AddMinutes(30 + i)); // a busy rule folder
        Put("f-projects", "late-1", Now.AddHours(-2)); // synced late, after the busy folder's 100th mail

        var sweep = await ReadSince(watermark - TimeSpan.FromDays(3));
        Assert.Contains("late-1", sweep.Messages.Select(m => m.SourceId));
        Assert.True(sweep.Partial); // News was cut: no "no longer in the Inbox" from it (the pipeline needs a complete sweep)
    }

    [Fact]
    public async Task Each_sweep_reads_further_into_a_busy_folder_so_its_late_mail_is_found()
    {
        _reader = new(TimeSpan.FromDays(2), cap: 100, sweepReads: 1); // one read per folder per sweep: a busy folder is cut
        var watermark = Now.AddMinutes(-5);
        await ReadSince(watermark - TimeSpan.FromMinutes(10));
        for (var i = 0; i < 250; i++) Put("f-news", $"news-{i}", Now.AddDays(-3).AddMinutes(30 + i)); // a rule folder
        Put("f-news", "late-1", Now.AddHours(-2)); // synced late and filed by a rule, behind 250 older mails

        var found = new HashSet<string>();
        var partial = new List<bool>();
        for (var i = 0; i < 3; i++) // each sweep starts from a slightly later since, as the pipeline's do
        {
            var (got, p, _) = await ReadSince(watermark - TimeSpan.FromDays(3) + TimeSpan.FromMinutes(i));
            found.UnionWith(got.Select(m => m.SourceId));
            partial.Add(p);
        }
        Assert.Contains("late-1", found);
        Assert.Equal([true, true, false], partial);
        Assert.Equal(251, found.Count(id => id.StartsWith("news-") || id == "late-1"));

        var again = await ReadSince(watermark - TimeSpan.FromDays(3) + TimeSpan.FromMinutes(3));
        Assert.Contains("news-0", again.Messages.Select(m => m.SourceId)); // read through: the next sweep starts over
    }

    [Fact]
    public async Task A_folder_that_timed_out_is_read_last_so_it_doesnt_stop_the_others_for_good()
    {
        _broken["f-news"] = OutlookStatus.Busy; // first by path: Newsletters, Projects, Projects/Alpha
        Put("f-projects", "proj-1", Now.AddMinutes(-5));
        Assert.DoesNotContain("proj-1", (await ReadSince(Now.AddHours(-1))).Messages.Select(m => m.SourceId)); // held this poll
        _folderReads = 0;
        var (got, _, _) = await ReadSince(Now.AddHours(-1));
        Assert.Equal(4, _folderReads); // Inbox, Projects, Projects/Alpha, then Newsletters last
        Assert.Empty(got); // Newsletters still holds the watermark...
        for (var i = 0; i < 3; i++) (got, _, _) = await ReadSince(Now.AddHours(-1));
        Assert.Equal(["proj-1"], got.Select(m => m.SourceId)); // ...until it is let go
    }

    [Fact]
    public async Task Only_polls_count_towards_letting_a_folder_go_and_it_is_named_once()
    {
        _broken["f-projects"] = OutlookStatus.Failed;
        var watermark = Now.AddMinutes(-5);
        var notes = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            notes.AddRange((await ReadSince(watermark - TimeSpan.FromMinutes(10))).Skipped); // a poll
            notes.AddRange((await ReadSince(watermark - TimeSpan.FromDays(3))).Skipped); // a sweep
        }
        Assert.True((await ReadSince(watermark - TimeSpan.FromDays(3))).Partial); // three polls: still held
        for (var i = 0; i < 3; i++) notes.AddRange((await ReadSince(watermark - TimeSpan.FromMinutes(10))).Skipped);
        Assert.Single(notes, n => n.Contains("no longer waits"));
        Assert.Contains(notes, n => n.Contains("4 syncs in a row"));
    }

    [Fact]
    public async Task Reading_back_past_a_let_go_folder_ends_done_and_names_it()
    {
        _broken["f-projects"] = OutlookStatus.Failed;
        for (var i = 0; i < 4; i++) await ReadSince(Now.AddHours(-1));
        Assert.True((await ReadSince(Now.AddHours(-1))).Partial); // polls stay partial: no "gone" from them
        var skipped = new List<string>();
        var pass = await _reader.ReadAsync(_options, List, (f, start, c) => Task.FromResult(Read(f.EntryId, start, c)), Classify,
            Now.AddDays(-7), Utc, Now, readingBack: true, skipped, CancellationToken.None);
        Assert.False(MailMerge.IsPartial(pass.Reads, readingBack: pass.ReadingBack));
        Assert.Contains("\"Projects\" can't be read and is no longer waited for", MailMerge.SubfolderNote(pass.Reads));
    }

    [Fact]
    public async Task Two_folders_that_time_out_take_turns_being_asked_first()
    {
        _broken["f-news"] = _broken["f-projects"] = OutlookStatus.Busy;
        for (var i = 0; i < 4; i++) await ReadSince(Now.AddHours(-1));
        Assert.Equal((2, 2), (_asked["f-news"], _asked["f-projects"])); // not News three times and Projects once
    }

    // The proof horizon. A retried row the read didn't return is gone only when it is older than newer mail the read
    // returned and older than the horizon (IngestPipeline.ResolveRetrying; ProvedGone here). Each route below once
    // let a read that hadn't covered the row prove it gone.

    [Fact]
    public async Task A_resumed_sweep_proves_nothing_before_its_resume_point()
    {
        _reader = new(TimeSpan.FromDays(2), cap: 100, sweepReads: 1); // one read per folder per sweep: a busy folder is cut
        var watermark = Now.AddMinutes(-5);
        await ReadSince(watermark - TimeSpan.FromMinutes(10));
        for (var i = 0; i < 150; i++) Put("f-news", $"news-{i}", Now.AddDays(-3).AddMinutes(30 + i));
        Put("inbox", "newer", Now.AddMinutes(-30));
        var row = Now.AddDays(-3).AddMinutes(40); // before where the first sweep's cut read got to
        await ReadSince(watermark - TimeSpan.FromDays(3)); // News cut at 100: the next sweep resumes there

        var (got, partial, _) = await ReadSince(watermark - TimeSpan.FromDays(3) + TimeSpan.FromMinutes(1));
        Assert.False(partial); // read through from the resume point: "complete", yet it never looked at the row's time
        Assert.False(ProvedGone(got, row));

        (got, _, _) = await ReadSince(watermark - TimeSpan.FromDays(3) + TimeSpan.FromMinutes(2)); // starts over
        Assert.True(ProvedGone(got, row)); // read through the row's time from since: really gone
        Assert.True(_horizon > row);
    }

    [Fact]
    public async Task A_cut_subfolder_proves_nothing_past_its_cut_whatever_newer_Inbox_mail_came()
    {
        _reader = new(TimeSpan.FromDays(2), cap: 100, sweepReads: 1); // one read per folder per sweep: a busy folder is cut
        var watermark = Now.AddMinutes(-5);
        await ReadSince(watermark - TimeSpan.FromMinutes(10));
        for (var i = 0; i < 150; i++) Put("f-news", $"news-{i}", Now.AddDays(-3).AddMinutes(30 + i));
        Put("inbox", "newer", Now.AddMinutes(-30));

        var (got, _, _) = await ReadSince(watermark - TimeSpan.FromDays(3));
        Assert.False(ProvedGone(got, Now.AddDays(-3).AddMinutes(140))); // past news-99, where News was cut
        Assert.True(ProvedGone(got, Now.AddDays(-3).AddMinutes(50))); // every folder was read through there
    }

    [Fact]
    public async Task A_let_go_folder_proves_nothing_even_in_a_read_taken_for_a_read_back()
    {
        _broken["f-projects"] = OutlookStatus.Failed;
        for (var i = 0; i < 4; i++) await ReadSince(Now.AddHours(-1)); // let go
        Put("inbox", "newer", Now.AddMinutes(-30));
        var (got, partial, _) = await ReadSince(Now.AddDays(-3), readingBack: true);
        Assert.False(partial); // a read-back isn't held by it...
        Assert.False(ProvedGone(got, Now.AddHours(-2))); // ...but nothing in it is proved
    }

    [Fact]
    public async Task A_child_folder_that_couldnt_be_listed_holds_then_is_let_go_and_proves_nothing()
    {
        _tree.Add(new MailFolder("(unlisted)/Projects/2", Store, "Projects/(subfolder 2)", "f-projects", Unlisted: true));
        Put("inbox", "newer", Now.AddMinutes(-30));
        var watermark = Now.AddMinutes(-5);
        var (got, partial, skipped) = await ReadSince(watermark - TimeSpan.FromMinutes(10));
        Assert.True(partial);
        for (var i = 0; i < 3; i++) (got, partial, skipped) = await ReadSince(watermark - TimeSpan.FromDays(3) + TimeSpan.FromMinutes(i));
        Assert.True(partial); // a sweep: newer Inbox mail came, and still nothing is proved
        Assert.False(ProvedGone(got, Now.AddHours(-2)));
        Put("inbox", "fresh", Now.AddMinutes(-2));
        (got, _, _) = await ReadSince(watermark - TimeSpan.FromMinutes(10));
        Assert.DoesNotContain("fresh", got.Select(m => m.SourceId)); // held, as a failed folder is
        var notes = new List<string>();
        for (var i = 0; i < 4; i++) { (got, _, skipped) = await ReadSince(watermark - TimeSpan.FromMinutes(10)); notes.AddRange(skipped); }
        Assert.Contains("fresh", got.Select(m => m.SourceId)); // let go after four polls
        Assert.Contains(notes, n => n.Contains("couldn't be listed 4 syncs in a row"));
        (got, _, _) = await ReadSince(watermark - TimeSpan.FromDays(3));
        Assert.False(ProvedGone(got, Now.AddHours(-2)));
    }

    [Fact]
    public async Task A_busy_folder_is_read_through_in_one_sweep_so_a_newer_retrying_row_is_proved_gone()
    {
        var watermark = Now.AddMinutes(-5);
        await ReadSince(watermark - TimeSpan.FromMinutes(10));
        for (var i = 0; i < 150; i++) Put("f-news", $"note-{i}", Now.AddDays(-3).AddMinutes(30 * i)); // ~50 a day, three days
        Put("inbox", "newer", Now.AddMinutes(-30));
        var inboxRow = Now.AddHours(-12); // a Try-again row whose mail is gone, newer than where one capped read stops
        var newsRow = Now.AddHours(-12).AddMinutes(7);

        for (var i = 0; i < 3; i++) // every sweep proves it, not one in two
        {
            var (got, partial, _) = await ReadSince(watermark - TimeSpan.FromDays(3) + TimeSpan.FromMinutes(i));
            Assert.False(partial);
            Assert.Null(_horizon);
            Assert.True(ProvedGone(got, inboxRow));
            Assert.True(ProvedGone(got, newsRow));
            Assert.Equal(150, got.Count(m => m.SourceId.StartsWith("note-")));
        }
    }

    [Fact]
    public async Task A_folder_too_busy_for_one_sweep_proves_only_up_to_where_its_reads_got()
    {
        _reader = new(TimeSpan.FromDays(2), cap: 100, sweepReads: 2);
        var watermark = Now.AddMinutes(-5);
        await ReadSince(watermark - TimeSpan.FromMinutes(10));
        for (var i = 0; i < 250; i++) Put("f-news", $"note-{i}", Now.AddDays(-3).AddMinutes(10 * i));
        Put("inbox", "newer", Now.AddMinutes(-30));

        var (got, partial, _) = await ReadSince(watermark - TimeSpan.FromDays(3));
        Assert.True(partial);
        var reached = got.Where(m => m.SourceId.StartsWith("note-")).Max(m => m.ReceivedAt);
        Assert.Equal(reached, _horizon); // two joined reads, no further
        Assert.True(ProvedGone(got, reached.AddMinutes(-5)));
        Assert.False(ProvedGone(got, reached.AddMinutes(5)));
    }

    [Fact]
    public async Task A_minute_given_up_on_holds_the_horizon_at_that_minute()
    {
        var watermark = Now.AddMinutes(-5);
        await ReadSince(watermark - TimeSpan.FromMinutes(10));
        var busy = Now.AddDays(-1);
        for (var i = 0; i < 1100; i++) Put("f-news", $"burst-{i}", busy); // more than the biggest cap in one minute
        Put("inbox", "newer", Now.AddMinutes(-30));

        var (got, partial, _) = await ReadSince(watermark - TimeSpan.FromDays(3));
        Assert.True(partial);
        Assert.Equal(busy, _horizon);
        Assert.True(ProvedGone(got, busy.AddMinutes(-1)));
        Assert.False(ProvedGone(got, busy));
        Assert.False(ProvedGone(got, busy.AddHours(2)));
    }

    [Fact]
    public async Task A_new_folders_floor_doesnt_switch_off_the_proof()
    {
        _tree.Remove(News);
        _reader = new(TimeSpan.FromDays(2), cap: 100, relistEvery: 1);
        var watermark = Now.AddMinutes(-5);
        await ReadSince(watermark - TimeSpan.FromMinutes(10)); // the folders there at the first read are known
        _tree.Add(News); // created later: read from two days before it was first seen
        Put("f-news", "news-old", Now.AddDays(-2.5)); // below its floor: never read, by design
        Put("f-news", "news-new", Now.AddDays(-1));
        Put("inbox", "newer", Now.AddMinutes(-30));

        var (got, partial, _) = await ReadSince(watermark - TimeSpan.FromDays(3));
        Assert.DoesNotContain("news-old", got.Select(m => m.SourceId));
        Assert.Contains("news-new", got.Select(m => m.SourceId));
        Assert.False(partial);
        Assert.Null(_horizon); // read through from its floor: it adds no limit
        Assert.True(ProvedGone(got, Now.AddHours(-12)));
    }

    [Fact]
    public async Task A_new_folder_cut_from_its_floor_proves_only_up_to_its_cut()
    {
        _tree.Remove(News);
        _reader = new(TimeSpan.FromDays(2), cap: 100, relistEvery: 1, sweepReads: 1);
        var watermark = Now.AddMinutes(-5);
        await ReadSince(watermark - TimeSpan.FromMinutes(10));
        _tree.Add(News);
        for (var i = 0; i < 150; i++) Put("f-news", $"note-{i}", Now.AddDays(-1.5).AddMinutes(5 * i));
        Put("inbox", "newer", Now.AddMinutes(-30));

        var (got, _, _) = await ReadSince(watermark - TimeSpan.FromDays(3));
        var reached = got.Where(m => m.SourceId.StartsWith("note-")).Max(m => m.ReceivedAt);
        Assert.Equal(reached, _horizon);
        Assert.False(ProvedGone(got, reached.AddMinutes(1)));
    }

    [Fact]
    public async Task A_folder_that_timed_out_stops_the_rest_and_nothing_is_proved()
    {
        _broken["f-news"] = OutlookStatus.Busy; // first by path: Projects and Projects/Alpha aren't asked
        var watermark = Now.AddMinutes(-5);
        await ReadSince(watermark - TimeSpan.FromMinutes(10));
        Put("inbox", "newer", Now.AddMinutes(-30));
        var since = watermark - TimeSpan.FromDays(3);
        var (got, partial, _) = await ReadSince(since);
        Assert.True(partial);
        Assert.Equal(since, _horizon);
        Assert.False(ProvedGone(got, Now.AddHours(-12)));
    }

    [Fact]
    public async Task A_listing_that_keeps_failing_proves_nothing_and_once_let_go_doesnt_hold_a_read_back()
    {
        _listBroken = OutlookStatus.Failed; // no tree listed before: nothing to fall back on
        Put("inbox", "newer", Now.AddMinutes(-30));
        var watermark = Now.AddMinutes(-5);
        var (got, partial, _) = await ReadSince(watermark - TimeSpan.FromDays(3), readingBack: true);
        Assert.True(partial); // held: "Read now again" may get it
        Assert.Equal(watermark - TimeSpan.FromDays(3), _horizon);
        var notes = new List<string>();
        for (var i = 0; i < 4; i++) notes.AddRange((await ReadSince(watermark - TimeSpan.FromMinutes(10))).Skipped); // let go
        Assert.Contains(notes, n => n.Contains("couldn't be listed 4 syncs in a row"));

        var since = watermark - TimeSpan.FromDays(3);
        (got, partial, _) = await ReadSince(since, readingBack: true);
        Assert.False(partial); // a read-back ends done, as past a let-go folder
        (got, partial, _) = await ReadSince(since);
        Assert.True(partial); // polls and sweeps stay partial
        Assert.Equal(since, _horizon); // and its folders' mail is still there: nothing is proved
        Assert.False(ProvedGone(got, Now.AddHours(-12)));
    }

    [Fact]
    public async Task A_folder_that_drops_out_of_one_listing_isnt_new_when_it_comes_back()
    {
        _reader = new(TimeSpan.FromDays(2), cap: 100, relistEvery: 1);
        var rowAt = Now.AddDays(-3.5); // a Try-again row from Alpha, read for weeks; its mail is still there
        Put("f-alpha", "alpha-r", rowAt);
        Put("inbox", "newer", Now.AddMinutes(-30));
        var watermark = Now.AddMinutes(-5);
        await ReadSince(watermark - TimeSpan.FromMinutes(10));

        _tree.Clear(); // one listing can't describe Projects: a stand-in, and Alpha isn't listed
        _tree.AddRange([new MailFolder("(unlisted)/f-projects", Store, "Inbox/(subfolder 2)", null, Unlisted: true), News]);
        await ReadSince(watermark - TimeSpan.FromMinutes(10), now: Now.AddMinutes(5));
        _tree.Clear();
        _tree.AddRange([Projects, Alpha, News]); // the next listing works

        var (got, _, _) = await ReadSince(Now.AddDays(-4), now: Now.AddMinutes(10)); // a sweep back to the row
        Assert.Contains("alpha-r", got.Select(m => m.SourceId)); // read from since, not from a floor
    }

    [Fact]
    public async Task After_a_listing_with_an_unlisted_folder_no_folder_gets_a_floor()
    {
        _reader = new(TimeSpan.FromDays(2), cap: 100, relistEvery: 1);
        _tree.Clear(); // at start-up Projects can't be described: Alpha isn't listed (it may have been read before a restart)
        _tree.AddRange([new MailFolder("(unlisted)/f-projects", Store, "Inbox/(subfolder 2)", null, Unlisted: true), News]);
        var watermark = Now.AddMinutes(-5);
        await ReadSince(watermark - TimeSpan.FromMinutes(10));
        _tree.Clear();
        _tree.AddRange([Projects, Alpha, News]);
        Put("f-alpha", "alpha-r", Now.AddDays(-3.5));

        var (got, _, _) = await ReadSince(Now.AddDays(-4), now: Now.AddMinutes(10));
        Assert.Contains("alpha-r", got.Select(m => m.SourceId));
    }

    [Fact]
    public async Task After_a_listing_cut_at_the_size_limit_no_folder_gets_a_floor()
    {
        _reader = new(TimeSpan.FromDays(2), cap: 100, relistEvery: 1);
        _tree.Clear(); // at start-up the listing stops short: Alpha is past the cut (it may have been read before a restart)
        _tree.Add(News);
        _listCut = true;
        var watermark = Now.AddMinutes(-5);
        await ReadSince(watermark - TimeSpan.FromMinutes(10));
        _listCut = false;
        _tree.AddRange([Projects, Alpha]); // a folder was deleted: the next listing reaches Alpha
        Put("f-alpha", "alpha-r", Now.AddDays(-3.5));

        var (got, _, _) = await ReadSince(Now.AddDays(-4), now: Now.AddMinutes(10));
        Assert.Contains("alpha-r", got.Select(m => m.SourceId)); // read from since, not from a floor
    }

    [Fact]
    public async Task A_listing_that_wasnt_cut_still_floors_a_new_folder()
    {
        _reader = new(TimeSpan.FromDays(2), cap: 100, relistEvery: 1);
        _tree.Clear();
        _tree.Add(News);
        await ReadSince(Now.AddMinutes(-15));
        _tree.AddRange([Projects, Alpha]);
        Put("f-alpha", "alpha-r", Now.AddDays(-3.5));

        var (got, _, _) = await ReadSince(Now.AddDays(-4), now: Now.AddMinutes(10));
        Assert.DoesNotContain("alpha-r", got.Select(m => m.SourceId));
    }

    [Fact]
    public async Task The_last_listing_is_kept_for_Settings_and_dropped_when_subfolders_are_off()
    {
        Assert.Null(_reader.Listed);
        await ReadSince(Now.AddMinutes(-15));
        Assert.Equal(["f-projects", "f-alpha", "f-news"], _reader.Listed!.Select(f => f.EntryId));

        _options = new MailFolderOptions(false, new HashSet<string>());
        await ReadSince(Now.AddMinutes(-10));
        Assert.Null(_reader.Listed);
    }

    [Fact]
    public async Task Cap_notes_from_a_listing_are_said_again_on_the_reads_that_reuse_its_tree()
    {
        _reader = new(TimeSpan.FromDays(2), cap: 100, maxFolders: 2); // relists every 6th read
        _listCut = true;
        var (_, _, first) = await ReadSince(Now.AddMinutes(-15));
        Assert.Contains(SubfolderReader.ListingCutNote, first);
        Assert.Contains(first, n => n.StartsWith(SubfolderReader.CapNoteStart)); // 3 folders, 2 read
        _listCut = false;

        var (_, _, again) = await ReadSince(Now.AddMinutes(-10)); // the tree is reused: no listing
        Assert.Equal(1, _lists);
        Assert.Contains(SubfolderReader.ListingCutNote, again);
        Assert.Equal(1, again.Count(n => n.StartsWith(SubfolderReader.CapNoteStart)));
    }

    [Fact]
    public async Task Folders_past_the_folder_cap_prove_nothing_so_a_Try_again_row_in_one_isnt_marked_gone()
    {
        _reader = new(TimeSpan.FromDays(2), cap: 100, maxFolders: 2); // Projects, Projects/Alpha and Newsletters: one is past the cap
        var since = Now.AddHours(-1);
        var (got, _, _) = await ReadSince(since);

        Assert.Equal(since, _horizon);
        Assert.False(ProvedGone(got, Now.AddMinutes(-30))); // a row the cap left out could be in the folder past it
    }

    [Fact]
    public async Task A_listing_cut_at_its_size_limit_proves_nothing_either_and_a_whole_listing_still_does()
    {
        _reader = new(TimeSpan.FromDays(2), cap: 100);
        var since = Now.AddHours(-1);
        _listCut = true;
        await ReadSince(since);
        Assert.Equal(since, _horizon);

        _reader = new(TimeSpan.FromDays(2), cap: 100);
        _listCut = false;
        await ReadSince(since);
        Assert.Null(_horizon); // nothing cut and nothing failed: read through
    }

    [Fact]
    public async Task The_listing_is_complete_until_it_is_cut_or_fails_to_be_listed_again()
    {
        _reader = new(TimeSpan.FromDays(2), cap: 100, relistEvery: 1);
        await ReadSince(Now.AddMinutes(-15));
        Assert.True(_reader.ListedComplete);

        _listBroken = OutlookStatus.Failed; // the next listing fails: the cached tree may be out of date
        await ReadSince(Now.AddMinutes(-10));
        Assert.False(_reader.ListedComplete);

        _listBroken = null;
        _listCut = true;
        await ReadSince(Now.AddMinutes(-5));
        Assert.False(_reader.ListedComplete);

        _listCut = false;
        await ReadSince(Now.AddMinutes(-2));
        Assert.True(_reader.ListedComplete);
    }

    [Fact]
    public void Cap_notes_are_told_apart_from_the_rest()
    {
        Assert.True(SubfolderReader.IsCapNote(SubfolderReader.ListingCutNote));
        Assert.True(SubfolderReader.IsCapNote($"{SubfolderReader.CapNoteStart}250 subfolders; only the first 200 by name are read."));
        Assert.True(SubfolderReader.IsCapNote($"{SubfolderReader.DepthNoteStart}12 levels deep (under \"A/B\") aren't read."));
        Assert.False(SubfolderReader.IsCapNote("Inbox subfolders: InvalidOperationException: boom"));
    }

    [Fact]
    public void The_cap_note_for_Settings_adds_how_long_mail_waiting_to_retry_can_wait()
    {
        Assert.Null(SubfolderReader.CapNoteFor([]));
        Assert.Equal($"{SubfolderReader.ListingCutNote} Mail waiting to retry can wait up to 14 days while folders are left out.",
            SubfolderReader.CapNoteFor([SubfolderReader.ListingCutNote]));
        var many = SubfolderReader.CapNoteFor(["a.", "b.", "c.", "d.", "e."])!;
        Assert.Equal("a. b. c. And 2 more notes like it. " + SubfolderReader.RetryWaitNote, many); // said once, after the list
    }

    [Fact]
    public async Task A_sweep_has_one_time_budget_and_the_next_reads_the_folders_it_didnt_reach_first()
    {
        var clock = new FakeClock();
        _reader = new(TimeSpan.FromDays(2), cap: 100, sweepBudget: TimeSpan.FromMinutes(1), clock: clock);
        var order = new List<string>();
        _onRead = f => { order.Add(f); clock.Advance(TimeSpan.FromSeconds(40)); };
        var watermark = Now.AddMinutes(-5);
        await ReadSince(watermark - TimeSpan.FromMinutes(10)); // a poll: no budget, all three read
        Assert.Equal(["f-news", "f-projects", "f-alpha"], order);
        Put("inbox", "newer", Now.AddMinutes(-30));

        order.Clear();
        var since = watermark - TimeSpan.FromDays(3);
        var (got, partial, _) = await ReadSince(since);
        Assert.Equal(["f-news", "f-projects"], order); // spent after two: Alpha isn't asked
        Assert.True(partial);
        Assert.Equal(since, _horizon); // so nothing is proved
        Assert.False(ProvedGone(got, Now.AddHours(-12)));

        order.Clear();
        await ReadSince(since + TimeSpan.FromMinutes(1));
        Assert.Equal(["f-alpha", "f-news"], order); // Alpha first this time
    }

    [Fact]
    public async Task A_sweep_stops_reading_on_when_a_read_makes_no_progress()
    {
        await ReadSince(Now.AddMinutes(-15)); // a poll first: what follows is a sweep
        var through = Now.AddDays(-2).AddMinutes(99);
        var stuck = Enumerable.Range(0, 99).Select(i => RawMail.Unguarded($"s-{i}", "s", Now.AddDays(-2).AddMinutes(i), $"c-{i}"))
            .Append(RawMail.Unguarded("s-last", "s", through.AddSeconds(-30), "c-last")).ToList();
        var asked = 0;
        var pass = await _reader.ReadAsync(_options, List,
            (f, start, c) => Task.FromResult(f.EntryId == "f-news" ? Stuck() : Read(f.EntryId, start, c)), Classify,
            Now.AddDays(-3), Utc, Now, false, [], CancellationToken.None);
        Assert.Equal(2, asked); // the first read, then one that got no further
        Assert.Equal(through, pass.Horizon);
        Assert.True(MailMerge.IsPartial(pass.Reads));

        FolderRead Stuck() { asked++; return new FolderRead(stuck, true, through, Capped: true); }
    }

    [Fact]
    public void Unlisted_folders_are_named_in_the_note()
    {
        var reads = new[] { new SubfolderRead(new MailFolder("(unlisted)/Projects/2", Store, "Projects/(subfolder 2)", "f-projects", true), new FolderRead([], true), 100, false, true) };
        Assert.Contains("couldn't list \"Projects/(subfolder 2)\" or the folders under it", MailMerge.SubfolderNote(reads));
    }

    [Fact]
    public async Task Inbox_only_a_read_cut_at_its_cap_proves_gone_what_it_read_past_as_on_main()
    {
        _options = new MailFolderOptions(false, new HashSet<string>());
        var watermark = Now.AddMinutes(-5);
        await ReadSince(watermark - TimeSpan.FromMinutes(10));
        for (var i = 0; i < 600; i++) Put("inbox", $"in-{i}", Now.AddDays(-2).AddMinutes(i));
        var (got, partial, _) = await ReadSince(watermark - TimeSpan.FromDays(3));
        Assert.True(partial);
        Assert.Equal(500, got.Count); // a sweep isn't held back
        Assert.True(ProvedGone(got, Now.AddDays(-2).AddMinutes(10.5))); // newer mail returned past it: gone
        Assert.False(ProvedGone(got, Now.AddDays(-2).AddMinutes(550))); // past the cut
    }

    [Fact]
    public async Task A_row_really_gone_from_a_tree_read_through_is_proved_gone()
    {
        var watermark = Now.AddMinutes(-5);
        await ReadSince(watermark - TimeSpan.FromMinutes(10));
        Put("f-alpha", "a-1", Now.AddHours(-3));
        Put("inbox", "newer", Now.AddMinutes(-30));
        var (got, partial, _) = await ReadSince(watermark - TimeSpan.FromDays(3));
        Assert.False(partial);
        Assert.Null(_horizon);
        Assert.True(ProvedGone(got, Now.AddHours(-2)));
    }

    [Fact]
    public async Task A_sweep_over_many_folders_returns_everything_it_read()
    {
        var watermark = Now.AddMinutes(-5);
        await ReadSince(watermark - TimeSpan.FromMinutes(10));
        for (var i = 0; i < 300; i++) Put("inbox", $"in-{i}", Now.AddDays(-2.9).AddMinutes(i * 10));
        foreach (var f in new[] { "f-projects", "f-alpha", "f-news" })
            for (var i = 0; i < 80; i++) Put(f, $"{f}-{i}", Now.AddDays(-2.9).AddMinutes(i * 30));

        var (got, partial, _) = await ReadSince(watermark - TimeSpan.FromDays(3));
        Assert.Equal(540, got.Count); // no silent cut at 500
        Assert.False(partial);
    }

    [Fact]
    public async Task Past_the_folder_limit_the_same_folders_are_read_by_name()
    {
        _reader = new SubfolderReader(TimeSpan.FromDays(2), maxFolders: 2);
        _tree.Reverse(); // Outlook's order changes
        Put("f-alpha", "alpha-1", Now.AddMinutes(-5));
        Put("f-news", "news-1", Now.AddMinutes(-5));
        var (got, _, skipped) = await ReadSince(Now.AddHours(-1));
        Assert.Equal(["news-1"], got.Select(m => m.SourceId)); // Newsletters, Projects (Projects/Alpha is third)
        Assert.Contains(skipped, s => s.Contains("only the first 2"));
    }

    [Theory]
    [InlineData(OutlookStatus.Failed, true, true, FolderFailure.ThisFolder)]
    [InlineData(OutlookStatus.Busy, true, true, FolderFailure.RestOfPoll)]
    [InlineData(OutlookStatus.NotRunning, true, true, FolderFailure.Fatal)]
    [InlineData(OutlookStatus.GuardDenied, true, true, FolderFailure.ThisFolder)] // access denied, but the guard refused nothing
    [InlineData(OutlookStatus.GuardDenied, true, false, FolderFailure.Fatal)]
    [InlineData(null, true, true, FolderFailure.Fatal)]   // cancelled, disconnected
    [InlineData(null, false, true, FolderFailure.ThisFolder)]
    public void Failures_are_classified_by_the_status_OutlookConnection_gives_them(OutlookStatus? status, bool fatal, bool guardOpen, FolderFailure expected) =>
        Assert.Equal(expected, SubfolderReader.Classify(status, fatal, guardOpen));

    [Fact]
    public void Folder_selection_follows_entry_ids_not_names()
    {
        var renamed = new List<MailFolder> { Projects with { Path = "Clients" }, Alpha with { Path = "Clients/Alpha" }, News };
        var picked = SubfolderReader.Selected(renamed, new MailFolderOptions(true, new HashSet<string> { "f-projects" }));
        Assert.Equal(["f-news"], picked.Select(f => f.EntryId));
    }

    [Fact]
    public async Task Cost_per_poll_with_many_subfolders()
    {
        _tree.Clear();
        for (var i = 0; i < 200; i++) _tree.Add(new MailFolder($"f-{i}", Store, $"Folder {i}", null));
        for (var i = 0; i < 200; i += 10) Put($"f-{i}", $"m-{i}", Now.AddMinutes(-i % 50));
        await ReadSince(Now.AddHours(-1)); // warm up
        _folderReads = 0;
        var clock = Stopwatch.StartNew();
        const int polls = 20;
        for (var p = 0; p < polls; p++) await ReadSince(Now.AddHours(-1));
        var each = clock.Elapsed / polls;
        output.WriteLine($"200 subfolders: {_folderReads / polls} folder reads and {each.TotalMilliseconds:0.00} ms of merge work per poll (COM excluded)");
        Assert.Equal(201, _folderReads / polls); // one capped Restrict per folder, the Inbox included
        Assert.True(each < TimeSpan.FromMilliseconds(250), $"{each.TotalMilliseconds} ms");
    }
}
