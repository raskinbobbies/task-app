using TaskApp.Outlook.Mapping;
using Xunit;

namespace TaskApp.Outlook.Tests;

public sealed class GoneProofTests
{
    private const string Inbox = "00AA01", Projects = "00AA02", Archive = "00AA03", Deleted = "00AA09", Old = "00AA0A";

    [Fact]
    public void Mail_moved_to_a_subfolder_and_still_there_isnt_gone() =>
        Assert.False(GoneProof.Decide(ItemLookup.Found, [Projects, Inbox, "root"], Deleted));

    [Fact]
    public void Mail_still_in_the_inbox_or_in_any_other_folder_of_the_store_isnt_gone()
    {
        Assert.False(GoneProof.Decide(ItemLookup.Found, [Inbox, "root"], Deleted));
        Assert.False(GoneProof.Decide(ItemLookup.Found, [Archive, "root"], Deleted));
    }

    [Fact]
    public void Mail_the_owner_deleted_is_gone_also_in_a_folder_under_deleted_items()
    {
        Assert.True(GoneProof.Decide(ItemLookup.Found, [Deleted, "root"], Deleted));
        Assert.True(GoneProof.Decide(ItemLookup.Found, [Old, Deleted.ToLowerInvariant(), "root"], Deleted));
    }

    [Fact]
    public void Not_found_is_gone() => Assert.True(GoneProof.Decide(ItemLookup.NotFound, null, null));

    [Fact]
    public void An_answer_outlook_couldnt_give_proves_nothing()
    {
        Assert.Null(GoneProof.Decide(ItemLookup.Unknown, null, Deleted));
        Assert.Null(GoneProof.Decide(ItemLookup.Found, null, Deleted)); // folder chain unreadable
        Assert.Null(GoneProof.Decide(ItemLookup.Found, [], Deleted));
        Assert.Null(GoneProof.Decide(ItemLookup.Found, [Projects, Inbox], null)); // Deleted Items unreadable
    }

    [Theory]
    [InlineData(unchecked((int)0x8004010F), true)] // MAPI_E_NOT_FOUND
    [InlineData(unchecked((int)0x80040107), true)] // MAPI_E_INVALID_ENTRYID
    [InlineData(unchecked((int)0x80070057), true)] // E_INVALIDARG
    [InlineData(unchecked((int)0x80070005), false)] // E_ACCESSDENIED (guard): proves nothing
    [InlineData(unchecked((int)0x80004004), false)] // E_ABORT (guard)
    [InlineData(unchecked((int)0x80040115), false)] // MAPI_E_NETWORK_ERROR: store offline
    public void Only_no_such_mail_errors_count_as_not_found(int hresult, bool noSuchMail) =>
        Assert.Equal(noSuchMail, GoneProof.IsNoSuchMail(hresult));
}
