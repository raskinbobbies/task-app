using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>The waiting owner check follows the owner's addresses as they are now, and falls back only when none is left.</summary>
public sealed class SentByOwnerTests
{
    private static SourceMessage From(string address) => Fx.Msg(from: "Alex", at: Fx.Wed10am) with { FromAddress = address };

    [Fact]
    public void A_removed_address_is_no_longer_the_owners()
    {
        var options = new CoreOptions { OwnerAddresses = ["alex.rivera@example.test"], LastOwnerAddresses = ["alex.rivera@example.test", "alex@work.example.test"] };

        Assert.True(TaskService.SentByOwner(From("Alex.Rivera@example.test"), options));
        Assert.False(TaskService.SentByOwner(From("alex@work.example.test"), options)); // removed in Settings: not kept until a restart
    }

    [Fact]
    public void With_no_address_left_the_last_list_still_tells_the_owners_mail_apart()
    {
        var options = new CoreOptions { LastOwnerAddresses = ["alex.rivera@example.test"] };

        Assert.True(TaskService.SentByOwner(From("alex.rivera@example.test"), options));
        Assert.False(TaskService.SentByOwner(From("pat.kim@example.test"), options));
        Assert.False(TaskService.SentByOwner(From("alex.rivera@example.test"), new CoreOptions())); // none ever: fails, as before
    }

    [Fact]
    public void LastOwnerAddresses_fallback_also_excludes_owner_in_Recipients_and_AskedRecipient()
    {
        var options = new CoreOptions { LastOwnerAddresses = ["alex.rivera@example.test"] };
        var msg = new SourceMessage("s1", SourceKind.Sent, "Alex", "alex.rivera@example.test",
            ["Alex <alex.rivera@example.test>", "Pat Kim <pat.kim@example.test>"], [], "Sync", "Please send update", Fx.Wed10am, "c1");

        var recipients = TaskService.Recipients(msg, options);
        var only = Assert.Single(recipients);
        Assert.Equal("pat.kim@example.test", only.Address);

        Assert.Null(TaskService.AskedRecipient("Alex", msg, recipients, options));
        Assert.Equal("pat.kim@example.test", TaskService.AskedRecipient("Pat", msg, recipients, options)?.Address);
    }
}
