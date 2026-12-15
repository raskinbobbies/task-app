using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

/// <summary>A folder item: mail, non-mail (meeting request, report) or a poison item whose read throws.</summary>
internal sealed record FakeItem(int Minute, string Kind = "mail")
{
    public DateTimeOffset Received => new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero).AddMinutes(Minute);
    public bool Released { get; set; }
}

public class FolderScanTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    private static RawMail? Read(FakeItem i) => i.Kind switch
    {
        "mail" => new RawMail($"entry-{i.Minute}", "Alex Rivera", "alex@example.com", [], $"Item {i.Minute}", "", null, i.Received, null),
        "irm" => throw new InvalidOperationException("Rights-protected item"),
        _ => null, // meeting request, report
    };

    private static FolderRead Scan(List<FakeItem> items, int cap, int maxExamined, ReadBudget? budget = null, List<string>? skipped = null) =>
        FolderScan.Run(items, Read, i => i.Received, cap, maxExamined, budget ?? new ReadBudget(TimeSpan.FromMinutes(5)),
            skipped ?? [], e => e is OperationCanceledException, i => i.Released = true, CancellationToken.None);

    private static List<FakeItem> Stretch(int from, int count, string kind) =>
        Enumerable.Range(from, count).Select(m => new FakeItem(m, kind)).ToList();

    [Fact]
    public void Only_mail_read_counts_toward_the_cap()
    {
        var items = Stretch(0, 30, "meeting").Concat(Stretch(30, 20, "irm")).Concat(Stretch(50, 5, "mail")).ToList();
        var skipped = new List<string>();
        var read = Scan(items, cap: 3, maxExamined: 1000, skipped: skipped);
        Assert.Equal(["entry-50", "entry-51", "entry-52"], read.Items.Select(m => m.EntryId));
        Assert.True(read.Partial && read.Capped); // two more mails are left
        Assert.Equal(20, skipped.Count);
        Assert.All(items.Take(54), i => Assert.True(i.Released)); // the one fetched after the cap is released too
    }

    [Fact]
    public void Examined_cap_stops_a_huge_skipped_stretch_but_reads_through_it()
    {
        var items = Stretch(0, 2, "mail").Concat(Stretch(2, 100, "meeting")).Concat(Stretch(102, 2, "mail")).ToList();
        var read = Scan(items, cap: 10, maxExamined: 50);
        Assert.True(read.Partial);
        Assert.Equal(2, read.Items.Count);
        Assert.Equal(items[49].Received, read.ReadThrough); // the last item examined, though not mail
    }

    [Fact]
    public void Spent_time_budget_keeps_what_was_examined()
    {
        var clock = new FakeClock();
        var budget = new ReadBudget(TimeSpan.FromMinutes(5), clock);
        var items = Stretch(0, 10, "irm");
        var read = FolderScan.Run(items, i => { clock.Advance(TimeSpan.FromMinutes(1)); return Read(i); }, i => i.Received, 10, 1000,
            budget, [], _ => false, i => i.Released = true, CancellationToken.None);
        Assert.True(read.Partial);
        Assert.Empty(read.Items);
        Assert.Equal(items[4].Received, read.ReadThrough);
    }

    [Fact]
    public void Partial_read_returns_mail_older_than_the_last_item_examined()
    {
        var since = new DateTimeOffset(2026, 12, 10, 7, 0, 0, TimeSpan.Zero);
        var mail = (RawMail)Read(new FakeItem(1))!;
        var inbox = new FolderRead([mail], true, new DateTimeOffset(2026, 12, 10, 8, 40, 0, TimeSpan.Zero));
        var flagged = (RawMail)Read(new FakeItem(20))! with { EntryId = "flagged-20" };
        var selected = MailMerge.Select(inbox, [flagged], since, Utc, 100);
        Assert.Equal(["entry-1", "flagged-20"], selected.Select(m => m.SourceId)); // before: only mail before 08:01
    }

    private static readonly DateTimeOffset Since = new(2026, 12, 10, 7, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Point = new(2026, 12, 10, 8, 49, 0, TimeSpan.Zero);
    private static FolderRead Cut(int hour, int minute) => new([], true, new DateTimeOffset(2026, 12, 10, hour, minute, 0, TimeSpan.Zero));

    [Fact]
    public void Cursor_resumes_a_minute_before_the_point_for_the_same_since_and_clears_when_done()
    {
        var cursor = new ReadCursor();
        Assert.Equal(Since, cursor.FilterFrom(Since));
        cursor.Update(Since, Cut(8, 49)); // nothing read, skipped through 08:49
        Assert.Equal(Point - ReadCursor.Overlap, cursor.FilterFrom(Since));

        cursor.Update(Since, new FolderRead([], false)); // finished: mail delivered late below the point is read again
        Assert.Equal(Since, cursor.FilterFrom(Since));

        cursor.Update(Since, Cut(8, 49));
        cursor.Update(Since + TimeSpan.FromHours(2), new FolderRead([], false)); // the watermark moved
        Assert.Equal(Since, cursor.FilterFrom(Since));
    }

    [Fact]
    public void Late_arrival_sweep_neither_uses_nor_changes_the_point()
    {
        var cursor = new ReadCursor();
        var sweep = Since - TimeSpan.FromDays(3);
        cursor.Update(Since, Cut(8, 49));
        Assert.Equal(sweep, cursor.FilterFrom(sweep));
        cursor.Update(sweep, new FolderRead([], false)); // completed sweep
        cursor.Update(sweep, Cut(7, 30));                // cut-short sweep
        Assert.Equal(Point - ReadCursor.Overlap, cursor.FilterFrom(Since));
        cursor.Update(Since, Cut(9, 30)); // the main read moves on
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 9, 29, 0, TimeSpan.Zero), cursor.FilterFrom(Since));
    }

    [Fact]
    public void Sweep_that_gives_up_on_a_minute_does_not_overwrite_the_main_reads_point()
    {
        var cursor = new ReadCursor();
        var sweep = Since - TimeSpan.FromDays(3);
        cursor.Update(Since, Cut(8, 49));
        cursor.SkipPast(sweep, new FolderRead([], false, new DateTimeOffset(2026, 12, 8, 7, 30, 0, TimeSpan.Zero))); // the sweep gave up
        Assert.Equal(Point - ReadCursor.Overlap, cursor.FilterFrom(Since)); // the main read still resumes where it was
        Assert.Equal(sweep, cursor.FilterFrom(sweep));

        cursor.SkipPast(Since, new FolderRead([], false, new DateTimeOffset(2026, 12, 10, 9, 5, 30, TimeSpan.Zero))); // the main read gives up
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 9, 6, 0, TimeSpan.Zero), cursor.FilterFrom(Since)); // the minute after
    }

    [Fact]
    public void Known_limit_more_than_max_examined_in_one_minute_does_not_progress()
    {
        var cursor = new ReadCursor();
        cursor.Update(Since, Cut(8, 49));
        // The resumed read starts at 08:48 and is cut short inside 08:49 again: the point stays, no progress.
        var pileUp = Stretch(0, 20, "meeting").Select(i => i with { Minute = 49 }).ToList();
        var read = Scan(pileUp, cap: 10, maxExamined: 5);
        cursor.Update(Since, read);
        Assert.Equal(Point - ReadCursor.Overlap, cursor.FilterFrom(Since));
    }

    [Fact]
    public void Resumed_read_returns_only_mail_after_the_original_since()
    {
        var cursor = new ReadCursor();
        cursor.Update(Since, Cut(8, 49));
        var from = cursor.FilterFrom(Since);
        Assert.Equal(Point - ReadCursor.Overlap, from); // the Restrict filter starts a minute early
        var inbox = new FolderRead([(RawMail)Read(new FakeItem(48))!, (RawMail)Read(new FakeItem(-61))!], false);
        var selected = MailMerge.Select(inbox, [], Since, Utc, 100); // filtered against the original since
        Assert.Equal(["entry-48"], selected.Select(m => m.SourceId));
    }

    [Fact]
    public void Ambiguous_fall_back_time_takes_the_earlier_instant()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.Zero, "Test", "Test", "Test Summer",
            [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 1, 0, 0), 3, 29),
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 2, 0, 0), 10, 25))]);
        var local = new DateTime(2026, 10, 25, 1, 30, 0); // happens twice
        Assert.Equal(new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero), MailMapper.EarliestUtc(local, zone));
    }
}

