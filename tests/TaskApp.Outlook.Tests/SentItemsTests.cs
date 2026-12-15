using System.Globalization;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

public class SentItemsTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly DateTimeOffset Since = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    private sealed record Item(int Minute, int Class = SentItems.OlMail, string? Subject = null, string? Conversation = "conv-1", bool NoDate = false, bool Throws = false, string? Id = null)
        : ISentItem
    {
        public bool Released { get; set; }
        int ISentItem.Class => Throws ? throw new InvalidOperationException("Item can't be read") : Class;
        public string EntryId => Id ?? $"sent-{Minute}";
        string? ISentItem.Subject => Subject ?? $"Question {Minute}";
        public DateTime SentLocal => NoDate ? new DateTime(4501, 1, 1) : Since.UtcDateTime.AddMinutes(Minute);
        string? ISentItem.ConversationId => Conversation;
    }

    private static FolderRead Scan(List<Item> items, int cap, List<string>? skipped = null) =>
        FolderScan.Run(items, i => SentItems.Read(i, Utc), i => SentItems.ReadThrough(i, Utc), cap, FolderScan.MaxExamined(cap),
            new ReadBudget(TimeSpan.FromMinutes(5)), skipped ?? [], e => e is OperationCanceledException, i => i.Released = true, CancellationToken.None);

    [Theory]
    [InlineData("en-US")]
    [InlineData("en-GB")]
    [InlineData("de-DE")]
    public void Sent_filter_is_the_sent_date_in_utc_in_the_users_locale(string locale)
    {
        var culture = CultureInfo.GetCultureInfo(locale);
        var since = new DateTimeOffset(2026, 12, 10, 19, 30, 45, TimeSpan.FromHours(10));
        var filter = SentItems.SentFilter(since, culture);
        Assert.Equal($"@SQL=\"urn:schemas:httpmail:date\" > '{MailMapper.OutlookDate(new DateTime(2026, 12, 10, 9, 30, 0), culture)}'", filter);
        Assert.DoesNotContain("datereceived", filter);
        Assert.DoesNotContain('\u202F', filter);
    }

    [Fact]
    public void A_sent_item_maps_from_unguarded_fields_only_and_invents_none()
    {
        var raw = SentItems.Read(new Item(5, Subject: "Can you confirm?"), Utc)!;
        Assert.True(raw.Degraded);
        var m = SentItems.Select(new FolderRead([raw], false), Since, Utc).Single();
        Assert.Equal(SourceKind.Sent, m.Kind);
        Assert.Equal("sent-5", m.SourceId);
        Assert.Equal("Can you confirm?", m.Subject);
        Assert.Equal("conv-1", m.ConversationId);
        Assert.Equal(Since.AddMinutes(5), m.ReceivedAt); // SentOn, in UTC
        Assert.Equal("", m.From);
        Assert.Null(m.FromAddress);
        Assert.Empty(m.To);
        Assert.Empty(m.Cc);
        Assert.Equal("", m.Body);
    }

    [Fact]
    public void An_empty_conversation_id_is_none_and_a_missing_subject_is_empty()
    {
        var raw = SentItems.Read(new NoSubject(), Utc)!;
        var m = SentItems.Select(new FolderRead([raw], false), Since, Utc).Single();
        Assert.Null(m.ConversationId);
        Assert.Equal("", m.Subject);
    }

    private sealed class NoSubject : ISentItem
    {
        public int Class => SentItems.OlMail;
        public string EntryId => "sent-x";
        public string? Subject => null;
        public DateTime SentLocal => Since.UtcDateTime.AddMinutes(1);
        public string? ConversationId => "";
    }

    [Fact]
    public void Sent_time_in_the_dst_fall_back_hour_is_stamped_later_with_the_earlier_as_the_resume_point()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "Eastern Standard Time" : "America/New_York");
        var ambiguous = new DateTime(2026, 11, 1, 1, 30, 0); // 01:30 happens twice
        var raw = SentItems.Read(new Ambiguous(ambiguous), zone)!;
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 6, 30, 0, TimeSpan.Zero), raw.ReceivedAt); // EST, the later one
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero), raw.EarliestAt); // EDT, the earlier one
    }

    private sealed class Ambiguous(DateTime sent) : ISentItem
    {
        public int Class => SentItems.OlMail;
        public string EntryId => "sent-dst";
        public string? Subject => "x";
        public DateTime SentLocal => sent;
        public string? ConversationId => null;
    }

    [Fact]
    public void Non_mail_is_skipped_and_an_item_without_a_sent_time_is_named_not_returned()
    {
        var items = new List<Item> { new(1, Class: 26), new(2, NoDate: true), new(3), new(4, Class: 53, NoDate: true) };
        var skipped = new List<string>();
        var read = Scan(items, cap: 10, skipped);
        Assert.Equal(["sent-3"], read.Items.Select(m => m.EntryId));
        Assert.Single(skipped);
        Assert.Contains("no sent time", skipped[0]);
        Assert.All(items, i => Assert.True(i.Released));
        Assert.False(read.Partial);
        Assert.Equal(Since.AddMinutes(3), read.ReadThrough);
    }

    [Fact]
    public void An_unreadable_item_is_skipped_and_the_scan_goes_on()
    {
        var items = new List<Item> { new(1, Throws: true), new(2) };
        var skipped = new List<string>();
        var read = Scan(items, cap: 10, skipped);
        Assert.Equal(["sent-2"], read.Items.Select(m => m.EntryId));
        Assert.Single(skipped);
    }

    [Fact]
    public void A_capped_read_returns_only_what_is_older_than_where_it_got_to_and_says_so()
    {
        var items = Enumerable.Range(1, 5).Select(i => new Item(i * 10)).ToList(); // 200 in production; 3 here
        var read = Scan(items, cap: 3);
        Assert.True(read.Partial && read.Capped);
        var returned = SentItems.Select(read, Since, Utc);
        // The newest item read shares its time with where the read stopped: it waits for the next read.
        Assert.Equal(["sent-10", "sent-20"], returned.Select(m => m.SourceId));
        Assert.All(returned, m => Assert.Equal(SourceKind.Sent, m.Kind));
        Assert.Equal("Sent Items read stopped at 3 items; the rest comes in the next sync.", SentItems.PartialNote(read, false, 3, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void A_complete_read_has_no_note_and_a_give_up_names_the_minute()
    {
        var complete = Scan([new Item(1)], cap: 10);
        Assert.Null(SentItems.PartialNote(complete, false, 10, TimeSpan.FromMinutes(5)));
        Assert.Contains("over 200 items were sent in one minute", SentItems.PartialNote(complete, true, 200, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task More_sent_in_one_minute_than_the_cap_is_read_again_with_a_bigger_cap()
    {
        // 6 items share one minute and the cap is 2: the read is stuck, so the inbox's rule doubles the cap.
        var items = Enumerable.Range(0, 6).Select(n => new Item(1, Id: $"sent-1-{n}")).ToList();
        var caps = new List<int>();
        var (read, cap, gaveUp) = await MailMerge.ReadAdvancingAsync(c => { caps.Add(c); return Task.FromResult(Scan(items, c)); }, Since, Utc, 2);
        Assert.Equal([2, 4, 8], caps);
        Assert.False(gaveUp);
        Assert.Equal(8, cap);
        Assert.Equal(6, SentItems.Select(read, Since, Utc).Count);
    }

    [Fact]
    public void The_diagnostics_line_has_counts_and_time_and_no_subjects()
    {
        Assert.Equal("Sent Items: not read yet", SentItems.Line(null));
        Assert.Equal("Sent Items: 7 read in 340 ms", SentItems.Line(new SentReadStats(7, TimeSpan.FromMilliseconds(340), false, 0)));
        Assert.Equal("Sent Items: 200 read in 1250 ms, 2 skipped, stopped early (the rest comes next sync)",
            SentItems.Line(new SentReadStats(200, TimeSpan.FromMilliseconds(1250), true, 2)));
        Assert.StartsWith("Sent Items: couldn't be read", SentItems.Line(new SentReadStats(0, TimeSpan.FromMilliseconds(12), true, 1, Unavailable: true)));
    }

    [Fact]
    public void A_sent_folder_that_cant_be_read_is_an_empty_read_with_a_skip_note()
    {
        var skipped = new List<string>();
        var none = new FolderRead([], true);
        var read = OptionalRead.Run<FolderRead>(() => throw new System.Runtime.InteropServices.COMException("no folder"), none, _ => false, skipped, SentItems.UnavailableNote);
        Assert.Same(none, read);
        Assert.Contains("Sent Items couldn't be read, so replies won't offer Done: COMException", skipped.Single());
    }

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    [Fact]
    public void A_missing_folder_is_partial_with_the_horizon_at_since_and_the_note_and_never_a_null_horizon()
    {
        var none = new FolderRead([], true);
        var cursor = new ReadCursor();
        var done = SentItems.Finish(none, unavailable: true, gaveUp: false, cap: 200, Since, Since, Utc, cursor, Timeout);
        Assert.Empty(done.Messages);
        Assert.True(done.Partial);
        Assert.Equal(Since, done.Horizon); // null would say "everything was read": mail still being tried would be called gone
        Assert.Equal(SentItems.UnavailableNote, done.Note);
        Assert.Equal(Since, cursor.FilterFrom(Since)); // the same period is read again next time
    }

    [Fact]
    public void A_complete_read_has_no_horizon_no_note_and_clears_the_cursor()
    {
        var cursor = new ReadCursor();
        var done = SentItems.Finish(Scan([new Item(5), new Item(7)], cap: 10), false, false, 10, Since, Since, Utc, cursor, Timeout);
        Assert.Equal(["sent-5", "sent-7"], done.Messages.Select(m => m.SourceId));
        Assert.False(done.Partial);
        Assert.Null(done.Horizon);
        Assert.Null(done.Note);
        Assert.Equal(Since, cursor.FilterFrom(Since));
    }

    [Fact]
    public void A_capped_read_is_partial_with_a_horizon_and_the_cursor_resumes_a_minute_before_where_it_got_to()
    {
        var items = Enumerable.Range(1, 5).Select(i => new Item(i * 10)).ToList();
        var cursor = new ReadCursor();
        var done = SentItems.Finish(Scan(items, cap: 3), false, false, 3, Since, Since, Utc, cursor, Timeout);
        Assert.Equal(["sent-10", "sent-20"], done.Messages.Select(m => m.SourceId));
        Assert.True(done.Partial);
        Assert.Equal(Since.AddMinutes(30), done.Horizon);
        Assert.Contains("stopped at 3 items", done.Note);
        Assert.Equal(Since.AddMinutes(30) - ReadCursor.Overlap, cursor.FilterFrom(Since));
        Assert.Equal(Since.AddMinutes(1), cursor.FilterFrom(Since.AddMinutes(1))); // a newer since starts where it says
    }

    [Fact]
    public void Giving_up_on_a_minute_is_partial_names_it_and_skips_past_it()
    {
        var read = Scan(Enumerable.Range(0, 4).Select(n => new Item(10, Id: $"sent-10-{n}")).ToList(), cap: 10);
        var cursor = new ReadCursor();
        var done = SentItems.Finish(read, false, gaveUp: true, 10, Since, Since, Utc, cursor, Timeout);
        Assert.True(done.Partial);
        Assert.Equal(Since.AddMinutes(10), done.Horizon);
        Assert.Contains("over 10 items were sent in one minute", done.Note);
        Assert.Equal(Since.AddMinutes(11), cursor.FilterFrom(Since)); // the minute after the one given up on
    }
}
