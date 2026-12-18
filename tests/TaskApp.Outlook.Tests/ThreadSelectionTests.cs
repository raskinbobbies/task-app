using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

/// <summary>What the thread reader keeps from Outlook's rows: the newest mail, and the thread in time order.</summary>
public class ThreadSelectionTests
{
    private const string Deleted = "DELETED-FOLDER";
    private const string Sent = "SENT-FOLDER";
    private static readonly DateTime T1 = new(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T2 = new(2026, 12, 11, 14, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T3 = new(2026, 12, 12, 16, 0, 0, DateTimeKind.Utc);

    private static ThreadCandidate Row(string id, DateTime at, string? parent = null, string? cls = "IPM.Note", bool unsent = false,
        bool fromSent = false, string? store = null, string? sender = "Alex Rivera", string? subject = "Budget") =>
        new(id, store, at, cls, unsent, parent, sender, subject, fromSent);

    [Fact]
    public void Latest_picks_the_newest_mail_and_keeps_the_first_on_a_tie()
    {
        Assert.Equal("B", ThreadSelection.Latest([Row("A", T1), Row("B", T3), Row("C", T2)], Deleted)!.EntryId);
        Assert.Equal("A", ThreadSelection.Latest([Row("A", T2), Row("B", T2)], Deleted)!.EntryId);
        Assert.Null(ThreadSelection.Latest([], Deleted));
    }

    [Fact]
    public void Latest_skips_deleted_items_drafts_meetings_and_rows_with_no_id()
    {
        var latest = ThreadSelection.Latest([
            Row("OLD", T1),
            Row("BIN", T3, parent: Deleted.ToLowerInvariant()),
            Row("DRAFT", T3, unsent: true),
            Row("MEETING", T3, cls: "IPM.Schedule.Meeting.Request"),
            Row(" ", T3),
            Row("SMIME", T2, cls: "IPM.Note.SMIME"),
        ], Deleted);

        Assert.Equal("SMIME", latest!.EntryId);
    }

    [Fact]
    public void A_row_in_Deleted_Items_counts_when_Deleted_Items_is_unknown()
    {
        Assert.Equal("BIN", ThreadSelection.Latest([Row("A", T1), Row("BIN", T2, parent: Deleted)], deletedItemsEntryId: null)!.EntryId);
    }

    [Fact]
    public void Emails_are_oldest_first_one_per_entry_id_without_deleted_items()
    {
        var emails = ThreadSelection.Emails([
            Row("C", T3, store: "store-2"),
            Row("A", T1, sender: " Priya Nair ", subject: " Re: Budget "),
            Row("BIN", T2, parent: Deleted),
            Row("c", T3, store: "store-other"), // the same mail found again (another folder read)
            Row("B", T2),
        ], Deleted, Sent);

        Assert.Equal(["A", "B", "C"], emails.Select(e => e.EntryId));
        Assert.Equal("store-2", emails[2].StoreId); // the first copy read wins
        Assert.Equal("Priya Nair", emails[0].Sender);
        Assert.Equal("Re: Budget", emails[0].Subject);
        Assert.Equal(new DateTimeOffset(T1), emails[0].ReceivedAt);
    }

    [Fact]
    public void Emails_mark_mails_from_Sent_Items_as_sent()
    {
        var emails = ThreadSelection.Emails([
            Row("IN", T1),
            Row("OUT-TABLE", T2, parent: Sent), // a conversation row whose folder is Sent Items
            Row("OUT-FOLDER", T3, fromSent: true), // read from Sent Items by conversation id
        ], Deleted, Sent);

        Assert.Equal([false, true, true], emails.Select(e => e.IsSent));
    }

    [Fact]
    public void A_duplicate_seen_in_Sent_Items_makes_the_mail_sent_and_fills_an_unknown_time()
    {
        var emails = ThreadSelection.Emails([Row("X", DateTime.MinValue), Row("X", T2, fromSent: true)], Deleted, Sent);

        var only = Assert.Single(emails);
        Assert.True(only.IsSent);
        Assert.Equal(new DateTimeOffset(T2), only.ReceivedAt);
    }

    private sealed class Folder(string name, params Folder[] children)
    {
        public string Name { get; } = name;
        public Folder[] Children { get; } = children;
        public int Released { get; set; }
        public bool Unreadable { get; init; }
    }

    private static IReadOnlyList<Folder> ChildrenOf(Folder f) => f.Unreadable ? [] : f.Children;

    [Fact]
    public void Walk_visits_subfolders_breadth_first_and_releases_each_once()
    {
        var deep = new Folder("Projects/Alpha/Q1");
        var alpha = new Folder("Projects/Alpha", deep);
        var projects = new Folder("Projects", alpha);
        var news = new Folder("Newsletters");
        var inbox = new Folder("Inbox", projects, news);
        var visited = new List<string>();

        var count = ThreadSelection.Walk(inbox, ChildrenOf, f => visited.Add(f.Name), f => f.Released++, 4, 100, CancellationToken.None);

        Assert.Equal(4, count);
        Assert.Equal(["Projects", "Newsletters", "Projects/Alpha", "Projects/Alpha/Q1"], visited);
        Assert.All(new[] { projects, news, alpha, deep }, f => Assert.Equal(1, f.Released));
        Assert.Equal(0, inbox.Released); // the root is the caller's
    }

    [Fact]
    public void Walk_stops_at_the_depth_and_count_limits_and_still_releases_what_it_listed()
    {
        var deep = new Folder("A/B/C");
        var b = new Folder("A/B", deep);
        var a = new Folder("A", b);
        var others = Enumerable.Range(0, 5).Select(i => new Folder($"F{i}")).ToArray();
        var inbox = new Folder("Inbox", [a, .. others]);
        var visited = new List<string>();

        ThreadSelection.Walk(inbox, ChildrenOf, f => visited.Add(f.Name), f => f.Released++, maxDepth: 2, maxCount: 100, CancellationToken.None);
        Assert.DoesNotContain("A/B/C", visited);
        Assert.Contains("A/B", visited);
        Assert.Equal(0, deep.Released); // never listed: never handed out

        visited.Clear();
        var count = ThreadSelection.Walk(inbox, ChildrenOf, f => visited.Add(f.Name), f => f.Released++, maxDepth: 4, maxCount: 3, CancellationToken.None);
        Assert.Equal(3, count);
        Assert.Equal(3, visited.Count);
        Assert.All(others, f => Assert.Equal(2, f.Released)); // listed both times, released both times
    }

    [Fact]
    public void Walk_releases_every_listed_folder_when_a_visit_throws_or_it_is_cancelled()
    {
        var kids = Enumerable.Range(0, 4).Select(i => new Folder($"F{i}")).ToArray();
        var inbox = new Folder("Inbox", kids);

        Assert.Throws<InvalidOperationException>(() =>
            ThreadSelection.Walk(inbox, ChildrenOf, f => { if (f.Name == "F1") throw new InvalidOperationException(); }, f => f.Released++,
                4, 100, CancellationToken.None));
        Assert.All(kids, f => Assert.Equal(1, f.Released));

        using var cts = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() =>
            ThreadSelection.Walk(inbox, ChildrenOf, f => { if (f.Name == "F0") cts.Cancel(); }, f => f.Released++, 4, 100, cts.Token));
        Assert.All(kids, f => Assert.Equal(2, f.Released));
    }

    [Fact]
    public void Walk_treats_an_unreadable_folder_as_having_no_subfolders()
    {
        var hidden = new Folder("Locked/Inner");
        var locked = new Folder("Locked", hidden) { Unreadable = true };
        var inbox = new Folder("Inbox", locked);
        var visited = new List<string>();

        ThreadSelection.Walk(inbox, ChildrenOf, f => visited.Add(f.Name), f => f.Released++, 4, 100, CancellationToken.None);

        Assert.Equal(["Locked"], visited);
    }
}
