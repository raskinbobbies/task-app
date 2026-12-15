using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

/// <summary>Flagged sent mail handed from the To-Do read to the sent source (docs/SENT-ITEMS.md, "Flagged sent mail").</summary>
public class FlaggedSentMailTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly DateTimeOffset Since = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    private static RawMail Mail(string id, int minute) =>
        new(id, "Alex Rivera", "alex@example.test", [new RawRecipient("Sam Rivers", "sam@example.test", RecipientType.To)],
            "Quarterly deck", "Could you send the deck?", null, Since.AddMinutes(minute), "conv-1");

    private static SourceMessage Read(string id, int minute) => SentItems.Select(new FolderRead([Mail(id, minute)], false), Since.AddMinutes(-1), Utc).Single();

    [Fact]
    public void A_To_Do_read_splits_into_received_mail_and_sent_mail_keeping_its_marks()
    {
        var read = new FolderRead([Mail("in-1", 1), Mail("sent-1", 2), Mail("in-2", 3)], Partial: true, Capped: true);

        var (received, sent) = FlaggedSentMail.Split(read, new HashSet<string> { "sent-1" });

        Assert.Equal(["in-1", "in-2"], received.Items.Select(m => m.EntryId));
        Assert.True(received.Partial && received.Capped);
        Assert.Equal(["sent-1"], sent.Select(m => m.EntryId));
    }

    private static readonly OwnerKeys Owner = new(["alex@example.test"], ["Alex Rivera"]);

    /// <summary>
    /// A flagged mail as Outlook gives it. <paramref name="Sent"/> is true for received mail too; null: reading it throws
    /// (a transient RPC error). <paramref name="GateOpen"/> false: the guard keeps the sender back.
    /// </summary>
    private sealed record Item(string Id, string? Sender, MailPlace Place = MailPlace.Elsewhere, bool? Sent = true, bool GateOpen = true);

    private static RawMail Received(Item i) => i.GateOpen
        ? Mail(i.Id, 1) with { SenderName = "Someone", SenderSmtp = i.Sender }
        : RawMail.Unguarded(i.Id, "Quarterly deck", Since.AddMinutes(1), "conv-1");

    private static Func<Item, RawMail?> Router(HashSet<string> sentIds, OwnerKeys? owner = null) =>
        FlaggedSentMail.Route<Item>(i => i.Sent ?? throw new InvalidOperationException("RPC failed"), i => i.Place,
            i => Received(i) with { Subject = "read as sent" }, Received, owner ?? Owner, sentIds);

    private static bool ReadAsSent(Item item, OwnerKeys? owner = null)
    {
        var ids = new HashSet<string>();
        var mail = Router(ids, owner)(item);
        Assert.Equal(ids.Contains(item.Id), mail!.Subject == "read as sent");
        return ids.Contains(item.Id);
    }

    [Theory]
    [InlineData(MailPlace.Inbox)]
    [InlineData(MailPlace.Elsewhere)]
    [InlineData(MailPlace.SentItems)] // dragged there
    public void Received_mail_is_received_wherever_it_lies_though_Outlook_says_Sent(MailPlace place)
    {
        Assert.False(ReadAsSent(new Item("in-1", "sam@example.test", place)));
        Assert.False(ReadAsSent(new Item("in-1", null, place))); // a sender with no readable address isn't known to be the owner
    }

    [Theory]
    [InlineData(MailPlace.SentItems)]
    [InlineData(MailPlace.Elsewhere)] // filed in a project folder
    public void Mail_from_one_of_the_owners_addresses_is_sent_mail(MailPlace place) =>
        Assert.True(ReadAsSent(new Item("sent-1", "Alex@Example.test", place)));

    [Fact]
    public void The_owners_mail_to_themselves_in_the_Inbox_is_received() =>
        Assert.False(ReadAsSent(new Item("in-1", "alex@example.test", MailPlace.Inbox)));

    [Theory]
    [InlineData(MailPlace.SentItems, true)]
    [InlineData(MailPlace.Inbox, false)]
    [InlineData(MailPlace.Elsewhere, false)] // can't tell: received, so the flag makes a task
    public void With_the_sender_kept_back_only_Sent_Items_is_sent(MailPlace place, bool sent) =>
        Assert.Equal(sent, ReadAsSent(new Item("m-1", "alex@example.test", place, GateOpen: false)));

    [Fact]
    public void A_draft_and_mail_read_without_owner_addresses_are_not_sent_mail()
    {
        Assert.False(ReadAsSent(new Item("draft", "alex@example.test", Sent: false)));
        Assert.False(ReadAsSent(new Item("m-1", "alex@example.test"), OwnerKeys.None));
    }

    /// <summary>As Core's owner check: with the last address cleared, sent mail is still judged by the last ones there were.</summary>
    [Fact]
    public void With_the_last_address_cleared_sent_mail_is_still_told_by_the_one_before()
    {
        var cleared = Owner.With([], ["Alex Rivera"]);
        Assert.True(ReadAsSent(new Item("sent-1", "alex@example.test", MailPlace.SentItems), cleared));
        Assert.True(ReadAsSent(new Item("sent-1", "alex@example.test"), cleared.With([], [])));
        Assert.False(ReadAsSent(new Item("in-1", "sam@example.test"), cleared));
        Assert.False(cleared.Matches(null, "alex@example.test")); // every other use: gone at once

        var other = cleared.With(["alex@work.example.test"], []);
        Assert.True(ReadAsSent(new Item("sent-2", "alex@work.example.test"), other));
        Assert.False(ReadAsSent(new Item("sent-1", "alex@example.test"), other));
    }

    [Fact]
    public void Where_a_mail_lies_comes_from_its_folder_chain()
    {
        Assert.Equal(MailPlace.Inbox, FlaggedSentMail.PlaceOf(["inbox", "root"], "inbox", "sent"));
        Assert.Equal(MailPlace.Elsewhere, FlaggedSentMail.PlaceOf(["project", "inbox", "root"], "inbox", "sent"));
        Assert.Equal(MailPlace.SentItems, FlaggedSentMail.PlaceOf(["sent", "root"], "inbox", "sent"));
        Assert.Equal(MailPlace.SentItems, FlaggedSentMail.PlaceOf(["2026", "sent", "root"], "inbox", "sent"));
        Assert.Equal(MailPlace.Elsewhere, FlaggedSentMail.PlaceOf(["sent", "root"], "inbox", null)); // no Sent Items folder
        Assert.Equal(MailPlace.Elsewhere, FlaggedSentMail.PlaceOf([], null, null));
        Assert.Equal(MailPlace.Elsewhere, FlaggedSentMail.PlaceOf(null, "inbox", "sent"));
    }

    [Fact]
    public void A_mail_flagged_through_the_other_source_is_never_called_unflagged()
    {
        HashSet<string> own = ["a"], other = ["b"], none = [];
        Assert.True(FlaggedSentMail.FlagState("a", own, other, true, none));
        Assert.Null(FlaggedSentMail.FlagState("b", own, other, true, none));
        Assert.False(FlaggedSentMail.FlagState("c", own, other, true, none));
        Assert.False(FlaggedSentMail.FlagState("b", own, null, true, none)); // waiting off: one source only
    }

    [Fact]
    public void A_mail_whose_Sent_flag_cant_be_read_is_unreadable_and_named()
    {
        var sentIds = new HashSet<string>();
        var skipped = new List<string>();
        var unreadable = new List<UnreadableItem?>();

        var scan = FolderScan.Run([new Item("in-1", "sam@example.test"), new Item("sent-1", "alex@example.test"), new Item("odd", null, Sent: null)],
            Router(sentIds), _ => null, 10, FolderScan.MaxExamined(10), new ReadBudget(TimeSpan.FromMinutes(5)), skipped, _ => false, _ => { },
            CancellationToken.None, identify: i => new UnreadableItem(i.Id, "subject"), unreadable: unreadable);

        Assert.Equal(["in-1", "sent-1"], scan.Items.Select(m => m.EntryId));
        Assert.Equal(["sent-1"], sentIds);
        Assert.Equal(["odd"], unreadable.Select(u => u!.Id));
        Assert.Single(skipped);
    }

    [Fact]
    public void The_snapshot_is_swapped_whole()
    {
        var flagged = new FlaggedSentMail();
        flagged.Set([Mail("sent-1", 1)]);
        Assert.Equal(["sent-1"], flagged.Ids);

        flagged.Set([]);
        Assert.Empty(flagged.Ids);
        Assert.Empty(flagged.Items);
    }

    [Fact]
    public void A_complete_read_returns_flagged_sent_mail_of_any_age_once_as_sent_mail_oldest_first()
    {
        var read = new List<SourceMessage> { Read("sent-5", 5) };

        var all = FlaggedSentMail.Add(read, [Mail("sent-5", 5), Mail("old", -600), Mail("new", 30)], partial: false, horizon: null, Since, Utc);

        Assert.Equal(["old", "sent-5", "new"], all.Select(m => m.SourceId));
        Assert.All(all, m => Assert.Equal(SourceKind.Sent, m.Kind));
    }

    [Fact]
    public void A_partial_read_holds_back_flagged_mail_newer_than_where_it_got_to()
    {
        var all = FlaggedSentMail.Add([Read("sent-5", 5)], [Mail("old", -600), Mail("new", 30)], partial: true,
            horizon: Since.AddMinutes(10), Since, Utc);

        Assert.Equal(["old", "sent-5"], all.Select(m => m.SourceId));

        // A folder that couldn't be read proves nothing past since.
        Assert.Equal(["old"], FlaggedSentMail.Add([], [Mail("old", -600), Mail("new", 30)], partial: true, horizon: Since, Since, Utc)
            .Select(m => m.SourceId));
    }

    [Fact]
    public void With_nothing_flagged_the_read_is_returned_as_it_was()
    {
        var read = new List<SourceMessage> { Read("sent-5", 5) };
        Assert.Same(read, FlaggedSentMail.Add(read, [], partial: false, horizon: null, Since, Utc));
    }

    private static SourceMessage ReadRecipients(params RawRecipient[] recipients) =>
        SentItems.Select(new FolderRead([Mail("sent-1", 5) with { Recipients = recipients }], false), Since.AddMinutes(-1), Utc).Single();

    [Fact]
    public void A_sent_mails_bcc_recipients_follow_its_cc_ones()
    {
        var m = ReadRecipients(
            new("Alex Rivera", "alex@example.test", RecipientType.To),
            new("Sam Rivers", "sam@example.test", RecipientType.Cc),
            new("Priya Shah", "priya@example.test", RecipientType.Bcc),
            new("Lee Park", null, RecipientType.Bcc));
        Assert.Equal(["Alex Rivera <alex@example.test>"], m.To);
        Assert.Equal(["Sam Rivers <sam@example.test>", "Priya Shah <priya@example.test>", "Lee Park"], m.Cc);
    }

    [Fact]
    public void A_sent_mail_without_bcc_keeps_its_cc_list_as_it_was()
    {
        var m = ReadRecipients(new RawRecipient("Alex Rivera", "alex@example.test", RecipientType.To));
        Assert.Empty(m.Cc);
    }

    [Fact]
    public void The_inbox_mapping_leaves_bcc_out()
    {
        var raw = Mail("in-1", 5) with { Recipients = [new("Alex Rivera", "alex@example.test", RecipientType.To), new("Priya Shah", "priya@example.test", RecipientType.Bcc)] };
        Assert.Empty(MailMapper.Map(raw, Utc).Cc);
    }
}
