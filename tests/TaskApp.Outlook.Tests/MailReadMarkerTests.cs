using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

public sealed class MailReadMarkerTests
{
    private sealed class FakeItem(bool unread) : IMailReadItem
    {
        public bool UnRead { get; set; } = unread;
        public int SaveCount { get; private set; }
        public void Save() => SaveCount++;
    }

    [Fact]
    public void Marks_unread_item_read_and_calls_Save()
    {
        var item = new FakeItem(unread: true);

        var saved = MailReadMarker.MarkIfUnread(item);

        Assert.True(saved);
        Assert.False(item.UnRead);
        Assert.Equal(1, item.SaveCount);
    }

    [Fact]
    public void Skips_Save_when_item_is_already_read()
    {
        var item = new FakeItem(unread: false);

        var saved = MailReadMarker.MarkIfUnread(item);

        Assert.False(saved);
        Assert.False(item.UnRead);
        Assert.Equal(0, item.SaveCount);
    }

    [Fact]
    public void NormalizeIds_drops_empty_entries_trims_and_deduplicates()
    {
        var ids = MailReadMarker.NormalizeIds(["", "  ", " A1 ", "B2", "A1", null!]);

        Assert.Equal(["A1", "B2"], ids);
    }
}
