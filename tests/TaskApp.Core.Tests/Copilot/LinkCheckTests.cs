using TaskApp.Core.Copilot;

namespace TaskApp.Core.Tests.Copilot;

public class LinkCheckTests
{
    private static readonly string[] Tenant = ["contoso.sharepoint.com"];

    [Theory]
    [InlineData("https://teams.microsoft.com/l/message/19:abc@thread.v2/1", LinkVerdict.Allowed)]
    [InlineData("https://OUTLOOK.office.com/mail/inbox/id/XXXX", LinkVerdict.Allowed)]
    [InlineData("https://teams.cloud.microsoft/l/meeting/1", LinkVerdict.Allowed)]
    [InlineData("https://contoso.sharepoint.com/sites/Site1/File1.docx", LinkVerdict.Allowed)]
    [InlineData("https://fabrikam.sharepoint.com/sites/Site1", LinkVerdict.AskTenant)]
    [InlineData("https://a.b.sharepoint.com/x", LinkVerdict.Refused)]
    [InlineData("http://teams.microsoft.com/l/message/1", LinkVerdict.Refused)]
    [InlineData("https://teams.microsoft.com@evil.example/", LinkVerdict.Refused)]
    [InlineData("https://user@teams.microsoft.com/", LinkVerdict.Refused)]
    [InlineData("https://teams.microsoft.com:8443/", LinkVerdict.Refused)]
    [InlineData("https://teams.microsoft.com./", LinkVerdict.Refused)]
    [InlineData("https://teams.microsoft.com.evil.example/", LinkVerdict.Refused)]
    [InlineData("https://xn--tams-loa.microsoft.com/", LinkVerdict.Refused)]
    [InlineData("https://tеams.microsoft.com/", LinkVerdict.Refused)] // Cyrillic е
    [InlineData(@"https://evil.example\@teams.microsoft.com/", LinkVerdict.Refused)]
    [InlineData(@"https:\\teams.microsoft.com/x", LinkVerdict.Refused)]
    [InlineData(@"https://teams.microsoft.com\l/message/1", LinkVerdict.Refused)]
    [InlineData("javascript:alert(1)", LinkVerdict.Refused)]
    [InlineData("https://1.2.3.4/", LinkVerdict.Refused)]
    [InlineData("none", LinkVerdict.Refused)]
    [InlineData(null, LinkVerdict.Refused)]
    public void Check(string? link, LinkVerdict verdict) => Assert.Equal(verdict, LinkCheck.Check(link, Tenant));

    [Fact]
    public void Too_long_is_refused() =>
        Assert.Equal(LinkVerdict.Refused, LinkCheck.Check("https://teams.microsoft.com/" + new string('a', 2000), Tenant));

    [Fact]
    public void Normalise_keeps_only_the_item_parameters()
    {
        Assert.Equal("https://outlook.office.com/owa/?itemid=XXXX&threadid=T1",
            LinkCheck.Normalise("HTTPS://Outlook.Office.com/owa/?viewmodel=ReadMessageItem&threadId=T1&ItemID=XXXX&exvsurl=1#frag"));
        Assert.Equal("https://teams.microsoft.com/l/message/19:abc@thread.v2/1",
            LinkCheck.Normalise("https://teams.microsoft.com/l/message/19:abc@thread.v2/1?tenantId=t&context=%7B%7D"));
        Assert.Equal(LinkCheck.Normalise("https://teams.microsoft.com/x?id=2&messageId=1"),
            LinkCheck.Normalise("https://teams.microsoft.com/x?messageId=1&id=2&utm_source=y"));
        Assert.Equal(LinkCheck.Normalise("https://outlook.office.com/owa/?ItemID=XXXX"),
            LinkCheck.Normalise("https://outlook.office.com/owa/?itemid=XXXX"));
        Assert.Equal("https://outlook.office.com/owa/?itemid=XXXX", LinkCheck.Normalise("https://outlook.office.com/owa/?ITEMID=XXXX"));
        Assert.Null(LinkCheck.Normalise("javascript:alert(1)"));
        Assert.Null(LinkCheck.Normalise(@"https:\\teams.microsoft.com/x"));
    }
}
