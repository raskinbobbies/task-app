using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

public class RecipientReaderTests
{
    private static RawRecipient R(int i, RecipientType t) => new($"Person {i}", $"p{i}@example.test", t);

    [Fact]
    public void Reads_at_most_MaxRead_entries_however_many_there_are()
    {
        var asked = 0;
        var list = RecipientReader.Read(100_000, i => { asked++; return R(i, RecipientType.Bcc); });
        Assert.Equal(RecipientReader.MaxKept, list.Count);
        Assert.True(asked <= RecipientReader.MaxRead);
    }

    [Fact]
    public void Bcc_does_not_use_up_the_To_and_Cc_slots_whatever_order_Outlook_lists_them()
    {
        var owner = new RawRecipient("Alex Rivera", "alex@example.test", RecipientType.To);
        var list = RecipientReader.Read(61, i => i <= 60 ? R(i, RecipientType.Bcc) : owner);
        Assert.Contains(owner, list);
        Assert.Equal(RecipientReader.MaxKept, list.Count(r => r.Type == RecipientType.Bcc));
    }

    [Fact]
    public void Keeps_the_first_MaxKept_To_and_Cc_and_skips_unreadable_entries()
    {
        var list = RecipientReader.Read(80, i => i == 3 ? null : R(i, i % 2 == 0 ? RecipientType.To : RecipientType.Cc));
        Assert.Equal(RecipientReader.MaxKept, list.Count);
        Assert.DoesNotContain(list, r => r.Name == "Person 3");
        Assert.Equal("Person 1", list[0].Name);
    }

    [Fact]
    public void A_short_list_is_read_whole()
    {
        Assert.Equal(3, RecipientReader.Read(3, i => R(i, RecipientType.To)).Count);
        Assert.Empty(RecipientReader.Read(0, _ => throw new InvalidOperationException()));
    }
}
