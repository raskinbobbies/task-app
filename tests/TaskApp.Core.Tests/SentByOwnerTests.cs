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
}
