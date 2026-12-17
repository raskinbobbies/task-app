using System.Runtime.InteropServices;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Tests;

/// <summary>The address book lookup behind OutlookContactEnricher, against late-bound fakes of the Outlook objects.</summary>
public class ContactOrgReaderTests
{
    public sealed class Ns(Recipient r) { public Recipient CreateRecipient(string _) => r; }
    public sealed class Recipient(Entry e) { public bool Resolve() => true; public Entry AddressEntry => e; }
    public sealed class Entry(User? u) { public User? GetExchangeUser() => u; }
    public sealed class Manager { public string PrimarySmtpAddress => "jo@example.test"; }
    public sealed class User(Manager? m, Exception? error = null)
    {
        public string Department => error is null ? "Finance" : throw error;
        public string JobTitle => "Analyst";
        public string CompanyName => "Contoso";
        public Manager? GetExchangeUserManager() => m;
    }

    private readonly List<object> _released = [];
    private readonly GuardGate _gate = new(new FakeClock());

    public ContactOrgReaderTests() => _gate.RecordFirst(GuardOutcome.Allowed);

    private ContactOrgInfo? Read(User? user, bool ran = true)
    {
        Assert.Equal(ran, ContactOrgReader.TryRead(new Ns(new Recipient(new Entry(user))), "sam@acme.example", _gate,
            o => { if (o is not null) _released.Add(o); }, e => e is OperationCanceledException, out var info));
        return info;
    }

    [Fact]
    public void Exchange_user_external_and_failing_entries_release_every_object()
    {
        Assert.Equal(new ContactOrgInfo("Finance", "Analyst", "Contoso", "jo@example.test"), Read(new User(new Manager())));
        Assert.Equal([typeof(Manager), typeof(User), typeof(Entry), typeof(Recipient)], _released.Select(o => o.GetType()));

        _released.Clear();
        Assert.Equal(new ContactOrgInfo(null, null, "Acme", null), Read(null));
        Assert.Equal([typeof(Entry), typeof(Recipient)], _released.Select(o => o.GetType()));

        _released.Clear();
        Assert.Null(Read(new User(null, new COMException("broken", unchecked((int)0x80004005)))));
        Assert.Equal(3, _released.Count);

        _released.Clear();
        Assert.Throws<OperationCanceledException>(() => Read(new User(null, new OperationCanceledException())));
        Assert.Equal(3, _released.Count);

        _gate.Reset();
        Assert.Null(Read(null, ran: false)); // nothing is read until the guard has been seen open
    }

    [Theory]
    [InlineData("acme.example", "Acme")]
    [InlineData("mail.acme.co.uk", "Acme")]
    [InlineData("gmail.com", null)]
    [InlineData("outlook.com", null)]
    [InlineData("hotmail.co.uk", null)]
    [InlineData("yahoo.com", null)]
    [InlineData("icloud.com", null)]
    [InlineData("fastmail.com", null)]
    [InlineData("zoho.com", null)]
    public void Company_from_domain(string domain, string? expected) =>
        Assert.Equal(expected, ContactOrgReader.CompanyFromDomain("sam@" + domain));

    [Fact]
    public void Company_from_domain_returns_null_for_non_address() =>
        Assert.Null(ContactOrgReader.CompanyFromDomain("not an address"));

    [Theory]
    [InlineData("Lee, Chan-Ho <chan.ho@acme.example>", "Acme")]
    [InlineData("  < chan.ho@mail.acme.example >  ", "Acme")]
    [InlineData("\"Team <Ops>\" <sam@acme.example>", "Acme")]
    [InlineData("  sam@acme.example  ", "Acme")]
    [InlineData("<>", null)]
    [InlineData("Lee, Chan-Ho <not-an-email>", null)]
    public void Company_from_domain_handles_angle_brackets_and_whitespace(string address, string? expected) =>
        Assert.Equal(expected, ContactOrgReader.CompanyFromDomain(address));

    [Fact]
    public void Company_from_domain_ignores_consumer_domains_inside_angle_brackets() =>
        Assert.Null(ContactOrgReader.CompanyFromDomain("Lee, Chan-Ho <chan.ho@" + "gmail.com>"));
}