public class UnreadableFlagsTests
{
    private static readonly UnreadableItem Irm = new("entry-irm", "Salary review");

    [Fact]
    public void A_flagged_item_unreadable_three_reads_running_stops_holding_flags_back_and_is_named_once()
    {
        var flags = new UnreadableFlags();
        Assert.Equal((false, 0), Run(flags.Record([Irm])));
        Assert.Equal((false, 0), Run(flags.Record([Irm])));
        var (known, newly) = flags.Record([Irm]);
        Assert.True(known);
        Assert.Equal(Irm, Assert.Single(newly));
        Assert.Equal((true, 0), Run(flags.Record([Irm]))); // named once only
        Assert.Equal((true, 0), Run(flags.Record([]))); // nothing unreadable
    }

    [Fact]
    public void A_read_it_was_readable_in_starts_it_over_and_an_unnamed_item_always_holds_back()
    {
        var flags = new UnreadableFlags();
        flags.Record([Irm]);
        flags.Record([Irm]);
        flags.Record([]);
        Assert.Equal((false, 0), Run(flags.Record([Irm])));
        for (var i = 0; i < 5; i++) Assert.False(flags.Record([null]).AllKnown);
    }

    [Fact]
    public void A_known_unreadable_flagged_mail_is_neither_flagged_nor_unflagged()
    {
        var flags = new UnreadableFlags();
        for (var i = 0; i < 3; i++) flags.Record([Irm]);
        var flagged = new HashSet<string> { "entry-a" };

        Assert.Equal(["entry-irm"], flags.Known);
        Assert.Null(UnreadableFlags.FlagState("entry-irm", flagged, flagsKnown: true, flags.Known));
        Assert.True(UnreadableFlags.FlagState("entry-a", flagged, flagsKnown: true, flags.Known));
        Assert.False(UnreadableFlags.FlagState("entry-b", flagged, flagsKnown: true, flags.Known));
        Assert.Null(UnreadableFlags.FlagState("entry-b", flagged, flagsKnown: false, flags.Known));

        flags.Record([]); // readable again: in the flagged set from now on
        Assert.Empty(flags.Known);
    }

    [Fact]
    public void Folder_scan_names_each_item_it_skips()
    {
        var items = new List<FakeItem> { new(0), new(1, "irm"), new(2) };
        var unreadable = new List<UnreadableItem?>();
        FolderScan.Run(items, i => i.Kind == "irm" ? throw new InvalidOperationException("Rights-protected item")
                : new RawMail($"entry-{i.Minute}", "Alex Rivera", "alex@example.com", [], "Item", "", null, i.Received, null),
            i => i.Received, 10, 1000, new ReadBudget(TimeSpan.FromMinutes(5)), [], _ => false, _ => { },
            CancellationToken.None, null, i => new UnreadableItem($"entry-{i.Minute}", "Item"), unreadable);
        Assert.Equal("entry-1", Assert.Single(unreadable)!.Id);
    }

    private static (bool, int) Run((bool AllKnown, IReadOnlyList<UnreadableItem> NewlyKnown) r) => (r.AllKnown, r.NewlyKnown.Count);
}
